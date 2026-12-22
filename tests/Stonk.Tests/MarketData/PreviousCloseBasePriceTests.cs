using Microsoft.Extensions.Options;
using Stonk.Backtest;
using Stonk.Backtest.Data;
using Stonk.Backtest.Reporting;
using Stonk.Core.Interfaces;
using Stonk.Core.MarketData;
using Stonk.Core.Models;
using Stonk.Core.Rules;
using Stonk.Core.Rules.Blocks;
using Stonk.Core.Strategies;
using Stonk.Tests.Backtest;
using Stonk.Worker.MarketData;
using static Stonk.Tests.Backtest.BacktestTestKit;

namespace Stonk.Tests.MarketData;

/// <summary>
/// H4 of docs/holding-period.md: the previous close a rule receives is the day's base price (5.5), marked when it is
/// not known, withheld on a day that opens more than 30% away from an unchecked last close (5.4), the same in the
/// backtest and the live worker. Every price and factor here is made up.
/// </summary>
public sealed class PreviousCloseBasePriceTests : IDisposable
{
    private static readonly DateOnly Friday = new(2026, 12, 11);
    private static readonly DateOnly Monday = new(2026, 12, 14);
    private static readonly DateOnly Tuesday = new(2026, 12, 15);

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"stonk-previous-close-tests-{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private static PriceAdjustment Row(string symbol, DateOnly date, DateOnly previousDate, decimal previousClose, decimal basePrice, PriceAdjustmentKind kind = PriceAdjustmentKind.Rights) =>
        new(symbol, date, previousDate, previousClose, basePrice, PriceAdjustmentFile.RoundFactor(basePrice / previousClose), null, null, kind, []);

    // ---- the shared answer ----

    [Fact]
    public void OnADayTheTableCovers_ThePreviousCloseIsTheBasePrice()
    {
        var table = new PriceAdjustments(
        [
            Row(A, Wednesday, Tuesday, 10_000m, 8_000m),                             // 1:0.25 rights day
            Row(B, Wednesday, Tuesday, 30_000m, 10_000m, PriceAdjustmentKind.SplitMerge), // 3:1 split
            Row(C, Thursday, Wednesday, 1_000m, 1_000m * 0.7m)
        ]);
        var book = BasePriceBook.FromTable(table);
        Assert.Equal(Thursday, book.TableThrough);

        Assert.Equal(new PreviousCloseAnswer(8_000m, PreviousCloseBasis.BasePrice), book.Answer(A, Wednesday, Tuesday, 10_000m));
        Assert.Equal(new PreviousCloseAnswer(10_000m, PreviousCloseBasis.BasePrice), book.Answer(B, Wednesday, Tuesday, 30_000m));

        // No factor that day: the base price is the last close, and it is known.
        Assert.Equal(new PreviousCloseAnswer(8_100m, PreviousCloseBasis.BasePrice), book.Answer(A, Thursday, Wednesday, 8_100m));

        // A later factor is never used for an earlier day.
        Assert.Equal(new PreviousCloseAnswer(1_000m, PreviousCloseBasis.BasePrice), book.Answer(C, Wednesday, Tuesday, 1_000m));

        // Nothing recorded the day before: nothing.
        Assert.Equal(PreviousCloseAnswer.Nothing, book.Answer(A, Wednesday, Tuesday, null));
        Assert.Equal(PreviousCloseAnswer.Nothing, book.Answer(A, Wednesday, null, 10_000m));
    }

    [Fact]
    public void AfterTheTablesLastDay_ThePreviousCloseIsTheLastClose_MarkedAsNotKnown()
    {
        var book = BasePriceBook.FromTable(new PriceAdjustments([Row(A, Tuesday, Monday, 10_000m, 8_000m)]));

        Assert.Equal(new PreviousCloseAnswer(9_000m, PreviousCloseBasis.LastClose), book.Answer(A, Wednesday, Tuesday, 9_000m));
        Assert.Equal(new PreviousCloseAnswer(9_000m, PreviousCloseBasis.LastClose), BasePriceBook.Empty.Answer(A, Wednesday, Tuesday, 9_000m));
        Assert.Same(BasePriceBook.Empty, BasePriceBook.FromTable(null));
        Assert.Same(BasePriceBook.Empty, BasePriceBook.FromTable(PriceAdjustments.Empty));
    }

