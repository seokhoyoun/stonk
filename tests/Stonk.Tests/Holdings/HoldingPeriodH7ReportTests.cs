using Stonk.Backtest;
using Stonk.Backtest.Data;
using Stonk.Core.Interfaces;
using Stonk.Core.MarketData;
using Stonk.Core.Models;
using Stonk.Core.Rules.Blocks;
using Stonk.Core.Strategies;

namespace Stonk.Tests.Holdings;

/// <summary>
/// docs/holding-period.md H7, second half: the daily liquidation value and the end-of-period valuation (8.2), the gap,
/// days-held and dividend reports, the goal line, and the fast daily-only engine (7.3) against the minute engine.
/// Every price, rank and number here is made up.
/// </summary>
public sealed partial class HoldingPeriodH7Tests
{
    // ---- 8.2 the end liquidation value of a candidate that never sells, by hand ----

    [Fact]
    public async Task EndLiquidationValue_OfAHoldingThatNeverSells_MatchesAHandCount_AcrossADividendAndASplit()
    {
        var market = new Market();
        market.Day(D(7), (A, 10_000m, 10_000m)).Rank(D(7), (A, 1));
        market.Day(D(8), (A, 9_500m, 9_500m)).Rank(D(8), (A, 1));    // ex-dividend: 500 won a share
        market.Day(D(9), (A, 4_750m, 4_800m)).Rank(D(9), (A, 1));    // 1:2 split, base price 4,750
        market.Day(D(10), (A, 5_200m, 5_500m)).Rank(D(10), (A, 1));
        var dividend = new PriceAdjustment(A, D(8), D(7), 10_000m, 10_000m, 1m, null, 500m, PriceAdjustmentKind.CashDividend, [])
        {
            DividendFactor = PriceAdjustmentFile.ComputeDividendFactor(10_000m, 500m),
            RecordDate = D(9),
            DisclosedDate = D(1),
            PayDate = D(31)
        };
        var split = new PriceAdjustment(A, D(9), D(8), 9_500m, 4_750m, 0.5m, 2m, null, PriceAdjustmentKind.SplitMerge, []);
        var table = new PriceAdjustments([dividend, split]);

        var rule = Rule([Top5], HoldingStyle.Open, [("decisionMinute", 30m), ("targetPositions", 1m)]);
        var result = await market.RunAsync(rule, adjustments: table);

        // Bought Mon: 99 shares at 10,010 = 990,990 won + 496 commission (ceiling of 495.495); 8,514 won left.
        var buy = Fills(result, A, OrderSide.Buy).Single();
        Assert.Equal((99, 10_010m), (buy.Quantity, buy.Price));
        Assert.Empty(Fills(result, A, OrderSide.Sell));

        // Dividend: 99 × 500 = 49,500, 15.4% withheld = 7,623, net 41,877 (receivable: paid on the 31st).
        // Split: 99 → 198 shares, average 10,010 → 5,005.
        // End: 5,500 one tick down = 5,490; 198 × 5,490 = 1,087,020; commission 544 (543.51), tax 2,175 (2,174.04).
        const decimal holdingValue = 1_087_020m - 544m - 2_175m;
        const decimal liquidation = 8_514m + 41_877m + holdingValue;
        Assert.Equal(1_134_692m, liquidation);

        var ending = Assert.Single(result.EndingHoldings);
        Assert.Equal(A, ending.Symbol);
        Assert.Equal(HoldingStyle.Open, ending.Style);
        Assert.Equal(D(7), ending.BoughtOn);
        Assert.Equal(198, ending.Quantity);
        Assert.Equal(5_005m, ending.AveragePrice);
        Assert.Equal(5_500m, ending.LastPrice);
        Assert.Equal(holdingValue, ending.LiquidationValue);
        Assert.Equal(holdingValue - 990_990m - 496m, ending.UnrealizedPnL);

        Assert.Equal(liquidation, result.Days[^1].LiquidationValue);
        var summary = HoldingPeriodSummary.From(result);
        Assert.Equal(liquidation, summary.LiquidationValueEnd);
        Assert.Equal(liquidation / 1_000_000m - 1m, summary.LiquidationReturnRate);
        Assert.Equal(holdingValue, summary.EndingHoldingsLiquidationValue);

        // The split of the result: gaps -49,500 (Tue) + 0 (Wed, after the split) + 198 × 400 (Thu);
        // dividends 41,877; intraday -1,486 (Mon: bought a tick up, plus commission) + 0 + 198 × 50 + 198 × 300.
        Assert.Equal(-49_500m, result.Days[1].GapPnL);
        Assert.Equal(0m, result.Days[2].GapPnL);
        Assert.Equal(79_200m, result.Days[3].GapPnL);
        Assert.Equal(41_877m, result.Days[1].DividendNet);
        Assert.Equal(29_700m, summary.GapPnL);
        Assert.Equal(41_877m, summary.DividendNet);
        Assert.Equal(-1_486m + 9_900m + 59_400m, summary.IntradayPnL);

        // Held from Mon to Thu: one interval, still open, three trading days.
        var interval = Assert.Single(result.HoldingIntervals);
        Assert.Equal((A, HoldingStyle.Open, D(7), (DateOnly?)null, 3), (interval.Symbol, interval.Style, interval.BoughtOn, interval.SoldOn, interval.TradingDaysHeld));
        Assert.Equal(1, summary.OpenIntervalsAtEnd);
        Assert.Equal(1, summary.DaysHeldBuckets.Single(b => b.Label == "2-5").Count);
    }

