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
using Stonk.Worker.Orders;
using Stonk.Worker.Virtual;

namespace Stonk.Worker.Services;

/// <summary>
/// The trading loop. Once a minute, for every watched symbol, it takes the
/// minute bar that just finished from the broker, hands the day's bars to the
/// trading rule, and passes what the rule signals to the order path
/// (<see cref="OrderExecutor"/>: RiskGuard, order records, DryRun gate, broker).
/// On every pass it also follows up the orders that have not ended
/// (<see cref="OrderMonitor"/>), and from the flatten time on it closes the
/// program's positions instead of asking the rule (<see cref="EndOfDayFlattener"/>).
/// While DryRun is on, the orders it keeps back are filled virtually against the
/// same minute bars, and the rule sees the virtual account (<see cref="VirtualAccount"/>).
/// See docs/architecture.md and docs/backtest.md.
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
    private readonly OrderExecutor _executor;
    private readonly OrderMonitor _orderMonitor;
    private readonly EndOfDayFlattener _flattener;
    private readonly OrderLedger _ledger;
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
    private readonly VirtualAccount? _virtual;
    private readonly LiveDailyBarHistory? _dailyHistory;
    private readonly IMorningBasePriceGate _basePriceGate;
    private DateOnly? _loggedBasePriceBlockDay;
    private readonly HashSet<string> _loggedBasePriceBlocked = new(StringComparer.Ordinal);
    private readonly CloseAllRequest? _closeAll;
    private readonly FactorDayQuantityCheck _factorDayCheck;

    private IReadOnlyList<string>? _cachedFeedSymbols;
    private IReadOnlyDictionary<string, int>? _cachedFeedRanks;
    private StrategyDayData? _dayData;
    private IReadOnlyDictionary<string, int>? _dayDataRanks;
    private DateOnly? _cachedFeedAsOfDate;
    private DateTime? _cachedFeedLastWriteUtc;
    private DateOnly? _cachedCheckDateUtc;
    private bool _loggedMissingFeedFallback;

    private DateTimeOffset _cycleMinute = DateTimeOffset.MinValue;
    private AccountBalance? _cycleBalance;
    private bool _loggedNoCredentials;
    private DateTimeOffset _loggedBalanceFailureFor = DateTimeOffset.MinValue;
    private DateOnly? _ledgerDay;
    private DateOnly? _summarizedOn;

    public TradingHostedService(
        IBrokerClient brokerClient,
        IMinuteBarClient barClient,
        IMarketCalendar calendar,
        IBrokerInfo brokerInfo,
        OrderSubmissionGate orderGate,
        ITradingStrategy strategy,
        IRiskGuard riskGuard,
        ITradeJournal tradeJournal,
        OrderExecutor executor,
        OrderMonitor orderMonitor,
        EndOfDayFlattener flattener,
        OrderLedger ledger,
        IMagicFormulaFeedProvider feedProvider,
        IOptions<RiskConfig> riskConfig,
        IOptions<WorkerOptions> workerOptions,
        IOptions<MagicFormulaFeedOptions> feedOptions,
        TimeProvider timeProvider,
        ILogger<TradingHostedService> logger,
        IMinuteBarSink? barSink = null,
        IPreviousCloseProvider? previousClose = null,
        VirtualAccount? virtualAccount = null,
        LiveDailyBarHistory? dailyHistory = null,
        IMorningBasePriceGate? basePriceGate = null,
        CloseAllRequest? closeAll = null)
    {
        _brokerClient = brokerClient ?? throw new ArgumentNullException(nameof(brokerClient));
        _barClient = barClient ?? throw new ArgumentNullException(nameof(barClient));
        _calendar = calendar ?? throw new ArgumentNullException(nameof(calendar));
        _brokerInfo = brokerInfo ?? throw new ArgumentNullException(nameof(brokerInfo));
        _orderGate = orderGate ?? throw new ArgumentNullException(nameof(orderGate));
        _strategy = strategy ?? throw new ArgumentNullException(nameof(strategy));
        _riskGuard = riskGuard ?? throw new ArgumentNullException(nameof(riskGuard));
        _tradeJournal = tradeJournal ?? throw new ArgumentNullException(nameof(tradeJournal));
        _executor = executor ?? throw new ArgumentNullException(nameof(executor));
        _orderMonitor = orderMonitor ?? throw new ArgumentNullException(nameof(orderMonitor));
        _flattener = flattener ?? throw new ArgumentNullException(nameof(flattener));
        _ledger = ledger ?? throw new ArgumentNullException(nameof(ledger));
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
        _virtual = virtualAccount;
        _dailyHistory = dailyHistory;
        _basePriceGate = basePriceGate ?? NoMorningBasePriceGate.Instance;
        _closeAll = closeAll;
        _factorDayCheck = new FactorDayQuantityCheck(_logger);
    }

    /// <summary>DryRun is on and the virtual account is wired: the rule sees it, and DryRun's orders fill in it.</summary>
    private bool VirtualFills => _orderGate.IsDryRun && _virtual is { IsActive: true };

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
            _cachedFeedRanks = RanksOf(feed);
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
        OpenOrderRecords();

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RefreshCalendarAsync(stoppingToken).ConfigureAwait(false);
                OpenOrderRecords();

                // Orders that have not ended are followed up on every pass, also after
                // the close (an order placed into the closing auction fills at 15:30).
                await FollowOrdersAsync(stoppingToken).ConfigureAwait(false);

                if (!_riskGuard.IsMarketOpen())
                {
                    LogBarTimingOfFinishedDays();
                    SummarizeDayAfterClose();
                    CloseVirtualDay();
                    _logger.LogDebug("KRX market is currently closed. Waiting for market open.");
                    var wait = _orderMonitor.HasWork ? _workerOptions.PollIntervalSeconds : _workerOptions.ClosedMarketPollIntervalSeconds;
                    await DelayAsync(TimeSpan.FromSeconds(Math.Max(1, wait)), stoppingToken).ConfigureAwait(false);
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

        // positions close-all (docs/holding-period.md 6.2): while asked for, every holding of the program is sold the
        // way the flatten sells, and the rule is not asked. Once nothing is left the request is removed.
        var closingAll = false;
        if (_closeAll is { IsPending: true })
        {
            if (VirtualFills)
            {
                _virtual!.OpenDay(MarketDate(now));
            }

            if (_flattener.NothingLeftToClose())
            {
                _closeAll.Complete();
            }
            else
            {
                closingAll = true;
            }
        }

        // From the flatten time on the rule is not asked: positions are closed instead.
        // Bars are still taken and recorded.
        var flattening = closingAll || _flattener.IsFlattenTime(now);
        if (flattening)
        {
            await FlattenAsync(closingAll, cancellationToken).ConfigureAwait(false);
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

        var pending = WithMultiDayHoldings(watchSymbols)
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
        if (VirtualFills)
        {
            // The virtual account stands in for the real one: no balance query.
            _virtual!.OpenDay(marketDate);
        }
        else if (_cycleBalance is null && !flattening)
        {
            try
            {
                _cycleBalance = await _brokerClient.GetAccountBalanceAsync(cancellationToken).ConfigureAwait(false);
                if (!_orderGate.IsDryRun)
                {
                    // A factor day's adjusted positions against the broker's quantities (docs/holding-period.md 6.5).
                    _factorDayCheck.Observe(marketDate, _ledger, _cycleBalance);
                }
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

        // The broker does not report the day's realized profit and loss; the program's
        // own order records do (null when they cannot tell).
        var balance = VirtualFills ? null : _cycleBalance is null ? null : WithRealizedPnL(_cycleBalance);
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

            var update = _barTracker.Accept(
                symbol,
                bars,
                _timeProvider.GetUtcNow(),
                _previousClose.GetPreviousCloseAnswer(symbol, marketDate));

            // Every new finished bar goes to the recorder. This only queues it: no disk
            // work happens here, and the sink never throws (docs/market-data.md).
            foreach (var bar in update.NewBars)
            {
                _barSink.Offer(bar);
            }

            // Waiting virtual orders fill on the new bars before the rule looks at them,
            // as in the backtest (a late bar fills too: it happened).
            if (VirtualFills)
            {
                _virtual!.OnBars(update.NewBars);
                if (update.ToEvaluate is not null && !flattening)
                {
                    balance = _virtual.Balance();
                }
            }

            _barTiming.AddSkipped(marketDate, update.SkippedLateBars);
            if (update.ToEvaluate is null || flattening || balance is null)
            {
                continue; // not visible yet (the next pass looks again), too late to decide on, or the rule's day is over
            }

            _barTiming.AddEvaluated(marketDate, update.Lateness ?? TimeSpan.Zero);

            var context = StrategyContextFactory.Create(
                update.ToEvaluate.Bars,
                update.ToEvaluate.Session,
                balance,
                _marketTimeZone,
                DayData(update.ToEvaluate.Bars[^1].Date));
            var signal = await _strategy.EvaluateAsync(context, cancellationToken).ConfigureAwait(false);

            if (signal is null)
            {
                continue;
            }

            if (signal.Side == OrderSide.Buy && _basePriceGate.IsDecisionBlocked(symbol, marketDate))
            {
                if (_loggedBasePriceBlockDay != marketDate)
                {
                    _loggedBasePriceBlocked.Clear();
                    _loggedBasePriceBlockDay = marketDate;
                }

                if (_loggedBasePriceBlocked.Add(symbol))
                {
                    _logger.LogWarning(
                        "Blocking new buy for {Symbol} on {Date:yyyy-MM-dd}: morning base-price query failed or was not completed before the open (exits for held positions still run).",
                        symbol, marketDate);
                }

                continue;
            }

            // Real orders only: a factor day's position the broker counts differently is not bought more of (6.5).
            if (signal.Side == OrderSide.Buy && !_orderGate.IsDryRun && _factorDayCheck.BlocksBuy(symbol, marketDate))
            {
                continue;
            }

            await _tradeJournal.RecordSignalAsync(signal, cancellationToken).ConfigureAwait(false);

            // Every order takes the one road: RiskGuard, order records, DryRun gate, broker.
            // A sell over the single-order limit goes as several orders under it.
            await _executor
                .SubmitSplitAsync(signal.ToOrderRequest(), OrderPurpose.Signal, context.LastPrice, balance, cancellationToken)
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

    /// <summary>
    /// Moves the order records to today and, on a new day or after a start, puts
    /// today's orders back into RiskGuard (duplicate-order cooldown, order counts).
    /// </summary>
    private void OpenOrderRecords()
    {
        var today = MarketDate(_timeProvider.GetUtcNow());
        if (_ledgerDay == today)
        {
            return;
        }

        _ledgerDay = today;
        _ledger.OpenDay(today);
        var orders = _ledger.Orders;
        foreach (var order in orders.Where(o => o.CarriedFrom is null))
        {
            _riskGuard.RecordOrderSubmission(order.Symbol, order.Side, order.DecidedAt);
        }

        if (!_ledger.IsPersistent)
        {
            _logger.LogWarning(
                "Order records are NOT kept on disk: {Problem} Orders, positions and the duplicate-order guard are forgotten at a restart, and real orders are not sent. " +
                "On the server the folder comes from StateDirectory=stonk-worker in stonk-worker.service: run deploy/linux/install.sh again and restart the worker (docs/server-setup.md).",
                _ledger.Problem);
            return;
        }

        _logger.LogInformation(
            "Order records for {Date:yyyy-MM-dd}: {Orders} order(s) on record, {Open} not ended, {Unknown} with an unknown outcome. Positions the program bought: [{Positions}].",
            today,
            orders.Count,
            orders.Count(o => o.State == LedgerOrderState.Open),
            orders.Count(o => o.State is LedgerOrderState.Unknown),
            DescribePositions(_ledger.Positions));
    }

    private async Task FollowOrdersAsync(CancellationToken cancellationToken)
    {
        if (!_brokerInfo.HasCredentials || !_orderMonitor.HasWork)
        {
            return;
        }

        await _orderMonitor.PollAsync(MarketDate(_timeProvider.GetUtcNow()), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The symbols the rule is asked about: the watch list, then the program's multi-day holdings that are not on it
    /// (docs/holding-period.md 6.4), in symbol order, as the backtest asks them. A same-day holding was bought from the
    /// day's list, so with only same-day holdings the list is the watch list as before. Their bars are recorded too.
    /// </summary>
    private IReadOnlyList<string> WithMultiDayHoldings(IReadOnlyList<string> watchSymbols)
    {
        var holdings = VirtualFills ? _virtual!.Holdings : _ledger.Holdings;
        var extra = holdings
            .Where(h => h.Style != HoldingStyle.SameDay && !watchSymbols.Contains(h.Symbol, StringComparer.Ordinal))
            .Select(h => h.Symbol)
            .Order(StringComparer.Ordinal)
            .ToList();
        return extra.Count == 0 ? watchSymbols : [.. watchSymbols, .. extra];
    }

    /// <summary>One pass of the end-of-day flatten (or of positions close-all). A failure is logged; the next pass tries again.</summary>
    private async Task FlattenAsync(bool closeAll, CancellationToken cancellationToken)
    {
        if (VirtualFills)
        {
            _virtual!.OpenDay(MarketDate(_timeProvider.GetUtcNow()));
            if (_virtual.Positions.Count == 0 && _virtual.Pending.Count == 0)
            {
                return;
            }

            await _flattener.RunAsync(_virtual.Balance(), closeAll, cancellationToken).ConfigureAwait(false);
            return;
        }

        // Nothing of the program's to cancel or sell: no broker call at all.
        if (_ledger.Positions.Count == 0 && !_ledger.Orders.Any(o => !o.IsDryRun && o.State == LedgerOrderState.Open))
        {
            return;
        }

        try
        {
            var balance = WithRealizedPnL(await _brokerClient.GetAccountBalanceAsync(cancellationToken).ConfigureAwait(false));
            await _flattener.RunAsync(balance, closeAll, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning("End-of-day flatten pass failed: {Error} Trying again on the next pass.", ex.Message);
        }
    }

    private AccountBalance WithRealizedPnL(AccountBalance balance) =>
        balance.RealizedPnL is null ? balance with { RealizedPnL = _ledger.RealizedPnLToday } : balance;

    /// <summary>Once a day, after the close: what the program did and what it still holds.</summary>
    private void SummarizeDayAfterClose()
    {
        var now = _timeProvider.GetUtcNow();
        var today = MarketDate(now);
        var afterClose = TimeOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, _marketTimeZone).DateTime) > _riskConfig.MarketSession.HoursOn(today).Close;
        if (!afterClose || _summarizedOn == today || _ledger.Day != today || _orderMonitor.HasWork)
        {
            return; // not over yet, already said, or some order has not ended
        }

        _summarizedOn = today;
        var orders = _ledger.Orders;
        if (orders.Count == 0 && _ledger.Positions.Count == 0)
        {
            return;
        }

        var realized = _ledger.RealizedPnLToday;
        _logger.LogInformation(
            "Orders {Date:yyyy-MM-dd}: on record={Total} (not sent: {NotSent}, refused by the broker: {Refused}, filled: {Filled}, cancelled: {Canceled}, rejected: {Rejected}, never created: {NotCreated}), " +
            "realized profit and loss of the program's own fills={Realized}, positions left=[{Positions}].",
            today,
            orders.Count,
            orders.Count(o => o.State == LedgerOrderState.NotSent),
            orders.Count(o => o.State == LedgerOrderState.Refused),
            orders.Count(o => o.State == LedgerOrderState.Filled),
            orders.Count(o => o.State == LedgerOrderState.Canceled),
            orders.Count(o => o.State == LedgerOrderState.Rejected),
            orders.Count(o => o.State == LedgerOrderState.NotCreated),
            realized is null ? "unknown" : realized.Value.ToString("0", CultureInfo.InvariantCulture),
            DescribePositions(_ledger.Positions));
        _flattener.ReportAfterClose(today);
    }

    /// <summary>After the close: the virtual day's result, once (DryRun only).</summary>
    private void CloseVirtualDay()
    {
        if (VirtualFills)
        {
            _virtual!.CloseDayIfOver();
        }
    }

    private static string DescribePositions(IReadOnlyList<BookPosition> positions) =>
        positions.Count == 0 ? "none" : string.Join(", ", positions.Select(p => $"{p.Symbol} x{p.Quantity}"));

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
            if (VirtualFills)
            {
                _logger.LogInformation(
                    "[VIRTUAL] Virtual fills are ON: orders DryRun keeps back are filled virtually against the broker's minute bars with the backtest's fill and cost rules. " +
                    "The trading rule and RiskGuard see the virtual account (cash {Cash}, positions [{Positions}]); real positions are not shown to the rule. Records: {Folder}.",
                    _virtual!.Cash.ToString("0", CultureInfo.InvariantCulture),
                    DescribePositions(_virtual.Positions),
                    _virtual.RecordsDirectory ?? "(none)");
            }

            return;
        }

        _logger.LogWarning(
            "DryRun is OFF ({DecidedBy}): this program is set to send REAL orders to a real {Broker} account. There is no paper-trading server.",
            _orderGate.DecidedBy,
            _brokerInfo.Name);
        _logger.LogWarning(
            "With DryRun off, an order is sent only when it can be written to the order records, while no earlier order's outcome is unknown, " +
            "and (for a buy) while the day's realized profit and loss is known. Turning DryRun off is the owner's decision (docs/architecture.md).");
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
                           > _riskConfig.MarketSession.HoursOn(today).Close;
        foreach (var day in _barTiming.TakeFinished(today, includeToday || marketIsOver))
        {
            _logger.LogInformation(
                "Bar timing {Date:yyyy-MM-dd}: bars decided={Decided}, typical delay={Median:F1}s, slowest={Slowest:F1}s, bars too late to decide on={Skipped}, failed queries={Failures}. " +
                "(Delay = from the end of the minute until its bar was in hand. Bars later than {Limit}s are recorded but the rule is not asked.)",
                day.Date, day.Decided, day.MedianSeconds, day.SlowestSeconds, day.Skipped, day.Failures,
                Math.Max(5, _workerOptions.MaxBarEvaluationDelaySeconds));
        }
    }

    /// <summary>
    /// What the day adds to the rule's context besides the minute bars (docs/holding-period.md H5): the server's daily
    /// bars, the feed's ranks, and, for the real account (whose balance does not say), the buy date and holding style
    /// from the order records. No rule reads them yet.
    /// </summary>
    private StrategyDayData DayData(DateOnly marketDate)
    {
        var ranks = _cachedFeedRanks;
        if (_dayData is { } known && known.Day == marketDate && ReferenceEquals(_dayDataRanks, ranks))
        {
            return known;
        }

        var history = _dailyHistory?.For(marketDate);
        var ledger = _ledger;
        _dayDataRanks = ranks;
        _dayData = new StrategyDayData(
            marketDate,
            history?.Dates,
            history is null ? null : symbol => history.Before(symbol, marketDate),
            ranks,
            symbol => ledger.Holdings.FirstOrDefault(h => string.Equals(h.Symbol, symbol, StringComparison.Ordinal)),
            history?.Adjustments);
        return _dayData;
    }

    private static Dictionary<string, int> RanksOf(MagicFormulaFeed feed)
    {
        var ranks = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var item in feed.Items)
        {
            ranks.TryAdd(item.Symbol, item.Rank);
        }

        return ranks;
    }

    private DateOnly MarketDate(DateTimeOffset instant) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(instant, _marketTimeZone).DateTime);

    private void ClearFeedCache()
    {
        _cachedFeedSymbols = null;
        _cachedFeedRanks = null;
        _cachedFeedAsOfDate = null;
        _cachedFeedLastWriteUtc = null;
        _cachedCheckDateUtc = null;
    }

    private Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken)
    {
        return Task.Delay(delay, _timeProvider, cancellationToken);
    }
}
