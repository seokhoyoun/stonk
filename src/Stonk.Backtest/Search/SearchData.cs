using Stonk.Backtest.Data;
using Stonk.Core.MarketData;

namespace Stonk.Backtest.Search;

/// <summary>
/// Bars read once into memory, so the many backtests of a search do not read the
/// files again. The contents are never changed after loading, so any number of
/// engine runs may read them at the same time.
/// </summary>
public sealed class PreloadedMinuteBarSource : IMinuteBarSource
{
    private readonly IReadOnlyList<DateOnly> _dates;
    private readonly Dictionary<DateOnly, IReadOnlyList<string>> _symbols;
    private readonly Dictionary<(DateOnly Date, string Symbol), MinuteBarFileContent> _content;

    private PreloadedMinuteBarSource(
        IReadOnlyList<DateOnly> dates,
        Dictionary<DateOnly, IReadOnlyList<string>> symbols,
        Dictionary<(DateOnly, string), MinuteBarFileContent> content)
    {
        _dates = dates;
        _symbols = symbols;
        _content = content;
    }

    /// <summary>Number of symbol-day files held.</summary>
    public int FileCount => _content.Count;

    /// <summary>Number of bars held.</summary>
    public long BarCount => _content.Values.Sum(c => (long)c.Bars.Count);

    /// <summary>
    /// Reads every file of <paramref name="source"/> from <paramref name="from"/> to
    /// <paramref name="to"/>, and the trading day before <paramref name="from"/>
    /// (the engine looks up the previous close).
    /// </summary>
    public static PreloadedMinuteBarSource Load(IMinuteBarSource source, DateOnly? from, DateOnly? to)
    {
        ArgumentNullException.ThrowIfNull(source);
        var all = source.ListDates();
        var first = 0;
        while (first < all.Count && from is not null && all[first] < from)
        {
            first++;
        }

        first = Math.Max(0, first - 1);
        var dates = new List<DateOnly>();
        var symbols = new Dictionary<DateOnly, IReadOnlyList<string>>();
        var content = new Dictionary<(DateOnly, string), MinuteBarFileContent>();
        for (var i = first; i < all.Count && (to is null || all[i] <= to); i++)
        {
            var date = all[i];
            var daySymbols = source.ListSymbols(date);
            var present = new List<string>();
            foreach (var symbol in daySymbols)
            {
                if (source.TryRead(date, symbol) is { } file)
                {
                    content[(date, symbol)] = file;
                    present.Add(symbol);
                }
            }

            dates.Add(date);
            symbols[date] = present.AsReadOnly();
        }

        return new PreloadedMinuteBarSource(dates.AsReadOnly(), symbols, content);
    }

    public IReadOnlyList<DateOnly> ListDates() => _dates;

    public IReadOnlyList<string> ListSymbols(DateOnly date) => _symbols.TryGetValue(date, out var list) ? list : [];

    public MinuteBarFileContent? TryRead(DateOnly date, string symbol) =>
        _content.TryGetValue((date, symbol), out var file) ? file : null;
}

/// <summary>
/// A view of a bar source that ends at <see cref="LastDate"/>: later days do not
/// exist for whoever reads through it. The search reads its search part only
/// through such a view, so the days it is later checked on cannot leak into it.
/// </summary>
public sealed class DateLimitedMinuteBarSource : IMinuteBarSource
{
    private readonly IMinuteBarSource _inner;
    private readonly IReadOnlyList<DateOnly> _dates;

    public DateLimitedMinuteBarSource(IMinuteBarSource inner, DateOnly lastDate)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        LastDate = lastDate;
        _dates = inner.ListDates().Where(d => d <= lastDate).ToList().AsReadOnly();
    }

    public DateOnly LastDate { get; }

    public IReadOnlyList<DateOnly> ListDates() => _dates;

    public IReadOnlyList<string> ListSymbols(DateOnly date) => date <= LastDate ? _inner.ListSymbols(date) : [];

    public MinuteBarFileContent? TryRead(DateOnly date, string symbol) => date <= LastDate ? _inner.TryRead(date, symbol) : null;
}

/// <summary>
/// Each day's watchlist, worked out once from another watchlist source (for example
/// the per-day lists <c>import-days</c> leaves), so the search does not read the
/// day records again for every backtest.
/// </summary>
public sealed class FrozenWatchlist : IWatchlistSource
{
    private readonly Dictionary<DateOnly, WatchlistSelection> _days;
    private readonly string _description;

    private FrozenWatchlist(Dictionary<DateOnly, WatchlistSelection> days, string description)
    {
        _days = days;
        _description = description;
    }

    public static FrozenWatchlist Freeze(IWatchlistSource watchlist, IMinuteBarSource source)
    {
        ArgumentNullException.ThrowIfNull(watchlist);
        ArgumentNullException.ThrowIfNull(source);
        var days = new Dictionary<DateOnly, WatchlistSelection>();
        foreach (var date in source.ListDates())
        {
            var selection = watchlist.GetWatchlist(date, source.ListSymbols(date));
            days[date] = selection with { Symbols = selection.Symbols.ToList().AsReadOnly() };
        }

        return new FrozenWatchlist(days, watchlist.Describe());
    }

    public WatchlistSelection GetWatchlist(DateOnly tradingDate, IReadOnlyList<string> symbolsWithData) =>
        _days.TryGetValue(tradingDate, out var selection) ? selection : new WatchlistSelection([], "none");

    public string Describe() => _description;
}

/// <summary>
/// The days of another source that are also in a given list (the fast engine's skeleton on the minute engine's days:
/// one common period for every candidate, docs/holding-period.md 8.2, 7).
/// </summary>
public sealed class DaySetMinuteBarSource : IMinuteBarSource
{
    private readonly IMinuteBarSource _inner;
    private readonly HashSet<DateOnly> _days;
    private readonly IReadOnlyList<DateOnly> _dates;

    public DaySetMinuteBarSource(IMinuteBarSource inner, IEnumerable<DateOnly> days)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _days = (days ?? throw new ArgumentNullException(nameof(days))).ToHashSet();
        _dates = inner.ListDates().Where(_days.Contains).ToList().AsReadOnly();
    }

    public IReadOnlyList<DateOnly> ListDates() => _dates;

    public IReadOnlyList<string> ListSymbols(DateOnly date) => _days.Contains(date) ? _inner.ListSymbols(date) : [];

    public MinuteBarFileContent? TryRead(DateOnly date, string symbol) => _days.Contains(date) ? _inner.TryRead(date, symbol) : null;
}