    [Fact]
    public async Task HoldingIntervals_CountTradingDays_AndTheBucketsSortThem()
    {
        var market = new Market();
        foreach (var day in new[] { 7, 8, 9, 10, 11, 14 })
        {
            market.Day(D(day), (A, 10_000m, 10_000m), (B, 20_000m, 20_000m)).Rank(D(day), (A, 1));
        }

        // A days holding of two: bought Mon, sold Wed (2), bought Wed again... no: sold on the decision bar, bought on
        // the buy bar the same day, so the intervals are Mon-Wed, Wed-Fri, and Fri-Mon still open at the end (the last
        // day, Mon 14th, is one trading day after Fri).
        var rule = Rule([Top5], HoldingStyle.Days, [("maxHoldDays", 2m), ("decisionMinute", 30m), ("targetPositions", 1m)]);
        var result = await market.RunAsync(rule);

        Assert.Equal(
            [(D(7), (DateOnly?)D(9), 2), (D(9), D(11), 2), (D(11), null, 1)],
            result.HoldingIntervals.Select(i => (i.BoughtOn, i.SoldOn, i.TradingDaysHeld)).ToArray());
        Assert.All(result.HoldingIntervals.Where(i => i.SoldOn is not null), i => Assert.True(i.RealizedPnL < 0m)); // a tick each way and costs

        var summary = HoldingPeriodSummary.From(result);
        Assert.Equal(3, summary.HoldingIntervals);
        Assert.Equal(3, summary.OvernightIntervals);
        Assert.Equal(1, summary.OpenIntervalsAtEnd);
        Assert.Equal(1, summary.DistinctSymbolsHeld);
        Assert.Equal((1, 2m, 2), (summary.DaysHeldMin, summary.DaysHeldMedian, summary.DaysHeldMax));
        Assert.Equal(
            [("0", 0), ("1", 1), ("2-5", 2), ("6-20", 0), ("21-60", 0), ("61+", 0)],
            summary.DaysHeldBuckets.Select(b => (b.Label, b.Count)).ToArray());
    }

    [Fact]
    public async Task SameDayHolding_HasZeroDayIntervals_AndNoGap()
    {
        var market = new Market();
        market.Day(D(7), (A, 10_000m, 10_000m)).Rank(D(7), (A, 1));
        market.Day(D(8), (A, 11_000m, 11_000m)).Rank(D(8), (A, 1));

        var rule = Rule([Top5], HoldingStyle.SameDay, [("decisionMinute", 30m)], [("exitByMinute", 300m)]);
        var result = await market.RunAsync(rule);

        Assert.Equal(2, result.HoldingIntervals.Count);

        // Tue opens 10% up: sized at Monday's close (99 shares) the buy would cost more than the cash, so it is cut to
        // what the cash pays for at today's price, 997,008 / 11,000 = 90 shares.
        Assert.Equal([99, 90], Fills(result, A, OrderSide.Buy).Select(f => f.Quantity).ToArray());
        Assert.All(result.HoldingIntervals, i => Assert.Equal(0, i.TradingDaysHeld));
        Assert.All(result.Days, d => Assert.Equal(0m, d.GapPnL));
        Assert.Empty(result.EndingHoldings);
        Assert.Equal(result.Days[^1].EndEquity, result.Days[^1].LiquidationValue);
    }

    // ---- the goal line: annualized return and drawdown on the liquidation value ----

