using System.Globalization;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Stonk.Core.Feeds;
using Stonk.Core.Interfaces;
using Stonk.Core.MarketData;
using Stonk.Core.Models;
using Stonk.Core.Strategies;
using Stonk.Core.Trading;

namespace Stonk.Worker.Services;

/// <summary>
/// The trading loop. Once a minute, for every watched symbol, it takes the
/// minute bar that just finished from the broker, hands the day's bars to the
/// trading rule, and sends what the rule signals through RiskGuard to the broker
/// (docs/architecture.md, docs/backtest.md).
/// </summary>
public sealed class TradingHostedService : BackgroundService
{
    private readonly IBrokerClient _brokerClient;
    private readonly IMinuteBarClient _barClient;
    private readonly IMarketCalendar _calendar;
    private readonly IBrokerInfo _brokerInfo;
    private readonly OrderSubmissionGate _orderGate;
    private readonly ITradingStrategy _strategy;
    private readonly IRiskGuard _riskGuard;
    private readonly ITradeJournal _tradeJournal;
    private readonly IMagicFormulaFeedProvider _feedProvider;
    private readonly RiskConfig _riskConfig;
    private readonly WorkerOptions _workerOptions;
    private readonly MagicFormulaFeedOptions _feedOptions;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<TradingHostedService> _logger;
    private readonly TimeZoneInfo _marketTimeZone;
    private readonly LiveBarTracker _barTracker;
    private readonly IMinuteBarSink _barSink;
    private readonly IPreviousCloseProvider _previousClose;
    private readonly BarTimingStats _barTiming = new();

    private IReadOnlyList<string>? _cachedFeedSymbols;
    private DateOnly? _cachedFeedAsOfDate;
    private DateTime? _cachedFeedLastWriteUtc;
    private DateOnly? _cachedCheckDateUtc;
    private bool _loggedMissingFeedFallback;

    private DateTimeOffset _cycleMinute = DateTimeOffset.MinValue;
    private AccountBalance? _cycleBalance;
    private bool _loggedNoCredentials;
    private DateOnly? _loggedRealizedPnLBlockOn;
    private DateTimeOffset _loggedBalanceFailureFor = DateTimeOffset.MinValue;

    public TradingHostedService(
        IBrokerClient brokerClient,
        IMinuteBarClient barClient,
        IMarketCalendar calendar,
        IBrokerInfo brokerInfo,
        OrderSubmissionGate orderGate,
        ITradingStrategy strategy,
        IRiskGuard riskGuard,
        ITradeJournal tradeJournal,
        IMagicFormulaFeedProvider feedProvider,
        IOptions<RiskConfig> riskConfig,
        IOptions<WorkerOptions> workerOptions,
        IOptions<MagicFormulaFeedOptions> feedOptions,
        TimeProvider timeProvider,
        ILogger<TradingHostedService> logger,
        IMinuteBarSink? barSink = null,
        IPreviousCloseProvider? previousClose = null)
    {
        _brokerClient = brokerClient ?? throw new ArgumentNullException(nameof(brokerClient));
        _barClient = barClient ?? throw new ArgumentNullException(nameof(barClient));
        _calendar = calendar ?? throw new ArgumentNullException(nameof(calendar));
        _brokerInfo = brokerInfo ?? throw new ArgumentNullException(nameof(brokerInfo));
        _orderGate = orderGate ?? throw new ArgumentNullException(nameof(orderGate));
        _strategy = strategy ?? throw new ArgumentNullException(nameof(strategy));
        _riskGuard = riskGuard ?? throw new ArgumentNullException(nameof(riskGuard));
        _tradeJournal = tradeJournal ?? throw new ArgumentNullException(nameof(tradeJournal));
        _feedProvider = feedProvider ?? throw new ArgumentNullException(nameof(feedProvider));
        _riskConfig = (riskConfig ?? throw new ArgumentNullException(nameof(riskConfig))).Value;
        _workerOptions = (workerOptions ?? throw new ArgumentNullException(nameof(workerOptions))).Value;
        _feedOptions = (feedOptions ?? throw new ArgumentNullException(nameof(feedOptions))).Value;
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _marketTimeZone = MarketTimeZone.Resolve(_riskConfig.MarketSession.TimeZoneId);
        _barTracker = new LiveBarTracker(
            _marketTimeZone,
            _riskConfig.MarketSession.MarketOpenTime,
            TimeSpan.FromSeconds(Math.Max(5, _workerOptions.MaxBarEvaluationDelaySeconds)));
        _barSink = barSink ?? NullMinuteBarSink.Instance;
        _previousClose = previousClose ?? NoPreviousCloseProvider.Instance;
    }

