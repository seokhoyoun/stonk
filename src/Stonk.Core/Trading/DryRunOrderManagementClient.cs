using Microsoft.Extensions.Logging;
using Stonk.Core.Interfaces;
using Stonk.Core.Models;

namespace Stonk.Core.Trading;

/// <summary>
/// Stands in front of the broker's order management, like <see cref="DryRunBrokerClient"/>
/// stands in front of order placement. While the gate says DryRun a cancel
/// request never reaches the broker. Status queries only read and pass through.
/// </summary>
public sealed class DryRunOrderManagementClient : IOrderManagementClient
{
    public const string DryRunCode = "DRYRUN";

    private readonly IOrderManagementClient _inner;
    private readonly OrderSubmissionGate _gate;
    private readonly ILogger<DryRunOrderManagementClient> _logger;

    public DryRunOrderManagementClient(IOrderManagementClient inner, OrderSubmissionGate gate, ILogger<DryRunOrderManagementClient> logger)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _gate = gate ?? throw new ArgumentNullException(nameof(gate));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public Task<IReadOnlyList<OrderStatusReport>> GetOpenOrdersAsync(CancellationToken cancellationToken = default) =>
        _inner.GetOpenOrdersAsync(cancellationToken);

    public Task<IReadOnlyList<OrderStatusReport>> GetClosedOrdersAsync(DateOnly marketDate, CancellationToken cancellationToken = default) =>
        _inner.GetClosedOrdersAsync(marketDate, cancellationToken);

    public Task<OrderStatusReport> GetOrderAsync(string orderId, CancellationToken cancellationToken = default) =>
        _inner.GetOrderAsync(orderId, cancellationToken);

    public Task<OrderCancelResult> CancelOrderAsync(string orderId, CancellationToken cancellationToken = default)
    {
        if (!_gate.IsDryRun)
        {
            return _inner.CancelOrderAsync(orderId, cancellationToken);
        }

        _logger.LogWarning("[DRY-RUN] Cancel request not sent to the broker.");
        return Task.FromResult(new OrderCancelResult(false, DryRunCode, "DryRun: the cancel request was not sent to the broker."));
    }
}