    [Fact]
    public async Task Summary_AnnualizesTheLiquidationReturn_AndMeasuresTheDrawdownFromItsPeak()
    {
        var market = new Market();
        foreach (var day in new[] { 7, 8, 9, 10 })
        {
            market.Day(D(day), (A, 10_000m, 10_000m));
        }

        var run = await market.RunAsync(Rule([Top5], HoldingStyle.Open, [("decisionMinute", 30m), ("targetPositions", 1m)]));
        Assert.Empty(run.Fills);

        BacktestResult With(params decimal[] values) => run with
        {
            Days = run.Days.Zip(values, (d, v) => d with { LiquidationValue = v }).ToList().AsReadOnly()
        };

        // 1,000,000 → 1,100,000 → 880,000 (20% under the peak) → 1,000,000 → 1,210,000: 21% in four days.
        var good = HoldingPeriodSummary.From(With(1_100_000m, 880_000m, 1_000_000m, 1_210_000m));
        Assert.Equal(0.21m, good.LiquidationReturnRate);
        Assert.Equal(Math.Round((decimal)(Math.Pow(1.21, 252.0 / 4) - 1.0), 10), good.AnnualizedReturnRate);
        Assert.Equal(0.2m, good.MaxDrawdownRate);
        Assert.Equal((D(7), D(8)), (good.MaxDrawdownPeakDate!.Value, good.MaxDrawdownTroughDate!.Value));
        Assert.True(good.MeetsGoal);

        // The same end with a 37.5% fall on the way misses the goal on the drawdown.
        var deep = HoldingPeriodSummary.From(With(1_600_000m, 1_000_000m, 1_100_000m, 1_210_000m));
        Assert.Equal(0.375m, deep.MaxDrawdownRate);
        Assert.False(deep.MeetsGoal);

        // A small gain misses it on the return.
        var slow = HoldingPeriodSummary.From(With(1_000_000m, 1_000_000m, 1_000_000m, 1_000_100m));
        Assert.True(slow.AnnualizedReturnRate < HoldingPeriodSummary.GoalAnnualReturn);
        Assert.Equal(0m, slow.MaxDrawdownRate);
        Assert.False(slow.MeetsGoal);

        // The summary carries it and the text report shows the goal line.
        var summary = BacktestSummary.From(With(1_100_000m, 880_000m, 1_000_000m, 1_210_000m));
        Assert.True(summary.HoldingPeriod!.MeetsGoal);
    }

    // ---- 7.3 the fast daily-only engine ----

    [Fact]
    public void DailyBacktest_RunsOnlyDailyCombinationsWithAMultiDayHolding()
    {
        Assert.Null(DailyBacktest.WhyNot(Rule([Top5], HoldingStyle.Days, [("maxHoldDays", 2m), ("decisionMinute", 30m), ("targetPositions", 1m)])));
        Assert.Null(DailyBacktest.WhyNot(Rule([Top5], HoldingStyle.Rebalance, [("decisionMinute", 30m), ("targetPositions", 5m)], rebalance: RebalanceCadence.Weekly)));

        Assert.Contains("same-day", DailyBacktest.WhyNot(Rule([Top5], HoldingStyle.SameDay, [("decisionMinute", 30m)], [("exitByMinute", 300m)])), StringComparison.Ordinal);
        Assert.Contains("minute entry", DailyBacktest.WhyNot(Rule([Block(BlockCatalog.GapDown, ("gapPercent", 3m)), Top5], HoldingStyle.Days, [("maxHoldDays", 2m), ("decisionMinute", 30m), ("targetPositions", 1m)])), StringComparison.Ordinal);

        var format2 = new BlockRuleSetting(
            [Block(BlockCatalog.GapDown, ("gapPercent", 3m))],
            new Dictionary<string, decimal>(StringComparer.Ordinal) { ["takeProfitPercent"] = 1m, ["stopLossPercent"] = 1m, ["exitByMinute"] = 300m },
            []);
        Assert.Contains("format 2", DailyBacktest.WhyNot(BlockCatalog.Create(format2, Rules)), StringComparison.Ordinal);
    }

    public static TheoryData<int> Seeds => [1, 7, 42];

    [Theory]
    [MemberData(nameof(Seeds))]
    public async Task FastEngine_GivesTheMinuteEnginesSignals_OnTheSamePrices(int seed)
    {
        var (minutes, daily, ranks) = RandomMarket(seed);
        var (minute, fast) = await RunBothAsync(minutes, daily, ranks);

        var comparison = DailyBacktest.Compare(minute, fast);
        Assert.True(comparison.SignalDifferences.Count == 0, comparison.Describe());
        Assert.True(minute.Signals.Count >= 6, $"only {minute.Signals.Count} signals");
        Assert.Contains(minute.Signals, s => s.Side == OrderSide.Sell);
        Assert.Equal(minute.Signals.Select(Line), fast.Signals.Select(Line));
        Assert.Equal("daily", fast.Engine);
        Assert.Equal("minute", minute.Engine);
        Assert.Contains(DailyBacktest.SourceName, fast.DataSources);
    }

