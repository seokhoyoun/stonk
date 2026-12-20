using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Stonk.Core.Interfaces;
using Stonk.Core.MarketData;
using Stonk.Core.Models;

namespace Stonk.Worker.MarketData;

/// <summary>
/// Records minute bars on the server (docs/market-data.md). One call to
/// <see cref="TickAsync"/> does, in this order:
///   1. writes the finished bars the trading loop got from the broker since the last call;
///   2. keeps the server's window: with the daily archives off, once a day it deletes what is
///      past the retention period or above the size cap; with them on, while the market is
///      closed it frees only days whose archive the upload receipts confirm (oldest first);
///   3. during the session, notes the day's trading and recording lists and session (<see cref="TradingDayLog"/>);
///   4. only while the market is closed, one step: first the whole of today once more
///      from the broker (after the close, for the final values), then one daily archive
///      into the outbox when that is on (<see cref="DataOutbox"/>, disk only), then one symbol's
///      daily bars when those are on (<see cref="DailyBars"/>, off unless <c>MarketData:DailyBarsEnabled</c>;
///      never in the hour before the open, never before the evening for the day itself), then the
///      next missing symbol-day of the past from the broker, and only when all of that had
///      nothing to do, one step of the research PC's extra bars (<see cref="ExtraBars"/>, off
///      unless <c>MarketData:ExtraBarsEnabled</c>; it never writes into <c>minute/</c>).
/// The symbols are the recording list (<see cref="MarketDataWatchlist"/>). Below the free-disk
/// floor (<see cref="MarketDataDiskGuard"/>) the backfill and the after-close fetch of the
/// symbols that are not traded pause; the trading list's are still fetched.
/// It makes no broker call of its own while the market is or may be open, none
/// without credentials, and none that is not a read-only candle or calendar
/// query. Every failure ends in a log line; nothing here can stop the trading loop.
/// </summary>
public sealed class MarketDataService
{
    private const int FailuresBeforeGivingUpOnASymbolToday = 3;

    private readonly MarketDataOptions _options;
    private readonly IBrokerInfo _brokerInfo;
    private readonly RiskConfig _riskConfig;
    private readonly MarketDataStorage _storage;
    private readonly MinuteBarRecorder _recorder;
    private readonly MarketDataWatchlist _watchlist;
    private readonly IMinuteBarClient _client;
    private readonly IMarketCalendar _calendar;
    private readonly IRiskGuard _riskGuard;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<MarketDataService> _logger;
    private readonly TimeZoneInfo _zone;
    private readonly TradingDayLog? _dayLog;
    private readonly DataOutbox? _outbox;
    private readonly MarketDataDiskGuard? _diskGuard;
    private readonly ExtraBars? _extra;
    private readonly DailyBars? _daily;
    private readonly MorningBasePrices? _morningBasePrices;
    private DateOnly? _todayFinalFor;
    private ReleasedDays? _released;
    private DateOnly? _releasedOn;
    private long? _minuteBytes;
    private bool _loggedBackfillWaiting;
    private DateOnly? _warnedWaitingOn;
    private bool _loggedWatchlistProblem;

    private bool _loggedNoCredentials;
    private bool _storageReady;
    private string? _loggedStorageProblem;
    private DateOnly? _warnedLowSpaceOn;
    private DateOnly? _retentionDoneOn;
    private DateOnly? _sizeCapFloor;

    private DateOnly _todayChecksFor;
    private readonly HashSet<string> _todayChecked = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _todayFailures = new(StringComparer.Ordinal);

    private string? _backfillPlanKey;
    private readonly Queue<(DateOnly Date, string Symbol)> _backfillQueue = new();
    private BackfillState? _backfillState;
    private int _backfillFetched;
    private bool _backfillCompleteLogged;

    private int _consecutiveErrors;
    private DateTimeOffset _pausedUntil = DateTimeOffset.MinValue;

