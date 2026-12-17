using System.Globalization;
using Stonk.Core.Models;

namespace Stonk.Core.Risk;

/// <summary>
/// Splits a sell into orders that each stay under the single-order limit
/// (<see cref="RiskConfig.MaxSingleOrderAmount"/>). The limit stops large buys;
/// a sell of what is held is never refused because of it, it is sold in parts.
/// The live worker (OrderExecutor) and the backtest use this same code.
/// </summary>
public static class SellSplitter
{
    /// <summary>
    /// The most shares at <paramref name="price"/> that one order may hold under
    /// <paramref name="cap"/>; at least 1 (a single share above the limit is still
    /// sold). No limit (cap 0) or no price: <see cref="int.MaxValue"/>.
    /// </summary>
    public static int MaxQuantityUnderCap(decimal price, decimal cap) =>
        cap > 0m && price > 0m
            ? (int)Math.Max(1m, Math.Min(int.MaxValue, Math.Floor(cap / price)))
            : int.MaxValue;

    /// <summary>
    /// The orders to send for <paramref name="request"/>. A buy, or a sell under the
    /// limit, comes back as it is. A larger sell comes back as parts 1..n with the
    /// identifiers <c>{id}-1</c>..<c>{id}-n</c>, so that the same decision always
    /// gives the same parts (an identifier on record is never sent again).
    /// </summary>
    /// <param name="referencePrice">The price a market order is valued at (RiskGuard's price).</param>
    public static IReadOnlyList<OrderRequest> Split(OrderRequest request, decimal referencePrice, decimal cap)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Side != OrderSide.Sell || request.Quantity <= 0)
        {
            return [request];
        }

        var price = request.Type == OrderType.Limit ? request.Price : referencePrice;
        var most = MaxQuantityUnderCap(price, cap);
        if (request.Quantity <= most)
        {
            return [request];
        }

        var parts = new List<OrderRequest>();
        var left = request.Quantity;
        while (left > 0)
        {
            var quantity = Math.Min(left, most);
            var part = parts.Count + 1;
            parts.Add(request with
            {
                Quantity = quantity,
                ClientOrderId = request.ClientOrderId is null
                    ? null
                    : string.Create(CultureInfo.InvariantCulture, $"{request.ClientOrderId}-{part}"),
                Part = part
            });
            left -= quantity;
        }

        return parts;
    }
}