    [Fact]
    public void OnTheServer_AMorningEstimateMakesTheDayKnown_AndEveryWeekdayInBetweenMustBeKnownToo()
    {
        // The table ends on Friday; Tuesday's and Wednesday's mornings were estimated for A, Wednesday's for B.
        var table = new PriceAdjustments([Row(C, Friday, Friday.AddDays(-1), 5_000m, 4_000m), Row(A, Wednesday, Tuesday, 10_000m, 5_000m, PriceAdjustmentKind.Other)]);
        var book = new BasePriceBook(table, Friday, [(A, Tuesday), (A, Wednesday), (B, Wednesday)]);

        Assert.Equal(new PreviousCloseAnswer(5_000m, PreviousCloseBasis.BasePrice), book.Answer(A, Wednesday, Tuesday, 10_000m));
        Assert.Equal(new PreviousCloseAnswer(20_000m, PreviousCloseBasis.BasePrice), book.Answer(B, Wednesday, Tuesday, 20_000m)); // estimated factor 1

        // From Friday to Wednesday: the weekend needs nothing, Tuesday and Wednesday are estimated, Monday is not.
        Assert.Equal(PreviousCloseBasis.LastClose, book.Answer(A, Wednesday, Friday, 10_000m).Basis);

        // From Monday: Tuesday and Wednesday are estimated for A, not for B.
        Assert.Equal(PreviousCloseBasis.BasePrice, book.Answer(A, Wednesday, Monday, 10_000m).Basis);
        Assert.Equal(PreviousCloseBasis.LastClose, book.Answer(B, Wednesday, Monday, 20_000m).Basis);

        // Friday to Monday over the weekend: Monday itself must be known.
        Assert.Equal(PreviousCloseBasis.LastClose, book.Answer(A, Monday, Friday, 10_000m).Basis);
    }

    [Fact]
    public void OverTwoFactorDays_TheBasePriceIsTheLastCloseTimesBoth()
    {
        var table = new PriceAdjustments([Row(A, Tuesday, Monday, 10_000m, 5_000m), Row(A, Wednesday, Tuesday, 5_000m, 4_000m)]);

        // Recorded last on Monday (the server was off on Tuesday): 10,000 × 0.5 × 0.8.
        Assert.Equal(new PreviousCloseAnswer(4_000m, PreviousCloseBasis.BasePrice), BasePriceBook.FromTable(table).Answer(A, Wednesday, Monday, 10_000m));
    }

    public static TheoryData<decimal, decimal?, PreviousCloseBasis> GuardCases => new()
    {
        // open, previous close the rule gets, basis — for an unchecked last close of 10,000
        { 7_000m, 10_000m, PreviousCloseBasis.LastClose },  // exactly -30%: still the price limit
        { 13_000m, 10_000m, PreviousCloseBasis.LastClose }, // exactly +30%
        { 6_999m, null, PreviousCloseBasis.Withheld },      // more than 30% down: a corporate action day
        { 13_001m, null, PreviousCloseBasis.Withheld },
        { 2_000m, null, PreviousCloseBasis.Withheld }       // a 5:1 split nobody told us about
    };

    [Theory]
    [MemberData(nameof(GuardCases))]
    public void ALastCloseWhoseBasePriceIsNotKnown_IsWithheld_WhenTheDayOpensMoreThan30PercentAway(decimal open, decimal? value, PreviousCloseBasis basis)
    {
        Assert.Equal((value, basis), new PreviousCloseAnswer(10_000m, PreviousCloseBasis.LastClose).ForOpen(open));
    }

    [Fact]
    public void TheGuard_LeavesABasePriceAndAnUncheckedCloseAlone()
    {
        Assert.Equal((2_000m, PreviousCloseBasis.BasePrice), new PreviousCloseAnswer(2_000m, PreviousCloseBasis.BasePrice).ForOpen(1_000m));
        Assert.Equal((10_000m, PreviousCloseBasis.Unchecked), PreviousCloseAnswer.Unchecked(10_000m).ForOpen(2_000m));
        Assert.Equal((null, PreviousCloseBasis.None), PreviousCloseAnswer.Unchecked(null).ForOpen(2_000m));
    }

    [Fact]
    public void ASummary_SaysWhatItsPreviousCloseIs_AndOneThatLeavesItOutEqualsOneThatGivesTheDefault()
    {
        var bars = new[] { Flat(A, Wednesday, "09:00", 2_000m) };
        var withheld = StrategyContextFactory.Summarize(bars, new PreviousCloseAnswer(10_000m, PreviousCloseBasis.LastClose));
        Assert.Null(withheld.PreviousClose);
        Assert.Equal(PreviousCloseBasis.Withheld, withheld.PreviousCloseBasis);

        Assert.Equal(new SessionSummary(1m, 1m, 1m, 1, 2m), new SessionSummary(1m, 1m, 1m, 1, 2m) { PreviousCloseBasis = PreviousCloseBasis.Unchecked });
        Assert.Equal(PreviousCloseBasis.None, new SessionSummary(1m, 1m, 1m, 1, null).PreviousCloseBasis);
        Assert.NotEqual(new SessionSummary(1m, 1m, 1m, 1, 2m), new SessionSummary(1m, 1m, 1m, 1, 2m) { PreviousCloseBasis = PreviousCloseBasis.BasePrice });
        Assert.Equal(StrategyContextFactory.SummarizeBars(bars, 10_000m), new SessionSummary(2_000m, 2_000m, 2_000m, 10_000, 10_000m));
    }