    public async Task<IReadOnlyList<string>> ResolveWatchSymbolsAsync(CancellationToken cancellationToken = default)
    {
        if (!_feedOptions.Enabled)
        {
            return _workerOptions.WatchSymbols;
        }

        var feedPath = _feedOptions.FeedFilePath;
        DateTime? currentLastWriteUtc = null;
        if (!string.IsNullOrWhiteSpace(feedPath) && File.Exists(feedPath))
        {
            currentLastWriteUtc = File.GetLastWriteTimeUtc(feedPath);
        }

        var todayUtc = DateOnly.FromDateTime(_timeProvider.GetUtcNow().UtcDateTime);
        if (_cachedFeedSymbols is not null
            && currentLastWriteUtc.HasValue
            && _cachedFeedLastWriteUtc == currentLastWriteUtc
            && _cachedCheckDateUtc == todayUtc)
        {
            return _cachedFeedSymbols;
        }

        try
        {
            var feed = await _feedProvider.LoadLatestAsync(cancellationToken).ConfigureAwait(false);
            if (feed is null)
            {
                ClearFeedCache();
                if (!_loggedMissingFeedFallback)
                {
                    _logger.LogWarning(
                        "Malphite Magic Formula feed file not found at '{FeedFilePath}'. Falling back to Worker:WatchSymbols ([{FallbackSymbols}]).",
                        feedPath,
                        string.Join(", ", _workerOptions.WatchSymbols));
                    _loggedMissingFeedFallback = true;
                }

                return _workerOptions.WatchSymbols;
            }

            var topN = Math.Max(0, _feedOptions.TopN);
            var selectedSymbols = feed.Items
                .Take(topN)
                .Select(item => item.Symbol)
                .ToList()
                .AsReadOnly();

            if (selectedSymbols.Count == 0)
            {
                ClearFeedCache();
                _logger.LogWarning(
                    "Malphite Magic Formula feed yielded 0 symbols with TopN={TopN}. Falling back to Worker:WatchSymbols ([{FallbackSymbols}]).",
                    _feedOptions.TopN,
                    string.Join(", ", _workerOptions.WatchSymbols));
                return _workerOptions.WatchSymbols;
            }

            var universeChanged = _cachedFeedSymbols is null
                || _cachedFeedAsOfDate != feed.AsOfDate
                || !_cachedFeedSymbols.SequenceEqual(selectedSymbols, StringComparer.Ordinal);

            _cachedFeedSymbols = selectedSymbols;
            _cachedFeedAsOfDate = feed.AsOfDate;
            _cachedFeedLastWriteUtc = currentLastWriteUtc;
            _cachedCheckDateUtc = todayUtc;
            _loggedMissingFeedFallback = false;

            if (universeChanged)
            {
                _logger.LogInformation(
                    "Loaded Malphite Magic Formula watch universe: AsOfDate={AsOfDate}, SchemaVersion={SchemaVersion}, SelectedCount={SelectedCount}/{TotalCount}, Symbols=[{Symbols}]",
                    feed.AsOfDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    feed.SchemaVersion,
                    selectedSymbols.Count,
                    feed.Items.Count,
                    string.Join(", ", selectedSymbols));
            }

            return selectedSymbols;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (MagicFormulaFeedValidationException ex)
        {
            ClearFeedCache();
            _logger.LogError(
                ex,
                "Malphite Magic Formula feed validation failed for '{FeedFilePath}'. Falling back to Worker:WatchSymbols ([{FallbackSymbols}]).",
                feedPath,
                string.Join(", ", _workerOptions.WatchSymbols));
            return _workerOptions.WatchSymbols;
        }
        catch (Exception ex)
        {
            ClearFeedCache();
            _logger.LogError(
                ex,
                "Failed to load Malphite Magic Formula feed from '{FeedFilePath}'. Falling back to Worker:WatchSymbols ([{FallbackSymbols}]).",
                feedPath,
                string.Join(", ", _workerOptions.WatchSymbols));
            return _workerOptions.WatchSymbols;
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var initialSymbols = await ResolveWatchSymbolsAsync(stoppingToken).ConfigureAwait(false);

        // The server's update script reads "Version=..., Commit=..., Mode=..., DryRun=...,"
        // from this line: keep those four fields first and in this order.
        _logger.LogInformation(
            "Stonk TradingHostedService started. Version={Version}, Commit={Commit}, Mode={Mode}, DryRun={DryRun}, TradingEnabled={TradingEnabled}, Strategy={Strategy}, Broker={Broker}, MalphiteFeedEnabled={FeedEnabled}, ActiveWatchSymbols=[{Symbols}], MarketHours={Open}-{Close} (NewEntryCutoff={Cutoff})",
            BuildInfo.Current.Version,
            BuildInfo.Current.Commit,
            _brokerInfo.Mode,
            _orderGate.IsDryRun,
            _riskConfig.TradingEnabled,
            _strategy.Name,
            _brokerInfo.Name,
            _feedOptions.Enabled,
            string.Join(", ", initialSymbols),
            _riskConfig.MarketSession.MarketOpenTime.ToString("HH:mm"),
            _riskConfig.MarketSession.MarketCloseTime.ToString("HH:mm"),
            _riskConfig.MarketSession.NewEntryCutoffTime.ToString("HH:mm"));

        LogOrderGate();
        WarnOnceWithoutCredentials();

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RefreshCalendarAsync(stoppingToken).ConfigureAwait(false);

                if (!_riskGuard.IsMarketOpen())
                {
                    LogBarTimingOfFinishedDays();
                    _logger.LogDebug("KRX market is currently closed. Waiting for market open.");
                    await DelayAsync(TimeSpan.FromSeconds(Math.Max(1, _workerOptions.ClosedMarketPollIntervalSeconds)), stoppingToken)
                        .ConfigureAwait(false);
                    continue;
                }

                await RunMarketCycleAsync(stoppingToken).ConfigureAwait(false);

                await DelayAsync(TimeSpan.FromSeconds(Math.Max(1, _workerOptions.PollIntervalSeconds)), stoppingToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Unhandled error in trading loop cycle. Continuing after backoff.");
                await DelayAsync(TimeSpan.FromSeconds(Math.Max(5, _workerOptions.PollIntervalSeconds)), stoppingToken)
                    .ConfigureAwait(false);
            }
        }

        LogBarTimingOfFinishedDays(includeToday: true);
        _logger.LogInformation("Stonk TradingHostedService stopped.");
    }

    /// <summary>
    /// Asks the exchange calendar about today when the clock says "session hours".
    /// Without an answer the day stays unknown and RiskGuard keeps the market closed.
    /// </summary>
    internal async Task RefreshCalendarAsync(CancellationToken cancellationToken)
    {
        if (!_brokerInfo.HasCredentials || !_riskGuard.IsWithinSessionHours())
        {
            return;
        }

        await _calendar.RefreshAsync(MarketDate(_timeProvider.GetUtcNow()), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// One pass of the loop while the market is open. It does broker work only once
    /// per minute per symbol: when the minute bar that just finished can be had.
    /// </summary>
    internal async Task RunMarketCycleAsync(CancellationToken cancellationToken)
    {
        var watchSymbols = await ResolveWatchSymbolsAsync(cancellationToken).ConfigureAwait(false);

        if (!_brokerInfo.HasCredentials)
        {
            WarnOnceWithoutCredentials();
            return;
        }

        if (watchSymbols.Count == 0)
        {
            _logger.LogDebug("No watch symbols configured.");
            return;
        }

        // The bar that just finished closed at the start of the current minute.
        var now = _timeProvider.GetUtcNow();
        var minuteClose = new DateTimeOffset(now.Ticks - now.Ticks % TimeSpan.TicksPerMinute, now.Offset);
        if (minuteClose != _cycleMinute)
        {
            _cycleMinute = minuteClose;
            _cycleBalance = null;
        }

        if (now - minuteClose < TimeSpan.FromSeconds(Math.Max(0, _workerOptions.BarSettleSeconds)))
        {
            return; // too soon after the minute ended: its bar is not finished yet
        }

        // In the session's first minute the minute that just ended was before the open:
        // there is no bar to take yet.
        var endedMinuteStart = TimeOnly.FromDateTime(TimeZoneInfo.ConvertTime(minuteClose, _marketTimeZone).DateTime).AddMinutes(-1);
        if (endedMinuteStart < _riskConfig.MarketSession.MarketOpenTime)
        {
            return;
        }

        var pending = watchSymbols
            .Where(s => !string.IsNullOrWhiteSpace(s) && !_barTracker.HasBarClosedAt(s, minuteClose))
            .ToList();
        if (pending.Count == 0)
        {
            return; // every symbol's bar of this minute has been taken
        }

        // One balance for the whole minute, like the backtest's one snapshot per bar.
        // It is fetched before any bar is taken: if it fails, nothing is marked as
        // decided and the next pass tries the minute again.
        var marketDate = MarketDate(now);
        if (_cycleBalance is null)
        {
            try
            {
                _cycleBalance = await _brokerClient.GetAccountBalanceAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // Said once per minute, not once per pass; the next pass asks again.
                _barTiming.AddFailures(marketDate, 1);
                if (_loggedBalanceFailureFor != minuteClose)
                {
                    _loggedBalanceFailureFor = minuteClose;
                    _logger.LogWarning(
                        "Balance query failed, so this minute's bars are not taken yet and the rule is not asked: {Error}",
                        ex.Message);
                }

                return;
            }
        }

        var balance = _cycleBalance;
        var failures = 0;
        string? firstFailure = null;

        foreach (var symbol in pending)
        {
            // A failed or rate-limited query for one symbol must not hold up the others.
            IReadOnlyList<MinuteBar> bars;
            try
            {
                bars = await _barClient
                    .GetRecentMinuteBarsAsync(symbol, _barTracker.BarsToRequest(symbol, now), cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                failures++;
                firstFailure ??= $"{symbol}: {ex.Message}";
                continue;
            }

            var update = _barTracker.Update(
                symbol,
                bars,
                _timeProvider.GetUtcNow(),
                _previousClose.GetPreviousClose(symbol, marketDate));

            // Every new finished bar goes to the recorder. This only queues it: no disk
            // work happens here, and the sink never throws (docs/market-data.md).
            foreach (var bar in update.NewBars)
            {
                _barSink.Offer(bar);
            }

            _barTiming.AddSkipped(marketDate, update.SkippedLateBars);
            if (update.ToEvaluate is null)
            {
                continue; // not visible yet (the next pass looks again), or too late to decide on
            }

            _barTiming.AddEvaluated(marketDate, update.Lateness ?? TimeSpan.Zero);

            var context = StrategyContextFactory.Create(
                update.ToEvaluate.Bars,
                update.ToEvaluate.Session,
                balance,
                _marketTimeZone);
            var signal = await _strategy.EvaluateAsync(context, cancellationToken).ConfigureAwait(false);

            if (signal is null)
            {
                continue;
            }

            await _tradeJournal.RecordSignalAsync(signal, cancellationToken).ConfigureAwait(false);

            var orderRequest = signal.ToOrderRequest();

            // With orders on, the daily loss limit must be able to see the day's
            // realized loss. This broker does not report it and the program does not
            // compute it yet, so a real order is refused rather than sent unguarded.
            if (!_orderGate.IsDryRun && balance.RealizedPnL is null)
            {
                var blocked = RiskCheckResult.Reject(
                    "Realized profit and loss of the day is not known, so the daily loss limit cannot be enforced. Real orders are refused until it is.");
                if (_loggedRealizedPnLBlockOn != marketDate)
                {
                    _logger.LogError(
                        "ORDERS ARE REFUSED: DryRun is off, but the day's realized profit and loss is not known, so the daily loss limit cannot be enforced.");
                    _loggedRealizedPnLBlockOn = marketDate;
                }

                await RecordRejectionAsync(orderRequest, blocked, cancellationToken).ConfigureAwait(false);
                continue;
            }

            var riskCheck = _riskGuard.EvaluateOrder(
                orderRequest,
                context.LastPrice,
                balance.RealizedPnL ?? 0m,
                balance.UnrealizedPnL);

            if (!riskCheck.IsAllowed)
            {
                _logger.LogWarning(
                    "Order rejected by RiskGuard for {Symbol} ({Side} x {Quantity}): {Reason}",
                    orderRequest.Symbol,
                    orderRequest.Side,
                    orderRequest.Quantity,
                    riskCheck.RejectionReason);

                await RecordRejectionAsync(orderRequest, riskCheck, cancellationToken).ConfigureAwait(false);
                continue;
            }

            var orderResult = await _brokerClient.PlaceOrderAsync(orderRequest, cancellationToken).ConfigureAwait(false);
            _riskGuard.RecordOrderSubmission(orderRequest.Symbol, orderRequest.Side);
            await _tradeJournal.RecordOrderAsync(orderRequest, orderResult, riskCheck, cancellationToken)
                .ConfigureAwait(false);
        }

        if (failures > 0)
        {
            _barTiming.AddFailures(marketDate, failures);
            _logger.LogWarning(
                "Minute-bar query failed for {Count} of {Total} symbol(s) this pass; the others were handled. First: {Failure}",
                failures, pending.Count, firstFailure);
        }
    }

    private async Task RecordRejectionAsync(OrderRequest orderRequest, RiskCheckResult riskCheck, CancellationToken cancellationToken)
    {
        var rejectedResult = new OrderResult(
            Success: false,
            OrderId: null,
            Symbol: orderRequest.Symbol,
            Side: orderRequest.Side,
            Type: orderRequest.Type,
            Quantity: orderRequest.Quantity,
            Price: orderRequest.Price,
            IsDryRun: _orderGate.IsDryRun,
            ExecutedAt: _timeProvider.GetUtcNow(),
            Message: riskCheck.RejectionReason);

        await _tradeJournal.RecordOrderAsync(orderRequest, rejectedResult, riskCheck, cancellationToken)
            .ConfigureAwait(false);
    }

    private void LogOrderGate()
    {
        foreach (var warning in _orderGate.Warnings)
        {
            _logger.LogWarning("{Warning}", warning);
        }

        if (_orderGate.IsDryRun)
        {
            _logger.LogInformation(
                "DryRun is ON ({DecidedBy}): no order is sent to the broker. Signals and order intents are only logged.",
                _orderGate.DecidedBy);
            return;
        }

        _logger.LogWarning(
            "DryRun is OFF ({DecidedBy}): this program is set to send REAL orders to a real {Broker} account. There is no paper-trading server.",
            _orderGate.DecidedBy,
            _brokerInfo.Name);
        _logger.LogWarning(
            "This build does not know the day's realized profit and loss (the broker does not report it, and the program does not compute it yet). " +
            "The daily loss limit would not see realized losses, so every real order is refused. Do not run with DryRun off.");
    }

    private void WarnOnceWithoutCredentials()
    {
        if (_brokerInfo.HasCredentials || _loggedNoCredentials)
        {
            return;
        }

        _loggedNoCredentials = true;
        _logger.LogWarning(
            "{Broker} credentials are not configured. The trading loop makes no broker call: no calendar, no prices, no orders.",
            _brokerInfo.Name);
    }

    /// <summary>
    /// One line per trading day on how late the finished bars became visible, so the
    /// first day on a server shows at once whether the broker's candles come in time.
    /// </summary>
    private void LogBarTimingOfFinishedDays(bool includeToday = false)
    {
        var today = MarketDate(_timeProvider.GetUtcNow());
        var marketIsOver = TimeOnly.FromDateTime(TimeZoneInfo.ConvertTime(_timeProvider.GetUtcNow(), _marketTimeZone).DateTime)
                           > _riskConfig.MarketSession.MarketCloseTime;
        foreach (var day in _barTiming.TakeFinished(today, includeToday || marketIsOver))
        {
            _logger.LogInformation(
                "Bar timing {Date:yyyy-MM-dd}: bars decided={Decided}, typical delay={Median:F1}s, slowest={Slowest:F1}s, bars too late to decide on={Skipped}, failed queries={Failures}. " +
                "(Delay = from the end of the minute until its bar was in hand. Bars later than {Limit}s are recorded but the rule is not asked.)",
                day.Date, day.Decided, day.MedianSeconds, day.SlowestSeconds, day.Skipped, day.Failures,
                Math.Max(5, _workerOptions.MaxBarEvaluationDelaySeconds));
        }
    }

    private DateOnly MarketDate(DateTimeOffset instant) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(instant, _marketTimeZone).DateTime);

    private void ClearFeedCache()
    {
        _cachedFeedSymbols = null;
        _cachedFeedAsOfDate = null;
        _cachedFeedLastWriteUtc = null;
        _cachedCheckDateUtc = null;
    }

    private Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken)
    {
        return Task.Delay(delay, _timeProvider, cancellationToken);
    }
}
