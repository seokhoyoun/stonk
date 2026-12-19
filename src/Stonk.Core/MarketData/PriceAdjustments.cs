using Stonk.Core.Models;

namespace Stonk.Core.MarketData;

/// <summary>
/// The price adjustment table in memory (docs/price-adjustment-format.md). Prices in the price folders are never
/// changed; a reader adjusts them when it reads, through <see cref="AsOf"/>: the view of the morning of one trading
/// day, which knows that day's factor (the exchange publishes the base price before the open) and nothing later.
/// </summary>
public sealed class PriceAdjustments
{
    private readonly Dictionary<string, PriceAdjustment[]> _bySymbol;

    public PriceAdjustments(IEnumerable<PriceAdjustment> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        var all = rows.ToList();
        _bySymbol = all
            .GroupBy(r => r.Symbol, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.OrderBy(r => r.Date).ToArray(), StringComparer.Ordinal);
        foreach (var (symbol, list) in _bySymbol)
        {
            for (var i = 1; i < list.Length; i++)
            {
                if (list[i].Date == list[i - 1].Date)
                {
                    throw new ArgumentException($"{symbol} {list[i].Date:yyyy-MM-dd} appears twice.", nameof(rows));
                }
            }
        }

        Count = all.Count;
        LastDate = all.Count == 0 ? null : all.Max(r => r.Date);
    }

    /// <summary>No adjustments at all: every factor is 1.</summary>
    public static PriceAdjustments Empty { get; } = new([]);

    public static PriceAdjustments Load(string path) => new(PriceAdjustmentFile.Read(path));

    public int Count { get; }

    /// <summary>The latest row's date, or <c>null</c> for an empty table: the table is taken to be complete up to it.</summary>
    public DateOnly? LastDate { get; }

    /// <summary>
    /// The table as known on the morning of <paramref name="day"/>: factors dated on or before
    /// <paramref name="day"/>. Rows dated after it are not reachable through the view.
    /// </summary>
    public PriceAdjustmentView AsOf(DateOnly day) => new(this, day);

    /// <summary>Every row, by symbol then date.</summary>
    public IEnumerable<PriceAdjustment> AllRows() =>
        _bySymbol.OrderBy(p => p.Key, StringComparer.Ordinal).SelectMany(p => p.Value);

    internal ReadOnlySpan<PriceAdjustment> Rows(string symbol) =>
        _bySymbol.TryGetValue(symbol, out var list) ? list : [];
}

/// <summary>
/// Prices adjusted as of the morning of <see cref="Day"/> (docs/holding-period.md 5.3, "읽을 때 적용하는 곳"). A price
/// of an earlier day u becomes <c>price × C(u→t)</c>, with <c>C(u→t) = ∏ r_d</c> over <c>u &lt; d ≤ t</c>. A factor
/// dated after <see cref="Day"/> is never used, and asking about a day after it throws: nothing in the view can
/// see the future.
/// </summary>
public sealed class PriceAdjustmentView
{
    private readonly PriceAdjustments _table;

    internal PriceAdjustmentView(PriceAdjustments table, DateOnly day)
    {
        _table = table;
        Day = day;
    }

    /// <summary>The trading day whose morning this view stands at.</summary>
    public DateOnly Day { get; }

    /// <summary>The factor of <paramref name="day"/> (1 when the base price did not change that day).</summary>
    public decimal Factor(string symbol, DateOnly day)
    {
        NotAfter(day, nameof(day));
        return On(symbol, day)?.Factor ?? 1m;
    }

    /// <summary>The row of <paramref name="day"/>, or <c>null</c> when its factor is 1.</summary>
    public PriceAdjustment? On(string symbol, DateOnly day)
    {
        ArgumentNullException.ThrowIfNull(symbol);
        NotAfter(day, nameof(day));
        foreach (var row in _table.Rows(symbol))
        {
            if (row.Date == day)
            {
                return row;
            }

            if (row.Date > day)
            {
                break;
            }
        }

        return null;
    }

