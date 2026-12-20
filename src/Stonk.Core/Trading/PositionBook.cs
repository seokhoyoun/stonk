using Stonk.Core.MarketData;
using Stonk.Core.Models;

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

/// <summary>
/// What a factor day (분할·병합·권리락, docs/holding-period.md 5.3) did to one position: quantity ÷ r, average price × r,
/// and the fractions of a share paid out in cash at the day's base price (단주 현금 정산). The cash-in-lieu is treated as a
/// sale of the fraction: it takes its proportional part of the cost and of the buy commission, with no commission or
/// tax of its own.
/// </summary>
/// <param name="CashInLieu">Cash paid for the fractions of a share (0 when none).</param>
/// <param name="CostOut">The fraction's part of the position's cost.</param>
/// <param name="BuyCommissionOut">The fraction's part of the buy commission.</param>
/// <param name="Net"><paramref name="CashInLieu"/> − <paramref name="CostOut"/> − <paramref name="BuyCommissionOut"/>: what the fraction realized.</param>
/// <param name="Applied">The factor days applied, oldest first. Never empty.</param>
public sealed record PositionAdjustment(
    string Symbol,
    int QuantityBefore,
    int QuantityAfter,
    decimal AveragePriceBefore,
    decimal AveragePriceAfter,
    decimal CashInLieu,
    decimal CostOut,
    decimal BuyCommissionOut,
    decimal Net,
    IReadOnlyList<PriceAdjustment> Applied);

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
        : this(positions, null)
    {
    }

    /// <param name="holdings">
    /// When and how each position was bought (<see cref="Holdings"/> of the book saved). A position without an entry
    /// here gets an unknown buy date and <see cref="HoldingStyle.SameDay"/>.
    /// </param>
    public PositionBook(IEnumerable<BookPosition> positions, IEnumerable<HoldingInfo>? holdings)
    {
        ArgumentNullException.ThrowIfNull(positions);
        var known = new Dictionary<string, HoldingInfo>(StringComparer.Ordinal);
        foreach (var holding in holdings ?? [])
        {
            if (holding is not null)
            {
                known[holding.Symbol] = holding;
            }
        }

        foreach (var position in positions)
        {
            if (position.Quantity > 0)
            {
                known.TryGetValue(position.Symbol, out var holding);
                _positions[position.Symbol] = new Entry
                {
                    Quantity = position.Quantity,
                    Cost = position.Cost,
                    BuyCommission = position.BuyCommission,
                    BoughtOn = holding?.BoughtOn,
                    Style = holding?.Style ?? HoldingStyle.SameDay,
                    Recipe = holding?.Recipe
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

    /// <summary>When and how each position with shares was bought, ordered by symbol.</summary>
    public IReadOnlyList<HoldingInfo> Holdings => _positions
        .Where(p => p.Value.Quantity > 0)
        .OrderBy(p => p.Key, StringComparer.Ordinal)
        .Select(p => new HoldingInfo(p.Key, p.Value.BoughtOn, p.Value.Style, p.Value.Recipe))
        .ToList();

    /// <summary>When and how the position in <paramref name="symbol"/> was bought, or <c>null</c> when nothing is held.</summary>
    public HoldingInfo? HoldingOf(string symbol) =>
        _positions.TryGetValue(symbol, out var entry) && entry.Quantity > 0
            ? new HoldingInfo(symbol, entry.BoughtOn, entry.Style, entry.Recipe)
            : null;

    /// <param name="boughtOn">
    /// The trading day the shares filled. It becomes the holding's buy date when nothing was held; buying more of a
    /// held symbol keeps the first buy date and style.
    /// </param>
    /// <param name="style">The holding style of the buy (<see cref="HoldingStyle.SameDay"/> for every rule but a format 3 recipe's).</param>
    /// <param name="recipe">The SHA-256 of the format 3 recipe whose rule bought, or <c>null</c>. Kept with the first buy, like the style.</param>
    public void ApplyBuy(
        string symbol,
        int quantity,
        decimal amount,
        decimal commission,
        DateOnly? boughtOn = null,
        HoldingStyle style = HoldingStyle.SameDay,
        string? recipe = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(symbol);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(quantity);

        if (!_positions.TryGetValue(symbol, out var entry))
        {
            entry = new Entry();
            _positions[symbol] = entry;
        }

        if (entry.Quantity == 0)
        {
            entry.BoughtOn = boughtOn;
            entry.Style = style;
            entry.Recipe = recipe;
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

    /// <summary>
    /// Carries the position in <paramref name="symbol"/> over the factor days after <paramref name="since"/> up to the
    /// morning of <see cref="PriceAdjustmentView.Day"/> (docs/holding-period.md 5.3, 2; 6.5): quantity ÷ r, average price
    /// × r (the cost stays), the fractions of a share paid out at the base price. Call it once per new day, with
    /// <paramref name="since"/> the last day the position was carried to, so no factor day is applied twice.
    /// </summary>
    /// <returns>What changed, or <c>null</c> when nothing is held or no factor day lies in between.</returns>
    public PositionAdjustment? ApplyAdjustment(string symbol, PriceAdjustmentView view, DateOnly since)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(symbol);
        ArgumentNullException.ThrowIfNull(view);
        if (!_positions.TryGetValue(symbol, out var entry) || entry.Quantity == 0 || since >= view.Day)
        {
            return null;
        }

        var averageBefore = entry.Cost / entry.Quantity;
        var carried = view.AdjustHolding(symbol, entry.Quantity, averageBefore, since);
        if (carried.Applied.Count == 0)
        {
            return null;
        }

        var quantityBefore = entry.Quantity;
        var costOut = 0m;
        var buyCommissionOut = 0m;
        if (carried.Quantity == 0)
        {
            costOut = entry.Cost;
            buyCommissionOut = entry.BuyCommission;
        }
        else if (carried.CashInLieu > 0m)
        {
            // The whole shares keep the adjusted average; the rest of the cost went with the fraction.
            costOut = Math.Clamp(entry.Cost - carried.AveragePrice * carried.Quantity, 0m, entry.Cost);
            buyCommissionOut = entry.Cost == 0m ? 0m : entry.BuyCommission * costOut / entry.Cost;
        }

        entry.Quantity = carried.Quantity;
        entry.Cost -= costOut;
        entry.BuyCommission -= buyCommissionOut;
        var averageAfter = entry.Quantity == 0 ? 0m : entry.Cost / entry.Quantity;

        return new PositionAdjustment(
            symbol,
            quantityBefore,
            entry.Quantity,
            averageBefore,
            averageAfter,
            carried.CashInLieu,
            costOut,
            buyCommissionOut,
            carried.CashInLieu - costOut - buyCommissionOut,
            carried.Applied);
    }

    /// <summary><see cref="ApplyAdjustment"/> for every position held, ordered by symbol. Only the ones that changed are returned.</summary>
    public IReadOnlyList<PositionAdjustment> ApplyAdjustments(PriceAdjustmentView view, DateOnly since)
    {
        ArgumentNullException.ThrowIfNull(view);
        var changed = new List<PositionAdjustment>();
        foreach (var symbol in _positions.Where(p => p.Value.Quantity > 0).Select(p => p.Key).Order(StringComparer.Ordinal).ToList())
        {
            if (ApplyAdjustment(symbol, view, since) is { } adjustment)
            {
                changed.Add(adjustment);
            }
        }

        return changed;
    }

    private sealed class Entry
    {
        public int Quantity;

        /// <summary>The trading day the holding was opened, when known.</summary>
        public DateOnly? BoughtOn;

        public HoldingStyle Style;

        /// <summary>The SHA-256 of the format 3 recipe whose rule opened the holding, when known.</summary>
        public string? Recipe;

        /// <summary>Sum of fill amounts of the shares held (no commission).</summary>
        public decimal Cost;

        /// <summary>Buy commission paid for the shares held, not yet charged to a closed trade.</summary>
        public decimal BuyCommission;
    }
}
