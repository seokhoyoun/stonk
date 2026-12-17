namespace Stonk.Core.Models;

public sealed record TradeSignal(
    string Symbol,
    OrderSide Side,
    OrderType OrderType,
    int Quantity,
    decimal? LimitPrice,
    string Reason,
    DateTimeOffset GeneratedAt)
{
    /// <summary>
    /// The order a signal asks for. The live loop and the backtest both use this,
    /// so a signal turns into the same order in both.
    /// </summary>
    public OrderRequest ToOrderRequest() => new(
        Symbol: Symbol,
        Side: Side,
        Type: OrderType,
        Quantity: Quantity,
        Price: LimitPrice ?? 0m,
        Reason: Reason);
}