    public MarketDataService(
        IOptions<MarketDataOptions> options,
        IBrokerInfo brokerInfo,
        IOptions<RiskConfig> riskConfig,
        MarketDataStorage storage,
        MinuteBarRecorder recorder,
        MarketDataWatchlist watchlist,
        IMinuteBarClient client,
        IMarketCalendar calendar,
        IRiskGuard riskGuard,
        TimeProvider timeProvider,
        ILogger<MarketDataService> logger,
        TradingDayLog? dayLog = null,
        DataOutbox? outbox = null,
        MarketDataDiskGuard? diskGuard = null,
        ExtraBars? extra = null,
        DailyBars? daily = null,
        MorningBasePrices? morningBasePrices = null)
    {
        _options = (options ?? throw new ArgumentNullException(nameof(options))).Value;
        _brokerInfo = brokerInfo ?? throw new ArgumentNullException(nameof(brokerInfo));
        _riskConfig = (riskConfig ?? throw new ArgumentNullException(nameof(riskConfig))).Value;
        _storage = storage ?? throw new ArgumentNullException(nameof(storage));
        _recorder = recorder ?? throw new ArgumentNullException(nameof(recorder));
        _watchlist = watchlist ?? throw new ArgumentNullException(nameof(watchlist));
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _calendar = calendar ?? throw new ArgumentNullException(nameof(calendar));
        _riskGuard = riskGuard ?? throw new ArgumentNullException(nameof(riskGuard));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _zone = MarketTimeZone.Resolve(_riskConfig.MarketSession.TimeZoneId);
        _dayLog = dayLog;
        _outbox = outbox;
        _diskGuard = diskGuard;
        _extra = extra;
        _daily = daily;
        _morningBasePrices = morningBasePrices;
    }

    /// <summary>
    /// The daily archives are on: Google Drive and the research machine are the long-term
    /// store, and a recorded day leaves the server only once its upload is confirmed.
    /// </summary>
    public bool DeletesOnlyUploadedDays => _outbox is { Enabled: true };

