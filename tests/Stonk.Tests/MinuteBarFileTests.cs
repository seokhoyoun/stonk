using Stonk.Core.MarketData;
using Stonk.Core.Models;

namespace Stonk.Tests;

public sealed class MinuteBarFileTests : IDisposable
{
    private const string Symbol = "005930";
    private static readonly DateOnly Date = new(2026, 12, 16);
    private readonly string _directory;

    public MinuteBarFileTests()
    {
        _directory = Path.Combine(Path.GetTempPath(), $"stonk-minute-bar-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_directory);
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    private static MinuteBar[] SampleBars() =>
    [
        new(Symbol, Date, new TimeOnly(9, 0), 70_000m, 70_200m, 69_900m, 70_100m, 12_345),
        new(Symbol, Date, new TimeOnly(9, 1), 70_100m, 70_100m, 70_000m, 70_000m, 0),
        // 09:02 has no bar: no row.
        new(Symbol, Date, new TimeOnly(9, 3), 70_000m, 70_300m, 70_000m, 70_300m, 987)
    ];

    [Fact]
    public void Format_WritesTheDocumentedText()
    {
        var text = MinuteBarFile.Format(Symbol, Date, "synthetic", SampleBars());

        Assert.Equal(
            "#stonk-minute-bars v1 symbol=005930 date=2026-12-16 tz=Asia/Seoul source=synthetic\n" +
            "time,open,high,low,close,volume\n" +
            "09:00,70000,70200,69900,70100,12345\n" +
            "09:01,70100,70100,70000,70000,0\n" +
            "09:03,70000,70300,70000,70300,987\n",
            text);
    }

    [Fact]
    public void WriteThenRead_ReturnsTheSameBars_AndLeavesNoTemporaryFile()
    {
        var store = new MinuteBarStore(_directory);
        store.Write(Date, Symbol, "synthetic", SampleBars());

        var content = store.TryRead(Date, Symbol);

        Assert.NotNull(content);
        Assert.Equal(Symbol, content.Symbol);
        Assert.Equal(Date, content.Date);
        Assert.Equal("synthetic", content.Source);
        Assert.False(content.HadIncompleteLastLine);
        Assert.Equal(SampleBars(), content.Bars);
        Assert.Equal(["005930.csv"], Directory.GetFiles(store.GetDateDirectory(Date)).Select(Path.GetFileName));
        Assert.Equal([Date], store.ListDates());
        Assert.Equal([Symbol], store.ListSymbols(Date));
    }

    [Fact]
    public void Write_ReplacesAnExistingFileWhole()
    {
        var store = new MinuteBarStore(_directory);
        store.Write(Date, Symbol, "synthetic", SampleBars());
        store.Write(Date, Symbol, "synthetic", SampleBars().Take(1));

        Assert.Single(store.TryRead(Date, Symbol)!.Bars);
    }

    [Fact]
    public void Parse_AcceptsWindowsLineEndings()
    {
        var text = MinuteBarFile.Format(Symbol, Date, "synthetic", SampleBars()).Replace("\n", "\r\n");

        Assert.Equal(SampleBars(), MinuteBarFile.Parse(text).Bars);
    }

    [Fact]
    public void Parse_DropsALastLineThatWasCutOff_AndSaysSo()
    {
        // A crash in the middle of a write: the last row has no line break.
        var text = MinuteBarFile.Format(Symbol, Date, "synthetic", SampleBars()) + "09:04,70300,703";

        var content = MinuteBarFile.Parse(text);

        Assert.True(content.HadIncompleteLastLine);
        Assert.Equal(SampleBars(), content.Bars);
    }

    [Fact]
    public void Parse_DropsACutOffLastLine_EvenWhenItLooksComplete()
    {
        // "09:04,70300,70300,70300,70300,12" could be a cut-off "…,1234": without the line break it is not trusted.
        var text = MinuteBarFile.Format(Symbol, Date, "synthetic", SampleBars()) + "09:04,70300,70300,70300,70300,12";

        var content = MinuteBarFile.Parse(text);

        Assert.True(content.HadIncompleteLastLine);
        Assert.Equal(3, content.Bars.Count);
    }

    [Theory]
    [InlineData("", "metadata line")]
    [InlineData("#stonk-minute-bars v1 symbol=005930 date=2026-12-16 tz=Asia/Seoul source=x\n", "header line")]
    [InlineData("#other v1 symbol=005930 date=2026-12-16 tz=Asia/Seoul source=x\ntime,open,high,low,close,volume\n", "first line must start")]
    [InlineData("#stonk-minute-bars v2 symbol=005930 date=2026-12-16 tz=Asia/Seoul source=x\ntime,open,high,low,close,volume\n", "not supported")]
    [InlineData("#stonk-minute-bars v1 symbol=59 date=2026-12-16 tz=Asia/Seoul source=x\ntime,open,high,low,close,volume\n", "symbol")]
    [InlineData("#stonk-minute-bars v1 symbol=005930 date=16/12/2026 tz=Asia/Seoul source=x\ntime,open,high,low,close,volume\n", "date")]
    [InlineData("#stonk-minute-bars v1 symbol=005930 date=2026-12-16 tz=UTC source=x\ntime,open,high,low,close,volume\n", "tz")]
    [InlineData("#stonk-minute-bars v1 symbol=005930 date=2026-12-16 tz=Asia/Seoul\ntime,open,high,low,close,volume\n", "source")]
    [InlineData("#stonk-minute-bars v1 symbol=005930 date=2026-12-16 tz=Asia/Seoul source=x\ntime,open,high,low,close\n", "header must be exactly")]
    public void Parse_RejectsABrokenPreamble(string text, string expectedMessagePart)
    {
        var ex = Assert.Throws<MinuteBarFormatException>(() => MinuteBarFile.Parse(text));
        Assert.Contains(expectedMessagePart, ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("09:00,100,100,100,100", "6 fields")]
    [InlineData("9:00,100,100,100,100,1", "HH:mm")]
    [InlineData("25:00,100,100,100,100,1", "HH:mm")]
    [InlineData("09:00,abc,100,100,100,1", "open")]
    [InlineData("09:00,-100,100,100,100,1", "open")]
    [InlineData("09:00,1e3,1000,1000,1000,1", "open")]
    [InlineData("09:00,0,100,100,100,1", "greater than zero")]
    [InlineData("09:00,100,90,100,100,1", "low <= open")]
    [InlineData("09:00,100,110,105,100,1", "low <= open")]
    [InlineData("09:00,100,100,100,100,-1", "volume")]
    [InlineData("09:00,100,100,100,100,1.5", "volume")]
    [InlineData("", "empty lines")]
    public void Parse_RejectsABrokenRow_WithItsLineNumber(string row, string expectedMessagePart)
    {
        var text = "#stonk-minute-bars v1 symbol=005930 date=2026-12-16 tz=Asia/Seoul source=x\n" +
                   "time,open,high,low,close,volume\n" +
                   row + "\n";

        var ex = Assert.Throws<MinuteBarFormatException>(() => MinuteBarFile.Parse(text));

        Assert.Equal(3, ex.LineNumber);
        Assert.Contains(expectedMessagePart, ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("09:01,100,100,100,100,1\n09:00,100,100,100,100,1\n")]
    [InlineData("09:00,100,100,100,100,1\n09:00,100,100,100,100,1\n")]
    public void Parse_RejectsRowsOutOfOrderOrRepeated(string rows)
    {
        var text = "#stonk-minute-bars v1 symbol=005930 date=2026-12-16 tz=Asia/Seoul source=x\n" +
                   "time,open,high,low,close,volume\n" + rows;

        var ex = Assert.Throws<MinuteBarFormatException>(() => MinuteBarFile.Parse(text));
        Assert.Equal(4, ex.LineNumber);
    }

    [Fact]
    public void Parse_IgnoresMetadataKeysItDoesNotKnow()
    {
        var text = "#stonk-minute-bars v1 symbol=005930 date=2026-12-16 tz=Asia/Seoul source=x later=addition\n" +
                   "time,open,high,low,close,volume\n";

        Assert.Empty(MinuteBarFile.Parse(text).Bars);
    }

    [Fact]
    public void Store_RejectsAFileWhoseContentDoesNotMatchItsPath()
    {
        var store = new MinuteBarStore(_directory);
        var path = store.GetPath(Date, "000660");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, MinuteBarFile.Format(Symbol, Date, "synthetic", SampleBars()));

        var ex = Assert.Throws<MinuteBarFormatException>(() => store.TryRead(Date, "000660"));
        Assert.Contains("path says", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Store_ReturnsNullForAMissingFile_AndRefusesSymbolsThatCouldLeaveTheFolder()
    {
        var store = new MinuteBarStore(_directory);

        Assert.Null(store.TryRead(Date, Symbol));
        Assert.Throws<ArgumentException>(() => store.GetPath(Date, "../etc"));
        Assert.Empty(store.ListDates());
        Assert.Empty(store.ListSymbols(Date));
    }

    [Fact]
    public void Format_RefusesBarsThatDoNotBelongOrAreInvalid()
    {
        var other = new MinuteBar("000660", Date, new TimeOnly(9, 0), 1m, 1m, 1m, 1m, 0);
        var badRange = new MinuteBar(Symbol, Date, new TimeOnly(9, 0), 100m, 90m, 100m, 100m, 0);
        var seconds = new MinuteBar(Symbol, Date, new TimeOnly(9, 0, 30), 100m, 100m, 100m, 100m, 0);

        Assert.Throws<ArgumentException>(() => MinuteBarFile.Format(Symbol, Date, "x", [other]));
        Assert.Throws<ArgumentException>(() => MinuteBarFile.Format(Symbol, Date, "x", [badRange]));
        Assert.Throws<ArgumentException>(() => MinuteBarFile.Format(Symbol, Date, "x", [seconds]));
        Assert.Throws<ArgumentException>(() => MinuteBarFile.Format(Symbol, Date, "Not Valid", []));
        Assert.Throws<ArgumentException>(() => MinuteBarFile.Format(Symbol, Date, "x", SampleBars().Reverse()));
    }
}