    // ---- gap-down on a made-up split and rights day, through the backtest ----

    /// <summary>
    /// Tuesday closes at <paramref name="tuesdayClose"/>; Wednesday opens at <paramref name="wednesdayOpen"/> and stays
    /// there (never back at Tuesday's close): without a base price, a gap down that is not filled.
    /// </summary>
    private static InMemoryMinuteBarSource GapDays(decimal tuesdayClose, decimal wednesdayOpen)
    {
        var source = new InMemoryMinuteBarSource();
        source.Add(A, Tuesday, [Flat(A, Tuesday, "09:00", tuesdayClose), Flat(A, Tuesday, "15:30", tuesdayClose)]);
        source.Add(A, Wednesday, [.. Enumerable.Range(0, 5).Select(i => Flat(A, Wednesday, $"09:0{i}", wednesdayOpen))]);
        return source;
    }

    private static ITradingStrategy GapDown() => BlockCatalog.Create(
        new BlockRuleSetting(
            [new EntryBlockSetting(BlockCatalog.GapDown, new Dictionary<string, decimal> { ["gapPercent"] = 2m })],
            new Dictionary<string, decimal> { ["takeProfitPercent"] = 10m, ["stopLossPercent"] = 5m, ["exitByMinute"] = 360 },
            []),
        new RuleSettings(1_000_000m, new TimeOnly(9, 0), "r-h4"));

    public static TheoryData<string, decimal, decimal, decimal> FactorDays => new()
    {
        // what, Tuesday's close, Wednesday's base price (= its open: no real move), Wednesday's previous close with the table
        { "1:0.25 rights (-20%, inside the price limit)", 10_000m, 8_000m, 8_000m },
        { "2:1 split (-50%)", 10_000m, 5_000m, 5_000m }
    };

    [Theory]
    [MemberData(nameof(FactorDays))]
    public async Task OnAMadeUpFactorDay_GapDownIsNoLongerTrue_WithTheTable(string what, decimal tuesdayClose, decimal basePrice, decimal expected)
    {
        Assert.NotNull(what);
        var data = GapDays(tuesdayClose, basePrice);
        var table = new PriceAdjustments([Row(A, Wednesday, Tuesday, tuesdayClose, basePrice)]);

        var withTable = await new BacktestEngine(data, new AllDataSymbolsWatchlist(), Settings(cash: 3_000_000m), adjustments: table)
            .RunAsync(GapDown(), TestContext.Current.CancellationToken);
        Assert.Empty(withTable.Signals);
        Assert.Equal(new PreviousCloseCounts(BasePrice: 1, LastClose: 0, Withheld: 0, None: 1), withTable.PreviousCloses);

        // The context the rule gets says so.
        var seen = new ScriptedStrategy(_ => null);
        await new BacktestEngine(data, new AllDataSymbolsWatchlist(), Settings(), adjustments: table).RunAsync(seen, TestContext.Current.CancellationToken);
        var wednesday = seen.Contexts.Where(c => c.LastBar.Date == Wednesday).ToList();
        Assert.All(wednesday, c => Assert.Equal((expected, PreviousCloseBasis.BasePrice), (c.Session.PreviousClose, c.Session.PreviousCloseBasis)));
    }

    [Fact]
    public async Task WithoutTheTable_ARightsDayInsideThePriceLimitStillLooksLikeAGap_AndASplitDayIsWithheld()
    {
        // As before H4: the rights day's -20% looks like a gap down (this is the limit the table removes).
        var rights = await RunAsync(GapDays(10_000m, 8_000m), GapDown(), Settings(cash: 3_000_000m));
        Assert.NotEmpty(rights.Signals);
        Assert.Equal(new PreviousCloseCounts(BasePrice: 0, LastClose: 1, Withheld: 0, None: 1), rights.PreviousCloses);

        // The split's -50% is beyond the ±30% price limit: the guard withholds the previous close, no gap.
        var split = await RunAsync(GapDays(10_000m, 5_000m), GapDown(), Settings(cash: 3_000_000m));
        Assert.Empty(split.Signals);
        Assert.Equal(new PreviousCloseCounts(BasePrice: 0, LastClose: 0, Withheld: 1, None: 1), split.PreviousCloses);
    }

