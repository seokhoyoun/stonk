using Stonk.Core.Models;

namespace Stonk.Core.MarketData;

/// <summary>
/// The previous close a rule receives, before the day's open is known: a value and what it is
/// (docs/holding-period.md 5.5). <see cref="ForOpen"/> applies the ±30% guard once the first bar is in.
/// </summary>
/// <param name="Value">The base price, the last close, or <c>null</c>.</param>
/// <param name="Basis"><see cref="PreviousCloseBasis.BasePrice"/>, <see cref="PreviousCloseBasis.LastClose"/>, <see cref="PreviousCloseBasis.None"/> or <see cref="PreviousCloseBasis.Unchecked"/>.</param>
public sealed record PreviousCloseAnswer(decimal? Value, PreviousCloseBasis Basis)
{
    /// <summary>How far the day's open may be from an unchecked last close before the day is taken for a corporate action day.</summary>
    public const decimal GuardBand = 0.30m;

    /// <summary>No previous close.</summary>
    public static PreviousCloseAnswer Nothing { get; } = new(null, PreviousCloseBasis.None);

    /// <summary>A previous close not looked at (a provider from before H4, or the server with the H4 switch off): no guard.</summary>
    public static PreviousCloseAnswer Unchecked(decimal? lastClose) =>
        lastClose is null ? Nothing : new PreviousCloseAnswer(lastClose, PreviousCloseBasis.Unchecked);

    /// <summary>
    /// The value and basis for a day that opened at <paramref name="open"/>. A last close whose base price is not known
    /// is withheld when the open is more than <see cref="GuardBand"/> away from it (docs/holding-period.md 5.4,
    /// "최소한의 방어선"). Every other answer is returned as it is.
    /// </summary>
    public (decimal? Value, PreviousCloseBasis Basis) ForOpen(decimal open)
    {
        if (Basis == PreviousCloseBasis.LastClose && Value is { } last && last > 0m && Math.Abs(open / last - 1m) > GuardBand)
        {
            return (null, PreviousCloseBasis.Withheld);
        }

        return (Value, Basis);
    }
}

/// <summary>
/// What base prices are known on a trading morning: the factor table (complete up to <see cref="TableThrough"/>) and,
/// on the server, the morning estimates for days after it (docs/holding-period.md 5.4, 5.5). The backtest and the
/// live worker turn a recorded last close into the previous close a rule receives through the same
/// <see cref="Answer"/>, so both give the same value for the same files.
/// </summary>
public sealed class BasePriceBook
{
    /// <summary>
    /// What a search's saved state is tied to (the resume check, docs/rule-search.md): change it whenever the previous
    /// close a rule receives is worked out differently.
    /// </summary>
    public const string Revision = "previous-close=base-price 1";

    private readonly HashSet<(string Symbol, DateOnly Date)> _estimated;

    /// <param name="table">Factor rows: the table's, plus the morning estimates turned into rows on the server.</param>
    /// <param name="tableThrough">The last day the factor table covers (its latest row), or <c>null</c> without a table.</param>
    /// <param name="estimated">Symbols and days with a good morning estimate after <paramref name="tableThrough"/> (factor 1 included).</param>
    public BasePriceBook(PriceAdjustments table, DateOnly? tableThrough, IEnumerable<(string Symbol, DateOnly Date)>? estimated = null)
    {
        Table = table ?? throw new ArgumentNullException(nameof(table));
        TableThrough = tableThrough;
        _estimated = estimated is null ? [] : new HashSet<(string, DateOnly)>(estimated);
    }

    /// <summary>Knows no base price: every previous close is a last close (guarded).</summary>
    public static BasePriceBook Empty { get; } = new(PriceAdjustments.Empty, null);

    /// <summary>The backtest's book: the table alone, complete up to its latest row.</summary>
    public static BasePriceBook FromTable(PriceAdjustments? table) =>
        table is null || table.LastDate is null ? Empty : new BasePriceBook(table, table.LastDate);

    public PriceAdjustments Table { get; }

    public DateOnly? TableThrough { get; }

    /// <summary>
    /// The previous close for <paramref name="today"/> from the symbol's last close on <paramref name="previousDate"/>
    /// (the recorded day just before today). The base price when every trading day after <paramref name="previousDate"/>
    /// up to today is known (in the table, or estimated that morning for the symbol; a Saturday or Sunday in between
    /// needs nothing), the last close otherwise.
    /// </summary>
    public PreviousCloseAnswer Answer(string symbol, DateOnly today, DateOnly? previousDate, decimal? lastClose)
    {
        ArgumentNullException.ThrowIfNull(symbol);
        if (lastClose is not { } close || previousDate is not { } since || since >= today)
        {
            return PreviousCloseAnswer.Nothing;
        }

        if (!Knows(symbol, since, today))
        {
            return new PreviousCloseAnswer(close, PreviousCloseBasis.LastClose);
        }

        var view = Table.AsOf(today);
        var rows = view.Since(symbol, since);
        if (rows.Count == 0)
        {
            return new PreviousCloseAnswer(close, PreviousCloseBasis.BasePrice);
        }

        // One factor day right after the recorded day: the row's own base price, not a product of rounded factors.
        var basePrice = rows.Count == 1 && rows[0].PreviousClose == close
            ? rows[0].BasePrice
            : view.BasePrice(symbol, since, close);
        return new PreviousCloseAnswer(basePrice, PreviousCloseBasis.BasePrice);
    }

    private bool Knows(string symbol, DateOnly since, DateOnly today)
    {
        for (var day = since.AddDays(1); day <= today; day = day.AddDays(1))
        {
            if (day < today && day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
            {
                continue;
            }

            if (TableThrough is { } through && day <= through)
            {
                continue;
            }

            if (!_estimated.Contains((symbol, day)))
            {
                return false;
            }
        }

        return true;
    }
}
