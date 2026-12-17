namespace Stonk.Backtest;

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
