using System.Text.Json;
using Stonk.Backtest;
using Stonk.Backtest.Data;
using Stonk.Core.Interfaces;
using Stonk.Core.MarketData;
using Stonk.Core.Models;
using Stonk.Core.Rules;
using Stonk.Core.Rules.Blocks;
using Stonk.Core.Strategies;

namespace Stonk.Tests.Holdings;

/// <summary>
/// docs/holding-period.md H7: the reference interpreter of the four holding styles (4.1), the daily blocks (4.2), the
/// multi-day exits (4.3), the once-a-day decision (4.4), the size (4.5), minute entries with multi-day holdings, and the
/// backtest engine's flatten by holding style. Every price, rank and recipe here is made up.
/// </summary>
public sealed partial class HoldingPeriodH7Tests
{
    private const string A = "005930";
    private const string B = "000660";
    private const string C = "035420";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // ---- a small market: flat minute bars per day, daily bars made from them ----

    private sealed class Market
    {
        private readonly Dictionary<(string Symbol, DateOnly Date), decimal> _open = [];
        private readonly Dictionary<(string Symbol, DateOnly Date), decimal> _close = [];

        public List<DateOnly> Days { get; } = [];

        public Dictionary<DateOnly, IReadOnlyDictionary<string, int>> Ranks { get; } = [];

        /// <summary>The day's bars open at <paramref name="open"/>, then sit at <paramref name="close"/> from 09:01 on.</summary>
        public Market Day(DateOnly date, params (string Symbol, decimal Open, decimal Close)[] prices)
        {
            Days.Add(date);
            foreach (var (symbol, open, close) in prices)
            {
                _open[(symbol, date)] = open;
                _close[(symbol, date)] = close;
            }

            return this;
        }

        public Market Rank(DateOnly date, params (string Symbol, int Rank)[] ranks)
        {
            Ranks[date] = ranks.ToDictionary(r => r.Symbol, r => r.Rank, StringComparer.Ordinal);
            return this;
        }

        public InMemoryMinuteBarSource Minutes(string lastBar = "15:29")
        {
            var data = new InMemoryMinuteBarSource();
            var end = TimeOnly.Parse(lastBar, System.Globalization.CultureInfo.InvariantCulture);
            foreach (var ((symbol, date), open) in _open)
            {
                var close = _close[(symbol, date)];
                var bars = new List<MinuteBar> { new(symbol, date, new TimeOnly(9, 0), open, Math.Max(open, close), Math.Min(open, close), close, 10_000) };
                for (var t = new TimeOnly(9, 1); t <= end; t = t.AddMinutes(1))
                {
                    bars.Add(new MinuteBar(symbol, date, t, close, close, close, close, 10_000));
                }

                data.Add(symbol, date, bars);
            }

            return data;
        }

        public Dictionary<DateOnly, IReadOnlyList<DailyBar>> Daily() =>
            _open.Keys.GroupBy(k => k.Date).ToDictionary(
                g => g.Key,
                g => (IReadOnlyList<DailyBar>)g.Select(k =>
                {
                    var open = _open[k];
                    var close = _close[k];
                    return new DailyBar(k.Symbol, k.Date, open, Math.Max(open, close), Math.Min(open, close), close, 1_000_000);
                }).ToList());

        public DailyBarHistory History(PriceAdjustments? adjustments = null)
        {
            var daily = Daily();
            return new DailyBarHistory(daily.Keys, d => daily.TryGetValue(d, out var bars) ? bars.ToDictionary(b => b.Symbol, StringComparer.Ordinal) : null, adjustments);
        }

        public Task<BacktestResult> RunAsync(ITradingStrategy rule, int topN = 30, PriceAdjustments? adjustments = null, decimal cash = 1_000_000m) =>
            new BacktestEngine(Minutes(), new RankedWatchlist(Ranks, topN), Settings(cash), History(adjustments), adjustments).RunAsync(rule, Token);
    }

    /// <summary>
    /// One tick against every fill, the usual costs, the 15:15 flatten on, and a daily-loss limit out of the way. The
    /// one-symbol weight limit of H9 (10% by default) is off: these rules hold one or two symbols with all the money.
    /// </summary>
    private static BacktestSettings Settings(decimal cash = 1_000_000m) => new()
    {
        InitialCash = cash,
        Costs = new CostSettings { CommissionRate = 0.0005m, SellTaxRate = 0.0020m, Rounding = CostRounding.Ceiling },
        Fills = new FillSettings { SpreadTicks = 1, SlippageTicks = 0 },
        FlattenAt = new TimeOnly(15, 15),
        Risk = new RiskConfig { MaxDailyLoss = 1_000_000_000m, MaxSingleOrderAmount = 10_000_000m, MaxPositionWeightPercent = 0m }
    };

    private static readonly RuleSettings Rules = new(10_000_000m, new TimeOnly(9, 0));

