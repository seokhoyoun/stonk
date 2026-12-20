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

    /// <summary>
    /// For a buy, the holding style of the holding it opens (docs/holding-period.md 6.1); <see cref="HoldingStyle.SameDay"/>
    /// for every other order. The order records and the virtual account keep it with the holding. It is never sent to a
    /// broker. RiskGuard reads it for the limits of a multi-day buy (docs/holding-period.md 6.3, H9).
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public HoldingStyle Holding { get; init; }

    /// <summary>For a buy of a format 3 recipe's rule, that recipe's SHA-256 (<see cref="TradeSignal.Recipe"/>); otherwise <c>null</c>.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Recipe { get; init; }

    /// <summary>
    /// For a multi-day buy of a format 3 recipe that sets <c>positionWeightPercent</c>: the limit of one symbol's weight
    /// RiskGuard uses instead of <c>Risk:MaxPositionWeightPercent</c> (docs/holding-period.md 4.5, decision 18); otherwise
    /// <c>null</c>. Never sent to a broker.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public decimal? PositionWeightPercent { get; init; }
}
