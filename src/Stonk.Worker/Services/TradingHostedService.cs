using System.Globalization;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Stonk.Broker.Kis;
using Stonk.Core.Feeds;
using Stonk.Core.Interfaces;
using Stonk.Core.MarketData;
using Stonk.Core.Models;
using Stonk.Core.Strategies;

namespace Stonk.Worker.Services;

public sealed class TradingHostedService : BackgroundService
{
    private readonly IBrokerClient _brokerClient;
    private readonly ITradingStrategy _strategy;
    private readonly IRiskGuard _riskGuard;
    private readonly ITradeJournal _tradeJournal;
    private readonly IMagicFormulaFeedProvider _feedProvider;
    private readonly KisOptions _kisOptions;
    private readonly RiskConfig _riskConfig;
    private readonly WorkerOptions _workerOptions;
    private readonly MagicFormulaFeedOptions _feedOptions;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<TradingHostedService> _logger;
    private readonly TimeZoneInfo _marketTimeZone;
    private readonly QuoteMinuteBarAggregator _barAggregator;
    private readonly IMinuteBarSink _barSink;

    private IReadOnlyList<string>? _cachedFeedSymbols;
    private DateOnly? _cachedFeedAsOfDate;
    private DateTime? _cachedFeedLastWriteUtc;
    private DateOnly? _cachedCheckDateUtc;
    private bool _loggedMissingFeedFallback;

