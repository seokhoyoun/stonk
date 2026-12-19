using System.Text;
using Stonk.Core.MarketData;
using Stonk.Core.Models;
using Stonk.Core.Rules.Blocks;

namespace Stonk.Tests.MarketData;

/// <summary>
/// The price adjustment table's file format and its reader in Stonk.Core (docs/price-adjustment-format.md,
/// docs/holding-period.md H1): made-up factors only. The look-ahead tests show that the view of a morning never
/// uses a factor dated after it; the preservation tests that a holding carried over a split keeps its value.
/// </summary>
public sealed class PriceAdjustmentTests
{
    private const string Split = "100010";   // 5:1 split on 4-25 (r = 0.2)
    private const string Bonus = "100020";   // 1:1 bonus issue on 4-15 (r = 0.5)
    private const string Merge = "100030";   // 10:1 reverse split on 4-17 (r = 10)
    private const string Plain = "100090";   // nothing ever happens

    private static DateOnly Day(int month, int day) => new(2024, month, day);

    private static PriceAdjustment Row(string symbol, DateOnly date, DateOnly previous, decimal previousClose, decimal basePrice,
        decimal? shareRatio = null, PriceAdjustmentKind kind = PriceAdjustmentKind.SplitMerge, params string[] flags) =>
        new(symbol, date, previous, previousClose, basePrice, PriceAdjustmentFile.RoundFactor(basePrice / previousClose),
            shareRatio, null, kind, flags);

    private static readonly PriceAdjustment[] Rows =
    [
        Row(Split, Day(4, 25), Day(4, 8), 517_000m, 103_400m, 5m, PriceAdjustmentKind.SplitMerge, PriceAdjustmentFlags.RelistOpen),
        Row(Bonus, Day(4, 15), Day(4, 12), 20_000m, 10_000m, 1m, PriceAdjustmentKind.Rights),
        Row(Merge, Day(4, 17), Day(4, 15), 1_000m, 10_000m, 0.1m, PriceAdjustmentKind.SplitMerge),
        Row(Split, Day(5, 20), Day(5, 17), 100_000m, 50_000m, 1m, PriceAdjustmentKind.Rights)
    ];

    // ---- the file ----

    [Fact]
    public void File_RoundTrips_SortedByDateThenSymbol_WithTheSameBytesEveryTime()
    {
        var bytes = PriceAdjustmentFile.ToBytes(Rows.Reverse());
        var text = Encoding.UTF8.GetString(bytes);

        Assert.Equal(
            PriceAdjustmentFile.Header + "\n" +
            "100020,2024-04-15,2024-04-12,20000,10000,0.5,1,,rights,\n" +
            "100030,2024-04-17,2024-04-15,1000,10000,10,0.1,,split-merge,\n" +
            "100010,2024-04-25,2024-04-08,517000,103400,0.2,5,,split-merge,relist-open\n" +
            "100010,2024-05-20,2024-05-17,100000,50000,0.5,1,,rights,\n",
            text);
        Assert.False(bytes.AsSpan().StartsWith(new byte[] { 0xEF, 0xBB, 0xBF }));

        var read = PriceAdjustmentFile.Read(new StringReader(text), "factors.csv");
        Assert.Equal(PriceAdjustmentFile.ToBytes(Rows), PriceAdjustmentFile.ToBytes(read));
        var split = read.Single(r => r.Symbol == Split && r.Date == Day(4, 25));
        Assert.Equal(0.2m, split.Factor);
        Assert.Equal(5m, split.ShareRatio);
        Assert.Equal(PriceAdjustmentKind.SplitMerge, split.Kind);
        Assert.True(split.HasFlag(PriceAdjustmentFlags.RelistOpen));
        Assert.Null(split.CashDividend);
    }

    [Fact]
    public void File_ReadsCrLfAndATrailingEmptyLine_AndAcceptsFlagsItDoesNotKnow()
    {
        var text = PriceAdjustmentFile.Header + "\r\n100010,2024-04-25,2024-04-08,517000,103400,0.2,,,split-merge,some-new-mark;review\r\n\r\n";

        var row = Assert.Single(PriceAdjustmentFile.Read(new StringReader(text), "x"));

        Assert.Null(row.ShareRatio);
        Assert.Equal(["some-new-mark", "review"], row.Flags);
    }

