using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Stonk.Core.Interfaces;
using Stonk.Core.MarketData;
using Stonk.Core.Models;

namespace Stonk.Worker.MarketData;

/// <summary>
/// During the session, takes the finished minute bars of the symbols that are recorded
/// but not traded (<see cref="MarketDataWatchlist.Lists.RecordingOnly"/>, docs/market-data.md)
/// and hands them to the recorder. The trading loop keeps fetching its own symbols; this
/// class never fetches those, never asks a rule, and has no order code.
///
/// How it stays out of the trading loop's way:
/// <list type="bullet">
/// <item>Its round for a minute starts only once the time in which the trading loop may
/// still hand that minute's bars to a rule is over (<c>Worker:MaxBarEvaluationDelaySeconds</c>,
/// 30 seconds by default), and it starts no query after the minute is over, so its queries
/// never sit in front of the trading loop's queries for the next minute.</item>
/// <item>It goes through the same candle rate limit as everything else (half of the
/// documented 20 per second). Orders are a different limit group and never wait for it.</item>
/// <item>A round that cannot finish in time stops; the symbols it did not reach go first in
/// the next round, which asks for every bar they missed. This is said once a day.</item>
/// </list>
/// Not thread-safe; its hosted service is its only caller.
/// </summary>
public sealed class RecordingOnlyBarPoller
{
    private static readonly TimeSpan Idle = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan IdleWhenOff = TimeSpan.FromMinutes(1);

    private readonly MarketDataOptions _options;
    private readonly WorkerOptions _workerOptions;
    private readonly RiskConfig _riskConfig;
    private readonly IBrokerInfo _brokerInfo;
    private readonly MarketDataStorage _storage;
    private readonly MarketDataWatchlist _watchlist;
    private readonly IMinuteBarClient _client;
    private readonly IRiskGuard _riskGuard;
    private readonly IMinuteBarSink _sink;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<RecordingOnlyBarPoller> _logger;
    private readonly MarketDataDiskGuard? _diskGuard;
    private readonly TimeZoneInfo _zone;
    private readonly LiveBarTracker _tracker;
    private readonly object _trackerLock = new();

    private DateTimeOffset _doneFor = DateTimeOffset.MinValue;
    private List<string> _carryFirst = [];
    private bool? _storageReady;
    private DayStats? _day;

    public RecordingOnlyBarPoller(
        IOptions<MarketDataOptions> options,
        IOptions<WorkerOptions> workerOptions,
        IOptions<RiskConfig> riskConfig,
        IBrokerInfo brokerInfo,
        MarketDataStorage storage,
        MarketDataWatchlist watchlist,
        IMinuteBarClient client,
        IRiskGuard riskGuard,
        IMinuteBarSink sink,
        TimeProvider timeProvider,
        ILogger<RecordingOnlyBarPoller> logger,
        MarketDataDiskGuard? diskGuard = null)
    {
        _options = (options ?? throw new ArgumentNullException(nameof(options))).Value;
        _workerOptions = (workerOptions ?? throw new ArgumentNullException(nameof(workerOptions))).Value;
        _riskConfig = (riskConfig ?? throw new ArgumentNullException(nameof(riskConfig))).Value;
        _brokerInfo = brokerInfo ?? throw new ArgumentNullException(nameof(brokerInfo));
        _storage = storage ?? throw new ArgumentNullException(nameof(storage));
        _watchlist = watchlist ?? throw new ArgumentNullException(nameof(watchlist));
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _riskGuard = riskGuard ?? throw new ArgumentNullException(nameof(riskGuard));
        _sink = sink ?? throw new ArgumentNullException(nameof(sink));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _diskGuard = diskGuard;
        _zone = MarketTimeZone.Resolve(_riskConfig.MarketSession.TimeZoneId);
        _tracker = new LiveBarTracker(_zone, _riskConfig.MarketSession.MarketOpenTime, TimeSpan.FromMinutes(1));
    }

