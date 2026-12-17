using Stonk.Backtest;
using Stonk.Backtest.Data;
using Stonk.Core.Models;
using static Stonk.Tests.Backtest.BacktestTestKit;

namespace Stonk.Tests.Backtest;

/// <summary>RiskGuard (the live worker's class) inside the backtest, the end-of-day flatten, and limit orders.</summary>
public sealed class BacktestRiskAndSessionTests
{
    private static InMemoryMinuteBarSource FlatDay(DateOnly date, decimal price, params string[] times) =>
        new InMemoryMinuteBarSource().Add(A, date, times.Select(t => Flat(A, date, t, price)));

    [Fact]
    public async Task NewBuysAreRefusedFromTheEntryCutoff_ByRiskGuard()
    {
        var data = FlatDay(Wednesday, 10_000, "15:07", "15:08", "15:09", "15:10", "15:11");
        var strategy = new ScriptedStrategy(c => Buy(c, 1));

        var result = await RunAsync(data, strategy, Settings());

        // Bars 15:07 and 15:08 close at 15:08 and 15:09: before the 15:10 cutoff, accepted.
        // Bar 15:09 closes at 15:10:00: refused, as are the later ones.
        Assert.Equal(2, result.Fills.Count);
        Assert.Equal([T("15:08"), T("15:09")], result.Fills.Select(f => f.SignalTime));
        Assert.Equal(3, result.RejectedOrders.Count);
        Assert.All(result.RejectedOrders, r =>
        {
            Assert.Equal(RejectionStage.RiskGuard, r.Stage);
            Assert.Contains("cutoff", r.Reason, StringComparison.OrdinalIgnoreCase);
        });
    }

    [Fact]
    public async Task SellsAreStillAllowedAfterTheEntryCutoff()
    {
        var data = FlatDay(Wednesday, 10_000, "15:07", "15:08", "15:12", "15:13");
        var strategy = ScriptedStrategy.At(new()
        {
            ["15:07"] = c => Buy(c, 1),
            ["15:12"] = c => Sell(c, 1)
        });

        var result = await RunAsync(data, strategy, Settings());

        Assert.Equal(2, result.Fills.Count);
        Assert.Empty(result.RejectedOrders);
    }