    public TradingHostedService(
        IBrokerClient brokerClient,
        ITradingStrategy strategy,
        IRiskGuard riskGuard,
        ITradeJournal tradeJournal,
        IMagicFormulaFeedProvider feedProvider,
        IOptions<KisOptions> kisOptions,
        IOptions<RiskConfig> riskConfig,
        IOptions<WorkerOptions> workerOptions,
        IOptions<MagicFormulaFeedOptions> feedOptions,
        TimeProvider timeProvider,
        ILogger<TradingHostedService> logger,
        IMinuteBarSink? barSink = null)
    {
        _brokerClient = brokerClient ?? throw new ArgumentNullException(nameof(brokerClient));
        _strategy = strategy ?? throw new ArgumentNullException(nameof(strategy));
        _riskGuard = riskGuard ?? throw new ArgumentNullException(nameof(riskGuard));
        _tradeJournal = tradeJournal ?? throw new ArgumentNullException(nameof(tradeJournal));
        _feedProvider = feedProvider ?? throw new ArgumentNullException(nameof(feedProvider));
        _kisOptions = (kisOptions ?? throw new ArgumentNullException(nameof(kisOptions))).Value;
        _riskConfig = (riskConfig ?? throw new ArgumentNullException(nameof(riskConfig))).Value;
        _workerOptions = (workerOptions ?? throw new ArgumentNullException(nameof(workerOptions))).Value;
        _feedOptions = (feedOptions ?? throw new ArgumentNullException(nameof(feedOptions))).Value;
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _marketTimeZone = MarketTimeZone.Resolve(_riskConfig.MarketSession.TimeZoneId);
        _barAggregator = new QuoteMinuteBarAggregator(_marketTimeZone);
        _barSink = barSink ?? NullMinuteBarSink.Instance;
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

        _logger.LogInformation(
            "Stonk TradingHostedService started. Version={Version}, Commit={Commit}, Mode={Mode}, DryRun={DryRun}, TradingEnabled={TradingEnabled}, Strategy={Strategy}, MalphiteFeedEnabled={FeedEnabled}, ActiveWatchSymbols=[{Symbols}], MarketHours={Open}-{Close} (NewEntryCutoff={Cutoff})",
            BuildInfo.Current.Version,
            BuildInfo.Current.Commit,
            _kisOptions.IsPaper ? "PAPER (VTS)" : "LIVE",
            _kisOptions.DryRun,
            _riskConfig.TradingEnabled,
            _strategy.Name,
            _feedOptions.Enabled,
            string.Join(", ", initialSymbols),
            _riskConfig.MarketSession.MarketOpenTime.ToString("HH:mm"),
            _riskConfig.MarketSession.MarketCloseTime.ToString("HH:mm"),
            _riskConfig.MarketSession.NewEntryCutoffTime.ToString("HH:mm"));

        if (!_kisOptions.IsPaper && !_kisOptions.DryRun)
        {
            _logger.LogWarning("LIVE trading mode with DryRun=false is active. Real orders may be transmitted to KIS.");
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (!_riskGuard.IsMarketOpen())
                {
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

        _logger.LogInformation("Stonk TradingHostedService stopped.");
    }

    internal async Task RunMarketCycleAsync(CancellationToken cancellationToken)
    {
        var watchSymbols = await ResolveWatchSymbolsAsync(cancellationToken).ConfigureAwait(false);

        if (!_kisOptions.HasAccountCredentials)
        {
            _logger.LogWarning(
                "KIS credentials are not configured (set KIS_APP_KEY, KIS_APP_SECRET, KIS_ACCOUNT_NO). Skipping broker API calls in skeleton loop.");
            return;
        }

        if (watchSymbols.Count == 0)
        {
            _logger.LogDebug("No watch symbols configured.");
            return;
        }

        var balance = await _brokerClient.GetAccountBalanceAsync(cancellationToken).ConfigureAwait(false);

        foreach (var symbol in watchSymbols)
        {
            if (string.IsNullOrWhiteSpace(symbol))
            {
                continue;
            }

            var quote = await _brokerClient.GetCurrentPriceAsync(symbol, cancellationToken).ConfigureAwait(false);

            // The strategy runs once per completed minute bar, on the same input
            // the backtest gives it (docs/backtest.md). A poll that does not
            // complete a bar only feeds the bar being built.
            var completedBar = _barAggregator.Add(quote);
            if (completedBar is null)
            {
                continue;
            }

            // Hand the finished bar to the recorder. This only queues it: no disk
            // work happens here, and the sink never throws (docs/market-data.md).
            _barSink.Offer(completedBar.Bars[^1]);

            var context = StrategyContextFactory.Create(
                completedBar.Bars,
                completedBar.Session,
                balance,
                _marketTimeZone);
            var signal = await _strategy.EvaluateAsync(context, cancellationToken).ConfigureAwait(false);

            if (signal is null)
            {
                continue;
            }

            await _tradeJournal.RecordSignalAsync(signal, cancellationToken).ConfigureAwait(false);

            var orderRequest = signal.ToOrderRequest();

            var riskCheck = _riskGuard.EvaluateOrder(
                orderRequest,
                quote.CurrentPrice,
                balance.RealizedPnL,
                balance.UnrealizedPnL);

            if (!riskCheck.IsAllowed)
            {
                _logger.LogWarning(
                    "Order rejected by RiskGuard for {Symbol} ({Side} x {Quantity}): {Reason}",
                    orderRequest.Symbol,
                    orderRequest.Side,
                    orderRequest.Quantity,
                    riskCheck.RejectionReason);

                var rejectedResult = new OrderResult(
                    Success: false,
                    OrderId: null,
                    Symbol: orderRequest.Symbol,
                    Side: orderRequest.Side,
                    Type: orderRequest.Type,
                    Quantity: orderRequest.Quantity,
                    Price: orderRequest.Price,
                    IsDryRun: _kisOptions.DryRun,
                    ExecutedAt: _timeProvider.GetUtcNow(),
                    Message: riskCheck.RejectionReason);

                await _tradeJournal.RecordOrderAsync(orderRequest, rejectedResult, riskCheck, cancellationToken)
                    .ConfigureAwait(false);
                continue;
            }

            var orderResult = await _brokerClient.PlaceOrderAsync(orderRequest, cancellationToken).ConfigureAwait(false);
            _riskGuard.RecordOrderSubmission(orderRequest.Symbol, orderRequest.Side);
            await _tradeJournal.RecordOrderAsync(orderRequest, orderResult, riskCheck, cancellationToken)
                .ConfigureAwait(false);
        }
    }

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