    /// <summary>The rows dated after <paramref name="since"/> and on or before <see cref="Day"/>, oldest first.</summary>
    public IReadOnlyList<PriceAdjustment> Since(string symbol, DateOnly since)
    {
        ArgumentNullException.ThrowIfNull(symbol);
        NotAfter(since, nameof(since));
        var found = new List<PriceAdjustment>();
        foreach (var row in _table.Rows(symbol))
        {
            if (row.Date > Day)
            {
                break;
            }

            if (row.Date > since)
            {
                found.Add(row);
            }
        }

        return found;
    }

    /// <summary><c>C(since→Day) = ∏ r_d</c> for <c>since &lt; d ≤ Day</c>: what a price of <paramref name="since"/> is multiplied by.</summary>
    public decimal Cumulative(string symbol, DateOnly since)
    {
        var product = 1m;
        foreach (var row in Since(symbol, since))
        {
            product *= row.Factor;
        }

        return product;
    }

    /// <summary>A price of <paramref name="priceDay"/> in today's terms. Not rounded to a tick.</summary>
    public decimal Adjust(string symbol, DateOnly priceDay, decimal price) => price * Cumulative(symbol, priceDay);

    /// <summary>
    /// The base price of <see cref="Day"/> from the close of the stock's previous trading day: the previous close in
    /// today's terms. Equals the row's <c>base_price</c> on a factor day, and the previous close on any other.
    /// </summary>
    public decimal BasePrice(string symbol, DateOnly previousDay, decimal previousClose) => Adjust(symbol, previousDay, previousClose);

    /// <summary>
    /// A bar of an earlier day in today's terms: the prices multiplied by <c>C</c>, the volume divided by it
    /// (rounded to whole shares), so price × volume stays about the same. A bar of <see cref="Day"/> itself is
    /// returned as it is.
    /// </summary>
    public MinuteBar Adjust(MinuteBar bar)
    {
        ArgumentNullException.ThrowIfNull(bar);
        var c = Cumulative(bar.Symbol, bar.Date);
        return c == 1m
            ? bar
            : bar with
            {
                Open = bar.Open * c,
                High = bar.High * c,
                Low = bar.Low * c,
                Close = bar.Close * c,
                Volume = (long)Math.Round(bar.Volume / c, MidpointRounding.AwayFromZero)
            };
    }

    /// <summary>
    /// Cash-dividend rows of <paramref name="symbol"/> dated after <paramref name="since"/> up to <see cref="Day"/>
    /// that are already known on the morning of <see cref="Day"/> (<see cref="PriceAdjustment.IsDividendKnownAsOf"/>),
    /// oldest first. Dividends disclosed after their ex-date are excluded until the morning after disclosure.
    /// </summary>
    public IReadOnlyList<PriceAdjustment> DividendsKnownSince(string symbol, DateOnly since)
    {
        ArgumentNullException.ThrowIfNull(symbol);
        NotAfter(since, nameof(since));
        var found = new List<PriceAdjustment>();
        foreach (var row in _table.Rows(symbol))
        {
            if (row.Date > Day)
            {
                break;
            }

            if (row.Date > since && row.IsDividendKnownAsOf(Day))
            {
                found.Add(row);
            }
        }

        return found;
    }

    /// <summary>
    /// All cash-dividend rows of <paramref name="symbol"/> with ex-dividend date after <paramref name="since"/> up to
    /// <see cref="Day"/>, oldest first, including late-disclosed dividends so an account can record ex-date share
    /// eligibility without recognizing the amount before <see cref="PriceAdjustment.RecognizedOn"/>.
    /// </summary>
    internal IReadOnlyList<PriceAdjustment> DividendsExSince(string symbol, DateOnly since)
    {
        ArgumentNullException.ThrowIfNull(symbol);
        NotAfter(since, nameof(since));
        var found = new List<PriceAdjustment>();
        foreach (var row in _table.Rows(symbol))
        {
            if (row.Date > Day)
            {
                break;
            }

            if (row.Date > since && row.HasCashDividend)
            {
                found.Add(row);
            }
        }

        return found;
    }

