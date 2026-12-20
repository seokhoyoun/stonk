using System.Net;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Stonk.Broker.Toss;
using Stonk.Core.Interfaces;
using Stonk.Core.MarketData;
using Stonk.Core.Models;

namespace Stonk.Worker.MarketData;

/// <summary>
/// Estimates each trading morning's base price from Toss's price-limit query (<c>GET /api/v1/price-limits</c>)
/// before the market opens (docs/holding-period.md 5.4, H3). Off by default unless
/// <see cref="MarketDataOptions.BasePriceEstimateEnabled"/> is <c>true</c>; when off, nothing here calls the
/// broker, reads or writes disk, or blocks any trading decision.
///
/// - Runs only in the pre-open window <c>[effectiveOpen − StartMinutes, effectiveOpen − CutoffMinutes)</c>
///   and never while the market is open (<see cref="IRiskGuard.IsWithinSessionHours"/>).
/// - Queries <c>trading watchlist ∪ held symbols</c>, one symbol per step, using the shared
///   <see cref="IPriceLimitClient"/> (same Toss client, one access token, <c>MARKET_DATA</c> rate limit).
/// - Failures log and skip: never throws to <see cref="MarketDataService"/> (so minute-bar backoff is untouched).
/// - Writes <c>base-prices/YYYY-MM-DD.csv</c> atomically so restarts keep the morning's results and
///   <see cref="DataOutbox"/> packs it into the day's version 3 archive.
/// - Implements <see cref="IMorningBasePriceGate"/>: when enabled, a symbol whose morning query did not succeed
///   is blocked from new buys for that day while exits for already-held positions still run.
/// </summary>
public sealed class MorningBasePrices : IMorningBasePriceGate
{
    /// <summary>A symbol that failed this many times is recorded as failed and skipped for the day.</summary>
    public const int AttemptsPerDay = 2;

    /// <summary>Short pause after a transient query failure so retries still finish before the open.</summary>
    public static readonly TimeSpan PauseAfterFailure = TimeSpan.FromSeconds(15);

    private readonly MarketDataOptions _options;
    private readonly RiskConfig _risk;
    private readonly MarketDataStorage _storage;
    private readonly IPriceLimitClient _client;
    private readonly IMarketCalendar _calendar;
    private readonly IRiskGuard _riskGuard;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<MorningBasePrices> _logger;
    private readonly Func<IReadOnlyList<string>> _heldSymbols;
    private readonly IRegularSessionCloses _closes;

    private readonly object _gateLock = new();
    private readonly Queue<string> _queue = new();
    private readonly Dictionary<string, int> _failures = new(StringComparer.Ordinal);
    private Dictionary<string, BasePriceEstimate> _estimates = new(StringComparer.Ordinal);
    private DateOnly? _estimatesDate;
    private DateOnly? _calendarRefreshedOn;
    private DateOnly? _closedDay;
    private DateOnly? _retentionDoneOn;
    private string? _planKey;
    private DateTimeOffset _retryAfter = DateTimeOffset.MinValue;
    private bool _loggedStart;
    private string? _loggedProblem;
    private string? _loggedTableProblem;

    public MorningBasePrices(
        IOptions<MarketDataOptions> options,
        IOptions<RiskConfig> riskConfig,
        MarketDataStorage storage,
        IPriceLimitClient client,
        IMarketCalendar calendar,
        IRiskGuard riskGuard,
        TimeProvider timeProvider,
        ILogger<MorningBasePrices> logger,
        Func<IReadOnlyList<string>>? heldSymbols = null,
        IRegularSessionCloses? closes = null)
    {
        _closes = closes ?? FixedRegularSessionCloses.Standard;
        _options = (options ?? throw new ArgumentNullException(nameof(options))).Value;
        _risk = (riskConfig ?? throw new ArgumentNullException(nameof(riskConfig))).Value;
        _storage = storage ?? throw new ArgumentNullException(nameof(storage));
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _calendar = calendar ?? throw new ArgumentNullException(nameof(calendar));
        _riskGuard = riskGuard ?? throw new ArgumentNullException(nameof(riskGuard));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _heldSymbols = heldSymbols ?? (() => []);
    }