    /// <summary>
    /// How long after a minute ends this class waits before asking for that minute's bars:
    /// the trading loop's window for handing a bar to the rule, and never less than its settle time.
    /// </summary>
    public TimeSpan RoundDelay => TimeSpan.FromSeconds(Math.Max(
        Math.Max(0, _workerOptions.BarSettleSeconds),
        Math.Max(5, _workerOptions.MaxBarEvaluationDelaySeconds)));

    /// <summary>
    /// Does what is due now (at most one round) and returns how long to wait before the next call.
    /// Never throws except for cancellation.
    /// </summary>
    public async Task<TimeSpan> StepAsync(CancellationToken cancellationToken = default)
    {
        if (!_options.Enabled || _options.RecordTopN <= 0 || !_brokerInfo.HasCredentials)
        {
            return IdleWhenOff;
        }

        var now = _timeProvider.GetUtcNow();
        if (!_riskGuard.IsMarketOpen(now))
        {
            ReportFinishedDay(MarketDate(now), includeToday: !_riskGuard.IsWithinSessionHours(now));
            return Idle;
        }

        // Without a folder to write to, the bars would only be thrown away.
        _storageReady ??= _storage.TryPrepare() is null;
        if (_storageReady != true)
        {
            _storageReady = null; // look again later; the market-data service says what is wrong
            return IdleWhenOff;
        }

        var minuteClose = new DateTimeOffset(now.Ticks - now.Ticks % TimeSpan.TicksPerMinute, TimeSpan.Zero);
        var roundStart = minuteClose + RoundDelay;
        var roundEnd = minuteClose + TimeSpan.FromMinutes(1);
        if (now < roundStart)
        {
            return roundStart - now;
        }

        if (_doneFor == minuteClose)
        {
            return roundStart + TimeSpan.FromMinutes(1) - now;
        }

        _doneFor = minuteClose;

        // The minute that just ended must be one of the session's.
        var endedMinuteStart = TimeOnly.FromDateTime(TimeZoneInfo.ConvertTime(minuteClose, _zone).DateTime).AddMinutes(-1);
        if (endedMinuteStart < _riskConfig.MarketSession.MarketOpenTime)
        {
            return roundStart + TimeSpan.FromMinutes(1) - now;
        }

        IReadOnlyList<string> extra;
        try
        {
            extra = (await _watchlist.ResolveListsAsync(cancellationToken).ConfigureAwait(false)).RecordingOnly;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning("The recording list could not be read: {Error} The trading loop is not affected.", ex.Message);
            return roundStart + TimeSpan.FromMinutes(1) - now;
        }

        // Below the free-disk floor these symbols wait (the guard says so once); the
        // trading loop's own symbols are still recorded.
        if (extra.Count > 0 && _diskGuard?.IsLow() == true)
        {
            var paused = _day is { } d && d.Date == MarketDate(minuteClose) ? d : (_day = new DayStats(MarketDate(minuteClose)));
            paused.RoundsPausedForDisk++;
            return roundStart + TimeSpan.FromMinutes(1) - now;
        }

        if (extra.Count > 0)
        {
            await RoundAsync(extra, MarketDate(minuteClose), roundEnd, cancellationToken).ConfigureAwait(false);
        }

        return roundStart + TimeSpan.FromMinutes(1) - _timeProvider.GetUtcNow();
    }