    [Fact]
    public async Task FastEngine_DoesNotFillBetter_ThanTheMinuteEngine()
    {
        // The minute bars stay at the open until the decision has filled, then go to the close: the minute engine fills
        // one tick off the open, the fast engine two.
        var (_, daily, ranks) = RandomMarket(seed: 7);
        var minutes = new InMemoryMinuteBarSource();
        foreach (var (day, bars) in daily.OrderBy(p => p.Key).Skip(60))
        {
            foreach (var bar in bars)
            {
                var list = new List<MinuteBar>();
                for (var t = new TimeOnly(9, 0); t < new TimeOnly(9, 45); t = t.AddMinutes(1))
                {
                    list.Add(new MinuteBar(bar.Symbol, day, t, bar.Open, bar.Open, bar.Open, bar.Open, 1_000));
                }

                list.Add(new MinuteBar(bar.Symbol, day, new TimeOnly(9, 45), bar.Open, Math.Max(bar.Open, bar.Close), Math.Min(bar.Open, bar.Close), bar.Close, 1_000));
                minutes.Add(bar.Symbol, day, list);
            }
        }

        var (minute, fast) = await RunBothAsync(minutes, daily, ranks);
        var comparison = DailyBacktest.Compare(minute, fast);

        Assert.Empty(comparison.SignalDifferences);
        Assert.True(comparison.MatchedFills >= 6, comparison.Describe());
        Assert.True(comparison.FastIsNotBetter, comparison.Describe());
        Assert.True(comparison.MeanTicksWorse > 0.9m, comparison.Describe());
        Assert.Contains("낫지 않음: 예", comparison.Describe(), StringComparison.Ordinal);

        // Valued the same way: the fast engine's end value is lower only by what its fills cost.
        Assert.True(comparison.Fast.LiquidationValueEnd < comparison.Minute.LiquidationValueEnd);
    }

    [Fact]
    public async Task FastEngine_RefusesARuleThatReadsMinuteBars()
    {
        var (_, daily, _) = RandomMarket(seed: 1);
        var history = new DailyBarHistory(daily.Keys, d => daily[d].ToDictionary(b => b.Symbol, StringComparer.Ordinal));
        var rule = Rule([Block(BlockCatalog.GapDown, ("gapPercent", 3m)), Top5], HoldingStyle.Days, [("maxHoldDays", 2m), ("decisionMinute", 30m), ("targetPositions", 1m)]);
        await Assert.ThrowsAsync<ArgumentException>(() =>
            DailyBacktest.RunAsync(history, new RankedWatchlist(new Dictionary<DateOnly, IReadOnlyDictionary<string, int>>(), 10), Settings(), rule, cancellationToken: Token));
    }

    private static string Line(SignalRecord s) => $"{s.Date:yyyy-MM-dd} {s.Symbol} {s.Side} {s.Reason}";

    private static async Task<(BacktestResult Minute, BacktestResult Fast)> RunBothAsync(
        InMemoryMinuteBarSource minutes,
        Dictionary<DateOnly, IReadOnlyList<DailyBar>> daily,
        Dictionary<DateOnly, IReadOnlyDictionary<string, int>> ranks)
    {
        // Exits that do not read the fill price (days held, rank), so the decisions cannot part on a fill.
        ITradingStrategy Create() => Rule(
            [Block(BlockCatalog.MfRank, ("topN", 12m)), Block(BlockCatalog.AboveMovingAverage, ("period", 10m))],
            HoldingStyle.Days,
            [("maxHoldDays", 3m), ("decisionMinute", 30m), ("targetPositions", 3m)],
            [("exitRank", 16m)]);

        var history = new DailyBarHistory(daily.Keys, d => daily[d].ToDictionary(b => b.Symbol, StringComparer.Ordinal));
        var dates = minutes.ListDates();
        var settings = Settings() with { From = dates[0], To = dates[^1] };
        var minute = await new BacktestEngine(minutes, new RankedWatchlist(ranks, 12), settings, history).RunAsync(Create(), Token);
        var fast = await DailyBacktest.RunAsync(history, new RankedWatchlist(ranks, 12), settings, Create(), cancellationToken: Token);
        return (minute, fast);
    }
}
