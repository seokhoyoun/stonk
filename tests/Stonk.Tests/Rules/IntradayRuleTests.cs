using Stonk.Backtest;
using Stonk.Backtest.Data;
using Stonk.Core.Interfaces;
using Stonk.Core.Models;
using Stonk.Core.Rules;
using Stonk.Tests.Backtest;
using static Stonk.Tests.Backtest.BacktestTestKit;
using static Stonk.Tests.Rules.RecipeTestKit;

namespace Stonk.Tests.Rules;

/// <summary>The two intraday rule types on hand-made bars, and that neither looks ahead.</summary>
public sealed class IntradayRuleTests
{
    private static readonly RuleSettings Settings1M = new(1_000_000m, new TimeOnly(9, 0), "r1");

    private static OpeningRangeBreakoutRule Orb(int range = 3, decimal tp = 1m, decimal sl = 1m, int exitBy = 60) =>
        new(range, tp, sl, exitBy, Settings1M);

    private static List<MinuteBar> Bars(params (string Time, decimal High, decimal Close)[] bars) =>
        bars.Select(b => Bar(A, Wednesday, b.Time, b.Close, Math.Max(b.High, b.Close), b.Close - 10m, b.Close)).ToList();

    private static async Task<TradeSignal?> Decide(ITradingStrategy rule, IReadOnlyList<MinuteBar> bars, decimal cash = 5_000_000m, Position? held = null) =>
        await rule.EvaluateAsync(Context(bars, cash, held), TestContext.Current.CancellationToken);

    [Fact]
    public async Task OpeningRangeBreakout_BuysOnTheFirstCloseAboveTheRangeHigh_Only()
    {
        var rule = Orb(range: 3);
        var day = Bars(
            ("09:00", 10_050m, 10_000m), ("09:01", 10_100m, 10_050m), ("09:02", 10_080m, 10_000m), // range high 10,100
            ("09:03", 10_100m, 10_100m), // touches, does not close above
            ("09:04", 10_150m, 10_150m), // the break
            ("09:05", 10_100m, 10_050m),
            ("09:06", 10_200m, 10_200m)); // above again: not a new break

        Assert.Null(await Decide(rule, day[..2])); // range still forming
        Assert.Null(await Decide(rule, day[..3]));
        Assert.Null(await Decide(rule, day[..4]));
        var buy = await Decide(rule, day[..5]);
        Assert.NotNull(buy);
        Assert.Equal(OrderSide.Buy, buy.Side);
        Assert.Equal(OrderType.Market, buy.OrderType);
        Assert.Equal(98, buy.Quantity); // floor(1,000,000 / 10,150): the single-order cap, not the recipe
        Assert.StartsWith("recipe r1 (opening-range-breakout):", buy.Reason, StringComparison.Ordinal);
        Assert.Null(await Decide(rule, day[..6]));
        Assert.Null(await Decide(rule, day)); // a second close above is not a break
    }

    [Fact]
    public async Task ABuy_IsSizedByTheCapAndTheCash_NeverMore()
    {
        var day = Bars(("09:00", 10_000m, 10_000m), ("09:01", 10_000m, 10_000m), ("09:02", 10_000m, 10_000m), ("09:03", 10_100m, 10_100m));

        Assert.Equal(99, (await Decide(Orb(), day, cash: 5_000_000m))!.Quantity); // floor(1,000,000 / 10,100)
        Assert.Equal(49, (await Decide(Orb(), day, cash: 500_000m))!.Quantity); // 500,000 / 1.003 / 10,100
        Assert.Null(await Decide(Orb(), day, cash: 10_000m)); // not even one share with room for its commission
    }

    [Fact]
    public async Task TheExits_TakeProfitStopLossAndLatestHoldingTime_SellEverything()
    {
        var rule = Orb(range: 3, tp: 1m, sl: 1m, exitBy: 30);
        List<MinuteBar> At(string time, decimal close) => [.. Bars(("09:00", 10_000m, 10_000m)), Bar(A, Wednesday, time, close, close, close, close)];
        var held = Held(A, 40, 10_000m);

        Assert.Null(await Decide(rule, At("09:10", 10_090m), held: held));
        var tp = await Decide(rule, At("09:10", 10_100m), held: held);
        Assert.Equal((OrderSide.Sell, 40), (tp!.Side, tp.Quantity));
        Assert.Contains("take profit", tp.Reason, StringComparison.Ordinal);
        var sl = await Decide(rule, At("09:10", 9_900m), held: held);
        Assert.Contains("stop loss", sl!.Reason, StringComparison.Ordinal);
        Assert.Null(await Decide(rule, At("09:28", 10_000m), held: held));
        var time = await Decide(rule, At("09:29", 10_000m), held: held); // closes 09:30 = open + 30 minutes
        Assert.Contains("latest holding time 09:30", time!.Reason, StringComparison.Ordinal);

        // Nothing new is bought from the latest holding time on, even on a break.
        var late = Bars(("09:00", 10_000m, 10_000m), ("09:01", 10_000m, 10_000m), ("09:02", 10_000m, 10_000m)).ToList();
        late.Add(Bar(A, Wednesday, "09:29", 10_500m, 10_500m, 10_500m, 10_500m));
        Assert.Null(await Decide(rule, late));
    }

