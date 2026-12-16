namespace Stonk.Core.Models;

public sealed record TradeSignal(
    string Symbol,
    OrderSide Side,
    OrderType OrderType,
    int Quantity,
    decimal? LimitPrice,
    string Reason,
    DateTimeOffset GeneratedAt);
