using Stonk.Core.Models;

namespace Stonk.Backtest;

/// <summary>How a fee or tax that is not a whole won is rounded.</summary>
public enum CostRounding
{
    /// <summary>Up to the next whole won (the costlier assumption; the default).</summary>
    Ceiling = 0,

    /// <summary>Down to a whole won.</summary>
    Floor = 1
}

/// <summary>When money from a sale can pay for a new buy.</summary>
public enum SaleProceedsUse
{
    /// <summary>Right after the sale fills, on the same day (the default).</summary>
    SameDay = 0,

    /// <summary>Only from the next trading day in the data.</summary>
    NextTradingDay = 1
}

/// <summary>Explicit trading costs. Rates are fractions: 0.002 is 0.20%.</summary>
public sealed record CostSettings
{
    /// <summary>Broker commission on the traded amount, charged on buys and on sells.</summary>
    public decimal CommissionRate { get; init; } = 0.0005m;

    /// <summary>Tax on the amount of a sale (securities transaction tax and its surtax together).</summary>
    public decimal SellTaxRate { get; init; } = 0.0020m;

    public CostRounding Rounding { get; init; } = CostRounding.Ceiling;
}

/// <summary>How far from the next bar's open a market order fills, in KRX ticks, always against the order.</summary>
public sealed record FillSettings
{
    /// <summary>Ticks given up for crossing the bid-ask spread.</summary>
    public int SpreadTicks { get; init; } = 1;

    /// <summary>Further ticks given up for slippage.</summary>
    public int SlippageTicks { get; init; }

    public int AdverseTicks => SpreadTicks + SlippageTicks;
}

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
