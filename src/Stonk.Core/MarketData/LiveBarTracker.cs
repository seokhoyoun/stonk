using Stonk.Core.Models;
using Stonk.Core.Strategies;

namespace Stonk.Core.MarketData;

/// <summary>A minute bar that just completed, with the day's bars and summary up to it.</summary>
/// <param name="Bars">Completed bars of the day for the symbol, oldest first; the last one is the new bar.</param>
public sealed record CompletedMinuteBar(IReadOnlyList<MinuteBar> Bars, SessionSummary Session);

/// <summary>What one look at the broker's recent bars brought for a symbol.</summary>
/// <param name="NewBars">Bars not seen before (or seen with other values), oldest first. These are recorded.</param>
/// <param name="ToEvaluate">
/// The bar that closed just now, with the day's bars up to it, for the rule to decide
/// on; or <c>null</c> when there is no fresh, not yet decided bar.
/// </param>
/// <param name="Lateness">How long after its close the bar in <paramref name="ToEvaluate"/> became visible.</param>
/// <param name="SkippedLateBars">
/// New bars that came too late to decide on: they join the history and the record,
/// but the rule is not asked about them.
/// </param>
public sealed record LiveBarUpdate(
    IReadOnlyList<MinuteBar> NewBars,
    CompletedMinuteBar? ToEvaluate,
    TimeSpan? Lateness,
    int SkippedLateBars);

/// <summary>
/// Keeps, per symbol, the day's completed minute bars as the broker reports them,
/// and decides which bar a rule may be asked about.
///
/// - A bar is handed to the rule at most once.
/// - Only the newest bar is ever handed to the rule, and only while it is fresh
///   (younger than the evaluation delay). Bars that arrive late (a failed or slow
///   query) are added to the history and reported as new, but the rule is never
///   asked about an old bar: that would be a decision on a stale price.
/// - The history is the whole day so far, also after a restart, because the
///   caller asks the broker for as many recent bars as are missing.
///
/// The bars given to <see cref="Update"/> must already be complete; deciding
/// that is the bar client's job. Not thread-safe; the trading loop is its only caller.
/// </summary>
public sealed class LiveBarTracker
{
    /// <summary>Most bars one request may ask for: more than a whole regular session.</summary>
    public const int MaxBarsPerRequest = 400;

    private const int MinBarsPerRequest = 3;

    private readonly TimeZoneInfo _zone;
    private readonly TimeOnly _sessionOpen;
    private readonly TimeSpan _maxEvaluationDelay;
    private readonly Dictionary<string, SymbolState> _states = new(StringComparer.Ordinal);

    /// <param name="maxEvaluationDelay">
    /// How long after its close a bar may still be handed to a rule.
    /// </param>
    public LiveBarTracker(TimeZoneInfo marketTimeZone, TimeOnly sessionOpen, TimeSpan maxEvaluationDelay)
    {
        _zone = marketTimeZone ?? throw new ArgumentNullException(nameof(marketTimeZone));
        _sessionOpen = sessionOpen;
        if (maxEvaluationDelay <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(maxEvaluationDelay));
        }

