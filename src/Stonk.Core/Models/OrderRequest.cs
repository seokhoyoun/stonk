namespace Stonk.Core.Models;

public sealed record OrderRequest(
    string Symbol,
    OrderSide Side,
    OrderType Type,
    int Quantity,
    decimal Price = 0m,
    string? ClientOrderId = null,
    string? Reason = null)
{
    /// <summary>
    /// 0 for an order that stands alone. 1, 2, ... for the parts of one sell that
    /// was split under the single-order limit (<see cref="Risk.SellSplitter"/>).
    /// </summary>
    public int Part { get; init; }
}