    private static ITradingStrategy Rule(
        IReadOnlyList<EntryBlockSetting> entry,
        HoldingStyle kind,
        (string, decimal)[]? holdingNumbers = null,
        (string, decimal)[]? exit = null,
        RebalanceCadence? rebalance = null,
        IReadOnlyList<string>? optionalExits = null)
    {
        var setting = new BlockRuleSetting(
            entry,
            (exit ?? []).ToDictionary(e => e.Item1, e => e.Item2, StringComparer.Ordinal),
            optionalExits ?? [])
        {
            Holding = new HoldingSetting(kind, (holdingNumbers ?? []).ToDictionary(n => n.Item1, n => n.Item2, StringComparer.Ordinal), rebalance)
        };
        Assert.Null(BlockCatalog.Check(setting));
        return BlockCatalog.Create(setting, Rules);
    }

    private static EntryBlockSetting Block(string name, params (string, decimal)[] numbers) =>
        new(name, numbers.ToDictionary(n => n.Item1, n => n.Item2, StringComparer.Ordinal));

    private static readonly EntryBlockSetting Top5 = Block(BlockCatalog.MfRank, ("topN", 5m));

    // Mon 2026-12-07 .. Fri 2026-12-11, Mon 2026-12-14 .. Fri 2026-12-18.
    private static DateOnly D(int day) => new(2026, 12, day);

    private static FillRecord[] Fills(BacktestResult result, string symbol, OrderSide side) =>
        result.Fills.Where(f => f.Symbol == symbol && f.Side == side).ToArray();

    // ---- 4.1 holding: days ----

    [Fact]
    public async Task DaysHolding_BuysOnTheBuyBar_CarriesOverTheFlatten_AndSellsOnTheDecisionBarOfDayMaxHoldDays()
    {
        var market = new Market();
        foreach (var day in new[] { 7, 8, 9, 10 })
        {
            market.Day(D(day), (A, 10_000m, 10_000m)).Rank(D(day), (A, 1));
        }

        var rule = Rule([Top5], HoldingStyle.Days, [("maxHoldDays", 2m), ("decisionMinute", 30m), ("targetPositions", 1m)]);
        var result = await market.RunAsync(rule);

        var buys = Fills(result, A, OrderSide.Buy);
        var sells = Fills(result, A, OrderSide.Sell);

        // Decided on the close of the 09:32 bar (decision minute 30 + 2), filled on 09:33 one tick up.
        Assert.Equal(D(7), buys[0].Date);
        Assert.Equal(new TimeOnly(9, 33), buys[0].Time);
        Assert.Equal(10_010m, buys[0].Price);

        // 997,008 won (1,000,000 / 1.003) over yesterday's close... none known on the first day, so the last price: 99 shares.
        Assert.Equal(99, buys[0].Quantity);

        // Not flattened on Mon or Tue; sold Wed (held 2 trading days) on the decision bar, filled 09:31 one tick down.
        Assert.Equal(D(9), sells[0].Date);
        Assert.Equal(new TimeOnly(9, 31), sells[0].Time);
        Assert.Equal(9_990m, sells[0].Price);
        Assert.Equal(FillKind.Signal, sells[0].Kind);
        Assert.Contains("held 2 trading days", sells[0].Reason, StringComparison.Ordinal);
        Assert.DoesNotContain(result.Fills, f => f.Kind != FillKind.Signal);
        Assert.Equal(1, result.Days.Single(d => d.Date == D(8)).OpenPositions);
    }

    [Fact]
    public async Task SameDayRule_IsStillFlattened_AndAFormat2RuleIsUnchanged()
    {
        var market = new Market();
        market.Day(D(7), (A, 10_000m, 10_000m)).Rank(D(7), (A, 1));
        market.Day(D(8), (A, 10_000m, 10_000m)).Rank(D(8), (A, 1));

        var rule = Rule([Top5], HoldingStyle.SameDay, [("decisionMinute", 30m)], [("exitByMinute", 300m)]);
        var result = await market.RunAsync(rule);

        // A same-day combination with a daily block buys once a day on the buy bar and sells at exitByMinute (14:00).
        var sells = Fills(result, A, OrderSide.Sell);
        Assert.Equal(2, sells.Length);
        Assert.All(sells, s => Assert.Equal(new TimeOnly(14, 0), s.Time));
        Assert.All(result.Days, d => Assert.Equal(0, d.OpenPositions));
    }

    // ---- 4.1 holding: open, no exit ----

    [Fact]
    public async Task OpenHoldingWithoutExits_NeverSells()
    {
        var market = new Market();
        foreach (var day in new[] { 7, 8, 9, 10, 11 })
        {
            // A falls 40% over the week and drops out of the feed: nothing sells it.
            market.Day(D(day), (A, 10_000m - (day - 7) * 1_000m, 10_000m - (day - 7) * 1_000m)).Rank(D(day), day < 9 ? [(A, 1)] : [(B, 1)]);
        }

        var rule = Rule([Top5], HoldingStyle.Open, [("decisionMinute", 30m), ("targetPositions", 1m)]);
        var result = await market.RunAsync(rule);

        Assert.Single(Fills(result, A, OrderSide.Buy));
        Assert.Empty(Fills(result, A, OrderSide.Sell));
        Assert.Equal(1, result.Days[^1].OpenPositions);
    }

