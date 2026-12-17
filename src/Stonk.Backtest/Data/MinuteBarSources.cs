using Stonk.Core.MarketData;
using Stonk.Core.Models;

namespace Stonk.Backtest.Data;

/// <summary>Where the engine gets a trading day's bars.</summary>
public interface IMinuteBarSource
{
    /// <summary>Trading dates that have data, oldest first.</summary>
    IReadOnlyList<DateOnly> ListDates();

    /// <summary>Symbols that have data on <paramref name="date"/>, in ordinal order.</summary>
    IReadOnlyList<string> ListSymbols(DateOnly date);

    /// <summary>The bars of one symbol on one day, or <c>null</c> when there is no data.</summary>
    MinuteBarFileContent? TryRead(DateOnly date, string symbol);
}

/// <summary>Bars from minute-bar files on disk (docs/minute-bar-format.md).</summary>
public sealed class FileMinuteBarSource : IMinuteBarSource
{
    private readonly MinuteBarStore _store;

    public FileMinuteBarSource(MinuteBarStore store)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
    }

    public IReadOnlyList<DateOnly> ListDates() => _store.ListDates();

    public IReadOnlyList<string> ListSymbols(DateOnly date) => _store.ListSymbols(date);

    public MinuteBarFileContent? TryRead(DateOnly date, string symbol) =>
        MinuteBarFile.IsValidSymbol(symbol) ? _store.TryRead(date, symbol) : null;
}

/// <summary>Bars held in memory, for tests and for <see cref="LookAheadProbe"/>.</summary>
public sealed class InMemoryMinuteBarSource : IMinuteBarSource
{
    private readonly SortedDictionary<DateOnly, SortedDictionary<string, MinuteBarFileContent>> _days = [];

    public InMemoryMinuteBarSource Add(string symbol, DateOnly date, IEnumerable<MinuteBar> bars, string source = "test")
    {
        ArgumentNullException.ThrowIfNull(bars);

        // Going through the file format applies the same validation as files on disk.
        var content = MinuteBarFile.Parse(MinuteBarFile.Format(symbol, date, source, bars));
        if (!_days.TryGetValue(date, out var day))
        {
            day = new SortedDictionary<string, MinuteBarFileContent>(StringComparer.Ordinal);
            _days[date] = day;
        }

        day[symbol] = content;
        return this;
    }

    public IReadOnlyList<DateOnly> ListDates() => _days.Keys.ToList().AsReadOnly();

    public IReadOnlyList<string> ListSymbols(DateOnly date) =>
        _days.TryGetValue(date, out var day) ? day.Keys.ToList().AsReadOnly() : [];

    public MinuteBarFileContent? TryRead(DateOnly date, string symbol) =>
        _days.TryGetValue(date, out var day) && day.TryGetValue(symbol, out var content) ? content : null;

    /// <summary>A copy with every bar passed through <paramref name="change"/>.</summary>
    public InMemoryMinuteBarSource Transform(Func<MinuteBar, MinuteBar> change)
    {
        ArgumentNullException.ThrowIfNull(change);
        var copy = new InMemoryMinuteBarSource();
        foreach (var (date, day) in _days)
        {
            foreach (var (symbol, content) in day)
            {
                copy.Add(symbol, date, content.Bars.Select(change), content.Source);
            }
        }

        return copy;
    }
}