    /// <summary>The market date right now.</summary>
    public DateOnly Today => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(_timeProvider.GetUtcNow(), _zone).DateTime);

    /// <summary>
    /// Whether the market is, or may be, in its regular session right now: the clock
    /// says session hours and the exchange calendar does not say "holiday". A day the
    /// calendar knows nothing about counts as "may be open": no fetch is made then.
    /// </summary>
    public bool MarketMayBeOpen(DateTimeOffset now) =>
        _riskGuard.IsWithinSessionHours(now)
        && _calendar.GetDay(DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, _zone).DateTime)).Status != TradingDayStatus.Closed;

    /// <summary>
    /// Does one round of work. Returns true when it fetched something from the broker
    /// and more may be waiting, so the caller may come back sooner.
    /// </summary>
    public async Task<bool> TickAsync(CancellationToken cancellationToken = default)
    {
        if (!_options.Enabled)
        {
            return false;
        }

        // Without keys the trading loop makes no broker call either: nothing to record.
        if (!_brokerInfo.HasCredentials)
        {
            if (!_loggedNoCredentials)
            {
                _logger.LogInformation(
                    "Market data recording is idle: {Broker} credentials are not configured, so nothing is recorded.",
                    _brokerInfo.Name);
                _loggedNoCredentials = true;
            }

            _recorder.Discard();
            return false;
        }

        if (!EnsureStorage())
        {
            _recorder.Discard();
            return false;
        }

        var now = _timeProvider.GetUtcNow();
        var local = TimeZoneInfo.ConvertTime(now, _zone);
        var today = DateOnly.FromDateTime(local.DateTime);

        if (!HasFreeSpace(today))
        {
            _recorder.Discard();
            return false;
        }

        var store = _storage.Store;
        _recorder.Flush(store);

        if (_retentionDoneOn != today)
        {
            if (!DeletesOnlyUploadedDays)
            {
                RunRetention(today, now);
            }

            _retentionDoneOn = today;
        }

        // Fetches of its own only while the market is closed: during the session the
        // candle queries belong to the trading loop.
        if (MarketMayBeOpen(now))
        {
            await ObserveTradingDayAsync(today, now, cancellationToken).ConfigureAwait(false);
            return false;
        }

        // Disk only: what the upload receipts confirm may leave the server.
        ReleaseUploadedDays(today, now);

        if (now < _pausedUntil)
        {
            return StepOutbox(today);
        }

        try
        {
            var lists = await _watchlist.ResolveListsAsync(cancellationToken).ConfigureAwait(false);
            var lowDisk = _diskGuard?.IsLow() == true;
            var worked = (_morningBasePrices is { Enabled: true } && await _morningBasePrices.StepAsync(lists.Trading, local, lowDisk, cancellationToken).ConfigureAwait(false))
                         || await FetchTodayStepAsync(store, lists, lowDisk, today, local, cancellationToken).ConfigureAwait(false)
                         || StepOutbox(today)
                         || (_daily is { Enabled: true } && await _daily.StepAsync(lists.Recording, local, lowDisk, cancellationToken).ConfigureAwait(false))
                         || (!lowDisk && await BackfillStepAsync(store, lists.Recording, today, cancellationToken).ConfigureAwait(false))
                         || (_extra is { Enabled: true } && await _extra.StepAsync(store, today, lowDisk, cancellationToken).ConfigureAwait(false));
            if (worked)
            {
                _consecutiveErrors = 0;
            }

            return worked;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Back off: 1, 2, 4 ... minutes, at most an hour.
            _consecutiveErrors++;
            var pause = TimeSpan.FromMinutes(Math.Min(60, Math.Pow(2, Math.Min(_consecutiveErrors - 1, 6))));
            _pausedUntil = now + pause;
            _logger.LogWarning(
                "Fetching minute bars failed ({Count} in a row): {Error} Trying again in {Minutes} minutes. The trading loop is not affected.",
                _consecutiveErrors, ex.Message, (int)pause.TotalMinutes);
            return false;
        }
    }

    /// <summary>
    /// Fetches the final bars for every symbol and weekday in a range, for the manual
    /// command. Days that already hold final bars are skipped unless <paramref name="overwrite"/>.
    /// </summary>
    public async Task<(int Written, int Empty, int Skipped)> FetchRangeAsync(
        IReadOnlyList<string> symbols,
        DateOnly from,
        DateOnly to,
        bool overwrite,
        Action<string> report,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(symbols);
        ArgumentNullException.ThrowIfNull(report);
        var problem = _storage.TryPrepare();
        if (problem is not null)
        {
            throw new InvalidOperationException(problem);
        }

        var store = _storage.Store;
        var today = Today;
        var released = ReleasedDays.Load(_storage.StateDirectory);
        int written = 0, empty = 0, skipped = 0;
        for (var date = to; date >= from; date = date.AddDays(-1))
        {
            if (date > today || IsWeekend(date))
            {
                continue;
            }

            // Uploaded and freed: a file added now would go out as an archive of part of the
            // day and replace the whole day on the research machine.
            if (released.Contains(date))
            {
                skipped += symbols.Count;
                report($"{date:yyyy-MM-dd}: 올라간 것을 확인하고 서버에서 비운 날이라 건너뜀");
                continue;
            }

            foreach (var symbol in symbols)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!overwrite && MinuteBarFile.TryReadSource(store.GetPath(date, symbol)) == MinuteBarFile.SourceTossCandles)
                {
                    skipped++;
                    continue;
                }

                var bars = await _client.GetMinuteBarsAsync(symbol, date, cancellationToken).ConfigureAwait(false);
                if (bars.Count == 0)
                {
                    empty++;
                    report($"{date:yyyy-MM-dd} {symbol}: 0");
                    continue;
                }

                // A day that is still trading is not final: it keeps the "live" mark.
                var source = date == today && MarketMayBeOpen(_timeProvider.GetUtcNow())
                    ? MinuteBarFile.SourceTossCandlesLive
                    : MinuteBarFile.SourceTossCandles;
                store.Write(date, symbol, source, bars);
                written++;
                report($"{date:yyyy-MM-dd} {symbol}: {bars.Count} ({bars[0].Time:HH\\:mm}~{bars[^1].Time:HH\\:mm})");
            }
        }

        return (written, empty, skipped);
    }

    /// <summary>
    /// The final bars of <paramref name="today"/> are stored: the after-close fetch has
    /// gone through every symbol (or is off and its time has come).
    /// </summary>
    public bool IsTodayFinal(DateOnly today) => _todayFinalFor == today;

    /// <summary>During the session: notes the day's watchlist and session times. Disk only.</summary>
    private async Task ObserveTradingDayAsync(DateOnly today, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var day = _calendar.GetDay(today);
        if (_dayLog is null || day.Status != TradingDayStatus.Open || !_riskGuard.IsWithinSessionHours(now))
        {
            return;
        }

        try
        {
            var lists = await _watchlist.ResolveListsAsync(cancellationToken).ConfigureAwait(false);
            _dayLog.Observe(day, lists.Trading, lists.Origin, _riskConfig.MarketSession.TimeZoneId, now, lists.Recording);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            if (!_loggedWatchlistProblem)
            {
                _logger.LogWarning("The day's watchlist could not be noted: {Error} The trading loop is not affected.", ex.Message);
                _loggedWatchlistProblem = true;
            }
        }
    }

    /// <summary>One daily archive into the outbox, when that is on. Disk only; never throws.</summary>
    private bool StepOutbox(DateOnly today)
    {
        if (_outbox is null || !_outbox.Enabled)
        {
            return false;
        }

        try
        {
            return _outbox.Step(
                today,
                IsTodayFinal(today),
                backfillIdle: _backfillPlanKey is not null && _backfillQueue.Count == 0,
                dailyGeneration: _daily is { Enabled: true } ? _daily.Generation : 0,
                basePriceGeneration: _morningBasePrices is { Enabled: true } ? _morningBasePrices.Generation : 0);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unexpected error in the data outbox. Continuing; the trading loop is not affected.");
            return false;
        }
    }

    private bool EnsureStorage()
    {
        if (_storageReady)
        {
            return true;
        }

        var problem = _storage.TryPrepare();
        if (problem is not null)
        {
            // Once per distinct problem, not once per tick.
            if (problem != _loggedStorageProblem)
            {
                _logger.LogWarning(
                    "Market data is NOT being recorded: {Problem} The trading loop is not affected. " +
                    "On the server this folder comes from StateDirectory=stonk-worker in stonk-worker.service: " +
                    "run deploy/linux/install.sh again and restart the worker (docs/server-setup.md).",
                    problem);
                _loggedStorageProblem = problem;
            }

            return false;
        }

        _storageReady = true;
        _loggedStorageProblem = null;
        _logger.LogInformation(
            "Recording minute bars under {Directory} (retention {RetentionDays} days, cap {CapMegabytes} MB, final bars after close: {Final}, backfill: {Backfill} for {BackfillDays} days).",
            _storage.DataDirectory, _options.RetentionDays, _options.MaxTotalMegabytes,
            _options.ExactBarsAfterClose, _options.BackfillEnabled, _options.BackfillDays);
        return true;
    }

    private bool HasFreeSpace(DateOnly today)
    {
        if (_options.MinFreeMegabytes <= 0)
        {
            return true;
        }

        var free = _storage.TryGetFreeBytes();
        if (free is null || free >= _options.MinFreeMegabytes * 1024L * 1024L)
        {
            return true;
        }

        if (_warnedLowSpaceOn != today)
        {
            _logger.LogWarning(
                "Market data is NOT being recorded: only {FreeMegabytes} MB free on the disk, below MarketData:MinFreeMegabytes={MinFree}. The trading loop is not affected.",
                free / (1024 * 1024), _options.MinFreeMegabytes);
            _warnedLowSpaceOn = today;
        }

        return false;
    }

    private void RunRetention(DateOnly today, DateTimeOffset now)
    {
        try
        {
            var result = MarketDataRetention.Apply(
                _storage.MinuteDirectory,
                _options.RetentionDays,
                _options.MaxTotalMegabytes * 1024L * 1024L,
                today,
                now.UtcDateTime);
            if (result.DeletedDates.Count == 0)
            {
                return;
            }

            // Days deleted for size (not age) must not be fetched again by the backfill.
            var ageLimit = _options.RetentionDays > 0 ? today.AddDays(-_options.RetentionDays) : DateOnly.MinValue;
            var deletedForSize = result.DeletedDates.Where(d => d >= ageLimit).ToList();
            if (deletedForSize.Count > 0)
            {
                _sizeCapFloor = deletedForSize.Max();
                _backfillPlanKey = null;
            }

            _logger.LogInformation(
                "Market data retention deleted {Count} day(s) ({First:yyyy-MM-dd} to {Last:yyyy-MM-dd}); {BeforeMegabytes} MB -> {AfterMegabytes} MB.",
                result.DeletedDates.Count, result.DeletedDates[0], result.DeletedDates[^1],
                result.BytesBefore / (1024 * 1024), result.BytesAfter / (1024 * 1024));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("Market data retention failed: {Error}", ex.Message);
        }
    }

    /// <summary>
    /// After the close: one symbol's whole day once more, replacing the file collected
    /// during the session. This fills the minutes the program missed and gives the
    /// closing bar its final values.
    /// </summary>
    private async Task<bool> FetchTodayStepAsync(
        MinuteBarStore store,
        MarketDataWatchlist.Lists lists,
        bool lowDisk,
        DateOnly today,
        DateTimeOffset local,
        CancellationToken cancellationToken)
    {
        var session = _riskConfig.MarketSession;
        if (IsWeekend(today)
            || local.TimeOfDay < session.HoursOn(today).Close.ToTimeSpan() + TimeSpan.FromMinutes(Math.Max(0, _options.AfterCloseDelayMinutes)))
        {
            return false;
        }

        if (!_options.ExactBarsAfterClose)
        {
            _todayFinalFor = today; // the bars collected during the session are all there will be
            return false;
        }

        // A known holiday needs no query at all. An unknown day is asked about first.
        await _calendar.RefreshAsync(today, cancellationToken).ConfigureAwait(false);
        var day = _calendar.GetDay(today);
        if (day.Status != TradingDayStatus.Open)
        {
            return false;
        }

        // On a day the exchange closes later than usual, wait for that close as well.
        if (day.RegularClose is { } exchangeClose
            && local.TimeOfDay < exchangeClose.ToTimeSpan() + TimeSpan.FromMinutes(Math.Max(0, _options.AfterCloseDelayMinutes)))
        {
            return false;
        }

        if (_todayChecksFor != today)
        {
            _todayChecked.Clear();
            _todayFailures.Clear();
            _todayChecksFor = today;
        }

        // Below the free-disk floor only the trading list's day is fetched again; the others
        // keep the bars collected during the session (the backfill finishes them later).
        var trading = new HashSet<string>(lists.Trading, StringComparer.Ordinal);
        foreach (var symbol in lists.Recording.Concat(store.ListSymbols(today)).Distinct(StringComparer.Ordinal))
        {
            if (lowDisk && !trading.Contains(symbol))
            {
                continue;
            }

            if (!_todayChecked.Add(symbol))
            {
                continue;
            }

            if (!MinuteBarFile.IsValidSymbol(symbol)
                || MinuteBarFile.TryReadSource(store.GetPath(today, symbol)) == MinuteBarFile.SourceTossCandles)
            {
                continue;
            }

            IReadOnlyList<MinuteBar> final;
            try
            {
                final = await _client.GetMinuteBarsAsync(symbol, today, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
                // Try this symbol again later, but not forever.
                var failures = _todayFailures.GetValueOrDefault(symbol) + 1;
                _todayFailures[symbol] = failures;
                if (failures < FailuresBeforeGivingUpOnASymbolToday)
                {
                    _todayChecked.Remove(symbol);
                }

                throw;
            }

            if (final.Count == 0)
            {
                _logger.LogInformation("No minute bars for {Symbol} on {Date:yyyy-MM-dd} (the broker has none).", symbol, today);
                return true;
            }

            IReadOnlyList<MinuteBar> live = [];
            try
            {
                live = store.TryRead(today, symbol)?.Bars ?? [];
            }
            catch (MinuteBarFormatException)
            {
                // The file collected during the session is being replaced anyway.
            }

            store.Write(today, symbol, MinuteBarFile.SourceTossCandles, final);
            _logger.LogInformation(
                "Stored the day's final minute bars for {Symbol} on {Date:yyyy-MM-dd}: {Count} bars ({First:HH\\:mm}-{Last:HH\\:mm}). Against the bars collected during the session: {Comparison}",
                symbol, today, final.Count, final[0].Time, final[^1].Time,
                live.Count == 0 ? "none collected" : MinuteBarComparison.Describe(live, final));
            return true;
        }

        // Every symbol of today has been through the after-close fetch.
        _todayFinalFor = today;
        return false;
    }

    /// <summary>One missing symbol-day of the past. The plan is rebuilt when the day or the watchlist changes.</summary>
    private async Task<bool> BackfillStepAsync(
        MinuteBarStore store,
        IReadOnlyList<string> symbols,
        DateOnly today,
        CancellationToken cancellationToken)
    {
        if (!_options.BackfillEnabled || _options.BackfillDays <= 0)
        {
            return false;
        }

        var planKey = $"{today:yyyy-MM-dd}|{string.Join(',', symbols)}";
        if (_backfillPlanKey != planKey)
        {
            BuildBackfillPlan(store, symbols, today);
            _backfillPlanKey = planKey;
        }

        if (_backfillQueue.Count == 0)
        {
            return false;
        }

        if (BackfillMustWait(today))
        {
            return false;
        }

        var (date, symbol) = _backfillQueue.Dequeue();
        if (DeletesOnlyUploadedDays && Released.Contains(date))
        {
            return true; // freed after upload while waiting in the queue: not fetched again
        }

        IReadOnlyList<MinuteBar> bars;
        try
        {
            bars = await _client.GetMinuteBarsAsync(symbol, date, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception)
        {
            _backfillQueue.Enqueue((date, symbol)); // stays on the list; another one goes first next time
            throw;
        }

        if (bars.Count == 0)
        {
            _backfillState!.MarkEmpty(symbol, date);
            _backfillState.Save();
        }
        else
        {
            store.Write(date, symbol, MinuteBarFile.SourceTossCandles, bars);
            if (_minuteBytes is not null)
            {
                _minuteBytes += new FileInfo(store.GetPath(date, symbol)).Length;
            }
        }

        _backfillFetched++;
        if (_backfillQueue.Count == 0)
        {
            _logger.LogInformation(
                "Backfill of past minute bars is complete: {Fetched} symbol-day(s) asked for in this run.", _backfillFetched);
            _backfillCompleteLogged = true;
        }
        else if (_backfillFetched % 500 == 0)
        {
            _logger.LogInformation(
                "Backfill of past minute bars: {Fetched} symbol-day(s) asked for, {Remaining} to go (now at {Date:yyyy-MM-dd}).",
                _backfillFetched, _backfillQueue.Count, date);
        }

        return true;
    }

    private void BuildBackfillPlan(MinuteBarStore store, IReadOnlyList<string> symbols, DateOnly today)
    {
        _backfillQueue.Clear();
        _backfillState = BackfillState.Load(_storage.StateDirectory);

        // Not further back than asked for, than the broker has bars for, or than
        // retention would keep: nothing is fetched only to be deleted again.
        var oldest = today.AddDays(-_options.BackfillDays);
        if (_client.EarliestAvailableDate is { } earliest && earliest > oldest)
        {
            oldest = earliest;
        }

        if (_options.RetentionDays > 0 && today.AddDays(-_options.RetentionDays) > oldest)
        {
            oldest = today.AddDays(-_options.RetentionDays);
        }

        if (_sizeCapFloor is { } floor && floor.AddDays(1) > oldest)
        {
            oldest = floor.AddDays(1);
        }

        var valid = symbols.Where(MinuteBarFile.IsValidSymbol).ToList();
        var released = DeletesOnlyUploadedDays ? Released : null;
        for (var date = today.AddDays(-1); date >= oldest; date = date.AddDays(-1))
        {
            // A day freed after its upload is on Google Drive and the research machine.
            if (IsWeekend(date) || released?.Contains(date) == true)
            {
                continue;
            }

            foreach (var symbol in valid)
            {
                if (_backfillState.IsKnownEmpty(symbol, date)
                    || MinuteBarFile.TryReadSource(store.GetPath(date, symbol)) == MinuteBarFile.SourceTossCandles)
                {
                    continue;
                }

                _backfillQueue.Enqueue((date, symbol));
            }
        }

        if (_backfillQueue.Count > 0)
        {
            _backfillCompleteLogged = false;
            _logger.LogInformation(
                "Backfill of past minute bars: {Count} symbol-day(s) to fetch for {Symbols} symbol(s) back to {Oldest:yyyy-MM-dd}. " +
                "It runs only while the market is closed and continues after a restart.",
                _backfillQueue.Count, valid.Count, oldest);
        }
        else if (!_backfillCompleteLogged)
        {
            _logger.LogInformation("Backfill of past minute bars: nothing to fetch.");
            _backfillCompleteLogged = true;
        }
    }

    private ReleasedDays Released => _released ??= ReleasedDays.Load(_storage.StateDirectory);

    /// <summary>
    /// With the daily archives on: while the recorded bars are at <c>MarketData:MaxTotalMegabytes</c>,
    /// the backfill waits until uploads are confirmed and old days are freed (said once each time).
    /// </summary>
    private bool BackfillMustWait(DateOnly today)
    {
        if (!DeletesOnlyUploadedDays || _options.MaxTotalMegabytes <= 0)
        {
            return false;
        }

        _minuteBytes ??= MarketDataRetention.TotalBytes(_storage.MinuteDirectory, _timeProvider.GetUtcNow().UtcDateTime);
        var cap = _options.MaxTotalMegabytes * 1024L * 1024L;
        var wait = _minuteBytes >= cap;
        if (wait && !_loggedBackfillWaiting)
        {
            _logger.LogInformation(
                "Backfill of past minute bars is waiting: the recorded bars take {Megabytes} MB, at MarketData:MaxTotalMegabytes={Cap}. " +
                "Old days are freed once stonk-data-sync confirms their upload, then it goes on ({Remaining} symbol-day(s) to go). The trading loop is not affected.",
                _minuteBytes / (1024 * 1024), _options.MaxTotalMegabytes, _backfillQueue.Count);
        }

        _loggedBackfillWaiting = wait;
        return wait;
    }

    /// <summary>
    /// With the daily archives on, while the market is closed: reads the upload receipts and,
    /// when they confirmed something new (or the day changed), frees the days outside the
    /// window whose upload is confirmed, oldest first. Disk only; never throws.
    /// </summary>
    private void ReleaseUploadedDays(DateOnly today, DateTimeOffset now)
    {
        if (!DeletesOnlyUploadedDays)
        {
            return;
        }

        try
        {
            var confirmed = _outbox!.RefreshUploads();
            if (confirmed == 0 && _releasedOn == today)
            {
                return;
            }

            _releasedOn = today;
            var released = Released;
            var freedAny = false;
            var result = MarketDataRetention.ReleaseUploaded(
                _storage.MinuteDirectory,
                _options.KeepDays,
                _options.RetentionDays,
                _options.MaxTotalMegabytes * 1024L * 1024L,
                today,
                now.UtcDateTime,
                _outbox.UploadedCheck(),
                (date, files) =>
                {
                    // Noted before the files go, so the backfill never fetches the day again.
                    released.Add(date, files);
                    released.Save();
                    freedAny = true;
                },
                out var waiting);
            _minuteBytes = result.BytesAfter;

            if (result.DeletedDates.Count > 0)
            {
                _logger.LogInformation(
                    "Freed {Count} recorded day(s) from the server ({First:yyyy-MM-dd} to {Last:yyyy-MM-dd}): their archives are confirmed uploaded. {BeforeMegabytes} MB -> {AfterMegabytes} MB.",
                    result.DeletedDates.Count, result.DeletedDates[0], result.DeletedDates[^1],
                    result.BytesBefore / (1024 * 1024), result.BytesAfter / (1024 * 1024));
            }

            if (waiting > 0 && _warnedWaitingOn != today
                && _options.MaxTotalMegabytes > 0 && result.BytesAfter > _options.MaxTotalMegabytes * 1024L * 1024L)
            {
                _warnedWaitingOn = today;
                _logger.LogWarning(
                    "The recorded bars take {Megabytes} MB, above MarketData:MaxTotalMegabytes={Cap}, and {Waiting} old day(s) wait for stonk-data-sync to confirm their upload. " +
                    "Nothing is deleted before that. Is stonk-data-sync.timer running (docs/data-sync.md)? The trading loop is not affected.",
                    result.BytesAfter / (1024 * 1024), _options.MaxTotalMegabytes, waiting);
            }

            if (freedAny)
            {
                _backfillPlanKey = null; // the plan no longer holds the freed days
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("Freeing uploaded days failed: {Error} The trading loop is not affected.", ex.Message);
        }
    }

    private bool IsWeekend(DateOnly date) =>
        !_riskConfig.MarketSession.AllowWeekends && date.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday;
}