    // ---- 4.3 exits ----

    [Fact]
    public async Task StopLoss_IsMeasuredOnYesterdaysDailyClose_FromTheDayAfterTheBuy()
    {
        var market = new Market();
        market.Day(D(7), (A, 10_000m, 10_000m)).Rank(D(7), (A, 1));
        market.Day(D(8), (A, 9_000m, 9_000m)).Rank(D(8), (A, 1));   // -10% intraday: not looked at until tomorrow
        market.Day(D(9), (A, 9_000m, 9_000m)).Rank(D(9), (A, 1));

        var rule = Rule([Top5], HoldingStyle.Open, [("decisionMinute", 30m), ("targetPositions", 1m)], [("stopLossPercent", 8m)]);
        var result = await market.RunAsync(rule);

        var sell = Fills(result, A, OrderSide.Sell).First();
        Assert.Equal(D(9), sell.Date);
        Assert.Contains("stop loss 8%", sell.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StopLoss_DoesNotTakeAnExDividendDropForALoss()
    {
        var market = new Market();
        market.Day(D(7), (A, 10_000m, 10_000m)).Rank(D(7), (A, 1));
        market.Day(D(8), (A, 9_000m, 9_000m)).Rank(D(8), (A, 1));   // ex-dividend day: 1,000 won a share
        market.Day(D(9), (A, 9_000m, 9_000m)).Rank(D(9), (A, 1));
        market.Day(D(10), (A, 9_000m, 9_000m)).Rank(D(10), (A, 1));
        var dividend = new PriceAdjustment(A, D(8), D(7), 10_000m, 10_000m, 1m, null, 1_000m, PriceAdjustmentKind.CashDividend, [])
        {
            DividendFactor = PriceAdjustmentFile.ComputeDividendFactor(10_000m, 1_000m),
            RecordDate = D(9),
            DisclosedDate = D(1)
        };
        var cover = new PriceAdjustment(B, D(11), D(10), 1_000m, 500m, 0.5m, 2m, null, PriceAdjustmentKind.SplitMerge, []);
        var table = new PriceAdjustments([dividend, cover]);

        var rule = Rule([Top5], HoldingStyle.Open, [("decisionMinute", 30m), ("targetPositions", 1m)], [("stopLossPercent", 8m)]);
        var result = await market.RunAsync(rule, adjustments: table);

        // 9,000 against 10,010 × 0.9 = 9,009 is -0.1%, not -10%.
        Assert.Empty(Fills(result, A, OrderSide.Sell));
        Assert.Contains(result.Dividends, d => d.Symbol == A && d.EventKind == "recognized");
    }

    [Fact]
    public async Task TrailingStop_SellsFromTheHighestCloseSinceTheBuy()
    {
        var market = new Market();
        market.Day(D(7), (A, 10_000m, 10_000m)).Rank(D(7), (A, 1));
        market.Day(D(8), (A, 12_000m, 12_000m)).Rank(D(8), (A, 1));
        market.Day(D(9), (A, 10_500m, 10_500m)).Rank(D(9), (A, 1));  // 12.5% under the high of 12,000
        market.Day(D(10), (A, 10_500m, 10_500m)).Rank(D(10), (A, 1));

        var rule = Rule([Top5], HoldingStyle.Open, [("decisionMinute", 30m), ("targetPositions", 1m)], [("trailingStopPercent", 10m), ("stopLossPercent", 20m)]);
        var result = await market.RunAsync(rule);

        var sell = Fills(result, A, OrderSide.Sell).Single();
        Assert.Equal(D(10), sell.Date);
        Assert.Contains("trailing stop 10%", sell.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TakeProfit_SellsOnYesterdaysClose()
    {
        var market = new Market();
        market.Day(D(7), (A, 10_000m, 10_000m)).Rank(D(7), (A, 1));
        market.Day(D(8), (A, 12_100m, 12_100m)).Rank(D(8), (A, 1));
        market.Day(D(9), (A, 12_100m, 12_100m)).Rank(D(9), (A, 1));

        var rule = Rule([Top5], HoldingStyle.Days, [("maxHoldDays", 10m), ("decisionMinute", 30m), ("targetPositions", 1m)], [("takeProfitPercent", 20m)]);
        var result = await market.RunAsync(rule);

        Assert.Contains("take profit 20%", Fills(result, A, OrderSide.Sell).Single().Reason, StringComparison.Ordinal);
        Assert.Equal(D(9), Fills(result, A, OrderSide.Sell).Single().Date);
    }

    [Fact]
    public async Task ExitRank_SellsWhenTheRankFallsPastIt_ButNotWithoutAFeed_AndTheHoldingIsAskedOutsideTheList()
    {
        var market = new Market();
        market.Day(D(7), (A, 10_000m, 10_000m)).Rank(D(7), (A, 1));
        market.Day(D(8), (A, 10_000m, 10_000m));                         // no feed today: not sold
        market.Day(D(9), (A, 10_000m, 10_000m)).Rank(D(9), (B, 1), (A, 45)); // A is out of the watched top 5 but still asked

        var rule = Rule([Top5], HoldingStyle.Open, [("decisionMinute", 30m), ("targetPositions", 1m)], [("exitRank", 40m)]);
        var result = await market.RunAsync(rule, topN: 5);

        var sell = Fills(result, A, OrderSide.Sell).Single();
        Assert.Equal(D(9), sell.Date);
        Assert.Contains("rank 45 is past exitRank 40", sell.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void StaleFeed_GivesNoRanks()
    {
        var ranks = new Dictionary<string, int>(StringComparer.Ordinal) { [A] = 1 };
        var selection = new WatchlistSelection([A], "feed") { Ranks = ranks, FeedAsOf = D(1) };
        Assert.Same(ranks, selection.RanksOn(D(6)));
        Assert.Null(selection.RanksOn(D(7)));
        Assert.Same(ranks, (selection with { FeedAsOf = null }).RanksOn(D(30)));
    }

    // ---- rebalance ----

    [Fact]
    public async Task WeeklyRebalance_SellsWhatIsNoLongerTrue_AndBuysWhatIs_OnTheFirstTradingDayOfTheWeek()
    {
        var market = new Market();
        market.Day(D(4), (A, 10_000m, 10_000m), (B, 10_000m, 10_000m)).Rank(D(4), (A, 1), (B, 2));        // Fri
        market.Day(D(7), (A, 10_000m, 10_000m), (B, 10_000m, 10_000m)).Rank(D(7), (A, 1), (B, 2));        // Mon: buy A
        market.Day(D(8), (A, 10_000m, 10_000m), (B, 10_000m, 10_000m)).Rank(D(8), (B, 1), (A, 2));        // Tue: kept
        market.Day(D(14), (A, 10_000m, 10_000m), (B, 10_000m, 10_000m)).Rank(D(14), (B, 1), (A, 6));      // Mon: A out of the top 5, B in

        var rule = Rule([Top5], HoldingStyle.Rebalance, [("decisionMinute", 30m), ("targetPositions", 1m)], rebalance: RebalanceCadence.Weekly);
        var result = await market.RunAsync(rule, topN: 1);

        Assert.Equal([D(7)], Fills(result, A, OrderSide.Buy).Select(f => f.Date));
        var sell = Fills(result, A, OrderSide.Sell).Single();
        Assert.Equal(D(14), sell.Date);
        Assert.Contains("rebalance day (weekly)", sell.Reason, StringComparison.Ordinal);
        Assert.Equal([D(14)], Fills(result, B, OrderSide.Buy).Select(f => f.Date));
    }

    [Theory]
    [InlineData(RebalanceCadence.Monthly, "2026-11-30", "2026-12-01", true)]
    [InlineData(RebalanceCadence.Monthly, "2026-12-01", "2026-12-02", false)]
    [InlineData(RebalanceCadence.Weekly, "2026-12-04", "2026-12-07", true)]
    [InlineData(RebalanceCadence.Weekly, "2026-12-07", "2026-12-08", false)]
    [InlineData(RebalanceCadence.Weekly, "2026-12-03", "2026-12-08", true)]
    public void RebalanceDay_IsTheFirstTradingDayOfTheMonthOrWeek(RebalanceCadence cadence, string previous, string today, bool expected) =>
        Assert.Equal(expected, HoldingCatalog.IsRebalanceDay(cadence, DateOnly.Parse(today, System.Globalization.CultureInfo.InvariantCulture), DateOnly.Parse(previous, System.Globalization.CultureInfo.InvariantCulture)));

    [Fact]
    public void RebalanceDay_IsNotKnownWithoutTheDayBefore() =>
        Assert.False(HoldingCatalog.IsRebalanceDay(RebalanceCadence.Monthly, D(1), null));

    // ---- 4.5 size ----

    [Fact]
    public async Task TargetPositions_SplitsTheEquity_AndStopsBuyingWhenThatManyAreHeld()
    {
        var market = new Market();
        market.Day(D(7), (A, 10_000m, 10_000m), (B, 10_000m, 10_000m), (C, 10_000m, 10_000m)).Rank(D(7), (A, 1), (B, 2));
        market.Day(D(8), (A, 10_000m, 10_000m), (B, 10_000m, 10_000m), (C, 10_000m, 10_000m)).Rank(D(8), (A, 1), (B, 2), (C, 3));

        var rule = Rule([Top5], HoldingStyle.Open, [("decisionMinute", 30m), ("targetPositions", 2m)]);
        var result = await market.RunAsync(rule);

        // Equity 1,000,000 ÷ 2 = 500,000 won a buy, at the last price (no daily bar before the first day): 50 shares.
        Assert.Equal(50, Fills(result, A, OrderSide.Buy).Single().Quantity);
        // B is asked in the same minute, after A's order set aside 500,250 won: (499,750 / 1.003) / 10,000 → 49 shares.
        Assert.Equal(49, Fills(result, B, OrderSide.Buy).Single().Quantity);
        Assert.Empty(Fills(result, C, OrderSide.Buy));
    }

    // ---- 4.1 mixing: a minute entry with a multi-day holding ----

    [Fact]
    public async Task MinuteEntryWithADaysHolding_BuysWhenTheMinuteCombinationTurnsTrue_AndCarriesIt()
    {
        var market = new Market();
        market.Day(D(7), (A, 10_000m, 10_000m)).Rank(D(7), (A, 1));
        market.Day(D(8), (A, 9_500m, 9_500m)).Rank(D(8), (A, 1));  // opens 5% under yesterday's close
        market.Day(D(9), (A, 9_500m, 9_500m)).Rank(D(9), (A, 1));

        var rule = Rule(
            [Block(BlockCatalog.GapDown, ("gapPercent", 3m)), Top5],
            HoldingStyle.Days,
            [("maxHoldDays", 1m), ("decisionMinute", 30m), ("targetPositions", 1m)]);
        var result = await market.RunAsync(rule);

        var buy = Fills(result, A, OrderSide.Buy).Single();
        Assert.Equal(D(8), buy.Date);
        Assert.Equal(new TimeOnly(9, 1), buy.Time); // decided on the close of the first bar
        var sell = Fills(result, A, OrderSide.Sell).Single();
        Assert.Equal(D(9), sell.Date);
        Assert.Equal(new TimeOnly(9, 31), sell.Time);
    }

    // ---- 5.4 the guard day ----

    [Fact]
    public async Task MultiDayJudgments_WaitOutADayWhosePreviousCloseWasWithheld()
    {
        var market = new Market();
        market.Day(D(7), (A, 10_000m, 10_000m)).Rank(D(7), (A, 1));
        market.Day(D(8), (A, 5_000m, 5_000m)).Rank(D(8), (A, 1));   // opens 50% away: withheld (no factor table)
        market.Day(D(9), (A, 5_000m, 5_000m)).Rank(D(9), (A, 1));

        var rule = Rule([Top5], HoldingStyle.Days, [("maxHoldDays", 1m), ("decisionMinute", 30m), ("targetPositions", 1m)]);
        var result = await market.RunAsync(rule);

        // Held 1 day on Tue, but Tue is withheld: sold Wed instead.
        Assert.Equal(D(9), Fills(result, A, OrderSide.Sell).First().Date);
    }

    // ---- 4.2 daily blocks: edges ----

    private static List<DailyBar> Closes(params decimal[] closes) =>
        closes.Select((c, i) => new DailyBar(A, D(1).AddDays(i), c, c, c, c, 1000)).ToList();

    [Fact]
    public void DailyBreakout_NeedsLookbackPlusOneBars_AndAStrictlyHigherClose()
    {
        var block = new DailyBreakoutBlock(3);
        Assert.Null(block.CheckDaily(Closes(1, 2, 3), null));
        Assert.NotNull(block.CheckDaily(Closes(1, 2, 3, 4), null));
        Assert.Null(block.CheckDaily(Closes(1, 2, 4, 4), null));
        Assert.NotNull(block.CheckDaily(Closes(9, 1, 2, 3, 4), null));
    }

    [Fact]
    public void AboveMovingAverage_IsTrueOnlyOnTheCrossing()
    {
        var block = new AboveMovingAverageBlock(2);
        Assert.NotNull(block.CheckDaily(Closes(5, 5, 6), null));   // 6 > (5+6)/2, and 5 was not above (5+5)/2
        Assert.Null(block.CheckDaily(Closes(4, 5, 6), null));      // already above the day before
        Assert.Null(block.CheckDaily(Closes(5, 6), null));         // too few bars
        Assert.Null(block.CheckDaily(Closes(5, 5, 5), null));      // on the average is not above
    }

    [Fact]
    public void Momentum_ComparesWithTheCloseLookbackDaysBefore()
    {
        var block = new MomentumBlock(2, 10m);
        Assert.NotNull(block.CheckDaily(Closes(100, 1, 110), null));
        Assert.Null(block.CheckDaily(Closes(100, 1, 109), null));
        Assert.Null(block.CheckDaily(Closes(1, 110), null));
    }

    [Fact]
    public void Pullback_IsMeasuredFromTheHighestCloseOfTheLookback()
    {
        var block = new PullbackBlock(3, 10m);
        Assert.NotNull(block.CheckDaily(Closes(1, 100, 95, 90), null));
        Assert.Null(block.CheckDaily(Closes(1, 100, 95, 91), null));
        Assert.Null(block.CheckDaily(Closes(100, 95, 90), null));
        Assert.NotNull(block.CheckDaily(Closes(200, 1, 100, 90), null)); // 200 is outside the lookback
    }

    [Fact]
    public void DailyRsiRebound_RisesThroughTheLevel()
    {
        var block = new DailyRsiReboundBlock(2, 30m);
        Assert.NotNull(block.CheckDaily(Closes(10, 9, 8, 9.5m), null));
        Assert.Null(block.CheckDaily(Closes(10, 9, 8), null));
        Assert.Null(block.CheckDaily(Closes(10, 11, 12, 13), null));
    }

    [Fact]
    public void MfRank_IsTrueWithinTopN_AndFalseOutsideTheFeed()
    {
        var block = new MfRankBlock(5);
        Assert.NotNull(block.CheckDaily([], 5));
        Assert.Null(block.CheckDaily([], 6));
        Assert.Null(block.CheckDaily([], null));
        Assert.False(block.HasYesterday);
    }

    // ---- 4.2 daily LookAheadProbe ----

    public static TheoryData<string> DailyBlocks() => [.. BlockCatalog.DailyEntries.Select(t => t.Name)];

    [Theory]
    [MemberData(nameof(DailyBlocks))]
    public async Task EveryDailyBlock_PassesTheDailyLookAheadProbe(string block)
    {
        var (minutes, daily, ranks) = RandomMarket(seed: 7);
        var entry = block switch
        {
            BlockCatalog.MfRank => Block(block, ("topN", 5m)),
            BlockCatalog.DailyBreakout => Block(block, ("lookbackDays", 20m)),
            BlockCatalog.AboveMovingAverage => Block(block, ("period", 10m)),
            BlockCatalog.Momentum => Block(block, ("lookbackDays", 20m), ("minReturnPercent", 0m)),
            BlockCatalog.DailyRsiRebound => Block(block, ("period", 5m), ("level", 45m)),
            BlockCatalog.Pullback => Block(block, ("lookbackDays", 20m), ("dropPercent", 5m)),
            _ => throw new InvalidOperationException(block)
        };
        ITradingStrategy Create() => Rule(
            [entry],
            HoldingStyle.Days,
            [("maxHoldDays", 3m), ("decisionMinute", 30m), ("targetPositions", 3m)],
            [("stopLossPercent", 5m), ("trailingStopPercent", 5m), ("exitRank", 20m), ("takeProfitPercent", 5m)]);

        var days = minutes.ListDates();
        var cut = days[days.Count / 2];
        var settings = Settings() with { FlattenAt = new TimeOnly(9, 50) };
        var probe = await LookAheadProbe.RunDailyAsync(minutes, daily, ranks, 10, cut, Create, settings, Token);
        Assert.True(probe.IsConsistent, string.Join(Environment.NewLine, probe.Differences));

        // Not vacuous: the rule trades before the cut.
        var history = new DailyBarHistory(daily.Keys, d => daily[d].ToDictionary(b => b.Symbol, StringComparer.Ordinal));
        var run = await new BacktestEngine(minutes, new RankedWatchlist(ranks, 10), settings, history).RunAsync(Create(), Token);
        Assert.Contains(run.Signals, s => s.Date <= cut && s.Side == OrderSide.Buy);
    }

    /// <summary>A random walk: 60 days of daily bars only, then 30 days with minute bars from 09:00 to 09:45 too.</summary>
    private static (InMemoryMinuteBarSource Minutes, Dictionary<DateOnly, IReadOnlyList<DailyBar>> Daily, Dictionary<DateOnly, IReadOnlyDictionary<string, int>> Ranks) RandomMarket(int seed)
    {
        var random = new Random(seed);
        var symbols = new[] { A, B, C, "000270", "068270", "105560" };
        var price = symbols.ToDictionary(s => s, _ => 10_000m);
        var minutes = new InMemoryMinuteBarSource();
        var daily = new Dictionary<DateOnly, IReadOnlyList<DailyBar>>();
        var ranks = new Dictionary<DateOnly, IReadOnlyDictionary<string, int>>();
        var day = new DateOnly(2026, 6, 1);
        for (var i = 0; i < 90; i++)
        {
            while (day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
            {
                day = day.AddDays(1);
            }

            var bars = new List<DailyBar>();
            foreach (var symbol in symbols)
            {
                var open = KrxTickSize.AlignUp(price[symbol] * (decimal)(0.98 + random.NextDouble() * 0.04));
                var close = KrxTickSize.AlignUp(open * (decimal)(0.96 + random.NextDouble() * 0.08));
                price[symbol] = close;
                bars.Add(new DailyBar(symbol, day, open, Math.Max(open, close), Math.Min(open, close), close, 1_000_000));
                if (i >= 60)
                {
                    var minuteBars = new List<MinuteBar>();
                    var last = open;
                    for (var t = new TimeOnly(9, 0); t <= new TimeOnly(9, 45); t = t.AddMinutes(1))
                    {
                        var next = t == new TimeOnly(9, 45) ? close : KrxTickSize.AlignUp(last * (decimal)(0.995 + random.NextDouble() * 0.01));
                        minuteBars.Add(new MinuteBar(symbol, day, t, last, Math.Max(last, next), Math.Min(last, next), next, 1_000));
                        last = next;
                    }

                    minutes.Add(symbol, day, minuteBars);
                }
            }

            daily[day] = bars;
            ranks[day] = symbols.OrderBy(_ => random.Next()).Select((s, r) => (s, r + 1)).ToDictionary(p => p.s, p => p.Item2 * 4, StringComparer.Ordinal);
            day = day.AddDays(1);
        }

        return (minutes, daily, ranks);
    }

    // ---- recipe format 3 ----

    private const string Swing = """
        {
          "kind": "stonk-recipe",
          "formatVersion": 3,
          "id": "example-swing-0001",
          "createdAt": "2026-12-20T18:00:00+09:00",
          "validFrom": "2026-12-21",
          "validTo": "2027-03-31",
          "rule": {
            "type": "blocks",
            "holding": {
              "kind": "days",
              "numbers": { "maxHoldDays": 20, "decisionMinute": 30, "targetPositions": 10 }
            },
            "entry": [
              { "block": "daily-breakout", "numbers": { "lookbackDays": 60 } },
              { "block": "mf-rank", "numbers": { "topN": 30 } }
            ],
            "exit": {
              "numbers": { "stopLossPercent": 8.0, "takeProfitPercent": 25.0, "trailingStopPercent": 10.0 }
            }
          },
          "evidence": { "note": "EXAMPLE ONLY." }
        }
        """;

    private const string Hold = """
        {
          "kind": "stonk-recipe", "formatVersion": 3, "id": "example-hold-0001",
          "createdAt": "2026-12-20T18:00:00+09:00", "validFrom": "2026-12-21", "validTo": "2027-06-30",
          "rule": {
            "type": "blocks",
            "holding": { "kind": "open", "numbers": { "decisionMinute": 30, "targetPositions": 30 } },
            "entry": [ { "block": "mf-rank", "numbers": { "topN": 30 } } ]
          }
        }
        """;

    private const string MfMonthly = """
        {
          "kind": "stonk-recipe", "formatVersion": 3, "id": "example-mf-monthly-0001",
          "createdAt": "2026-12-28T18:00:00+09:00", "validFrom": "2027-01-04", "validTo": "2027-06-30",
          "rule": {
            "type": "blocks",
            "holding": { "kind": "rebalance", "rebalance": "monthly", "numbers": { "decisionMinute": 30, "targetPositions": 20 } },
            "entry": [ { "block": "mf-rank", "numbers": { "topN": 20 } } ],
            "exit": { "numbers": { "stopLossPercent": 30.0, "exitRank": 40 } }
          }
        }
        """;

    private const string Intraday = """
        {
          "kind": "stonk-recipe", "formatVersion": 3, "id": "example-intraday-0001",
          "createdAt": "2026-12-20T18:00:00+09:00", "validFrom": "2026-12-21", "validTo": "2026-12-31",
          "rule": {
            "type": "blocks",
            "holding": { "kind": "same-day" },
            "entry": [ { "block": "gap-down", "numbers": { "gapPercent": 3.0 } } ],
            "exit": { "numbers": { "takeProfitPercent": 2.0, "stopLossPercent": 1.0, "exitByMinute": 300 }, "previousCloseTarget": true }
          }
        }
        """;

    [Theory]
    [InlineData(Swing, HoldingStyle.Days)]
    [InlineData(Hold, HoldingStyle.Open)]
    [InlineData(MfMonthly, HoldingStyle.Rebalance)]
    [InlineData(Intraday, HoldingStyle.SameDay)]
    public void TheDesignsExamples_AreRead_OnlyByAReaderThatOptsIntoFormat3(string json, HoldingStyle kind)
    {
        var read = RecipeFile.Parse(json, acceptHoldingFormat: true);
        Assert.True(read.Recipe is not null, read.Problem);
        Assert.Equal(3, read.Recipe!.FormatVersion);
        Assert.Equal(kind, read.Recipe.Blocks!.Holding!.Kind);
        var rule = Assert.IsType<BlockRule>(read.Recipe.CreateRule(Rules));
        Assert.Equal(kind, rule.Style);

        // Without opting in, format 3 is refused. The research tools and, since H8, the worker opt in.
        var worker = RecipeFile.Parse(json);
        Assert.Null(worker.Recipe);
        Assert.Contains("format version 3 is not known", worker.Problem, StringComparison.Ordinal);
    }

    public static TheoryData<string, string> RefusedEdits() => new()
    {
        { """{"kind":"days","numbers":{"decisionMinute":30,"targetPositions":10}}""", "needs the number(s) maxHoldDays" },
        { """{"kind":"open","numbers":{"maxHoldDays":5,"decisionMinute":30,"targetPositions":10}}""", "takes no number(s) maxHoldDays" },
        { """{"kind":"days","numbers":{"maxHoldDays":20,"targetPositions":10}}""", "needs the number(s) decisionMinute" },
        { """{"kind":"days","numbers":{"maxHoldDays":20,"decisionMinute":30}}""", "needs the number(s) targetPositions" },
        { """{"kind":"rebalance","numbers":{"decisionMinute":30,"targetPositions":10}}""", "needs rebalance" },
        { """{"kind":"days","rebalance":"monthly","numbers":{"maxHoldDays":20,"decisionMinute":30,"targetPositions":10}}""", "takes no rebalance" },
        { """{"kind":"forever"}""", "holding kind must be one of" },
        { """{"kind":"days","numbers":{"maxHoldDays":251,"decisionMinute":30,"targetPositions":10}}""", "maxHoldDays must be between 1 and 250" },
        { """{"kind":"days","numbers":{"maxHoldDays":20,"decisionMinute":361,"targetPositions":10}}""", "decisionMinute must be between 1 and 360" },
        { """{"kind":"days","extra":1,"numbers":{"maxHoldDays":20,"decisionMinute":30,"targetPositions":10}}""", "holding has unknown field(s) extra" }
    };

    [Theory]
    [MemberData(nameof(RefusedEdits))]
    public void AHoldingThatDoesNotFit_IsRefused(string holding, string problem)
    {
        var json = Swing.Replace(
            """
            "holding": {
                  "kind": "days",
                  "numbers": { "maxHoldDays": 20, "decisionMinute": 30, "targetPositions": 10 }
                },
            """,
            $"\"holding\": {holding},",
            StringComparison.Ordinal);
        Assert.NotEqual(Swing, json);
        var read = RecipeFile.Parse(json, acceptHoldingFormat: true);
        Assert.Null(read.Recipe);
        Assert.Contains(problem, read.Problem, StringComparison.Ordinal);
    }

    [Fact]
    public void ExitsThatDoNotFitTheStyle_AreRefused()
    {
        // A trailing stop on a same-day holding, a same-day optional exit on a multi-day one, exitRank under topN,
        // a same-day holding without exitByMinute, a daily block in format 2.
        static string? Check(BlockRuleSetting setting) => BlockCatalog.Check(setting);
        var sameDay = new HoldingSetting(HoldingStyle.SameDay, new Dictionary<string, decimal> { ["decisionMinute"] = 30m });
        var days = new HoldingSetting(HoldingStyle.Days, new Dictionary<string, decimal> { ["maxHoldDays"] = 5m, ["decisionMinute"] = 30m, ["targetPositions"] = 5m });
        var exitBy = new Dictionary<string, decimal> { ["exitByMinute"] = 300m };

        Assert.Contains("has no number(s) trailingStopPercent",
            Check(new BlockRuleSetting([Top5], new Dictionary<string, decimal>(exitBy) { ["trailingStopPercent"] = 5m }, []) { Holding = sameDay }), StringComparison.Ordinal);
        Assert.Contains("are same-day exits",
            Check(new BlockRuleSetting([Top5], new Dictionary<string, decimal>(), [BlockCatalog.VwapTarget]) { Holding = days }), StringComparison.Ordinal);
        Assert.Contains("must not be below the topN",
            Check(new BlockRuleSetting([Block(BlockCatalog.MfRank, ("topN", 30m))], new Dictionary<string, decimal> { ["exitRank"] = 20m }, []) { Holding = days }), StringComparison.Ordinal);
        Assert.Contains("needs the exit number exitByMinute",
            Check(new BlockRuleSetting([Top5], new Dictionary<string, decimal>(), []) { Holding = sameDay }), StringComparison.Ordinal);
        Assert.Contains("must be at least decisionMinute + 3",
            Check(new BlockRuleSetting([Top5], new Dictionary<string, decimal> { ["exitByMinute"] = 32m }, []) { Holding = sameDay }), StringComparison.Ordinal);
        Assert.Contains("is a daily block; it needs a holding",
            Check(new BlockRuleSetting([Top5], new Dictionary<string, decimal> { ["exitByMinute"] = 300m, ["takeProfitPercent"] = 1m, ["stopLossPercent"] = 1m }, [])), StringComparison.Ordinal);
        Assert.Null(Check(new BlockRuleSetting([Top5], new Dictionary<string, decimal> { ["stopLossPercent"] = 50m, ["takeProfitPercent"] = 200m }, []) { Holding = days }));
    }

    [Fact]
    public void Format2_StillDoesNotKnowTheDailyBlocks_AndTheSearchSeesOnlyMinuteBlocks()
    {
        var json = Rules_BlocksJson("mf-rank");
        var read = RecipeFile.Parse(json);
        Assert.Null(read.Recipe);
        Assert.Contains("entry block mf-rank is not known", read.Problem, StringComparison.Ordinal);
        Assert.DoesNotContain(BlockCatalog.Entries, e => e.IsDaily);
        Assert.All(BlockCatalog.DailyEntries, e => Assert.True(e.IsDaily));
    }

    private static string Rules_BlocksJson(string block) => JsonSerializer.Serialize(new Dictionary<string, object?>
    {
        ["kind"] = "stonk-recipe",
        ["formatVersion"] = 2,
        ["id"] = "f2",
        ["createdAt"] = "2026-12-20T18:00:00+09:00",
        ["validFrom"] = "2026-12-21",
        ["validTo"] = "2026-12-31",
        ["rule"] = new Dictionary<string, object?>
        {
            ["type"] = "blocks",
            ["entry"] = new[] { new Dictionary<string, object?> { ["block"] = block, ["numbers"] = new Dictionary<string, object?> { ["topN"] = 10 } } },
            ["exit"] = new Dictionary<string, object?> { ["numbers"] = new Dictionary<string, object?> { ["takeProfitPercent"] = 1, ["stopLossPercent"] = 1, ["exitByMinute"] = 300 } }
        }
    });
}
