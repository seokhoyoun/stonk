using Stonk.Core.Models;

namespace Stonk.Core.Interfaces;

/// <summary>
/// What the program needs from a broker after an order was accepted: how much of
/// it filled, and cancelling what is still open. "Accepted" is not "filled";
/// this is how the program finds out.
/// </summary>
public interface IOrderManagementClient
{
    /// <summary>Every order of the account that is still open (waiting or partly filled).</summary>
    Task<IReadOnlyList<OrderStatusReport>> GetOpenOrdersAsync(CancellationToken cancellationToken = default);

    /// <summary>The orders created on <paramref name="marketDate"/> that are no longer open.</summary>
    Task<IReadOnlyList<OrderStatusReport>> GetClosedOrdersAsync(DateOnly marketDate, CancellationToken cancellationToken = default);

    /// <summary>One order, whatever its state.</summary>
    Task<OrderStatusReport> GetOrderAsync(string orderId, CancellationToken cancellationToken = default);

    /// <summary>Asks the broker to cancel what is left of an order.</summary>
    Task<OrderCancelResult> CancelOrderAsync(string orderId, CancellationToken cancellationToken = default);
}
