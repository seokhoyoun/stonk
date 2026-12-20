namespace Stonk.Core.Models;

public sealed class RiskConfig
{
    public const string SectionName = "Risk";

    /// <summary>Global kill switch. When false, all order submissions are blocked.</summary>
    public bool TradingEnabled { get; set; } = true;

    /// <summary>Maximum allowed notional amount (KRW) for a single order.</summary>
    public decimal MaxSingleOrderAmount { get; set; } = 1_000_000m;

    /// <summary>
    /// Maximum tolerated daily loss (positive KRW threshold).
    /// New buys are blocked when today's profit and loss &lt;= -MaxDailyLoss: today's realized profit and loss plus the
    /// holdings' value against their value at the day's start (docs/holding-period.md 6.3, H9). A multi-day holding
    /// carried into the day counts from yesterday's close; everything else from its purchase price, so with same-day
    /// holdings only this is RealizedPnL + UnrealizedPnL, as it always was.
    /// Sells are never blocked by it: past the limit a position must still be closable.
    /// </summary>
    public decimal MaxDailyLoss { get; set; } = 100_000m;

    /// <summary>
    /// Most orders (buys and sells together) in one trading day. Once reached, new
    /// buys are blocked; sells still count but are never blocked. 0 means no limit.
    /// </summary>
    public int MaxOrdersPerDay { get; set; } = 100;

    /// <summary>
    /// Most orders (buys and sells together) in any 60 seconds. Once reached, new
    /// buys are blocked; sells still count but are never blocked. 0 means no limit.
    /// </summary>
    public int MaxOrdersPerMinute { get; set; } = 10;

    /// <summary>Minimum cooldown between orders with the same symbol and side.</summary>
    public TimeSpan DuplicateOrderCooldown { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Most symbols held at once, by every rule, same-day holdings included (docs/holding-period.md 6.3). A multi-day buy
    /// of a symbol not held yet is refused when it would make more than this. Same-day buys and sells are never refused by
    /// it. 0 means no limit.
    /// </summary>
    public int MaxHeldPositions { get; set; } = 30;

    /// <summary>
    /// Largest share of the account's evaluation amount (평가금액) one symbol may take after a multi-day buy, in percent
    /// (docs/holding-period.md 6.3). Same-day buys and sells are never refused by it. 0 means no limit. A format 3 recipe
    /// whose holding gives <c>positionWeightPercent</c> sets its own limit for its buys instead (decision 18).
    /// </summary>
    public decimal MaxPositionWeightPercent { get; set; } = 10m;

    /// <summary>
    /// Largest share of the account's evaluation amount the multi-day holdings together may take after a multi-day buy,
    /// in percent (docs/holding-period.md 6.3). 100 while DryRun runs; the owner decides whether to lower it before real
    /// orders. Same-day buys and sells are never refused by it. 0 means no limit.
    /// </summary>
    public decimal MaxOvernightExposurePercent { get; set; } = 100m;

    /// <summary>
    /// Trading days after which the server sells a multi-day holding no rule will sell (docs/holding-period.md 6.2, 6 and
    /// 7): its rule cannot be found, or its rule retired and has no exit at all. Counted from the first day the holding
    /// was seen that way. 0 means never (sell it with <c>positions close-all</c>).
    /// </summary>
    public int OrphanHoldingMaxDays { get; set; } = 20;

    public MarketSessionConfig MarketSession { get; set; } = new();
}
