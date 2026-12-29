using Stonk.Backtest.Data;
using Stonk.Core.MarketData;
using Stonk.Core.Models;

namespace Stonk.Backtest.Search;

/// <summary>
/// Bars read once into memory, so the many backtests of a search do not read the
/// files again. The contents are never changed after loading, so any number of
/// engine runs may read them at the same time.
///
/// <para>Each file is held as an array of small structs (<see cref="PackedBar"/>, 22 bytes a bar: the minute, the four
/// prices and the volume as whole numbers) instead of one <see cref="MinuteBar"/> object a bar (about 120 bytes with its
/// place in the list; issue #129: the research PC could not hold the whole period). A file is packed only when that
/// loses nothing (whole minutes, prices that are whole numbers written without decimals, and volumes that fit), so the
/// bars read back are equal to the ones read, to the decimal's scale; any other file is kept as it was read.
/// <see cref="TryRead"/> makes the bar objects of a file when they are asked for and keeps the
/// <see cref="CachedFiles"/> most recently read files made, so the backtests running at the same time on the same days
/// share them (and the engine's per-file caches keep working).</para>
/// </summary>
public sealed class PreloadedMinuteBarSource : IMinuteBarSource
{
    /// <summary>Files whose bar objects are kept made (about 50 KB each): the days the running backtests read.</summary>
    public const int CachedFiles = 4_096;

    private readonly IReadOnlyList<DateOnly> _dates;
    private readonly Dictionary<DateOnly, IReadOnlyList<string>> _symbols;
    private readonly Dictionary<(DateOnly Date, string Symbol), StoredFile> _files;
    private readonly MadeFiles _made = new(CachedFiles);

    private PreloadedMinuteBarSource(
        IReadOnlyList<DateOnly> dates,
        Dictionary<DateOnly, IReadOnlyList<string>> symbols,
        Dictionary<(DateOnly, string), StoredFile> files)
    {
        _dates = dates;
        _symbols = symbols;
        _files = files;
    }

    /// <summary>Number of symbol-day files held.</summary>
    public int FileCount => _files.Count;

    /// <summary>Number of bars held.</summary>
    public long BarCount => _files.Values.Sum(f => (long)f.Count);

    /// <summary>Files held as struct arrays (the rest are held as they were read).</summary>
    public int PackedFileCount => _files.Values.Count(f => f.Packed is not null);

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
        var files = new Dictionary<(DateOnly, string), StoredFile>();
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = first; i < all.Count && (to is null || all[i] <= to); i++)
        {
            var date = all[i];
            var daySymbols = source.ListSymbols(date);
            var present = new List<string>();
            foreach (var symbol in daySymbols)
            {
                if (source.TryRead(date, symbol) is { } file)
                {
                    files[(date, symbol)] = StoredFile.Of(file, names);
                    present.Add(symbol);
                }
            }

            dates.Add(date);
            symbols[date] = present.AsReadOnly();
        }

        return new PreloadedMinuteBarSource(dates.AsReadOnly(), symbols, files);
    }

    public IReadOnlyList<DateOnly> ListDates() => _dates;

    public IReadOnlyList<string> ListSymbols(DateOnly date) => _symbols.TryGetValue(date, out var list) ? list : [];

    public MinuteBarFileContent? TryRead(DateOnly date, string symbol)
    {
        if (!_files.TryGetValue((date, symbol), out var file))
        {
            return null;
        }

        return file.Kept ?? _made.GetOrMake((date, symbol), file);
    }

    /// <summary>One file as held: its bars packed, or the content as it was read.</summary>
    private sealed class StoredFile
    {
        public required string Symbol { get; init; }

        public required DateOnly Date { get; init; }

        public required string Source { get; init; }

        public required bool HadIncompleteLastLine { get; init; }

        public PackedBar[]? Packed { get; init; }

        public MinuteBarFileContent? Kept { get; init; }

        public int Count => Packed?.Length ?? Kept!.Bars.Count;

        public static StoredFile Of(MinuteBarFileContent content, Dictionary<string, string> names)
        {
            // One string per symbol and source name for every file, as most files share them.
            string Name(string text) => names.TryGetValue(text, out var known) ? known : names[text] = text;

            var packed = new PackedBar[content.Bars.Count];
            for (var i = 0; i < packed.Length; i++)
            {
                var bar = content.Bars[i];
                if (!string.Equals(bar.Symbol, content.Symbol, StringComparison.Ordinal) || bar.Date != content.Date || !PackedBar.TryPack(bar, out packed[i]))
                {
                    return new StoredFile
                    {
                        Symbol = content.Symbol,
                        Date = content.Date,
                        Source = content.Source,
                        HadIncompleteLastLine = content.HadIncompleteLastLine,
                        Kept = content
                    };
                }
            }

            return new StoredFile
            {
                Symbol = Name(content.Symbol),
                Date = content.Date,
                Source = Name(content.Source),
                HadIncompleteLastLine = content.HadIncompleteLastLine,
                Packed = packed
            };
        }

        public MinuteBarFileContent Make()
        {
            var bars = new MinuteBar[Packed!.Length];
            for (var i = 0; i < bars.Length; i++)
            {
                bars[i] = Packed[i].Unpack(Symbol, Date);
            }

            return new MinuteBarFileContent(Symbol, Date, Source, Array.AsReadOnly(bars), HadIncompleteLastLine);
        }
    }

    /// <summary>
    /// The most recently read files' bar objects, least recently read out first. A file read again after it went out is
    /// made again: equal bars, new objects.
    /// </summary>
    private sealed class MadeFiles(int capacity)
    {
        private readonly Lock _gate = new();
        private readonly Dictionary<(DateOnly, string), LinkedListNode<((DateOnly, string) Key, MinuteBarFileContent Content)>> _index = [];
        private readonly LinkedList<((DateOnly, string) Key, MinuteBarFileContent Content)> _order = new();

        public MinuteBarFileContent GetOrMake((DateOnly, string) key, StoredFile file)
        {
            lock (_gate)
            {
                if (_index.TryGetValue(key, out var node))
                {
                    _order.Remove(node);
                    _order.AddFirst(node);
                    return node.Value.Content;
                }
            }

            // Made outside the lock; two threads making the same file at once keep the first one put back.
            var made = file.Make();
            lock (_gate)
            {
                if (_index.TryGetValue(key, out var node))
                {
                    return node.Value.Content;
                }

                _index[key] = _order.AddFirst((key, made));
                if (_index.Count > capacity)
                {
                    var last = _order.Last!;
                    _order.RemoveLast();
                    _index.Remove(last.Value.Key);
                }

                return made;
            }
        }
    }
}