    private async Task RoundAsync(IReadOnlyList<string> extra, DateOnly date, DateTimeOffset roundEnd, CancellationToken cancellationToken)
    {
        var day = _day is { } d && d.Date == date ? d : (_day = new DayStats(date));
        day.Rounds++;
        day.Symbols = Math.Max(day.Symbols, extra.Count);

        // Symbols the last round did not reach go first.
        var set = new HashSet<string>(extra, StringComparer.Ordinal);
        var order = _carryFirst.Where(set.Contains)
            .Concat(extra)
            .Distinct(StringComparer.Ordinal)
            .Where(MinuteBarFile.IsValidSymbol)
            .ToList();

        var next = 0;
        var notReached = new List<string>();
        var failures = 0;
        string? firstFailure = null;
        var bars = 0;
        var gate = new object();

        async Task WorkAsync()
        {
            while (true)
            {
                string symbol;
                lock (gate)
                {
                    if (next >= order.Count)
                    {
                        return;
                    }

                    // No query starts once the minute is over: the trading loop's next one is due.
                    if (_timeProvider.GetUtcNow() >= roundEnd)
                    {
                        notReached.AddRange(order.Skip(next));
                        next = order.Count;
                        return;
                    }

                    symbol = order[next++];
                }

                try
                {
                    int count;
                    lock (_trackerLock)
                    {
                        count = _tracker.BarsToRequest(symbol, _timeProvider.GetUtcNow());
                    }

                    var recent = await _client.GetRecentMinuteBarsAsync(symbol, count, cancellationToken).ConfigureAwait(false);
                    LiveBarUpdate update;
                    lock (_trackerLock)
                    {
                        update = _tracker.Update(symbol, recent, _timeProvider.GetUtcNow(), previousClose: null);
                    }

                    // Only queued here; the market-data service writes them (never throws).
                    foreach (var bar in update.NewBars)
                    {
                        _sink.Offer(bar);
                    }

                    lock (gate)
                    {
                        bars += update.NewBars.Count;
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    lock (gate)
                    {
                        failures++;
                        firstFailure ??= $"{symbol}: {ex.Message}";
                        notReached.Add(symbol);
                    }
                }
            }
        }

        var workers = Math.Clamp(_options.RecordParallelQueries, 1, 8);
        await Task.WhenAll(Enumerable.Range(0, workers).Select(_ => WorkAsync())).ConfigureAwait(false);

        _carryFirst = notReached;
        day.Queries += order.Count - notReached.Count + failures;
        day.Failures += failures;
        day.Bars += bars;
        var cutShort = notReached.Count - failures;
        if (cutShort > 0)
        {
            day.RoundsCutShort++;
            if (!day.WarnedCutShort)
            {
                day.WarnedCutShort = true;
                _logger.LogWarning(
                    "Recording-only symbols: a round could not query all {Total} symbol(s) within the minute ({Left} left for the next round, which asks for every bar they missed). " +
                    "The trading loop and its symbols are not affected; the after-close fetch fills the day in any case. Said once a day; the day's summary line counts the rounds.",
                    order.Count, cutShort);
            }
        }

        if (failures > 0 && !day.WarnedFailure)
        {
            day.WarnedFailure = true;
            _logger.LogWarning(
                "Recording-only symbols: the minute-bar query failed for {Count} of {Total} symbol(s) ({First}). They are tried again next minute. " +
                "The trading loop is not affected. Said once a day; the day's summary line counts the failures.",
                failures, order.Count, firstFailure);
        }
    }

    /// <summary>One line per day with the rounds of the recording-only symbols, after the session.</summary>
    private void ReportFinishedDay(DateOnly today, bool includeToday)
    {
        if (_day is not { } day || (day.Date == today && !includeToday))
        {
            return;
        }

        _day = null;
        _carryFirst = [];
        _logger.LogInformation(
            "Recording-only symbols {Date:yyyy-MM-dd}: symbols={Symbols}, rounds={Rounds}, rounds cut short={CutShort}, rounds paused for low disk={Paused}, queries={Queries}, failed queries={Failures}, bars={Bars}. " +
            "(Recorded but not traded: the top MarketData:RecordTopN={RecordTopN} of the feed beyond the trading list.)",
            day.Date, day.Symbols, day.Rounds, day.RoundsCutShort, day.RoundsPausedForDisk, day.Queries, day.Failures, day.Bars, _options.RecordTopN);
    }

    private DateOnly MarketDate(DateTimeOffset instant) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(instant, _zone).DateTime);

    private sealed class DayStats(DateOnly date)
    {
        public DateOnly Date { get; } = date;

        public int Symbols { get; set; }

        public int Rounds { get; set; }

        public int RoundsCutShort { get; set; }

        public int RoundsPausedForDisk { get; set; }

        public int Queries { get; set; }

        public int Failures { get; set; }

        public int Bars { get; set; }

        public bool WarnedCutShort { get; set; }

        public bool WarnedFailure { get; set; }
    }
}