        _maxEvaluationDelay = maxEvaluationDelay;
    }

    /// <summary>
    /// How many recent bars to ask the broker for: the minutes since the last bar
    /// known for the symbol today (or since the session opened when none is known),
    /// plus a little, so that gaps heal and a restart refills the day.
    /// </summary>
    public int BarsToRequest(string symbol, DateTimeOffset now)
    {
        var local = TimeZoneInfo.ConvertTime(now, _zone);
        var today = DateOnly.FromDateTime(local.DateTime);
        var nowTime = TimeOnly.FromDateTime(local.DateTime);

        var from = _sessionOpen;
        if (_states.TryGetValue(symbol, out var state) && state.Date == today && state.Bars.Count > 0)
        {
            from = state.Bars.Keys[^1].AddMinutes(1);
        }

        var missing = (int)Math.Ceiling((nowTime - from).TotalMinutes);
        return Math.Clamp(missing + 2, MinBarsPerRequest, MaxBarsPerRequest);
    }

    /// <summary>Whether the symbol's bar that closed at <paramref name="closeInstant"/> is already known.</summary>
    public bool HasBarClosedAt(string symbol, DateTimeOffset closeInstant)
    {
        var local = TimeZoneInfo.ConvertTime(closeInstant, _zone);
        var date = DateOnly.FromDateTime(local.DateTime);
        var start = TimeOnly.FromDateTime(local.DateTime).AddMinutes(-1);
        return _states.TryGetValue(symbol, out var state) && state.Date == date && state.Bars.ContainsKey(start);
    }

    /// <summary>
    /// Takes the broker's recent completed bars for a symbol.
    /// </summary>
    /// <param name="previousClose">The previous trading day's close, when known; it goes into the day summary.</param>
    public LiveBarUpdate Update(string symbol, IReadOnlyList<MinuteBar> bars, DateTimeOffset now, decimal? previousClose) =>
        Accept(symbol, bars, now, PreviousCloseAnswer.Unchecked(previousClose));

    /// <summary>
    /// Takes the broker's recent completed bars for a symbol (<see cref="Update"/> with a previous close that says what it is).
    /// </summary>
    /// <param name="previousCloseAnswer">
    /// The previous close and what it is (docs/holding-period.md 5.5); the day summary gets what the ±30% guard leaves of it.
    /// </param>
    public LiveBarUpdate Accept(string symbol, IReadOnlyList<MinuteBar> bars, DateTimeOffset now, PreviousCloseAnswer previousCloseAnswer)
    {
        ArgumentNullException.ThrowIfNull(previousCloseAnswer);
        ArgumentException.ThrowIfNullOrWhiteSpace(symbol);
        ArgumentNullException.ThrowIfNull(bars);

        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, _zone).DateTime);
        if (!_states.TryGetValue(symbol, out var state) || state.Date != today)
        {
            state = new SymbolState(today);
            _states[symbol] = state;
        }

        // The first answer of the day for a symbol is its history so far (the open, or
        // a restart in the middle of the day), not bars that came late.
        var isFirstAnswer = state.Bars.Count == 0;
        var added = new List<MinuteBar>();
        foreach (var bar in bars)
        {
            // Bars of another day (yesterday's tail at the open) and of another symbol are not today's history.
            if (bar.Date != today || !string.Equals(bar.Symbol, symbol, StringComparison.Ordinal))
            {
                continue;
            }

            // A bar whose close is still ahead is not complete, whatever the caller thought.
            if (CloseInstant(bar) > now)
            {
                continue;
            }

            if (state.Bars.TryGetValue(bar.Time, out var known) && known == bar)
            {
                continue;
            }

            state.Bars[bar.Time] = bar;
            added.Add(bar);
        }

        added.Sort((a, b) => a.Time.CompareTo(b.Time));
        if (state.Bars.Count == 0)
        {
            return new LiveBarUpdate(added.AsReadOnly(), null, null, 0);
        }

        var newest = state.Bars.Values[^1];
        var newestClose = CloseInstant(newest);
        var age = now - newestClose;
        var isUndecided = state.LastDecidedClose is null || newestClose > state.LastDecidedClose;
        var isFresh = age < _maxEvaluationDelay;

        CompletedMinuteBar? toEvaluate = null;
        TimeSpan? lateness = null;
        if (isUndecided && isFresh)
        {
            // A copy: later bars must not show up in a context that was already handed out.
            var history = state.Bars.Values.ToArray();
            toEvaluate = new CompletedMinuteBar(
                Array.AsReadOnly(history),
                StrategyContextFactory.Summarize(history, previousCloseAnswer));
            lateness = age;
        }

        // New bars after the last decided one that the rule is not asked about.
        var skipped = 0;
        if (!isFirstAnswer)
        {
            skipped = added.Count(b => state.LastDecidedClose is null || CloseInstant(b) > state.LastDecidedClose);
            if (toEvaluate is not null && added.Contains(newest))
            {
                skipped--;
            }
        }

        if (isUndecided)
        {
            // Decided or passed over: either way this bar is never offered again.
            state.LastDecidedClose = newestClose;
        }

        return new LiveBarUpdate(added.AsReadOnly(), toEvaluate, lateness, Math.Max(0, skipped));
    }

    private DateTimeOffset CloseInstant(MinuteBar bar) =>
        MarketTimeZone.ToInstant(_zone, bar.Date, bar.Time).AddMinutes(1);

    private sealed class SymbolState(DateOnly date)
    {
        public DateOnly Date { get; } = date;

        public SortedList<TimeOnly, MinuteBar> Bars { get; } = [];

        public DateTimeOffset? LastDecidedClose { get; set; }
    }
}
