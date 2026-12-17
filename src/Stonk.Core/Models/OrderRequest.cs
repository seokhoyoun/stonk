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

    /// <summary>
    /// True for an order that sells a virtual position (DryRun's virtual fills). The
    /// order road refuses it outright unless DryRun is on: a virtual position is
    /// never sold with a real order.
    /// </summary>
    public bool VirtualOnly { get; init; }
}