    [Fact]
    public async Task TheReport_SaysOnHowManyDaysTheBasePriceWasNotKnown()
    {
        var result = await RunAsync(GapDays(10_000m, 5_000m), new ScriptedStrategy(_ => null), Settings());
        var summary = BacktestSummary.From(result);
        Assert.Equal((0, 1, 1), (summary.PreviousCloseBasePriceDays, summary.PreviousCloseUnknownBaseDays, summary.PreviousCloseWithheldDays));

        var text = ReportWriter.FormatSummary(result, summary, isFrameworkCheck: false);
        Assert.Contains("전일 종가: 기준가 0종목·일, 기준가를 모른 날 1종목·일 (그중 시가가 앞 종가에서 그날 가격제한폭(±30%, 2015-06-15 전 ±15%) 밖이라 전일 종가를 주지 않은 날 1)", text, StringComparison.Ordinal);
        Assert.Contains("\"previousCloseUnknownBaseDays\": 1", ReportWriter.FormatJson(result, summary, isFrameworkCheck: false), StringComparison.Ordinal);
    }

    // ---- the server ----

    private MarketDataStorage Storage()
    {
        Directory.CreateDirectory(_root);
        var storage = new MarketDataStorage(Options.Create(new MarketDataOptions { DataDirectory = Path.Combine(_root, "market-data") }));
        Assert.Null(storage.TryPrepare());
        return storage;
    }

    [Fact]
    public void TheWorkersProvider_GivesTheBasePriceOnlyWhenSwitchedOn()
    {
        var storage = Storage();
        storage.Store.Write(Tuesday, A, MinuteBarFile.SourceTossCandles, [Flat(A, Tuesday, "15:30", 10_000m)]);
        var table = BasePriceBook.FromTable(new PriceAdjustments([Row(A, Wednesday, Tuesday, 10_000m, 8_000m)]));
        var reads = 0;

        var off = new RecordedPreviousCloseProvider(storage, basePrices: false, _ =>
        {
            reads++;
            return table;
        });
        Assert.Equal(PreviousCloseAnswer.Unchecked(10_000m), off.GetPreviousCloseAnswer(A, Wednesday));
        Assert.Equal(10_000m, off.GetPreviousClose(A, Wednesday));
        Assert.Equal(0, reads); // off: nothing about base prices is read

        var on = new RecordedPreviousCloseProvider(storage, basePrices: true, _ =>
        {
            reads++;
            return table;
        });
        Assert.Equal(new PreviousCloseAnswer(8_000m, PreviousCloseBasis.BasePrice), on.GetPreviousCloseAnswer(A, Wednesday));
        Assert.Equal(8_000m, on.GetPreviousClose(A, Wednesday));
        Assert.Equal(PreviousCloseAnswer.Nothing, on.GetPreviousCloseAnswer(B, Wednesday));
        Assert.Equal(1, reads); // once for the day

        // The legacy constructor is off.
        Assert.Equal(PreviousCloseBasis.Unchecked, new RecordedPreviousCloseProvider(storage).GetPreviousCloseAnswer(A, Wednesday).Basis);
    }

    [Fact]
    public void TheWorkersProvider_ReadsTheBookAgain_WhenNewMorningEstimatesAreWritten()
    {
        var storage = Storage();
        storage.Store.Write(Tuesday, A, MinuteBarFile.SourceTossCandles, [Flat(A, Tuesday, "15:30", 10_000m)]);
        var generation = 0;
        var book = BasePriceBook.Empty;
        var provider = new RecordedPreviousCloseProvider(storage, basePrices: true, _ => book, () => generation);

        Assert.Equal(new PreviousCloseAnswer(10_000m, PreviousCloseBasis.LastClose), provider.GetPreviousCloseAnswer(A, Wednesday));

        book = new BasePriceBook(PriceAdjustments.Empty, null, [(A, Wednesday)]);
        Assert.Equal(PreviousCloseBasis.LastClose, provider.GetPreviousCloseAnswer(A, Wednesday).Basis); // same generation: remembered
        generation++;
        Assert.Equal(new PreviousCloseAnswer(10_000m, PreviousCloseBasis.BasePrice), provider.GetPreviousCloseAnswer(A, Wednesday));
    }

    [Fact]
    public void TheWorkersProvider_TreatsABookThatCannotBeReadAsEmpty()
    {
        var storage = Storage();
        storage.Store.Write(Tuesday, A, MinuteBarFile.SourceTossCandles, [Flat(A, Tuesday, "15:30", 10_000m)]);
        var provider = new RecordedPreviousCloseProvider(storage, basePrices: true, _ => throw new IOException("disk"));

        Assert.Equal(new PreviousCloseAnswer(10_000m, PreviousCloseBasis.LastClose), provider.GetPreviousCloseAnswer(A, Wednesday));
    }

    [Fact]
    public void TheSwitch_IsOffByDefault()
    {
        Assert.False(new MarketDataOptions().PreviousCloseBasePriceEnabled);
        var settings = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "appsettings.json")));
        Assert.False(settings.RootElement.GetProperty("MarketData").GetProperty("PreviousCloseBasePriceEnabled").GetBoolean());
    }
}
