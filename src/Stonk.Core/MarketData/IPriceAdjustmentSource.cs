namespace Stonk.Core.MarketData;

/// <summary>
/// The price adjustment table the server knows right now (docs/holding-period.md 5.4). The order records and the
/// virtual account ask it once per new trading day to carry their positions over factor days (H5). How the table gets
/// to the server (the research PC's table, the morning estimate) is not this interface's business (H3); without a
/// source every factor is 1 and nothing is adjusted, as before H5.
/// </summary>
public interface IPriceAdjustmentSource
{
    /// <summary>The table as it stands now. Never <c>null</c>; <see cref="PriceAdjustments.Empty"/> when nothing is known.</summary>
    PriceAdjustments Current { get; }
}

/// <summary>A fixed table: tests, the backtest, or a server that has none (<see cref="None"/>).</summary>
public sealed class FixedPriceAdjustmentSource(PriceAdjustments table) : IPriceAdjustmentSource
{
    /// <summary>No factor at all.</summary>
    public static FixedPriceAdjustmentSource None { get; } = new(PriceAdjustments.Empty);

    public PriceAdjustments Current { get; } = table ?? throw new ArgumentNullException(nameof(table));
}