    [Theory]
    [InlineData("symbol,date", 1, "first line")]
    [InlineData("100010,2024-04-25,2024-04-08,517000,103400,0.2,5,,split-merge", 2, "columns")]
    [InlineData("10001,2024-04-25,2024-04-08,517000,103400,0.2,5,,split-merge,", 2, "6-character")]
    [InlineData("100010,2024/04/25,2024-04-08,517000,103400,0.2,5,,split-merge,", 2, "YYYY-MM-DD")]
    [InlineData("100010,2024-04-08,2024-04-08,517000,103400,0.2,5,,split-merge,", 2, "before date")]
    [InlineData("100010,2024-04-25,2024-04-08,0,103400,0.2,5,,split-merge,", 2, "above 0")]
    [InlineData("100010,2024-04-25,2024-04-08,517000,517000,1,5,,split-merge,", 2, "factor 1")]
    [InlineData("100010,2024-04-25,2024-04-08,517000,103400,0.25,5,,split-merge,", 2, "is not base_price")]
    [InlineData("100010,2024-04-25,2024-04-08,517000,103400,0.2,5,-1,split-merge,", 2, "negative")]
    [InlineData("100010,2024-04-25,2024-04-08,517000,103400,0.2,5,,split,", 2, "unknown kind")]
    [InlineData("100010,2024-04-25,2024-04-08,517000,103400,0.2,5,,split-merge,Review", 2, "flag")]
    [InlineData("100010,2024-04-25,2024-04-08,1e5,103400,0.2,5,,split-merge,", 2, "not a number")]
    public void File_RefusesTheWholeTable_OnAnyBadLine(string line, int lineNumber, string expected)
    {
        var text = lineNumber == 1 ? line + "\n" : PriceAdjustmentFile.Header + "\n" + line + "\n";

        var ex = Assert.Throws<PriceAdjustmentFormatException>(() => PriceAdjustmentFile.Read(new StringReader(text), "factors.csv"));

        Assert.Equal(lineNumber, ex.Line);
        Assert.Contains(expected, ex.Message, StringComparison.Ordinal);
        Assert.StartsWith($"factors.csv:{lineNumber}:", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void File_RefusesTheSameSymbolAndDayTwice()
    {
        var row = "100010,2024-04-25,2024-04-08,517000,103400,0.2,5,,split-merge,";
        var text = $"{PriceAdjustmentFile.Header}\n{row}\n{row}\n";

        var ex = Assert.Throws<PriceAdjustmentFormatException>(() => PriceAdjustmentFile.Read(new StringReader(text), "f"));

        Assert.Equal(3, ex.Line);
        Assert.Contains("twice", ex.Message, StringComparison.Ordinal);
    }

    // ---- the reader: prices as of the morning of day t ----

    [Fact]
    public void View_AppliesOnlyTheFactorsAfterThePriceDayUpToTheMorning()
    {
        var table = new PriceAdjustments(Rows);

        // The morning of the split day already knows the split (the base price is published before the open).
        Assert.Equal(103_400m, table.AsOf(Day(4, 25)).Adjust(Split, Day(4, 8), 517_000m));
        Assert.Equal(103_400m, table.AsOf(Day(4, 25)).BasePrice(Split, Day(4, 8), 517_000m));
        Assert.Equal(0.2m, table.AsOf(Day(4, 25)).Factor(Split, Day(4, 25)));
        // The day before does not.
        Assert.Equal(517_000m, table.AsOf(Day(4, 24)).Adjust(Split, Day(4, 8), 517_000m));
        // A price of the split day itself is not changed on that morning.
        Assert.Equal(1m, table.AsOf(Day(4, 25)).Cumulative(Split, Day(4, 25)));
        // Two factors in between multiply: 0.2 × 0.5.
        Assert.Equal(0.1m, table.AsOf(Day(5, 20)).Cumulative(Split, Day(4, 1)));
        Assert.Equal(0.5m, table.AsOf(Day(5, 20)).Cumulative(Split, Day(4, 25)));
        // Reverse split and bonus issue.
        Assert.Equal(10_000m, table.AsOf(Day(4, 17)).Adjust(Merge, Day(4, 15), 1_000m));
        Assert.Equal(10_000m, table.AsOf(Day(4, 30)).Adjust(Bonus, Day(4, 12), 20_000m));
        // A symbol without rows, and the empty table.
        Assert.Equal(12_345m, table.AsOf(Day(12, 31)).Adjust(Plain, Day(1, 2), 12_345m));
        Assert.Equal(517_000m, PriceAdjustments.Empty.AsOf(Day(12, 31)).Adjust(Split, Day(4, 8), 517_000m));
    }

    [Fact]
    public void View_AdjustsABarOfAnEarlierDay_PricesTimesC_VolumeDividedByC()
    {
        var view = new PriceAdjustments(Rows).AsOf(Day(4, 25));
        var bar = new MinuteBar(Split, Day(4, 8), new TimeOnly(15, 19), 516_000m, 518_000m, 515_000m, 517_000m, 1_001);

        var adjusted = view.Adjust(bar);

        Assert.Equal(new MinuteBar(Split, Day(4, 8), new TimeOnly(15, 19), 103_200m, 103_600m, 103_000m, 103_400m, 5_005), adjusted);
        var today = bar with { Date = Day(4, 25) };
        Assert.Same(today, view.Adjust(today));
    }

    [Fact]
    public void LookAhead_ViewNeverUsesAFactorDatedAfterItsMorning()
    {
        // The same table, but every factor after the morning replaced by something absurd, or removed: every answer
        // the view of that morning gives must stay the same.
        var symbols = new[] { Split, Bonus, Merge, Plain };
        for (var t = Day(4, 1); t <= Day(6, 1); t = t.AddDays(1))
        {
            var morning = t;
            var full = new PriceAdjustments(Rows).AsOf(morning);
            var cut = new PriceAdjustments(Rows.Where(r => r.Date <= morning)).AsOf(morning);
            var poisoned = new PriceAdjustments(Rows.Select(r => r.Date <= morning
                ? r
                : r with { BasePrice = r.PreviousClose * 7m, Factor = 7m })).AsOf(morning);

            foreach (var symbol in symbols)
            {
                for (var u = Day(3, 25); u <= morning; u = u.AddDays(1))
                {
                    var expected = cut.Adjust(symbol, u, 10_000m);
                    Assert.Equal(expected, full.Adjust(symbol, u, 10_000m));
                    Assert.Equal(expected, poisoned.Adjust(symbol, u, 10_000m));
                    Assert.Equal(cut.Factor(symbol, u), full.Factor(symbol, u));
                    Assert.Equal(cut.AdjustHolding(symbol, 7, 10_000m, u), poisoned.AdjustHolding(symbol, 7, 10_000m, u), HoldingComparer);
                }
            }
        }
    }

    [Fact]
    public void LookAhead_AskingAboutADayAfterTheMorningThrows()
    {
        var view = new PriceAdjustments(Rows).AsOf(Day(4, 24));

        Assert.Throws<ArgumentOutOfRangeException>(() => view.Factor(Split, Day(4, 25)));
        Assert.Throws<ArgumentOutOfRangeException>(() => view.On(Split, Day(4, 25)));
        Assert.Throws<ArgumentOutOfRangeException>(() => view.Adjust(Split, Day(4, 25), 1m));
        Assert.Throws<ArgumentOutOfRangeException>(() => view.Since(Split, Day(4, 25)));
        Assert.Throws<ArgumentOutOfRangeException>(() => view.Adjust(new MinuteBar(Split, Day(4, 25), new TimeOnly(9, 0), 1m, 1m, 1m, 1m, 1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => view.AdjustHolding(Split, 1, 1m, Day(4, 25)));
        Assert.Empty(view.Since(Split, Day(4, 1)));
    }

    // ---- preservation over a split: P&L 0, no stop loss ----

    [Fact]
    public void Preservation_BuyTheDayBeforeASplit_SellAtTheNextBasePrice_PnLIsZero_AndTheStopLossDoesNotFire()
    {
        // Bought 10 shares at the 4-08 close; the stock is halted, then splits 5:1 on 4-25 (base 103,400). No costs.
        var table = new PriceAdjustments(Rows);
        const int bought = 10;
        const decimal buyPrice = 517_000m;
        var view = table.AsOf(Day(4, 25));

        var held = view.AdjustHolding(Split, bought, buyPrice, Day(4, 8));

        Assert.Equal(50, held.Quantity);
        Assert.Equal(103_400m, held.AveragePrice);
        Assert.Equal(0m, held.CashInLieu);
        Assert.Single(held.Applied);
        var sellPrice = view.On(Split, Day(4, 25))!.BasePrice;
        var pnl = held.Quantity * sellPrice + held.CashInLieu - bought * buyPrice;
        Assert.Equal(0m, pnl);

        // The stop loss (3%) looks at the first bar of the split day, at the base price.
        var stopLoss = new StopLossExit(3m);
        Assert.Null(stopLoss.Check(ExitAt(Split, Day(4, 25), sellPrice, held.Quantity, held.AveragePrice)));
        // Without the factor the same bar looks like −80% and the stop loss fires: what H1 fixes.
        Assert.NotNull(stopLoss.Check(ExitAt(Split, Day(4, 25), sellPrice, bought, buyPrice)));
    }

    [Fact]
    public void Preservation_BonusIssueWithAFraction_PaysTheFractionInCash_AndKeepsTheValue()
    {
        // 3 shares at 15,000; a 1:0.5 bonus issue (r = 2/3, base 10,000): 4.5 shares → 4 shares and 0.5 × 10,000 in cash.
        var rows = new[] { Row(Bonus, Day(4, 15), Day(4, 12), 15_000m, 10_000m, 1m, PriceAdjustmentKind.Rights) };
        var view = new PriceAdjustments(rows).AsOf(Day(4, 15));

        var held = view.AdjustHolding(Bonus, 3, 15_000m, Day(4, 12));

        Assert.Equal(4, held.Quantity);
        Assert.Equal(10_000m, held.AveragePrice);
        Assert.Equal(5_000m, held.CashInLieu);
        Assert.Equal(0m, held.Quantity * 10_000m + held.CashInLieu - 3 * 15_000m);
        Assert.Null(new StopLossExit(1m).Check(ExitAt(Bonus, Day(4, 15), 10_000m, held.Quantity, held.AveragePrice)));
    }

    [Fact]
    public void Preservation_ReverseSplitAndTwoFactorsInARow_KeepTheCost()
    {
        var table = new PriceAdjustments(Rows);

        var merged = table.AsOf(Day(4, 17)).AdjustHolding(Merge, 25, 1_000m, Day(4, 15));
        Assert.Equal(2, merged.Quantity);                     // 2.5 shares → 2 and half a share in cash
        Assert.Equal(10_000m, merged.AveragePrice);
        Assert.Equal(5_000m, merged.CashInLieu);
        Assert.Equal(25 * 1_000m, merged.Quantity * merged.AveragePrice + merged.CashInLieu);

        var twice = table.AsOf(Day(5, 20)).AdjustHolding(Split, 3, 517_000m, Day(4, 8));
        Assert.Equal(30, twice.Quantity);                     // ×5, then ×2
        Assert.Equal(51_700m, twice.AveragePrice);
        Assert.Equal(3 * 517_000m, twice.Quantity * twice.AveragePrice + twice.CashInLieu);
        Assert.Equal([Day(4, 25), Day(5, 20)], twice.Applied.Select(r => r.Date));

        var nothing = table.AsOf(Day(5, 20)).AdjustHolding(Plain, 3, 1_000m, Day(4, 8));
        Assert.Equal(new HoldingAdjustment(3, 1_000m, 0m, []), nothing, HoldingComparer);
    }

    private static ExitInput ExitAt(string symbol, DateOnly day, decimal price, int quantity, decimal average)
    {
        var bar = new MinuteBar(symbol, day, new TimeOnly(9, 0), price, price, price, price, 100);
        var asOf = new DateTimeOffset(day.ToDateTime(new TimeOnly(9, 1)), TimeSpan.FromHours(9));
        var position = new Position(symbol, "가상회사", quantity, average, price, quantity * price, quantity * (price - average),
            (price - average) / average * 100m);
        var balance = new AccountBalance(0m, 0m, quantity * price, null, quantity * (price - average), [position], asOf);
        var context = new StrategyContext(symbol, asOf, [bar], new SessionSummary(price, price, price, 100, null), balance, position);
        return new ExitInput(context, [bar], average);
    }

    private static readonly IEqualityComparer<HoldingAdjustment> HoldingComparer = EqualityComparer<HoldingAdjustment>.Create(
        (a, b) => a!.Quantity == b!.Quantity && a.AveragePrice == b.AveragePrice && a.CashInLieu == b.CashInLieu
                  && a.Applied.Select(r => (r.Symbol, r.Date)).SequenceEqual(b.Applied.Select(r => (r.Symbol, r.Date))),
        h => h.Quantity);
}
