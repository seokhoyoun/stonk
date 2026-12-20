using Stonk.Core.Interfaces;
using Stonk.Core.MarketData;
using Stonk.Core.Models;
using Stonk.Core.Risk;
using Stonk.Tests.TestDoubles;

namespace Stonk.Tests;

public sealed class RiskGuardTests
{
    private static RiskConfig CreateDefaultConfig() => new()
    {
        TradingEnabled = true,
        MaxSingleOrderAmount = 1_000_000m,
        MaxDailyLoss = 100_000m,
        DuplicateOrderCooldown = TimeSpan.FromSeconds(10),
        MarketSession = new MarketSessionConfig
        {
            TimeZoneId = "Asia/Seoul",
            MarketOpenTime = new TimeOnly(9, 0),
            NewEntryCutoffTime = new TimeOnly(15, 10),
            MarketCloseTime = new TimeOnly(15, 30),
            AllowWeekends = false
        }
    };

    // 2026-12-16 is a Wednesday.
    private static FakeTimeProvider CreateWeekdayKst(int hour, int minute, int second = 0) =>
        FakeTimeProvider.FromKst(2026, 12, 16, hour, minute, second);

    [Fact]
    public void KillSwitchDisabled_RejectsOrder()
    {
        var config = CreateDefaultConfig();
        config.TradingEnabled = false;

        var guard = new RiskGuard(config, CreateWeekdayKst(10, 0));
        var order = new OrderRequest("005930", OrderSide.Buy, OrderType.Limit, 1, 70_000m);

        var result = guard.EvaluateOrder(order, 70_000m, 0m, 0m);

        Assert.False(result.IsAllowed);
        Assert.Contains("kill switch", result.RejectionReason, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(8, 59, 59, false)]
    [InlineData(9, 0, 0, true)]
    [InlineData(12, 30, 0, true)]
    [InlineData(15, 9, 59, true)]
    [InlineData(15, 30, 1, false)]
    public void MarketHours_WeekdayRegularSession_EnforcedForBuyOrders(
        int hour,
        int minute,
        int second,
        bool expectedAllowed)
    {
        var guard = new RiskGuard(CreateDefaultConfig(), CreateWeekdayKst(hour, minute, second));
        var order = new OrderRequest("005930", OrderSide.Buy, OrderType.Limit, 1, 70_000m);

        var result = guard.EvaluateOrder(order, 70_000m, 0m, 0m);

        Assert.Equal(expectedAllowed, result.IsAllowed);
    }

    [Fact]
    public void NewEntryCutoff_BlocksBuyButAllowsSellUntilMarketClose()
    {
        // 15:15 KST is after the 15:10 new-entry cutoff, but before 15:30 close.
        var guard = new RiskGuard(CreateDefaultConfig(), CreateWeekdayKst(15, 15));

        var buyOrder = new OrderRequest("005930", OrderSide.Buy, OrderType.Limit, 1, 70_000m);
        var sellOrder = new OrderRequest("005930", OrderSide.Sell, OrderType.Limit, 1, 70_000m);

        var buyResult = guard.EvaluateOrder(buyOrder, 70_000m, 0m, 0m);
        var sellResult = guard.EvaluateOrder(sellOrder, 70_000m, 0m, 0m);

        Assert.False(buyResult.IsAllowed);
        Assert.Contains("cutoff", buyResult.RejectionReason, StringComparison.OrdinalIgnoreCase);
        Assert.True(sellResult.IsAllowed);
    }

    [Fact]
    public void Weekend_MarketClosed_RejectsOrder()
    {
        // 2026-12-19 is a Saturday.
        var saturday = FakeTimeProvider.FromKst(2026, 12, 19, 10, 30);
        var guard = new RiskGuard(CreateDefaultConfig(), saturday);
        var order = new OrderRequest("005930", OrderSide.Buy, OrderType.Limit, 1, 70_000m);

        Assert.False(guard.IsMarketOpen());
        var result = guard.EvaluateOrder(order, 70_000m, 0m, 0m);
        Assert.False(result.IsAllowed);
    }

    [Fact]
    public void MaxSingleOrderAmount_EnforcedForLimitAndMarketOrders()
    {
        var guard = new RiskGuard(CreateDefaultConfig(), CreateWeekdayKst(10, 0));

        // 10 * 100,000 = 1,000,000 (at cap -> allowed)
        var allowedLimit = new OrderRequest("005930", OrderSide.Buy, OrderType.Limit, 10, 100_000m);
        Assert.True(guard.EvaluateOrder(allowedLimit, 100_000m, 0m, 0m).IsAllowed);

        // 11 * 100,000 = 1,100,000 (above cap -> rejected)
        var oversizedLimit = new OrderRequest("005930", OrderSide.Buy, OrderType.Limit, 11, 100_000m);
        var limitResult = guard.EvaluateOrder(oversizedLimit, 100_000m, 0m, 0m);
        Assert.False(limitResult.IsAllowed);
        Assert.Contains("exceeds cap", limitResult.RejectionReason, StringComparison.OrdinalIgnoreCase);

        // Market order evaluated against referencePrice (20 * 60,000 = 1,200,000 -> rejected)
        var oversizedMarket = new OrderRequest("005930", OrderSide.Buy, OrderType.Market, 20, 0m);
        var marketResult = guard.EvaluateOrder(oversizedMarket, 60_000m, 0m, 0m);
        Assert.False(marketResult.IsAllowed);
    }

    [Theory]
    [InlineData(-100_000, 0, false)]      // Realized loss hits limit
    [InlineData(0, -100_000, false)]      // Unrealized loss hits limit
    [InlineData(-60_000, -45_000, false)] // Combined loss breaches limit
    [InlineData(-60_000, -39_999, true)]  // Combined loss within limit
    [InlineData(50_000, -100_000, true)]  // Net PnL is -50,000 (within limit)
    public void MaxDailyLoss_EnforcesCombinedRealizedAndUnrealizedPnL(
        decimal realizedPnL,
        decimal unrealizedPnL,
        bool expectedAllowed)
    {
        var guard = new RiskGuard(CreateDefaultConfig(), CreateWeekdayKst(10, 0));
        var order = new OrderRequest("005930", OrderSide.Buy, OrderType.Limit, 1, 70_000m);

        var result = guard.EvaluateOrder(order, 70_000m, realizedPnL, unrealizedPnL);

        Assert.Equal(expectedAllowed, result.IsAllowed);
    }

    [Theory]
    [InlineData(-100_000, 0)]
    [InlineData(0, -100_000)]
    [InlineData(-500_000, -500_000)]
    public void PastTheDailyLossLimit_ASellIsStillAllowed(decimal realizedPnL, decimal unrealizedPnL)
    {
        // The limit is there to stop the loss from growing. Refusing the exit would keep the losing position open.
        var guard = new RiskGuard(CreateDefaultConfig(), CreateWeekdayKst(10, 0));
        var sell = new OrderRequest("005930", OrderSide.Sell, OrderType.Market, 10);
        var buy = new OrderRequest("005930", OrderSide.Buy, OrderType.Limit, 1, 70_000m);

        Assert.True(guard.EvaluateOrder(sell, 70_000m, realizedPnL, unrealizedPnL).IsAllowed);

        var refusedBuy = guard.EvaluateOrder(buy, 70_000m, realizedPnL, unrealizedPnL);
        Assert.False(refusedBuy.IsAllowed);
        Assert.Contains("New buys are blocked; sells are not", refusedBuy.RejectionReason, StringComparison.Ordinal);
    }

    [Fact]
    public void TheDailyOrderLimit_CountsBuysAndSells_AndStopsNewBuysOnly()
    {
        var config = CreateDefaultConfig();
        config.MaxOrdersPerDay = 3;
        config.MaxOrdersPerMinute = 0;
        config.DuplicateOrderCooldown = TimeSpan.Zero;
        var time = CreateWeekdayKst(10, 0);
        var guard = new RiskGuard(config, time);
        var buy = new OrderRequest("005930", OrderSide.Buy, OrderType.Limit, 1, 70_000m);
        var sell = new OrderRequest("005930", OrderSide.Sell, OrderType.Limit, 1, 70_000m);

        foreach (var order in new[] { buy, sell, buy })
        {
            Assert.True(guard.EvaluateOrder(order, 70_000m, 0m, 0m).IsAllowed);
            guard.RecordOrderSubmission(order.Symbol, order.Side);
            time.Advance(TimeSpan.FromMinutes(5));
        }

        var refused = guard.EvaluateOrder(buy, 70_000m, 0m, 0m);
        Assert.False(refused.IsAllowed);
        Assert.Contains("Daily order limit reached (3 orders today, limit 3)", refused.RejectionReason, StringComparison.Ordinal);
        Assert.True(guard.EvaluateOrder(sell, 70_000m, 0m, 0m).IsAllowed); // a position can still be closed

        // The next trading day starts from zero.
        time.SetKst(2026, 12, 17, 9, 30);
        Assert.True(guard.EvaluateOrder(buy, 70_000m, 0m, 0m).IsAllowed);
    }

    [Fact]
    public void ThePerMinuteOrderLimit_LooksAtTheLast60Seconds()
    {
        var config = CreateDefaultConfig();
        config.MaxOrdersPerMinute = 2;
        config.DuplicateOrderCooldown = TimeSpan.Zero;
        var time = CreateWeekdayKst(10, 0);
        var guard = new RiskGuard(config, time);
        var buy = new OrderRequest("005930", OrderSide.Buy, OrderType.Limit, 1, 70_000m);

        guard.RecordOrderSubmission("005930", OrderSide.Buy);
        time.Advance(TimeSpan.FromSeconds(20));
        guard.RecordOrderSubmission("000660", OrderSide.Sell);

        var refused = guard.EvaluateOrder(buy, 70_000m, 0m, 0m);
        Assert.False(refused.IsAllowed);
        Assert.Contains("Per-minute order limit reached (2 orders in the last 60s, limit 2)", refused.RejectionReason, StringComparison.Ordinal);
        Assert.True(guard.EvaluateOrder(buy with { Side = OrderSide.Sell }, 70_000m, 0m, 0m).IsAllowed);

        // 61 seconds after the first order only one is left in the window.
        time.Advance(TimeSpan.FromSeconds(41));
        Assert.True(guard.EvaluateOrder(buy, 70_000m, 0m, 0m).IsAllowed);
    }

    [Fact]
    public void TheOrderLimits_AreOffWhenSetToZero_AndOnByDefault()
    {
        var defaults = new RiskConfig();
        Assert.Equal(100, defaults.MaxOrdersPerDay);
        Assert.Equal(10, defaults.MaxOrdersPerMinute);

        var config = CreateDefaultConfig();
        config.MaxOrdersPerDay = 0;
        config.MaxOrdersPerMinute = 0;
        config.DuplicateOrderCooldown = TimeSpan.Zero;
        var guard = new RiskGuard(config, CreateWeekdayKst(10, 0));
        for (var i = 0; i < 500; i++)
        {
            guard.RecordOrderSubmission("005930", OrderSide.Buy);
        }

        Assert.True(guard.EvaluateOrder(new OrderRequest("005930", OrderSide.Buy, OrderType.Limit, 1, 70_000m), 70_000m, 0m, 0m).IsAllowed);
    }

    [Fact]
    public void OrdersPutBackAfterARestart_CountAndCoolDownAsIfTheProgramHadNeverStopped()
    {
        var config = CreateDefaultConfig();
        config.MaxOrdersPerDay = 2;
        var time = CreateWeekdayKst(10, 0, 0);
        var buy = new OrderRequest("005930", OrderSide.Buy, OrderType.Limit, 1, 70_000m);

        // A new process: the order records say two orders went out today, the last one four seconds ago.
        var restarted = new RiskGuard(config, time);
        restarted.RecordOrderSubmission("005930", OrderSide.Buy, time.GetUtcNow().AddHours(-1));
        restarted.RecordOrderSubmission("005930", OrderSide.Sell, time.GetUtcNow().AddSeconds(-4));

        Assert.Contains("Daily order limit reached", restarted.EvaluateOrder(buy, 70_000m, 0m, 0m).RejectionReason, StringComparison.Ordinal);
        Assert.Contains("cooldown", restarted.EvaluateOrder(buy with { Side = OrderSide.Sell }, 70_000m, 0m, 0m).RejectionReason, StringComparison.OrdinalIgnoreCase);

        // Yesterday's orders are not today's.
        var nextDay = new RiskGuard(config, time);
        nextDay.RecordOrderSubmission("005930", OrderSide.Buy, time.GetUtcNow().AddDays(-1));
        nextDay.RecordOrderSubmission("005930", OrderSide.Buy, time.GetUtcNow().AddDays(-1));
        Assert.True(nextDay.EvaluateOrder(buy, 70_000m, 0m, 0m).IsAllowed);
    }

    [Fact]
    public void DuplicateOrderCooldown_BlocksSameSymbolAndSideUntilWindowExpires()
    {
        var time = CreateWeekdayKst(10, 0, 0);
        var guard = new RiskGuard(CreateDefaultConfig(), time);

        var buySamsung = new OrderRequest("005930", OrderSide.Buy, OrderType.Limit, 1, 70_000m);
        var sellSamsung = new OrderRequest("005930", OrderSide.Sell, OrderType.Limit, 1, 70_000m);
        var buySkHynix = new OrderRequest("000660", OrderSide.Buy, OrderType.Limit, 1, 200_000m);

        Assert.True(guard.EvaluateOrder(buySamsung, 70_000m, 0m, 0m).IsAllowed);
        guard.RecordOrderSubmission(buySamsung.Symbol, buySamsung.Side);

        // 5 seconds later: same symbol & side blocked, opposite side and other symbol allowed.
        time.Advance(TimeSpan.FromSeconds(5));
        var duplicateResult = guard.EvaluateOrder(buySamsung, 70_000m, 0m, 0m);
        Assert.False(duplicateResult.IsAllowed);
        Assert.Contains("cooldown", duplicateResult.RejectionReason, StringComparison.OrdinalIgnoreCase);

        Assert.True(guard.EvaluateOrder(sellSamsung, 70_000m, 0m, 0m).IsAllowed);
        Assert.True(guard.EvaluateOrder(buySkHynix, 200_000m, 0m, 0m).IsAllowed);

        // After total 10 seconds elapsed: allowed again.
        time.Advance(TimeSpan.FromSeconds(5));
        Assert.True(guard.EvaluateOrder(buySamsung, 70_000m, 0m, 0m).IsAllowed);
    }

    [Fact]
    public void InvalidQuantityOrPrice_Rejected()
    {
        var guard = new RiskGuard(CreateDefaultConfig(), CreateWeekdayKst(10, 0));

        var zeroQty = new OrderRequest("005930", OrderSide.Buy, OrderType.Limit, 0, 70_000m);
        Assert.False(guard.EvaluateOrder(zeroQty, 70_000m, 0m, 0m).IsAllowed);

        var zeroLimitPrice = new OrderRequest("005930", OrderSide.Buy, OrderType.Limit, 1, 0m);
        Assert.False(guard.EvaluateOrder(zeroLimitPrice, 70_000m, 0m, 0m).IsAllowed);
    }

    // Days of KrxSessionDays: 2026-11-19 is a CSAT day (10:00-16:30), 2027-01-04 the year's first trading day
    // (10:00-15:30), 2026-12-16 an ordinary Wednesday (09:00-15:30). The clock goes to the day's close; a late open is
    // the exchange calendar's to give (here as the broker's calendar would report the day).
    [Theory]
    [InlineData("2026-12-16", 8, 59, false, false)]
    [InlineData("2026-12-16", 9, 0, true, true)]
    [InlineData("2026-12-16", 15, 30, true, true)]
    [InlineData("2026-12-16", 15, 31, false, false)]
    [InlineData("2026-12-16", 16, 0, false, false)]
    [InlineData("2026-11-19", 9, 30, true, false)]
    [InlineData("2026-11-19", 10, 0, true, true)]
    [InlineData("2026-11-19", 15, 31, true, true)]
    [InlineData("2026-11-19", 16, 30, true, true)]
    [InlineData("2026-11-19", 16, 31, false, false)]
    [InlineData("2027-01-04", 9, 0, true, false)]
    [InlineData("2027-01-04", 9, 59, true, false)]
    [InlineData("2027-01-04", 10, 0, true, true)]
    [InlineData("2027-01-04", 15, 30, true, true)]
    [InlineData("2027-01-04", 15, 31, false, false)]
    public void SessionHours_FollowTheDaysOwnHours_OrdinaryCsatAndFirstDayOfTheYear(string date, int hour, int minute, bool clock, bool open)
    {
        var day = DateOnly.Parse(date, System.Globalization.CultureInfo.InvariantCulture);
        var hours = KrxSessionDays.For(day);
        var calendar = new FakeCalendar();
        calendar.Days[day] = new TradingDay(day, TradingDayStatus.Open, hours.Open, hours.Close);
        var time = FakeTimeProvider.FromKst(day.Year, day.Month, day.Day, hour, minute);
        var guard = new RiskGuard(CreateDefaultConfig(), time, calendar);
        var sell = new OrderRequest("005930", OrderSide.Sell, OrderType.Limit, 1, 70_000m);

        Assert.Equal(clock, guard.IsWithinSessionHours());
        Assert.Equal(open, guard.IsMarketOpen());
        Assert.Equal(open, guard.EvaluateOrder(sell, 70_000m, 0m, 0m).IsAllowed);

        // Without a calendar (a backtest) only the clock counts: the close moves, the open does not.
        Assert.Equal(clock, new RiskGuard(CreateDefaultConfig(), time).IsMarketOpen());
    }

    [Fact]
    public void OnACsatDay_TheCutoffStaysAt1510_AndTheClosedMessageNamesTheDaysHours()
    {
        var time = FakeTimeProvider.FromKst(2026, 11, 19, 15, 20);
        var guard = new RiskGuard(CreateDefaultConfig(), time);
        var buy = new OrderRequest("005930", OrderSide.Buy, OrderType.Limit, 1, 70_000m);

        // New buys stop at the configured 15:10 as on any day (the backtest keeps it too); sells go on to 16:30.
        Assert.Contains("cutoff 15:10", guard.EvaluateOrder(buy, 70_000m, 0m, 0m).RejectionReason, StringComparison.Ordinal);
        Assert.True(guard.EvaluateOrder(buy with { Side = OrderSide.Sell }, 70_000m, 0m, 0m).IsAllowed);

        time.SetKst(2026, 11, 19, 16, 45);
        Assert.Contains("Regular session is 10:00-16:30", guard.EvaluateOrder(buy with { Side = OrderSide.Sell }, 70_000m, 0m, 0m).RejectionReason, StringComparison.Ordinal);
        time.SetKst(2026, 12, 16, 16, 45);
        Assert.Contains("Regular session is 09:00-15:30", guard.EvaluateOrder(buy with { Side = OrderSide.Sell }, 70_000m, 0m, 0m).RejectionReason, StringComparison.Ordinal);
    }

    [Fact]
    public void OnACsatDay_TheExchangeCalendarStillNarrows_AndOtherConfiguredHoursAreKept()
    {
        var calendar = new FakeCalendar();
        var csat = new DateOnly(2026, 11, 19);
        var time = FakeTimeProvider.FromKst(2026, 11, 19, 16, 0);

        calendar.Days[csat] = new TradingDay(csat, TradingDayStatus.Open, new TimeOnly(10, 0), new TimeOnly(16, 30));
        Assert.True(new RiskGuard(CreateDefaultConfig(), time, calendar).IsMarketOpen());

        // The calendar's hours narrow the day's hours, never widen them.
        calendar.Days[csat] = new TradingDay(csat, TradingDayStatus.Open, new TimeOnly(9, 0), new TimeOnly(15, 30));
        Assert.False(new RiskGuard(CreateDefaultConfig(), time, calendar).IsMarketOpen());

        // Someone who configured other hours meant them: the table is not used.
        var config = CreateDefaultConfig();
        config.MarketSession.MarketCloseTime = new TimeOnly(15, 0);
        Assert.False(new RiskGuard(config, time).IsWithinSessionHours());
        Assert.Equal((new TimeOnly(9, 0), new TimeOnly(15, 0)), config.MarketSession.HoursOn(csat));
    }
}
