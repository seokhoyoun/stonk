using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Stonk.Broker.Toss;
using Stonk.Core.Interfaces;
using Stonk.Core.MarketData;
using Stonk.Core.Models;

namespace Stonk.Worker.MarketData;

/// <summary>
/// Fetches the daily bars of the recording list and the symbols held (docs/holding-period.md 5.7 and H2,
/// docs/daily-bar-format.md) into <c>daily/YYYY-MM-DD.csv</c>. Off unless <see cref="MarketDataOptions.DailyBarsEnabled"/>;
/// when off, nothing here reads, writes or asks anything.
///
/// - <see cref="MarketDataService"/> calls <see cref="StepAsync"/> only while the market is closed, after the
///   after-close fetch and the daily archive, and this itself asks nothing between
///   <see cref="MarketDataOptions.DailyBarsQuietMinutesBeforeOpen"/> before the open and
///   <see cref="MarketDataOptions.DailyBarsFetchAfter"/>. So no daily query is ever made while the trading loop
///   trades, or in the hour before it starts.
/// - One query per call, through the same <see cref="IDailyBarClient"/> (one access token, the same candle rate
///   limit group) as everything else, with the service's usual pause between calls.
/// - A symbol seen for the first time gets <see cref="MarketDataOptions.DailyBarsHistoryDays"/> trading days
///   (two queries of 200 at most), after that only the days since its last fetch (one query).
/// - A failure is logged and skipped: the symbol is tried again a few times, then left for the day; a
///   <c>404</c> (delisted) is noted once. Nothing is thrown to the caller, so the minute bars' own back-off
///   never starts because of a daily bar.
/// - What each symbol was last fetched up to is kept in <c>state/daily-bars.json</c>.
/// - Toss's daily close is the last trade after the regular session (issue #85), so when a run is done, and once a day,
///   the regular-session bars are made from the server's own minute bars into <c>daily-minute/</c>
///   (<see cref="RegularDailyBars"/>); the trading side reads those, not Toss's close.
/// </summary>
public sealed class DailyBars
{
    public const string StateFileName = "daily-bars.json";

    /// <summary>A symbol that failed this many times is left until the next day to fetch.</summary>
    public const int AttemptsPerDay = 3;

    /// <summary>After a failure nothing is asked for this long.</summary>
    public static readonly TimeSpan PauseAfterFailure = TimeSpan.FromMinutes(5);

    private const int MaxIncrementalCount = 200;

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly MarketDataOptions _options;
    private readonly RiskConfig _risk;
    private readonly MarketDataStorage _storage;
    private readonly IDailyBarClient _client;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<DailyBars> _logger;
    private readonly Func<IReadOnlyList<string>> _heldSymbols;
    private readonly RegularDailyBars _regular;

    private readonly Queue<string> _queue = new();
    private readonly Dictionary<string, int> _failures = new(StringComparer.Ordinal);
    private Dictionary<string, SymbolState>? _state;
    private string? _planKey;
    private DateOnly? _retentionDoneOn;
    private DateTimeOffset _retryAfter = DateTimeOffset.MinValue;
    private int _fetchedInPlan;
    private int _plannedCount;
    private bool _loggedStart;
    private string? _loggedProblem;

    /// <param name="heldSymbols">
    /// The symbols held right now (the order records' and the virtual account's positions); read once per plan.
    /// </param>
    /// <param name="closes">When each day's regular session ended (the closing bar to fold to); 15:30 when not given.</param>
    public DailyBars(
        IOptions<MarketDataOptions> options,
        IOptions<RiskConfig> riskConfig,
        MarketDataStorage storage,
        IDailyBarClient client,
        TimeProvider timeProvider,
        ILogger<DailyBars> logger,
        Func<IReadOnlyList<string>>? heldSymbols = null,
        IRegularSessionCloses? closes = null)
    {
        _options = (options ?? throw new ArgumentNullException(nameof(options))).Value;
        _risk = (riskConfig ?? throw new ArgumentNullException(nameof(riskConfig))).Value;
        _storage = storage ?? throw new ArgumentNullException(nameof(storage));
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _heldSymbols = heldSymbols ?? (() => []);
        _regular = new RegularDailyBars(storage, closes);
    }

