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
    /// For a buy, the holding style of the holding it opens (docs/holding-period.md 4.1): a block combination of
    /// recipe format 3 says it. <see cref="HoldingStyle.SameDay"/> for every other rule. Not part of the order.
    /// </summary>
    public HoldingStyle Holding { get; init; }

    /// <summary>
    /// For a buy of a format 3 recipe's rule, the SHA-256 of that recipe file (docs/holding-period.md 6.1, 6.2): the
    /// holding it opens remembers which rule bought it. <c>null</c> for every other buy. Not sent to a broker.
    /// </summary>
    public string? Recipe { get; init; }

    /// <summary>
    /// For a buy of a format 3 recipe whose holding gives <c>positionWeightPercent</c>: that limit of one symbol's weight,
    /// which RiskGuard uses instead of <c>Risk:MaxPositionWeightPercent</c> (docs/holding-period.md 4.5, decision 18).
    /// <c>null</c> for every other signal: the server's setting applies.
    /// </summary>
    public decimal? PositionWeightPercent { get; init; }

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
        Reason: Reason)
    {
        // What the holding a buy opens is kept with (docs/holding-period.md 6.1); a sell opens nothing.
        Holding = Side == OrderSide.Buy ? Holding : HoldingStyle.SameDay,
        Recipe = Side == OrderSide.Buy ? Recipe : null,
        PositionWeightPercent = Side == OrderSide.Buy ? PositionWeightPercent : null
    };

    // At most 36 characters of letters, digits, '-' and '_' (the strictest broker rule we know).
    private string BuildClientOrderId() => string.Create(
        System.Globalization.CultureInfo.InvariantCulture,
        $"stonk-{GeneratedAt.UtcDateTime:yyyyMMddHHmm}-{Symbol}-{(Side == OrderSide.Buy ? 'B' : 'S')}");
}