/// <summary>
/// One minute bar in 22 bytes: the minute of the day, the prices as whole numbers, the volume. Only bars that come back
/// exactly are packed (<see cref="TryPack"/>): a price with decimals or a scale (<c>100.0</c>) is not.
/// </summary>
[System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential, Pack = 2)]
internal readonly struct PackedBar
{
    private readonly ushort _minute;
    private readonly int _open;
    private readonly int _high;
    private readonly int _low;
    private readonly int _close;
    private readonly int _volume;

    private PackedBar(ushort minute, int open, int high, int low, int close, int volume)
    {
        _minute = minute;
        _open = open;
        _high = high;
        _low = low;
        _close = close;
        _volume = volume;
    }

    public static bool TryPack(MinuteBar bar, out PackedBar packed)
    {
        packed = default;
        var ticks = bar.Time.Ticks;
        if (ticks % TimeSpan.TicksPerMinute != 0
            || bar.Volume is < 0 or > int.MaxValue
            || !TryWhole(bar.Open, out var open)
            || !TryWhole(bar.High, out var high)
            || !TryWhole(bar.Low, out var low)
            || !TryWhole(bar.Close, out var close))
        {
            return false;
        }

        packed = new PackedBar((ushort)(ticks / TimeSpan.TicksPerMinute), open, high, low, close, (int)bar.Volume);
        return true;
    }

    public MinuteBar Unpack(string symbol, DateOnly date) => new(
        symbol,
        date,
        new TimeOnly(_minute * TimeSpan.TicksPerMinute),
        _open,
        _high,
        _low,
        _close,
        _volume);

    /// <summary>A whole number from 0 up with no scale and no sign bit, which <c>new decimal(int)</c> gives back bit for bit.</summary>
    private static bool TryWhole(decimal value, out int whole)
    {
        whole = 0;
        if (value.Scale != 0 || decimal.IsNegative(value) || value > int.MaxValue)
        {
            return false;
        }

        whole = (int)value;
        return true;
    }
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

    internal IMinuteBarSource Inner => _inner;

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

    /// <summary>Freezes each trading day's watchlist from <paramref name="daily"/> without minute bars (docs/daily-base-search.md D5).</summary>
    public static FrozenWatchlist Freeze(IWatchlistSource watchlist, Core.Strategies.DailyBarHistory daily, IEnumerable<DateOnly>? dates = null)
    {
        ArgumentNullException.ThrowIfNull(watchlist);
        ArgumentNullException.ThrowIfNull(daily);
        var days = new Dictionary<DateOnly, WatchlistSelection>();
        foreach (var date in dates ?? daily.Dates)
        {
            var raw = daily.RawDay(date);
            var available = raw is null ? (IReadOnlyList<string>)[] : raw.Keys.Order(StringComparer.Ordinal).ToList().AsReadOnly();
            var selection = watchlist.GetWatchlist(date, available);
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

    internal IMinuteBarSource Inner => _inner;

    internal bool Allows(DateOnly date) => _days.Contains(date);

    public IReadOnlyList<DateOnly> ListDates() => _dates;

    public IReadOnlyList<string> ListSymbols(DateOnly date) => _days.Contains(date) ? _inner.ListSymbols(date) : [];

    public MinuteBarFileContent? TryRead(DateOnly date, string symbol) => _days.Contains(date) ? _inner.TryRead(date, symbol) : null;
}