    [Fact]
    public async Task OversoldRebound_BuysOnTheFirstBarThatTurnsUpAfterTheFall()
    {
        var rule = new OversoldReboundRule(2m, 0.5m, 1m, 1m, 300, Settings1M);
        var day = new List<MinuteBar>
        {
            Bar(A, Wednesday, "09:00", 10_000m, 10_200m, 10_000m, 10_150m), // day high 10,200
            Bar(A, Wednesday, "09:01", 10_150m, 10_150m, 10_000m, 10_000m),
            Bar(A, Wednesday, "09:02", 10_000m, 10_000m, 9_950m, 9_960m), // low 9,950: -2.45%, no turn yet
            Bar(A, Wednesday, "09:03", 9_960m, 9_990m, 9_960m, 9_990m), // +0.40%: not enough
            Bar(A, Wednesday, "09:04", 9_990m, 10_010m, 9_990m, 10_000m), // +0.50%: the turn
            Bar(A, Wednesday, "09:05", 10_000m, 10_030m, 10_000m, 10_020m) // still turned: not a new one
        };

        for (var n = 1; n <= 4; n++)
        {
            Assert.Null(await Decide(rule, day[..n]));
        }

        var buy = await Decide(rule, day[..5]);
        Assert.Equal(OrderSide.Buy, buy!.Side);
        Assert.Contains("fell from 10200 to 9950", buy.Reason, StringComparison.Ordinal);
        Assert.Null(await Decide(rule, day));

        // A fall that is not deep enough never buys.
        var shallow = new OversoldReboundRule(3m, 0.5m, 1m, 1m, 300, Settings1M);
        for (var n = 1; n <= day.Count; n++)
        {
            Assert.Null(await Decide(shallow, day[..n]));
        }
    }

    [Fact]
    public async Task NoTrade_NeverSignals()
    {
        var rule = new NoTradeRule(Settings1M);
        var day = WaveDay(A, Wednesday, 10_000m, 10m);
        for (var n = 1; n <= day.Count; n += 7)
        {
            Assert.Null(await Decide(rule, day[..n]));
        }
    }

    [Fact]
    public async Task BothRules_TradeTheWaveDayInTheBacktest_AndEveryPositionIsFlatByTheClose()
    {
        var data = new InMemoryMinuteBarSource()
            .Add(A, Wednesday, WaveDay(A, Wednesday, 10_000m, 10m))
            .Add(B, Wednesday, WaveDay(B, Wednesday, 60_000m, 100m, phase: 0.7));
        foreach (var recipe in new[] { Json(), Json("oversold-rebound") })
        {
            var rule = RecipeFile.Parse(recipe).Recipe!.CreateRule(RuleSettings.FromRisk(new RiskConfig()));
            var result = await RunAsync(data, rule, Settings(cash: 3_000_000m, flatten: true));

            Assert.Contains(result.Fills, f => f.Side == OrderSide.Buy);
            Assert.Contains(result.Fills, f => f.Side == OrderSide.Sell);
            Assert.DoesNotContain(result.RejectedOrders, r => r.Reason.Contains("Single order", StringComparison.Ordinal)); // sized under the cap
            Assert.Equal(0, result.Days[0].OpenPositions);
        }
    }

    public static TheoryData<string, string> CutTimes => new()
    {
        { "opening-range-breakout", "09:10" }, { "opening-range-breakout", "09:16" }, { "opening-range-breakout", "10:30" },
        { "oversold-rebound", "09:30" }, { "oversold-rebound", "11:00" }, { "oversold-rebound", "12:40" }
    };

    [Theory]
    [MemberData(nameof(CutTimes))]
    public async Task NeitherRule_LooksAhead(string type, string cut)
    {
        var data = new InMemoryMinuteBarSource()
            .Add(A, Wednesday, WaveDay(A, Wednesday, 10_000m, 10m))
            .Add(B, Wednesday, WaveDay(B, Wednesday, 60_000m, 100m, phase: 0.7));
        var recipe = RecipeFile.Parse(Json(type)).Recipe!;

        var probe = await LookAheadProbe.RunAsync(
            data, Wednesday, T(cut),
            _ => recipe.CreateRule(RuleSettings.FromRisk(new RiskConfig())),
            new AllDataSymbolsWatchlist(), Settings(cash: 3_000_000m, flatten: true),
            TestContext.Current.CancellationToken);

        Assert.True(probe.IsConsistent, string.Join("; ", probe.Differences));
    }
}