    /// <summary>
    /// <c>D(since→Day) = ∏ d_t</c> for <c>since &lt; t ≤ Day</c> over cash dividends known on the morning of
    /// <see cref="Day"/> (docs/holding-period.md 5.6). Never applied to <see cref="BasePrice"/>.
    /// </summary>
    public decimal CumulativeDividend(string symbol, DateOnly since)
    {
        var product = 1m;
        foreach (var row in DividendsKnownSince(symbol, since))
        {
            product *= row.EffectiveDividendFactor;
        }

        return product;
    }

    /// <summary>
    /// Combined price-factor and known cash-dividend adjustment <c>C(since→Day) × D(since→Day)</c> for daily bars
    /// and multi-day exits (docs/holding-period.md 5.6). Never applied to <see cref="BasePrice"/> (previous close / gap blocks).
    /// </summary>
    public decimal CumulativeWithDividends(string symbol, DateOnly since) =>
        Cumulative(symbol, since) * CumulativeDividend(symbol, since);

    /// <summary>A price of <paramref name="priceDay"/> in today's total-return terms (price factors and known cash dividends).</summary>
    public decimal AdjustWithDividends(string symbol, DateOnly priceDay, decimal price) =>
        price * CumulativeWithDividends(symbol, priceDay);

    /// <summary>
    /// Adjusts an already price-factor-adjusted average purchase price by known cash-dividend factors since
    /// <paramref name="boughtOn"/>, so multi-day stop-loss and take-profit checks do not treat ex-dividend drops as losses.
    /// </summary>
    public decimal AdjustAveragePriceWithDividends(string symbol, DateOnly boughtOn, decimal currentAveragePrice) =>
        currentAveragePrice * CumulativeDividend(symbol, boughtOn);

    /// <summary>
    /// A holding bought (or last adjusted) on <paramref name="since"/>, carried to the morning of <see cref="Day"/>
    /// (docs/holding-period.md 5.3, 2): for each price-factor day (<c>Factor != 1</c>) in between, quantity ← quantity ÷ r
    /// (using <c>previous_close / base_price</c>), average price ← average price × r, so the cost stays the same. Fractions of
    /// a share are paid out in cash at that day's base price (단주 현금 정산). Cash-dividend-only rows (<c>Factor == 1</c>)
    /// do not change share count or cost basis. The share count comes from prices, which the exchange rounds to the won;
    /// the broker's balance is the final word (H5).
    /// </summary>
    public HoldingAdjustment AdjustHolding(string symbol, int quantity, decimal averagePrice, DateOnly since)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(quantity);
        ArgumentOutOfRangeException.ThrowIfNegative(averagePrice);
        var rows = Since(symbol, since).Where(r => r.HasPriceFactor).ToList();
        var shares = quantity;
        var average = averagePrice;
        var cash = 0m;
        foreach (var row in rows)
        {
            var exact = shares * row.SharesPerShare;
            var whole = (int)Math.Floor(exact);
            cash += (exact - whole) * row.BasePrice;
            average = average * row.BasePrice / row.PreviousClose;
            shares = whole;
        }

        return new HoldingAdjustment(shares, average, cash, rows);
    }

    private void NotAfter(DateOnly day, string name)
    {
        if (day > Day)
        {
            throw new ArgumentOutOfRangeException(
                name,
                $"{day:yyyy-MM-dd} is after {Day:yyyy-MM-dd}: the view of that morning cannot know it.");
        }
    }
}

/// <summary>A holding carried over the factor days between two mornings.</summary>
/// <param name="Quantity">Whole shares held now.</param>
/// <param name="AveragePrice">The average purchase price in today's terms.</param>
/// <param name="CashInLieu">Cash paid for the fractions of a share, at each day's base price (0 when none).</param>
/// <param name="Applied">The factor days applied, oldest first (empty when nothing changed).</param>
public sealed record HoldingAdjustment(int Quantity, decimal AveragePrice, decimal CashInLieu, IReadOnlyList<PriceAdjustment> Applied);
