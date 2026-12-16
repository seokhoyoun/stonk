using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Stonk.Broker.Kis;
using Stonk.Core.Interfaces;
using Stonk.Core.Models;

namespace Stonk.Worker.Services;

public sealed class TradingHostedService : BackgroundService
{
    private readonly IBrokerClient _brokerClient;
    private readonly ITradingStrategy _strategy;
    private readonly IRiskGuard _riskGuard;
    private readonly ITradeJournal _tradeJournal;
    private readonly KisOptions _kisOptions;
    private readonly RiskConfig _riskConfig;
    private readonly WorkerOptions _workerOptions;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<TradingHostedService> _logger;

    public TradingHostedService(
        IBrokerClient brokerClient,
        ITradingStrategy strategy,
        IRiskGuard riskGuard,
        ITradeJournal tradeJournal,
        IOptions<KisOptions> kisOptions,
        IOptions<RiskConfig> riskConfig,
        IOptions<WorkerOptions> workerOptions,
        TimeProvider timeProvider,
        ILogger<TradingHostedService> logger)
    {
        _brokerClient = brokerClient ?? throw new ArgumentNullException(nameof(brokerClient));
        _strategy = strategy ?? throw new ArgumentNullException(nameof(strategy));
        _riskGuard = riskGuard ?? throw new ArgumentNullException(nameof(riskGuard));
        _tradeJournal = tradeJournal ?? throw new ArgumentNullException(nameof(tradeJournal));
        _kisOptions = (kisOptions ?? throw new ArgumentNullException(nameof(kisOptions))).Value;
        _riskConfig = (riskConfig ?? throw new ArgumentNullException(nameof(riskConfig))).Value;
        _workerOptions = (workerOptions ?? throw new ArgumentNullException(nameof(workerOptions))).Value;
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation(
            "Stonk TradingHostedService started. Mode={Mode}, DryRun={DryRun}, TradingEnabled={TradingEnabled}, Strategy={Strategy}, WatchSymbols=[{Symbols}], MarketHours={Open}-{Close} (NewEntryCutoff={Cutoff})",
            _kisOptions.IsPaper ? "PAPER (VTS)" : "LIVE",
            _kisOptions.DryRun,
            _riskConfig.TradingEnabled,
            _strategy.Name,
            string.Join(", ", _workerOptions.WatchSymbols),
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

    private async Task RunMarketCycleAsync(CancellationToken cancellationToken)
    {
        if (!_kisOptions.HasAccountCredentials)
        {
            _logger.LogWarning(
                "KIS credentials are not configured (set KIS_APP_KEY, KIS_APP_SECRET, KIS_ACCOUNT_NO). Skipping broker API calls in skeleton loop.");
            return;
        }

        if (_workerOptions.WatchSymbols.Count == 0)
        {
            _logger.LogDebug("No watch symbols configured.");
            return;
        }

        var balance = await _brokerClient.GetAccountBalanceAsync(cancellationToken).ConfigureAwait(false);

        foreach (var symbol in _workerOptions.WatchSymbols)
        {
            if (string.IsNullOrWhiteSpace(symbol))
            {
                continue;
            }

            var quote = await _brokerClient.GetCurrentPriceAsync(symbol, cancellationToken).ConfigureAwait(false);
            var signal = await _strategy.EvaluateAsync(quote, balance, cancellationToken).ConfigureAwait(false);

            if (signal is null)
            {
                continue;
            }

            await _tradeJournal.RecordSignalAsync(signal, cancellationToken).ConfigureAwait(false);

            var orderRequest = new OrderRequest(
                Symbol: signal.Symbol,
                Side: signal.Side,
                Type: signal.OrderType,
                Quantity: signal.Quantity,
                Price: signal.LimitPrice ?? 0m,
                Reason: signal.Reason);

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

    private Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken)
    {
        return Task.Delay(delay, _timeProvider, cancellationToken);
    }
}