    public bool Enabled => _options.DailyBarsEnabled;

    public string StatePath => Path.Combine(_storage.StateDirectory, StateFileName);

    /// <summary>Symbols still to fetch in the current plan.</summary>
    public int Remaining => _queue.Count;

    /// <summary>
    /// Goes up by one each time a plan that fetched something is done. The daily archives look again at
    /// the days then (<see cref="DataOutbox.Step"/>), not after every symbol.
    /// </summary>
    public int Generation { get; private set; }

    /// <summary>
    /// The day whose candle is the newest one to fetch at <paramref name="local"/> (market time), or <c>null</c>
    /// when no daily query may go out now: from <see cref="MarketDataOptions.DailyBarsQuietMinutesBeforeOpen"/>
    /// before the open until <see cref="MarketDataOptions.DailyBarsFetchAfter"/>. Before the evening time the newest
    /// day is the weekday before; a weekend day is never one (the candle of the Friday before is).
    /// </summary>
    public DateOnly? FetchThrough(DateTimeOffset local)
    {
        var time = TimeOnly.FromTimeSpan(local.TimeOfDay);
        var quietFrom = _risk.MarketSession.MarketOpenTime.AddMinutes(-Math.Max(0, _options.DailyBarsQuietMinutesBeforeOpen));
        var evening = time >= _options.DailyBarsFetchAfter;
        if (!evening && time >= quietFrom)
        {
            return null;
        }

        var day = DateOnly.FromDateTime(local.DateTime);
        var through = evening ? day : day.AddDays(-1);
        while (!_risk.MarketSession.AllowWeekends && through.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
        {
            through = through.AddDays(-1);
        }

        return through;
    }

    /// <summary>
    /// One step while the market is closed: deletes old daily files once a day, or fetches one symbol.
    /// Returns true when it asked the broker and more may follow. Never throws, except for cancellation.
    /// </summary>
    /// <param name="recording">The recording list (the trading list first).</param>
    /// <param name="local">Now, in market time.</param>
    /// <param name="lowDisk">Below the free-disk floor: nothing is fetched.</param>
    public async Task<bool> StepAsync(IReadOnlyList<string> recording, DateTimeOffset local, bool lowDisk, CancellationToken cancellationToken)
    {
        if (!_options.DailyBarsEnabled)
        {
            return false;
        }

        var now = _timeProvider.GetUtcNow();
        if (lowDisk || now < _retryAfter || FetchThrough(local) is not { } through)
        {
            return false;
        }

        var today = DateOnly.FromDateTime(local.DateTime);
        try
        {
            Retain(today);
            var list = Symbols(recording);
            var planKey = $"{through:yyyy-MM-dd}|{string.Join(',', list)}";
            if (planKey != _planKey)
            {
                Plan(list, through);
                _planKey = planKey;
            }

            if (!_queue.TryDequeue(out var symbol))
            {
                return false;
            }

            return await FetchAsync(symbol, through, today, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Disk or state problems: logged once each, tried again after a pause. Never to the caller.
            _retryAfter = now + PauseAfterFailure;
            _planKey = null;
            if (ex.Message != _loggedProblem)
            {
                _logger.LogWarning(
                    "Daily bars: {Error} Trying again in {Minutes} minutes. The trading loop is not affected.",
                    ex.Message, (int)PauseAfterFailure.TotalMinutes);
                _loggedProblem = ex.Message;
            }

            return false;
        }
    }

    private List<string> Symbols(IReadOnlyList<string> recording)
    {
        IReadOnlyList<string> held;
        try
        {
            held = _heldSymbols();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            held = [];
            _logger.LogDebug("Daily bars: the symbols held could not be read ({Error}); the recording list alone is used.", ex.Message);
        }

        return recording.Concat(held)
            .Where(MinuteBarFile.IsValidSymbol)
            .Distinct(StringComparer.Ordinal)
            .ToList();
    }

    private void Plan(IReadOnlyList<string> symbols, DateOnly through)
    {
        _queue.Clear();
        _failures.Clear();
        _fetchedInPlan = 0;
        var state = State;
        foreach (var symbol in symbols)
        {
            if (!state.TryGetValue(symbol, out var known) || known.Through < through)
            {
                _queue.Enqueue(symbol);
            }
        }

        _plannedCount = _queue.Count;
        if (!_loggedStart)
        {
            _logger.LogInformation(
                "Daily bars are on: Toss daily candles (adjusted=false) of {Count} symbol(s) into {Directory}, only while the market is closed " +
                "and not from {Quiet} minutes before the open until {After:HH\\:mm}.",
                symbols.Count, _storage.DailyDirectory, _options.DailyBarsQuietMinutesBeforeOpen, _options.DailyBarsFetchAfter);
            _loggedStart = true;
        }

        if (_plannedCount > 0)
        {
            _logger.LogInformation(
                "Daily bars: {Count} symbol(s) to fetch up to {Through:yyyy-MM-dd} ({New} new, {History} trading days each).",
                _plannedCount, through, _queue.Count(s => !state.ContainsKey(s)), _options.DailyBarsHistoryDays);
        }
    }

    private async Task<bool> FetchAsync(string symbol, DateOnly through, DateOnly today, CancellationToken cancellationToken)
    {
        var state = State;
        var known = state.GetValueOrDefault(symbol);
        var count = known is null
            ? Math.Max(1, _options.DailyBarsHistoryDays)
            : Math.Clamp(through.DayNumber - known.Through.DayNumber, 1, MaxIncrementalCount);

        IReadOnlyList<DailyBar> bars;
        try
        {
            bars = await _client.GetDailyBarsAsync(symbol, through, count, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (TossApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            // Delisted (or unknown): noted for this day, asked again on the next one.
            state[symbol] = new SymbolState { Through = through, First = known?.First, NotFound = true };
            SaveState();
            if (known?.NotFound != true)
            {
                _logger.LogInformation("Daily bars: the broker does not know {Symbol} ({Code}); skipped.", symbol, ex.Code);
            }

            return true;
        }
        catch (Exception ex)
        {
            var failures = _failures.GetValueOrDefault(symbol) + 1;
            _failures[symbol] = failures;
            if (failures < AttemptsPerDay)
            {
                _queue.Enqueue(symbol);
            }

            _retryAfter = _timeProvider.GetUtcNow() + PauseAfterFailure;
            _logger.LogWarning(
                "Daily bars: fetching {Symbol} failed ({Attempt} of {Max} today): {Error} " +
                "{Next} The trading loop is not affected.",
                symbol, failures, AttemptsPerDay, ex.Message,
                failures < AttemptsPerDay ? $"Trying again in {(int)PauseAfterFailure.TotalMinutes} minutes." : "Left until tomorrow.");
            return false;
        }

        var keepFrom = _options.DailyBarsKeepDays > 0 ? today.AddDays(-_options.DailyBarsKeepDays) : DateOnly.MinValue;
        var kept = bars.Where(b => b.Symbol == symbol && b.Date <= through && b.Date >= keepFrom).ToList();
        _storage.DailyStore.Merge(kept);

        state[symbol] = new SymbolState
        {
            Through = through,
            First = known?.First ?? (kept.Count > 0 ? kept[0].Date : null),
            NotFound = false
        };
        SaveState();
        _loggedProblem = null;

        _fetchedInPlan++;
        if (_queue.Count == 0)
        {
            FoldRegular();
            Generation++;
            _logger.LogInformation(
                "Daily bars up to {Through:yyyy-MM-dd} are stored: {Fetched} symbol(s) fetched in this run.", through, _fetchedInPlan);
        }

        return true;
    }

    /// <summary>Once a day: the daily files past <see cref="MarketDataOptions.DailyBarsKeepDays"/> go.</summary>
    private void Retain(DateOnly today)
    {
        if (_retentionDoneOn == today)
        {
            return;
        }

        _retentionDoneOn = today;
        FoldRegular();
        if (_options.DailyBarsKeepDays <= 0)
        {
            return;
        }

        var oldestKept = today.AddDays(-_options.DailyBarsKeepDays);
        var deleted = _storage.DailyStore.DeleteBefore(oldestKept) + _regular.DeleteBefore(oldestKept);
        if (deleted > 0)
        {
            _logger.LogInformation("Daily bars: deleted {Count} day file(s) older than {Days} days.", deleted, _options.DailyBarsKeepDays);
        }
    }

    /// <summary>
    /// The regular-session bars of the stored days from the server's minute bars (issue #85), for the symbols that do
    /// not have one yet; then one line on how many symbol-days are still read with Toss's close.
    /// </summary>
    private void FoldRegular()
    {
        int added, rows, days;
        try
        {
            added = _regular.FoldMissing();
            (rows, days) = _regular.CountTossCloses();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            _logger.LogWarning(
                "Daily bars: the regular-session bars could not be made ({Error}); tried again with the next run. The trading loop is not affected.",
                ex.Message);
            return;
        }

        if (added > 0 || rows > 0)
        {
            _logger.LogInformation(
                "Daily bars: {Added} regular-session bar(s) made from the recorded minute bars into {Directory}. " +
                "{Rows} symbol-day(s) on {Days} day(s) have no regular-session close on the server (no final minute bars) and are read " +
                "with Toss's close until data.go.kr's daily files are copied into {DataGo} (docs/daily-bar-format.md).",
                added, _storage.DailyMinuteDirectory, rows, days, _storage.DailyDataGoDirectory);
        }
    }

    private Dictionary<string, SymbolState> State => _state ??= LoadState();

    private Dictionary<string, SymbolState> LoadState()
    {
        try
        {
            if (File.Exists(StatePath))
            {
                var document = JsonSerializer.Deserialize<StateDocument>(File.ReadAllText(StatePath), JsonOptions);
                if (document is { Version: 1, Symbols: not null })
                {
                    return new Dictionary<string, SymbolState>(document.Symbols, StringComparer.Ordinal);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // A lost state only costs each symbol its history query once more.
        }

        return new Dictionary<string, SymbolState>(StringComparer.Ordinal);
    }

    private void SaveState()
    {
        Directory.CreateDirectory(_storage.StateDirectory);
        var document = new StateDocument
        {
            Version = 1,
            Symbols = new SortedDictionary<string, SymbolState>(State, StringComparer.Ordinal)
                .ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal)
        };
        var temporary = Path.Combine(_storage.StateDirectory, $".{StateFileName}.{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllBytes(temporary, Utf8NoBom.GetBytes(JsonSerializer.Serialize(document, JsonOptions) + "\n"));
            File.Move(temporary, StatePath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary))
            {
                File.Delete(temporary);
            }
        }
    }

    private sealed class StateDocument
    {
        public int Version { get; set; } = 1;

        public Dictionary<string, SymbolState>? Symbols { get; set; }
    }

    /// <summary>What one symbol was last fetched up to.</summary>
    public sealed class SymbolState
    {
        /// <summary>The newest day asked for (its candle is stored when the broker had one).</summary>
        public DateOnly Through { get; set; }

        /// <summary>The oldest day the first fetch stored.</summary>
        public DateOnly? First { get; set; }

        /// <summary>The last answer was <c>404</c>: the broker does not know the symbol (delisted).</summary>
        public bool NotFound { get; set; }
    }

    internal static string Format(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}
