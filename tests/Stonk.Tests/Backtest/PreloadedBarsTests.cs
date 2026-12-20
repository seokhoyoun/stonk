using Stonk.Backtest.Data;
using Stonk.Backtest.Search;
using Stonk.Backtest.Synthetic;
using Stonk.Core.MarketData;
using Stonk.Core.Models;

namespace Stonk.Tests.Backtest;

/// <summary>
/// Issue #129, step 3: the search holds its bars as struct arrays (<see cref="PreloadedMinuteBarSource"/>). Every bar
/// it hands out must be the bar it read, to the decimal's bits, and a file it cannot pack without losing something must
/// be kept as read. Every price here is made up.
/// </summary>
public sealed class PreloadedBarsTests
{
    private static void AssertSameBars(MinuteBarFileContent expected, MinuteBarFileContent actual)
    {
        Assert.Equal(expected.Symbol, actual.Symbol);
        Assert.Equal(expected.Date, actual.Date);
        Assert.Equal(expected.Source, actual.Source);
        Assert.Equal(expected.HadIncompleteLastLine, actual.HadIncompleteLastLine);
        Assert.Equal(expected.Bars.Count, actual.Bars.Count);
        for (var i = 0; i < expected.Bars.Count; i++)
        {
            var e = expected.Bars[i];
            var a = actual.Bars[i];
            Assert.Equal(e, a);
            foreach (var (x, y) in new[] { (e.Open, a.Open), (e.High, a.High), (e.Low, a.Low), (e.Close, a.Close) })
            {
                Assert.Equal(decimal.GetBits(x), decimal.GetBits(y));
            }
        }
    }

    [Fact]
    public void EveryBar_ComesBackAsItWasRead_ToTheDecimalsBits()
    {
        var symbols = new[] { "005930", "000660", "035420" };
        var raw = new InMemoryMinuteBarSource();
        foreach (var (date, symbol, bars) in SyntheticBarGenerator.Generate(new SyntheticDataSettings { Seed = 3, Symbols = symbols, From = new DateOnly(2026, 3, 2), Days = 5 }))
        {
            raw.Add(symbol, date, bars, MinuteBarFile.SourceSynthetic);
        }

        var held = PreloadedMinuteBarSource.Load(raw, null, null);

        Assert.Equal(15, held.FileCount);
        Assert.Equal(15, held.PackedFileCount);
        Assert.Equal(raw.ListDates(), held.ListDates());
        foreach (var date in raw.ListDates())
        {
            Assert.Equal(raw.ListSymbols(date), held.ListSymbols(date));
            foreach (var symbol in raw.ListSymbols(date))
            {
                AssertSameBars(raw.TryRead(date, symbol)!, held.TryRead(date, symbol)!);
            }
        }

        Assert.Null(held.TryRead(new DateOnly(2026, 3, 2), "999990"));
    }

    [Fact]
    public void AFileThatCannotBePackedExactly_IsKeptAsRead()
    {
        var date = new DateOnly(2026, 3, 2);
        var open = new TimeOnly(9, 0);
        MinuteBarFileContent File(string symbol, MinuteBar bar) => new(symbol, date, "test", [bar], false);

        // Contents as a source other than a file might give them (a file's reader gives whole minutes and no scale).
        var odd = new Contents(
        [
            File("000010", new MinuteBar("000010", date, open, 100.0m, 101m, 99m, 100m, 10)), // a scale: 100.0
            File("000020", new MinuteBar("000020", date, open, 100.5m, 101m, 99m, 100m, 10)), // decimals
            File("000030", new MinuteBar("000030", date, open, 3_000_000_000m, 3_000_000_000m, 3_000_000_000m, 3_000_000_000m, 10)), // past int
            File("000040", new MinuteBar("000040", date, open, 100m, 101m, 99m, 100m, 3_000_000_000)), // a volume past int
            File("000050", new MinuteBar("000050", date, open.Add(TimeSpan.FromSeconds(30)), 100m, 101m, 99m, 100m, 10)), // not a whole minute
            File("000060", new MinuteBar("000060", date, open, 100m, 101m, new decimal(0, 0, 0, isNegative: true, scale: 0), 100m, 10)), // a sign bit on zero
            File("000070", new MinuteBar("000070", date, open, 100m, 101m, 99m, 100m, 10))
        ]);

        var held = PreloadedMinuteBarSource.Load(odd, null, null);

        Assert.Equal(7, held.FileCount);
        Assert.Equal(1, held.PackedFileCount);
        foreach (var symbol in odd.ListSymbols(date))
        {
            AssertSameBars(odd.TryRead(date, symbol)!, held.TryRead(date, symbol)!);
        }

        // A kept file is the very content read.
        Assert.Same(odd.TryRead(date, "000020"), held.TryRead(date, "000020"));
    }

    [Fact]
    public void AFileReadAgain_IsTheSameObject_WhileItIsKept_AndEqualBarsAfter()
    {
        var symbols = Enumerable.Range(0, 3).Select(i => (100_000 + i * 10).ToString(System.Globalization.CultureInfo.InvariantCulture)).ToArray();
        var raw = new InMemoryMinuteBarSource();
        var days = PreloadedMinuteBarSource.CachedFiles / symbols.Length + 10;
        foreach (var (date, symbol, bars) in SyntheticBarGenerator.Generate(new SyntheticDataSettings { Seed = 5, Symbols = symbols, From = new DateOnly(2010, 1, 4), Days = days }))
        {
            raw.Add(symbol, date, bars.Take(3), MinuteBarFile.SourceSynthetic);
        }

        var held = PreloadedMinuteBarSource.Load(raw, null, null);
        var first = raw.ListDates()[0];
        var once = held.TryRead(first, symbols[0])!;
        Assert.Same(once, held.TryRead(first, symbols[0]));

        // Every other file read: the first goes out of the kept ones, and comes back made again with equal bars.
        foreach (var date in raw.ListDates())
        {
            foreach (var symbol in symbols)
            {
                _ = held.TryRead(date, symbol);
            }
        }

        var again = held.TryRead(first, symbols[0])!;
        Assert.NotSame(once, again);
        AssertSameBars(once, again);
    }

    /// <summary>The given contents, one date.</summary>
    private sealed class Contents(IReadOnlyList<MinuteBarFileContent> files) : IMinuteBarSource
    {
        public IReadOnlyList<DateOnly> ListDates() => [files[0].Date];

        public IReadOnlyList<string> ListSymbols(DateOnly day) => files.Where(f => f.Date == day).Select(f => f.Symbol).ToList();

        public MinuteBarFileContent? TryRead(DateOnly day, string name) => files.FirstOrDefault(f => f.Date == day && f.Symbol == name);
    }
}
