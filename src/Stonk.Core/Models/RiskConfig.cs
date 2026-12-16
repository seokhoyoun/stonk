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
    /// Orders are blocked when (RealizedPnL + UnrealizedPnL) &lt;= -MaxDailyLoss.
    /// </summary>
    public decimal MaxDailyLoss { get; set; } = 100_000m;

    /// <summary>Minimum cooldown between orders with the same symbol and side.</summary>
    public TimeSpan DuplicateOrderCooldown { get; set; } = TimeSpan.FromSeconds(10);

    public MarketSessionConfig MarketSession { get; set; } = new();
}
