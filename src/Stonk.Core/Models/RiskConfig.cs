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
    /// New buys are blocked when (RealizedPnL + UnrealizedPnL) &lt;= -MaxDailyLoss.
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

    public MarketSessionConfig MarketSession { get; set; } = new();
}
