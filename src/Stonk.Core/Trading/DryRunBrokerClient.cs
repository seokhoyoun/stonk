using Microsoft.Extensions.Logging;
using Stonk.Core.Interfaces;
using Stonk.Core.Models;

namespace Stonk.Core.Trading;

/// <summary>
/// Stands in front of the real broker client. While the gate says DryRun, an
/// order never reaches the broker client behind it: it is logged as an intent
/// and answered locally. Price and balance queries pass through unchanged.
/// This is what makes DryRun independent of the broker: a new adapter cannot
/// forget to check it.
/// </summary>
public sealed class DryRunBrokerClient : IBrokerClient
{
    public const string DryRunReturnCode = "DRYRUN";

    private readonly IBrokerClient _inner;
    private readonly OrderSubmissionGate _gate;
    private readonly ILogger<DryRunBrokerClient> _logger;
    private readonly TimeProvider _timeProvider;

    public DryRunBrokerClient(
        IBrokerClient inner,
        OrderSubmissionGate gate,
        ILogger<DryRunBrokerClient> logger,
        TimeProvider? timeProvider = null)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _gate = gate ?? throw new ArgumentNullException(nameof(gate));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public Task<StockQuote> GetCurrentPriceAsync(string symbol, CancellationToken cancellationToken = default) =>
        _inner.GetCurrentPriceAsync(symbol, cancellationToken);

    public Task<IReadOnlyList<StockQuote>> GetCurrentPricesAsync(
        IReadOnlyList<string> symbols,
        CancellationToken cancellationToken = default) =>
        _inner.GetCurrentPricesAsync(symbols, cancellationToken);

    public Task<AccountBalance> GetAccountBalanceAsync(CancellationToken cancellationToken = default) =>
        _inner.GetAccountBalanceAsync(cancellationToken);

    public Task<OrderResult> PlaceOrderAsync(OrderRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!_gate.IsDryRun)
        {
            return _inner.PlaceOrderAsync(request, cancellationToken);
        }

        var now = _timeProvider.GetUtcNow();
        var simulatedOrderId = $"DRYRUN-{now:yyyyMMddHHmmssfff}-{Guid.NewGuid().ToString("N")[..6].ToUpperInvariant()}";
        _logger.LogWarning(
            "[DRY-RUN] Order not sent to the broker: Symbol={Symbol}, Side={Side}, Type={Type}, Qty={Quantity}, Price={Price}, ClientOrderId={ClientOrderId}, SimulatedOrderId={OrderId}",
            request.Symbol,
            request.Side,
            request.Type,
            request.Quantity,
            request.Price,
            request.ClientOrderId,
            simulatedOrderId);

        return Task.FromResult(new OrderResult(
            Success: true,
            OrderId: simulatedOrderId,
            Symbol: request.Symbol,
            Side: request.Side,
            Type: request.Type,
            Quantity: request.Quantity,
            Price: request.Price,
            IsDryRun: true,
            ExecutedAt: now,
            Message: "DryRun: the order was not sent to the broker.",
            BrokerReturnCode: DryRunReturnCode));
    }
}