    public bool Enabled => _options.BasePriceEstimateEnabled;

    /// <summary>Symbols still waiting to be queried in today's morning plan.</summary>
    public int Remaining => _queue.Count;

    /// <summary>Bumps when a morning run finishes writing its file so <see cref="DataOutbox"/> notices.</summary>
    public int Generation { get; private set; }

    /// <summary>
    /// Whether <paramref name="local"/> (market time) is inside the pre-open query window for
    /// <paramref name="effectiveOpen"/>: strictly before the open and before the cutoff.
    /// </summary>
    public bool IsInMorningWindow(DateTimeOffset local, TimeOnly effectiveOpen)
    {
        var day = DateOnly.FromDateTime(local.DateTime);
        if (!_risk.MarketSession.AllowWeekends && day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
        {
            return false;
        }

        var startMinutes = Math.Max(1, _options.BasePriceQueryStartMinutesBeforeOpen);
        var cutoffMinutes = Math.Clamp(_options.BasePriceQueryCutoffMinutesBeforeOpen, 1, startMinutes);
        var start = effectiveOpen.AddMinutes(-startMinutes);
        var cutoff = effectiveOpen.AddMinutes(-cutoffMinutes);
        if (start >= cutoff || cutoff >= effectiveOpen)
        {
            return false;
        }

        var time = TimeOnly.FromTimeSpan(local.TimeOfDay);
        return time >= start && time < cutoff;
    }

    /// <summary>
    /// One pre-open step while the market is closed: queries one symbol's price limits and updates
    /// <c>base-prices/YYYY-MM-DD.csv</c>. Returns <c>true</c> when it queried the broker (more symbols may follow).
    /// Never throws, except for cancellation.
    /// </summary>
    public async Task<bool> StepAsync(
        IReadOnlyList<string> tradingSymbols,
        DateTimeOffset local,
        bool lowDisk,
        CancellationToken cancellationToken)
    {
        if (!_options.BasePriceEstimateEnabled)
        {
            return false;
        }

        var now = _timeProvider.GetUtcNow();
        if (lowDisk || now < _retryAfter || _riskGuard.IsWithinSessionHours(now))
        {
            return false;
        }

        var today = DateOnly.FromDateTime(local.DateTime);
        if (!_risk.MarketSession.AllowWeekends && today.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
        {
            return false;
        }

        if (_closedDay == today)
        {
            return false;
        }

        // Do not call the calendar overnight before the earliest possible morning window.
        var defaultOpen = _risk.MarketSession.MarketOpenTime;
        var earliestStart = defaultOpen.AddMinutes(-Math.Max(1, _options.BasePriceQueryStartMinutesBeforeOpen));
        var localTime = TimeOnly.FromTimeSpan(local.TimeOfDay);
        if (localTime < earliestStart)
        {
            return false;
        }

        try
        {
            if (_calendarRefreshedOn != today)
            {
                await _calendar.RefreshAsync(today, cancellationToken).ConfigureAwait(false);
                _calendarRefreshedOn = today;
            }

            var day = _calendar.GetDay(today);
            if (day.Status == TradingDayStatus.Closed)
            {
                _closedDay = today;
                return false;
            }

            var effectiveOpen = day.RegularOpen ?? defaultOpen;
            if (!IsInMorningWindow(local, effectiveOpen))
            {
                return false;
            }

            Retain(today);
            var symbols = Symbols(tradingSymbols);
            var planKey = $"{today:yyyy-MM-dd}|{string.Join(',', symbols)}";
            if (planKey != _planKey)
            {
                Plan(today, symbols);
                _planKey = planKey;
            }

            if (!_queue.TryDequeue(out var symbol))
            {
                return false;
            }

            return await QueryOneAsync(today, symbol, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _retryAfter = now + PauseAfterFailure;
            _planKey = null;
            if (ex.Message != _loggedProblem)
            {
                _logger.LogWarning(
                    "Morning base prices: {Error} Trying again shortly. The trading loop is not affected.",
                    ex.Message);
                _loggedProblem = ex.Message;
            }

            return false;
        }
    }

    /// <inheritdoc />
    public bool IsDecisionBlocked(string symbol, DateOnly marketDate)
    {
        if (!_options.BasePriceEstimateEnabled)
        {
            return false;
        }

        lock (_gateLock)
        {
            EnsureLoadedLocked(marketDate);
            return !_estimates.TryGetValue(symbol, out var estimate)
                   || estimate.Status != BasePriceEstimateStatus.Ok;
        }
    }

    /// <summary>
    /// Combines the fetched factor table (<see cref="MarketDataOptions.AdjustmentsFile"/>) with the server's
    /// morning base-price estimates for dates newer than the table (such as yesterday and today), up to
    /// <paramref name="asOfDate"/> (never reading dates after <paramref name="asOfDate"/>). Once a date enters
    /// the fetched factor table, the table's values replace any morning estimate for that date.
    /// <see cref="LoadBasePriceBook"/> also says which symbols and days the estimates cover.
    /// </summary>
    public PriceAdjustments LoadEffectiveAdjustments(DateOnly asOfDate) => LoadBasePriceBook(asOfDate).Table;

    /// <summary>
    /// What base prices the server knows on the morning of <paramref name="asOfDate"/> (docs/holding-period.md 5.5, H4):
    /// <see cref="LoadEffectiveAdjustments"/>, the factor table's latest date, and every symbol and day after it with
    /// a good morning estimate (factor 1 included). <c>RecordedPreviousCloseProvider</c> turns a recorded last close into
    /// the base price with it. Reads files only; never calls the broker. Works whether or not the morning query is on
    /// (without estimate files it knows the table alone).
    /// </summary>
    public BasePriceBook LoadBasePriceBook(DateOnly asOfDate)
    {
        var combined = new List<PriceAdjustment>();
        var estimated = new List<(string Symbol, DateOnly Date)>();
        var hasTable = false;
        var tableMaxDate = DateOnly.MinValue;

        var tablePath = _options.AdjustmentsFile;
        if (!string.IsNullOrWhiteSpace(tablePath) && File.Exists(tablePath))
        {
            var check = PriceAdjustmentFile.VerifyFile(tablePath);
            if (check.Rows is not null)
            {
                _loggedTableProblem = null;
                hasTable = true;
                foreach (var row in check.Rows)
                {
                    if (row.Date > tableMaxDate)
                    {
                        tableMaxDate = row.Date;
                    }

                    if (row.Date <= asOfDate)
                    {
                        combined.Add(row);
                    }
                }
            }
            else if (check.Error != _loggedTableProblem)
            {
                _loggedTableProblem = check.Error;
                _logger.LogWarning(
                    "Price adjustment table at '{Path}' could not be used ({Error}); using morning estimates only.",
                    tablePath, check.Error);
            }
        }

        // Overlay morning estimates for days strictly after the factor table's latest date, up to asOfDate.
        if (Directory.Exists(_storage.BasePricesDirectory))
        {
            foreach (var date in _storage.BasePriceStore.ListDates())
            {
                if (date <= tableMaxDate || date > asOfDate)
                {
                    continue;
                }

                BasePriceEstimateFileContent? content;
                try
                {
                    content = _storage.BasePriceStore.TryRead(date);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException)
                {
                    continue;
                }

                if (content is null)
                {
                    continue;
                }

                foreach (var est in content.Estimates)
                {
                    if (est.Status != BasePriceEstimateStatus.Ok
                        || est.BasePrice is not { } basePrice
                        || est.PreviousClose is not { } previousClose
                        || est.EstimatedFactor is not { } factor)
                    {
                        continue;
                    }

                    estimated.Add((est.Symbol, date));
                    if (factor == 1m)
                    {
                        continue;
                    }

                    var previousDate = FindPreviousBarDate(est.Symbol, date) ?? date.AddDays(-1);
                    if (previousDate >= date)
                    {
                        previousDate = date.AddDays(-1);
                    }

                    combined.Add(new PriceAdjustment(
                        est.Symbol,
                        date,
                        previousDate,
                        previousClose,
                        basePrice,
                        PriceAdjustmentFile.RoundFactor(basePrice / previousClose),
                        ShareRatio: null,
                        CashDividend: null,
                        PriceAdjustmentKind.Other,
                        est.Flags));
                }
            }
        }

        return new BasePriceBook(new PriceAdjustments(combined), hasTable && tableMaxDate != DateOnly.MinValue ? tableMaxDate : null, estimated);
    }

    private List<string> Symbols(IReadOnlyList<string> tradingSymbols)
    {
        IReadOnlyList<string> held;
        try
        {
            held = _heldSymbols();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            held = [];
            _logger.LogDebug("Morning base prices: held symbols could not be read ({Error}); watchlist alone is used.", ex.Message);
        }

        return tradingSymbols.Concat(held)
            .Where(MinuteBarFile.IsValidSymbol)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();
    }

    private void Plan(DateOnly today, IReadOnlyList<string> symbols)
    {
        _queue.Clear();
        _failures.Clear();

        lock (_gateLock)
        {
            EnsureLoadedLocked(today);
            foreach (var symbol in symbols)
            {
                if (!_estimates.ContainsKey(symbol))
                {
                    _queue.Enqueue(symbol);
                }
            }
        }

        if (!_loggedStart)
        {
            _logger.LogInformation(
                "Morning base-price estimation is on: querying /api/v1/price-limits for {Count} symbol(s) into {Directory}, " +
                "only before the open ({Start} to {Cutoff} minutes before open).",
                symbols.Count, _storage.BasePricesDirectory,
                _options.BasePriceQueryStartMinutesBeforeOpen, _options.BasePriceQueryCutoffMinutesBeforeOpen);
            _loggedStart = true;
        }

        if (_queue.Count > 0)
        {
            _logger.LogInformation(
                "Morning base prices: {Count} symbol(s) to query for {Date:yyyy-MM-dd}.",
                _queue.Count, today);
        }
    }

    private async Task<bool> QueryOneAsync(DateOnly today, string symbol, CancellationToken cancellationToken)
    {
        var queriedAt = _timeProvider.GetUtcNow();
        var previousClose = FindPreviousClose(symbol, today);
        PriceLimit limit;
        try
        {
            limit = await _client.GetPriceLimitAsync(symbol, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (TossApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            var estimate = new BasePriceEstimate(
                symbol, BasePriceEstimateStatus.Failed, null, null, null, null, null, null,
                previousClose, null, queriedAt, [BasePriceEstimateFlags.NotFound]);
            RecordAndSave(today, estimate);
            _logger.LogWarning(
                "Morning base prices: broker returned 404 ({Code}) for {Symbol} on {Date:yyyy-MM-dd}; new buys for {Symbol} will be blocked today (exits still run).",
                ex.Code, symbol, today, symbol);
            CheckPlanComplete(today);
            return true;
        }
        catch (Exception ex)
        {
            var failures = _failures.GetValueOrDefault(symbol) + 1;
            _failures[symbol] = failures;
            if (failures < AttemptsPerDay)
            {
                _queue.Enqueue(symbol);
                _retryAfter = _timeProvider.GetUtcNow() + PauseAfterFailure;
                _logger.LogWarning(
                    "Morning base prices: querying {Symbol} failed ({Attempt} of {Max}): {Error} Trying again in {Seconds}s.",
                    symbol, failures, AttemptsPerDay, ex.Message, (int)PauseAfterFailure.TotalSeconds);
                return false;
            }

            var estimate = new BasePriceEstimate(
                symbol, BasePriceEstimateStatus.Failed, null, null, null, null, null, null,
                previousClose, null, queriedAt, [BasePriceEstimateFlags.QueryFailed]);
            RecordAndSave(today, estimate);
            _logger.LogWarning(
                "Morning base prices: querying {Symbol} failed ({Attempt} of {Max}): {Error} Skipping {Symbol}; new buys for {Symbol} will be blocked today (exits still run).",
                symbol, failures, AttemptsPerDay, ex.Message, symbol, symbol);
            CheckPlanComplete(today);
            return true;
        }

        var row = BuildEstimate(symbol, limit, previousClose, queriedAt);
        RecordAndSave(today, row);
        _loggedProblem = null;

        if (row.Status != BasePriceEstimateStatus.Ok)
        {
            _logger.LogWarning(
                "Morning base prices: {Symbol} on {Date:yyyy-MM-dd} has no standard ±30% price limits (upper={Upper}, lower={Lower}, flags={Flags}); new buys for {Symbol} will be blocked today (exits still run).",
                symbol, today, row.UpperLimit, row.LowerLimit, string.Join(';', row.Flags), symbol);
        }
        else if (row.HasFlag(BasePriceEstimateFlags.Changed))
        {
            _logger.LogInformation(
                "Morning base prices: {Symbol} on {Date:yyyy-MM-dd} base price changed: previousClose={Prev} -> basePrice={Base} (factor={Factor}, flags={Flags}).",
                symbol, today, row.PreviousClose, row.BasePrice, row.EstimatedFactor, string.Join(';', row.Flags));
        }

        CheckPlanComplete(today);
        return true;
    }

    private static BasePriceEstimate BuildEstimate(string symbol, PriceLimit limit, decimal? previousClose, DateTimeOffset queriedAt)
    {
        if (limit.UpperLimitPrice is not { } upper || limit.LowerLimitPrice is not { } lower)
        {
            return new BasePriceEstimate(
                symbol, BasePriceEstimateStatus.NoLimits, limit.UpperLimitPrice, limit.LowerLimitPrice,
                null, null, null, null, previousClose, null, queriedAt, [BasePriceEstimateFlags.NoLimits]);
        }

        var inversion = KrxPriceLimits.Invert(upper, lower);
        if (!inversion.IsMatched || inversion.BasePrice is not { } basePrice)
        {
            return new BasePriceEstimate(
                symbol, BasePriceEstimateStatus.NoLimits, upper, lower,
                null, null, null, null, previousClose, null, queriedAt, [BasePriceEstimateFlags.NonStandardLimits]);
        }

        var flags = new List<string>();
        decimal? estimatedFactor = null;
        if (previousClose is { } prev && prev > 0m)
        {
            if (inversion.ContainsCandidate(prev))
            {
                estimatedFactor = 1m;
            }
            else
            {
                estimatedFactor = PriceAdjustmentFile.RoundFactor(basePrice / prev);
                flags.Add(BasePriceEstimateFlags.Changed);
            }
        }

        if (inversion.IsAmbiguous)
        {
            flags.Add(BasePriceEstimateFlags.Estimated);
        }

        return new BasePriceEstimate(
            symbol,
            BasePriceEstimateStatus.Ok,
            upper,
            lower,
            basePrice,
            inversion.CandidateMin,
            inversion.CandidateMax,
            inversion.Candidates.Count,
            previousClose,
            estimatedFactor,
            queriedAt,
            flags);
    }

    private void RecordAndSave(DateOnly today, BasePriceEstimate estimate)
    {
        List<BasePriceEstimate> snapshot;
        lock (_gateLock)
        {
            EnsureLoadedLocked(today);
            _estimates[estimate.Symbol] = estimate;
            snapshot = _estimates.Values.ToList();
        }

        _storage.BasePriceStore.Write(today, snapshot);
    }

    private void CheckPlanComplete(DateOnly today)
    {
        if (_queue.Count > 0)
        {
            return;
        }

        Generation++;
        int ok, changed, failed;
        lock (_gateLock)
        {
            ok = _estimates.Values.Count(e => e.Status == BasePriceEstimateStatus.Ok);
            changed = _estimates.Values.Count(e => e.HasFlag(BasePriceEstimateFlags.Changed));
            failed = _estimates.Values.Count(e => e.Status != BasePriceEstimateStatus.Ok);
        }

        _logger.LogInformation(
            "Morning base prices for {Date:yyyy-MM-dd} stored: {Ok} ok ({Changed} changed), {Failed} failed/no-limits.",
            today, ok, changed, failed);
    }

    private void EnsureLoadedLocked(DateOnly date)
    {
        if (_estimatesDate == date)
        {
            return;
        }

        _estimates = new Dictionary<string, BasePriceEstimate>(StringComparer.Ordinal);
        _estimatesDate = date;
        try
        {
            var content = _storage.BasePriceStore.TryRead(date);
            if (content is not null)
            {
                foreach (var row in content.Estimates)
                {
                    _estimates[row.Symbol] = row;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException)
        {
            // A damaged estimate file starts fresh in memory; nothing throws to the trading loop.
        }
    }

    /// <summary>
    /// The regular-session close of the symbol's last day before <paramref name="today"/> (issue #85): the last day the
    /// server has the symbol in its minute bars or daily bars, and on it the closing bar of the final minute bars
    /// (<see cref="RegularSessionBars.ClosingBar"/>), else the regular-session daily bar (data.go.kr's, else the one made
    /// from the minute bars). <c>null</c> when that day's regular-session close is not known: Toss's daily close is the
    /// last trade after the session and an older day's close is not yesterday's, so neither stands in for it.
    /// </summary>
    private decimal? FindPreviousClose(string symbol, DateOnly today)
    {
        DateOnly? minuteDate = null;
        MinuteBarFileContent? minuteContent = null;
        try
        {
            if (Directory.Exists(_storage.MinuteDirectory))
            {
                var store = _storage.Store;
                foreach (var date in store.ListDates().Reverse())
                {
                    if (date >= today)
                    {
                        continue;
                    }

                    var content = store.TryRead(date, symbol);
                    if (content is { Bars.Count: > 0 })
                    {
                        minuteDate = date;
                        minuteContent = content;
                        break;
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or MinuteBarFormatException)
        {
            // Read-only lookup; ignore and try the daily bars below.
        }

        RegularDailyBar? daily = null;
        DateOnly? dailyDate = null;
        try
        {
            var regular = new RegularDailyBars(_storage);
            foreach (var date in regular.Dates().Reverse())
            {
                if (date >= today)
                {
                    continue;
                }

                if (minuteDate is not null && date < minuteDate.Value)
                {
                    break;
                }

                if (regular.Day(date) is { } bars && bars.TryGetValue(symbol, out var bar))
                {
                    daily = bar;
                    dailyDate = date;
                    break;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException)
        {
            // Read-only lookup; ignore.
        }

        // The latest day the symbol is seen on decides; a later daily row means the minute file is not the last day.
        if (minuteContent is not null && (dailyDate is null || dailyDate <= minuteDate)
            && minuteContent.Source != MinuteBarFile.SourceTossCandlesLive
            && RegularSessionBars.ClosingBar(minuteContent.Bars, _closes.CloseOf(minuteDate!.Value)) is { } closing)
        {
            return closing.Close;
        }

        return daily is { IsTossClose: false } && (minuteDate is null || dailyDate >= minuteDate) ? daily.Bar.Close : null;
    }

    private DateOnly? FindPreviousBarDate(string symbol, DateOnly date)
    {
        try
        {
            if (Directory.Exists(_storage.MinuteDirectory))
            {
                var store = _storage.Store;
                foreach (var d in store.ListDates().Reverse())
                {
                    if (d < date && store.TryRead(d, symbol) is { Bars.Count: > 0 })
                    {
                        return d;
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or MinuteBarFormatException)
        {
            // Read-only lookup.
        }

        return null;
    }

    private void Retain(DateOnly today)
    {
        if (_retentionDoneOn == today)
        {
            return;
        }

        _retentionDoneOn = today;
        if (_options.BasePriceKeepDays <= 0)
        {
            return;
        }

        var deleted = _storage.BasePriceStore.DeleteBefore(today.AddDays(-_options.BasePriceKeepDays));
        if (deleted > 0)
        {
            _logger.LogInformation("Morning base prices: deleted {Count} file(s) older than {Days} days.", deleted, _options.BasePriceKeepDays);
        }
    }
}
