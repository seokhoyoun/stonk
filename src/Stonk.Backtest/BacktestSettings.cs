using Stonk.Core.Models;

namespace Stonk.Backtest;

public sealed record BacktestSettings
{
    /// <summary>Cash at the start. Cash account only: it is never allowed to go below zero.</summary>
    public required decimal InitialCash { get; init; }

    public CostSettings Costs { get; init; } = new();

    public FillSettings Fills { get; init; } = new();

    /// <summary>
    /// Market time from which the engine stops calling the rule and sells everything
    /// held, or <c>null</c> to carry positions overnight.
    /// </summary>
    public TimeOnly? FlattenAt { get; init; } = new TimeOnly(15, 15);

    public SaleProceedsUse ProceedsUse { get; init; } = SaleProceedsUse.SameDay;

    /// <summary>The daily net return the result is measured against (0.01 is 1%).</summary>
    public decimal TargetDailyReturn { get; init; } = 0.01m;

    /// <summary>The same limits the live worker's RiskGuard uses.</summary>
    public RiskConfig Risk { get; init; } = new();

    /// <summary>
    /// Ticks a holding's last price is moved down to value it at its liquidation value (docs/holding-period.md 8.2), or
    /// <c>null</c> for <see cref="FillSettings.AdverseTicks"/>. The fast daily engine fills one tick worse but values the
    /// same way as the minute engine.
    /// </summary>
    public int? ValuationTicks { get; init; }

    /// <summary>The ticks the liquidation value uses.</summary>
    public int EffectiveValuationTicks => ValuationTicks ?? Fills.AdverseTicks;

    /// <summary>First trading date to run (inclusive), or <c>null</c> for the first date in the data.</summary>
    public DateOnly? From { get; init; }

    /// <summary>Last trading date to run (inclusive), or <c>null</c> for the last date in the data.</summary>
    public DateOnly? To { get; init; }

    public void Validate()
    {
        if (InitialCash <= 0m)
        {
            throw new ArgumentException("Initial cash must be greater than zero.");
        }

        if (Costs.CommissionRate < 0m || Costs.CommissionRate >= 1m)
        {
            throw new ArgumentException("Commission rate must be a fraction in [0, 1).");
        }

        if (Costs.SellTaxRate < 0m || Costs.SellTaxRate >= 1m)
        {
            throw new ArgumentException("Sell tax rate must be a fraction in [0, 1).");
        }

        if (Fills.SpreadTicks < 0 || Fills.SlippageTicks < 0)
        {
            throw new ArgumentException("Spread and slippage ticks must not be negative.");
        }

        if (From is not null && To is not null && From > To)
        {
            throw new ArgumentException("The start date is after the end date.");
        }

        var session = Risk.MarketSession;
        if (FlattenAt is not null && (FlattenAt <= session.MarketOpenTime || FlattenAt > session.MarketCloseTime))
        {
            throw new ArgumentException("The flatten time must be after the market open and not after the market close.");
        }
    }
}