    [Fact]
    public async Task OrdersAboveTheSingleOrderCap_AreRefusedByRiskGuard()
    {
        var data = FlatDay(Wednesday, 10_000, "09:00", "09:01");
        var strategy = ScriptedStrategy.At(new() { ["09:00"] = c => Buy(c, 101) });

        // 101 x 10,000 = 1,010,000 is over the default 1,000,000 cap, however much cash there is.
        var result = await RunAsync(data, strategy, Settings(cash: 50_000_000m));

        Assert.Empty(result.Fills);
        var rejected = Assert.Single(result.RejectedOrders);
        Assert.Equal(RejectionStage.RiskGuard, rejected.Stage);
        Assert.Contains("exceeds cap", rejected.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheKillSwitch_StopsEveryOrder()
    {
        var data = FlatDay(Wednesday, 10_000, "09:00", "09:01", "09:02");
        var settings = Settings() with { Risk = new RiskConfig { TradingEnabled = false } };

        var result = await RunAsync(data, new ScriptedStrategy(c => Buy(c, 1)), settings);

        Assert.Empty(result.Fills);
        Assert.Equal(3, result.RejectedOrders.Count);
        Assert.All(result.RejectedOrders, r => Assert.Contains("kill switch", r.Reason, StringComparison.OrdinalIgnoreCase));
        Assert.Equal(1_000_000m, result.Days[0].EndEquity);
    }

    [Fact]
    public async Task AfterTheDailyLossLimitIsHit_NewOrdersAreRefused()
    {
        var data = new InMemoryMinuteBarSource().Add(A, Wednesday,
        [
            Flat(A, Wednesday, "09:00", 10_000),
            Flat(A, Wednesday, "09:01", 10_000),
            Flat(A, Wednesday, "09:02", 10_000), // the sell is decided here, while the loss is still small
            Flat(A, Wednesday, "09:03", 9_500),  // ...and fills here, after a 5% drop
            Flat(A, Wednesday, "09:04", 9_500),
            Flat(A, Wednesday, "09:05", 9_500)
        ]);
        var strategy = ScriptedStrategy.At(new()
        {
            ["09:00"] = c => Buy(c, 50),
            ["09:02"] = c => Sell(c, 50),
            ["09:04"] = c => Buy(c, 1)
        });
        var settings = Settings() with { Risk = new RiskConfig { MaxDailyLoss = 20_000m } };

        var result = await RunAsync(data, strategy, settings);

        // Buy 50 at 10,010, sell 50 at 9,490: gross -26,000, and costs on top. Realized loss is past -20,000.
        Assert.Equal(2, result.Fills.Count);
        Assert.True(result.Trades[0].NetPnL < -20_000m);
        var rejected = Assert.Single(result.RejectedOrders);
        Assert.Equal(RejectionStage.RiskGuard, rejected.Stage);
        Assert.Contains("Daily loss limit", rejected.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PastTheDailyLossLimit_TheExitStillGoesThrough_AndOnlyNewBuysAreBlocked()
    {
        // Until this change RiskGuard refused sells too once realized + unrealized loss was
        // past the limit (the test here was "..._AndBlocksEvenTheExit"). A loss limit that
        // keeps a losing position open does the opposite of what it is for, so it now stops
        // new buys only. The same RiskGuard runs live.
        var data = new InMemoryMinuteBarSource().Add(A, Wednesday,
        [
            Flat(A, Wednesday, "09:00", 10_000),
            Flat(A, Wednesday, "09:01", 10_000),
            Flat(A, Wednesday, "09:02", 9_000),
            Flat(A, Wednesday, "09:03", 9_000),
            Flat(A, Wednesday, "09:04", 9_000),
            Flat(A, Wednesday, "09:05", 9_000)
        ]);
        var strategy = ScriptedStrategy.At(new()
        {
            ["09:00"] = c => Buy(c, 50),
            ["09:02"] = c => Sell(c, 50),   // 50 x (9,000 - 10,010) = -50,500 unrealized: past the limit
            ["09:04"] = c => Buy(c, 10)     // the loss is realized by now: still past the limit
        });
        var settings = Settings() with { Risk = new RiskConfig { MaxDailyLoss = 20_000m } };

        var result = await RunAsync(data, strategy, settings);

        // The sell was allowed and filled on the next bar, one tick below its open.
        Assert.Equal([OrderSide.Buy, OrderSide.Sell], result.Fills.Select(f => f.Side));
        Assert.Equal(8_990m, result.Fills[1].Price);
        Assert.Equal(0, result.Days[0].OpenPositions);

        // The buy after it was not.
        var rejected = Assert.Single(result.RejectedOrders);
        Assert.Equal(OrderSide.Buy, rejected.Side);
        Assert.Equal(RejectionStage.RiskGuard, rejected.Stage);
        Assert.Contains("Daily loss limit", rejected.Reason, StringComparison.Ordinal);
        Assert.Contains("New buys are blocked; sells are not", rejected.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheOrderCountLimits_ApplyInTheBacktestToo_AndStopBuysOnly()
    {
        var bars = Enumerable.Range(0, 12).Select(i => Flat(A, Wednesday, $"09:{i:00}", 10_000)).ToList();
        var data = new InMemoryMinuteBarSource().Add(A, Wednesday, bars);

        // Buy one share on every even bar, sell it on every odd one.
        var strategy = new ScriptedStrategy(c => c.LastBar.Time.Minute % 2 == 0 ? Buy(c, 1) : Sell(c, 1));
        var settings = Settings() with { Risk = new RiskConfig { MaxOrdersPerDay = 5, DuplicateOrderCooldown = TimeSpan.Zero } };

        var result = await RunAsync(data, strategy, settings);

        // Orders 1 to 5 go out (buy, sell, buy, sell, buy). After that every buy is
        // refused, and the one sell that still has something to sell goes through.
        var refusedBuys = result.RejectedOrders.Where(r => r.Stage == RejectionStage.RiskGuard).ToList();
        Assert.NotEmpty(refusedBuys);
        Assert.All(refusedBuys, r =>
        {
            Assert.Equal(OrderSide.Buy, r.Side);
            Assert.Contains("Daily order limit reached (", r.Reason, StringComparison.Ordinal);
        });
        Assert.Equal(3, result.Fills.Count(f => f.Side == OrderSide.Buy));
        Assert.Equal(3, result.Fills.Count(f => f.Side == OrderSide.Sell));
        Assert.Equal(0, result.Days[0].OpenPositions);
    }

    [Fact]
    public async Task OnAWeekend_RiskGuardRefusesEverything()
    {
        var saturday = new DateOnly(2026, 12, 19);
        var data = FlatDay(saturday, 10_000, "09:00", "09:01");

        var result = await RunAsync(data, new ScriptedStrategy(c => Buy(c, 1)), Settings());

        Assert.Empty(result.Fills);
        Assert.All(result.RejectedOrders, r => Assert.Contains("Market is closed", r.Reason, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Flatten_SellsEverythingOnTheBarAfterTheFlattenTime_AndStopsCallingTheRule()
    {
        var data = FlatDay(Wednesday, 10_000, "15:05", "15:06", "15:13", "15:14", "15:15", "15:16");
        var strategy = ScriptedStrategy.At(new() { ["15:05"] = c => Buy(c, 10) });

        var result = await RunAsync(data, strategy, Settings(flatten: true));

        // The 15:14 bar closes at 15:15, the flatten time: sell at the 15:15 open minus a tick.
        Assert.Equal(2, result.Fills.Count);
        var sell = result.Fills[1];
        Assert.Equal(FillKind.Flatten, sell.Kind);
        Assert.Equal(T("15:15"), sell.SignalTime);
        Assert.Equal(T("15:15"), sell.Time);
        Assert.Equal(9_990m, sell.Price);
        Assert.Equal(0, result.Days[0].OpenPositions);

        // The rule was called for 15:05, 15:06 and 15:13 only: not for the bar that triggered the flatten or later.
        Assert.Equal([T("15:05"), T("15:06"), T("15:13")], strategy.Contexts.Select(c => c.LastBar.Time));
    }

    [Fact]
    public async Task Flatten_WithNoLaterBar_SellsAtTheLastCloseMovedAgainstTheSale_AndMarksIt()
    {
        var data = FlatDay(Wednesday, 10_000, "15:05", "15:06", "15:14");
        var strategy = ScriptedStrategy.At(new() { ["15:05"] = c => Buy(c, 10) });

        var result = await RunAsync(data, strategy, Settings(flatten: true));

        var sell = result.Fills[1];
        Assert.Equal(FillKind.FlattenAtLastClose, sell.Kind);
        Assert.Equal(T("15:14"), sell.Time);
        Assert.Equal(10_000m, sell.ReferencePrice);
        Assert.Equal(9_990m, sell.Price);
        Assert.Equal(0, result.Days[0].OpenPositions);
        Assert.Equal(1, BacktestSummary.From(result).FlattenAtLastCloseFills);
    }

    [Fact]
    public async Task Flatten_AlsoClosesPositions_WhenTheDataEndsBeforeTheFlattenTime()
    {
        var data = FlatDay(Wednesday, 10_000, "09:00", "09:01", "09:02");
        var strategy = ScriptedStrategy.At(new() { ["09:00"] = c => Buy(c, 10) });

        var result = await RunAsync(data, strategy, Settings(flatten: true));

        Assert.Equal(FillKind.FlattenAtLastClose, result.Fills[1].Kind);
        Assert.Equal(0, result.Days[0].OpenPositions);
    }

    [Fact]
    public async Task Flatten_CancelsOrdersThatHaveNotFilled()
    {
        var data = new InMemoryMinuteBarSource()
            .Add(A, Wednesday, [Flat(A, Wednesday, "15:05", 10_000), Flat(A, Wednesday, "15:16", 10_000)])
            .Add(B, Wednesday, [Flat(B, Wednesday, "15:05", 5_000), Flat(B, Wednesday, "15:14", 5_000), Flat(B, Wednesday, "15:16", 5_000)]);
        var strategy = new ScriptedStrategy(c => c.Symbol == A && c.LastBar.Time == T("15:05") ? Buy(c, 10) : null);

        var result = await RunAsync(data, strategy, Settings(flatten: true), new FixedWatchlist([A, B]));

        // A's buy waits for A's next bar (15:16). B's 15:14 bar closes at 15:15: flatten cancels the buy first.
        Assert.Empty(result.Fills);
        var cancelled = Assert.Single(result.RejectedOrders);
        Assert.Equal(RejectionStage.Expired, cancelled.Stage);
        Assert.Contains("flatten", cancelled.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task WithoutFlatten_APositionIsCarriedAndMarkedAtEachDaysLastClose()
    {
        var data = new InMemoryMinuteBarSource()
            .Add(A, Wednesday, [Flat(A, Wednesday, "09:00", 10_000), Flat(A, Wednesday, "09:01", 10_000)])
            .Add(A, Thursday, [Flat(A, Thursday, "09:00", 10_400), Flat(A, Thursday, "09:01", 10_500)]);
        var strategy = new ScriptedStrategy(c => c.Position is null ? Buy(c, 10) : null);

        var result = await RunAsync(data, strategy, Settings(), new FixedWatchlist([]));
        Assert.Empty(result.Fills); // nothing watched, nothing done

        result = await RunAsync(data, strategy, Settings());

        // Wednesday: buy 10 at 10,010 (+51 commission). Marked at 10,000: 1,000,000 - 100,151 + 100,000.
        Assert.Equal(999_849m, result.Days[0].EndEquity);
        Assert.Equal(1, result.Days[0].OpenPositions);

        // Thursday: still held, marked at the last close 10,500: +5,000.
        Assert.Equal(999_849m, result.Days[1].StartEquity);
        Assert.Equal(1_004_849m, result.Days[1].EndEquity);
        Assert.Single(result.Fills);
    }

    [Fact]
    public async Task ALimitBuy_FillsAtTheLimitOnlyWhenTheNextBarTradesThroughIt()
    {
        var data = new InMemoryMinuteBarSource().Add(A, Wednesday,
        [
            Flat(A, Wednesday, "09:00", 10_000),
            Bar(A, Wednesday, "09:01", 10_000, 10_050, 9_950, 10_000),  // low 9,950: only touches a 9,950 limit
            Bar(A, Wednesday, "09:02", 10_000, 10_050, 9_940, 10_000),  // low 9,940: trades through it
            Flat(A, Wednesday, "09:03", 10_000)
        ]);
        var strategy = ScriptedStrategy.At(new()
        {
            ["09:00"] = c => Buy(c, 10, limit: 9_950),
            ["09:01"] = c => Buy(c, 10, limit: 9_950)
        });

        var result = await RunAsync(data, strategy, Settings());

        // First order: the next bar only touched 9,950, so it lapsed. Second: filled at exactly 9,950.
        var expired = Assert.Single(result.RejectedOrders);
        Assert.Equal(RejectionStage.Expired, expired.Stage);
        var fill = Assert.Single(result.Fills);
        Assert.Equal(T("09:02"), fill.Time);
        Assert.Equal(9_950m, fill.Price);
        Assert.Equal(0m, fill.SpreadSlippageCost);
    }

    [Fact]
    public async Task AMarketableLimitOrder_FillsLikeAMarketOrderButNeverWorseThanItsLimit()
    {
        var data = new InMemoryMinuteBarSource().Add(A, Wednesday,
        [
            Flat(A, Wednesday, "09:00", 10_000),
            Flat(A, Wednesday, "09:01", 10_000),
            Flat(A, Wednesday, "09:02", 10_000),
            Flat(A, Wednesday, "09:03", 10_000),
            Flat(A, Wednesday, "09:04", 10_000)
        ]);
        var strategy = ScriptedStrategy.At(new()
        {
            ["09:00"] = c => Buy(c, 10, limit: 10_100),  // open 10,000 is under the limit: 10,010
            ["09:01"] = c => Buy(c, 10, limit: 10_000),  // open equals the limit: capped at 10,000
            ["09:02"] = c => Sell(c, 10, limit: 9_900),  // open above the limit: 9,990
            ["09:03"] = c => Sell(c, 10, limit: 10_000)  // open equals the limit: floored at 10,000
        });

        var result = await RunAsync(data, strategy, Settings());

        Assert.Equal([10_010m, 10_000m, 9_990m, 10_000m], result.Fills.Select(f => f.Price));
        Assert.Empty(result.RejectedOrders);
    }

    [Fact]
    public async Task ALimitPriceOffTheTickGrid_IsRefused()
    {
        var data = FlatDay(Wednesday, 10_000, "09:00", "09:01");
        var strategy = ScriptedStrategy.At(new() { ["09:00"] = c => Buy(c, 1, limit: 10_005) });

        var result = await RunAsync(data, strategy, Settings());

        Assert.Empty(result.Fills);
        Assert.Contains("tick grid", Assert.Single(result.RejectedOrders).Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task BarsOutsideTheRegularSession_AreNotUsed()
    {
        var data = FlatDay(Wednesday, 10_000, "08:59", "09:00", "09:01", "15:30", "15:31");
        var strategy = new ScriptedStrategy(_ => null);

        var result = await RunAsync(data, strategy, Settings());

        Assert.Equal([T("09:00"), T("09:01"), T("15:30")], strategy.Contexts.Select(c => c.LastBar.Time));
        Assert.Contains(result.Notes, n => n.Contains("정규장 시간 밖의 봉 2개", StringComparison.Ordinal));
    }

    [Fact]
    public async Task PreviousClose_ComesFromThePrecedingDateInTheData_OrIsUnknown()
    {
        var data = new InMemoryMinuteBarSource()
            .Add(A, Wednesday, [Flat(A, Wednesday, "09:00", 10_000), Flat(A, Wednesday, "15:19", 10_250)])
            .Add(A, Thursday, [Flat(A, Thursday, "09:00", 10_300)]);
        var strategy = new ScriptedStrategy(_ => null);

        await RunAsync(data, strategy, Settings());

        Assert.Null(strategy.Contexts[0].Session.PreviousClose);   // first day in the data
        Assert.Equal(10_250m, strategy.Contexts[^1].Session.PreviousClose);
    }

    [Fact]
    public async Task DateRange_LimitsTheDaysThatRun()
    {
        var data = new InMemoryMinuteBarSource()
            .Add(A, Wednesday, [Flat(A, Wednesday, "09:00", 10_000)])
            .Add(A, Thursday, [Flat(A, Thursday, "09:00", 10_000)]);

        var result = await RunAsync(data, new ScriptedStrategy(_ => null), Settings() with { From = Thursday, To = Thursday });

        Assert.Equal(Thursday, Assert.Single(result.Days).Date);
    }

    [Fact]
    public void Settings_AreValidated()
    {
        var data = new InMemoryMinuteBarSource();
        var watch = new AllDataSymbolsWatchlist();

        Assert.Throws<ArgumentException>(() => new BacktestEngine(data, watch, Settings(cash: 0m)));
        Assert.Throws<ArgumentException>(() => new BacktestEngine(data, watch, Settings() with { Costs = new CostSettings { CommissionRate = -0.1m } }));
        Assert.Throws<ArgumentException>(() => new BacktestEngine(data, watch, Settings() with { Fills = new FillSettings { SpreadTicks = -1 } }));
        Assert.Throws<ArgumentException>(() => new BacktestEngine(data, watch, Settings() with { FlattenAt = new TimeOnly(16, 0) }));
        Assert.Throws<ArgumentException>(() => new BacktestEngine(data, watch, Settings() with { From = Thursday, To = Wednesday }));
    }
}
