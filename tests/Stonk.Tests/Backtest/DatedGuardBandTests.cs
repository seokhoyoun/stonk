using Stonk.Backtest;
using Stonk.Backtest.Data;
using Stonk.Core.Interfaces;
using Stonk.Core.MarketData;
using Stonk.Core.Models;
using Stonk.Core.Rules;
using Stonk.Core.Rules.Blocks;
using Stonk.Core.Strategies;
using static Stonk.Tests.Backtest.BacktestTestKit;

namespace Stonk.Tests.Backtest;

/// <summary>
/// D3 of docs/daily-base-search.md: the backtest's previous-close guard is the day's price limit, ±15% before
/// 2015-06-15 and the shared ±30% from then on. Every price here is made up.
/// </summary>
public sealed class DatedGuardBandTests
{
    private static readonly DateOnly Thursday11 = new(2015, 6, 11);
    private static readonly DateOnly Friday12 = new(2015, 6, 12);
    private static readonly DateOnly Sunday14 = new(2015, 6, 14);
    private static readonly DateOnly Monday15 = new(2015, 6, 15);

    [Fact]
    public void TheBand_IsFifteenPercentUpTo2015_06_14_AndTheSharedBandFrom2015_06_15()
    {
        Assert.Equal(0.15m, DatedGuardBand.On(new DateOnly(2011, 1, 3)));
        Assert.Equal(0.15m, DatedGuardBand.On(Friday12));
        Assert.Equal(0.15m, DatedGuardBand.On(Sunday14));
        Assert.Equal(PreviousCloseAnswer.GuardBand, DatedGuardBand.On(Monday15));
        Assert.Equal(PreviousCloseAnswer.GuardBand, DatedGuardBand.On(new DateOnly(2026, 12, 22)));
    }

    public static TheoryData<DateOnly, decimal, decimal?, PreviousCloseBasis> Cases => new()
    {
        // day, open, previous close the rule gets, basis — for an unchecked last close of 10,000
        { Friday12, 8_500m, 10_000m, PreviousCloseBasis.LastClose },  // exactly -15%: still the price limit
        { Friday12, 11_500m, 10_000m, PreviousCloseBasis.LastClose }, // exactly +15%
        { Friday12, 8_499m, null, PreviousCloseBasis.Withheld },      // beyond that day's limit
        { Friday12, 11_501m, null, PreviousCloseBasis.Withheld },
        { Friday12, 7_000m, null, PreviousCloseBasis.Withheld },
        { Monday15, 8_499m, 10_000m, PreviousCloseBasis.LastClose },  // the new ±30% limit
        { Monday15, 7_000m, 10_000m, PreviousCloseBasis.LastClose },
        { Monday15, 13_000m, 10_000m, PreviousCloseBasis.LastClose },
        { Monday15, 6_999m, null, PreviousCloseBasis.Withheld },
        { Monday15, 13_001m, null, PreviousCloseBasis.Withheld }
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public void ALastClose_IsWithheld_BeyondTheDaysPriceLimit(DateOnly day, decimal open, decimal? value, PreviousCloseBasis basis)
    {
        var answer = new PreviousCloseAnswer(10_000m, PreviousCloseBasis.LastClose);
        Assert.Equal((value, basis), DatedGuardBand.ForOpen(answer, day, open));
    }

    [Fact]
    public void From2015_06_15_ItIsTheSharedGuardUnchanged_AndABasePriceOrUncheckedCloseIsLeftAlone()
    {
        var answers = new[]
        {
            new PreviousCloseAnswer(10_000m, PreviousCloseBasis.LastClose),
            new PreviousCloseAnswer(2_000m, PreviousCloseBasis.BasePrice),
            PreviousCloseAnswer.Unchecked(10_000m),
            PreviousCloseAnswer.Nothing
        };
        foreach (var answer in answers)
        {
            foreach (var open in new[] { 1_000m, 6_999m, 7_000m, 8_499m, 10_000m, 13_000m, 13_001m, 50_000m })
            {
                Assert.Equal(answer.ForOpen(open), DatedGuardBand.ForOpen(answer, Monday15, open));
            }
        }

        Assert.Equal((2_000m, PreviousCloseBasis.BasePrice), DatedGuardBand.ForOpen(new PreviousCloseAnswer(2_000m, PreviousCloseBasis.BasePrice), Friday12, 1_000m));
        Assert.Equal((10_000m, PreviousCloseBasis.Unchecked), DatedGuardBand.ForOpen(PreviousCloseAnswer.Unchecked(10_000m), Friday12, 8_000m));
    }

    // ---- through the backtest: the same -20% open on either side of the change ----

    private static InMemoryMinuteBarSource Gap(DateOnly before, DateOnly day, decimal close, decimal open)
    {
        var source = new InMemoryMinuteBarSource();
        source.Add(A, before, [Flat(A, before, "09:00", close), Flat(A, before, "15:30", close)]);
        source.Add(A, day, [.. Enumerable.Range(0, 5).Select(i => Flat(A, day, $"09:0{i}", open))]);
        return source;
    }

    private static ITradingStrategy GapDown() => BlockCatalog.Create(
        new BlockRuleSetting(
            [new EntryBlockSetting(BlockCatalog.GapDown, new Dictionary<string, decimal> { ["gapPercent"] = 2m })],
            new Dictionary<string, decimal> { ["takeProfitPercent"] = 10m, ["stopLossPercent"] = 5m, ["exitByMinute"] = 360 },
            []),
        new RuleSettings(1_000_000m, new TimeOnly(9, 0), "r-d3"));

    [Fact]
    public async Task On2015_06_12_ATwentyPercentGapIsWithheld_On2015_06_15_ItIsAGap()
    {
        var friday = await RunAsync(Gap(Thursday11, Friday12, 10_000m, 8_000m), GapDown(), Settings(cash: 3_000_000m));
        Assert.Empty(friday.Signals);
        Assert.Equal(new PreviousCloseCounts(BasePrice: 0, LastClose: 0, Withheld: 1, None: 1), friday.PreviousCloses);

        var monday = await RunAsync(Gap(Friday12, Monday15, 10_000m, 8_000m), GapDown(), Settings(cash: 3_000_000m));
        Assert.NotEmpty(monday.Signals);
        Assert.Equal(new PreviousCloseCounts(BasePrice: 0, LastClose: 1, Withheld: 0, None: 1), monday.PreviousCloses);

        // Inside ±15% it is a gap on 2015-06-12 too.
        var inside = await RunAsync(Gap(Thursday11, Friday12, 10_000m, 9_000m), GapDown(), Settings(cash: 3_000_000m));
        Assert.NotEmpty(inside.Signals);
        Assert.Equal(new PreviousCloseCounts(BasePrice: 0, LastClose: 1, Withheld: 0, None: 1), inside.PreviousCloses);
    }

    [Fact]
    public async Task TheRuleIsTold_ThePreviousCloseWasWithheld_On2015_06_12()
    {
        var seen = new ScriptedStrategy(_ => null);
        await RunAsync(Gap(Thursday11, Friday12, 10_000m, 8_000m), seen, Settings());
        var friday = seen.Contexts.Where(c => c.LastBar.Date == Friday12).ToList();
        Assert.NotEmpty(friday);
        Assert.All(friday, c => Assert.Equal(((decimal?)null, PreviousCloseBasis.Withheld), (c.Session.PreviousClose, c.Session.PreviousCloseBasis)));
    }
}
