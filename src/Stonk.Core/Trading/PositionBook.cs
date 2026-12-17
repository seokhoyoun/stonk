namespace Stonk.Core.Trading;

/// <summary>What selling part of a position realized.</summary>
/// <param name="AverageBuyPrice">Average price the sold shares were bought at.</param>
/// <param name="CostOut">The sold shares' part of the position's cost (no commission).</param>
/// <param name="BuyCommissionOut">The sold shares' part of the buy commission paid for the position.</param>
/// <param name="Gross">Sale amount minus <paramref name="CostOut"/>.</param>
/// <param name="Net">Gross minus the buy commission share, the sell commission and the tax.</param>
public sealed record PositionSale(
    int Quantity,
    decimal AverageBuyPrice,
    decimal CostOut,
    decimal BuyCommissionOut,
    decimal Gross,
    decimal Net);

/// <summary>One position as kept in a <see cref="PositionBook"/>.</summary>
public sealed record BookPosition(string Symbol, int Quantity, decimal Cost, decimal BuyCommission)
{
    public decimal AveragePrice => Quantity == 0 ? 0m : Cost / Quantity;
}

/// <summary>
/// Positions at moving-average cost, and the profit or loss a sale realizes.
/// The backtest's account and the live order records both use this one class,
/// so "realized profit and loss" means the same thing in both:
///
///   - a buy adds its amount to the position's cost and its commission to the
///     position's unpaid buy commission;
///   - a sale takes the sold shares' proportional part of both, and realizes
///     sale amount - cost part - buy commission part - sell commission - tax.
/// </summary>
public sealed class PositionBook
{
    private readonly Dictionary<string, Entry> _positions = new(StringComparer.Ordinal);

    public PositionBook()
    {
    }

    public PositionBook(IEnumerable<BookPosition> positions)
    {
        ArgumentNullException.ThrowIfNull(positions);
        foreach (var position in positions)
        {
            if (position.Quantity > 0)
            {
                _positions[position.Symbol] = new Entry
                {
                    Quantity = position.Quantity,
                    Cost = position.Cost,
                    BuyCommission = position.BuyCommission
                };
            }
        }
    }

    public int QuantityOf(string symbol) => _positions.TryGetValue(symbol, out var entry) ? entry.Quantity : 0;

    public decimal AveragePriceOf(string symbol) =>
        _positions.TryGetValue(symbol, out var entry) && entry.Quantity > 0 ? entry.Cost / entry.Quantity : 0m;

    /// <summary>Positions with shares, ordered by symbol.</summary>
    public IReadOnlyList<BookPosition> Positions => _positions
        .Where(p => p.Value.Quantity > 0)
        .OrderBy(p => p.Key, StringComparer.Ordinal)
        .Select(p => new BookPosition(p.Key, p.Value.Quantity, p.Value.Cost, p.Value.BuyCommission))
        .ToList();

    public void ApplyBuy(string symbol, int quantity, decimal amount, decimal commission)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(symbol);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(quantity);

        if (!_positions.TryGetValue(symbol, out var entry))
        {
            entry = new Entry();
            _positions[symbol] = entry;
        }

        entry.Quantity += quantity;
        entry.Cost += amount;
        entry.BuyCommission += commission;
    }

    /// <summary>
    /// Takes <paramref name="quantity"/> shares out of the position. The quantity
    /// must not exceed what is held.
    /// </summary>
    public PositionSale ApplySell(string symbol, int quantity, decimal amount, decimal sellCommission, decimal tax)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(symbol);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(quantity);
        if (!_positions.TryGetValue(symbol, out var entry) || quantity > entry.Quantity)
        {
            throw new InvalidOperationException(
                $"Cannot take {quantity} shares of {symbol} out of a position of {QuantityOf(symbol)}.");
        }

        // The sold shares take their share of the cost and of the buy commission.
        var sellsAll = quantity == entry.Quantity;
        var costOut = sellsAll ? entry.Cost : entry.Cost * quantity / entry.Quantity;
        var buyCommissionOut = sellsAll ? entry.BuyCommission : entry.BuyCommission * quantity / entry.Quantity;
        var averageBuyPrice = entry.Cost / entry.Quantity;

        entry.Quantity -= quantity;
        entry.Cost -= costOut;
        entry.BuyCommission -= buyCommissionOut;

        var gross = amount - costOut;
        return new PositionSale(quantity, averageBuyPrice, costOut, buyCommissionOut, gross, gross - buyCommissionOut - sellCommission - tax);
    }

    private sealed class Entry
    {
        public int Quantity;

        /// <summary>Sum of fill amounts of the shares held (no commission).</summary>
        public decimal Cost;

        /// <summary>Buy commission paid for the shares held, not yet charged to a closed trade.</summary>
        public decimal BuyCommission;
    }
}
