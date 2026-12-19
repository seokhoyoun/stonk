namespace Stonk.Core.Trading.Simulation;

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

    /// <summary>Only from the next trading day.</summary>
    NextTradingDay = 1
}

/// <summary>Explicit trading costs. Rates are fractions: 0.002 is 0.20%.</summary>
public sealed record CostSettings
{
    /// <summary>Broker commission on the traded amount, charged on buys and on sells.</summary>
    public decimal CommissionRate { get; init; } = 0.0005m;

    /// <summary>Tax on the amount of a sale (securities transaction tax and its surtax together).</summary>
    public decimal SellTaxRate { get; init; } = 0.0020m;

    /// <summary>Withholding tax rate on cash dividends (15.4%: 14% dividend income tax + 1.4% local income tax, docs/holding-period.md 5.6).</summary>
    public decimal DividendTaxRate { get; init; } = 0.154m;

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

/// <summary>Commission and sell tax in whole won.</summary>
public sealed class CostModel
{
    private readonly CostSettings _settings;

    public CostModel(CostSettings settings)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
    }

    /// <summary>Commission on a buy or a sell of <paramref name="amount"/> won.</summary>
    public decimal Commission(decimal amount) => Round(amount * _settings.CommissionRate);

    /// <summary>Tax on a sale of <paramref name="amount"/> won. Buys are not taxed.</summary>
    public decimal SellTax(decimal amount) => Round(amount * _settings.SellTaxRate);

    /// <summary>Withholding tax on a gross cash dividend of <paramref name="grossAmount"/> won (default 15.4%).</summary>
    public decimal DividendTax(decimal grossAmount) => grossAmount <= 0m ? 0m : Round(grossAmount * _settings.DividendTaxRate);

    /// <summary>The most whole shares that <paramref name="cash"/> pays for at <paramref name="price"/>, commission included.</summary>
    public int MaxAffordableQuantity(decimal cash, decimal price)
    {
        if (cash <= 0m || price <= 0m)
        {
            return 0;
        }

        var quantity = (int)Math.Min(int.MaxValue, Math.Floor(cash / price));
        while (quantity > 0 && BuyCost(price, quantity) > cash)
        {
            quantity--;
        }

        return quantity;
    }

    /// <summary>Cash that leaves the account for a buy: amount plus commission.</summary>
    public decimal BuyCost(decimal price, int quantity)
    {
        var amount = price * quantity;
        return amount + Commission(amount);
    }

    private decimal Round(decimal value) => _settings.Rounding == CostRounding.Floor
        ? Math.Floor(value)
        : Math.Ceiling(value);
}
