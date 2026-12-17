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
    ///
    /// The order carries an identifier made from the signal's minute, symbol and
    /// side. A rule is asked once per bar per symbol, so the same signal always
    /// gives the same identifier: if the program is restarted and decides the
    /// same bar again, a broker that deduplicates on the identifier does not
    /// create a second order.
    /// </summary>
    public OrderRequest ToOrderRequest() => new(
        Symbol: Symbol,
        Side: Side,
        Type: OrderType,
        Quantity: Quantity,
        Price: LimitPrice ?? 0m,
        ClientOrderId: BuildClientOrderId(),
        Reason: Reason);

    // At most 36 characters of letters, digits, '-' and '_' (the strictest broker rule we know).
    private string BuildClientOrderId() => string.Create(
        System.Globalization.CultureInfo.InvariantCulture,
        $"stonk-{GeneratedAt.UtcDateTime:yyyyMMddHHmm}-{Symbol}-{(Side == OrderSide.Buy ? 'B' : 'S')}");
}
