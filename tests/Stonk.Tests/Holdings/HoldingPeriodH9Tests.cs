using System.Text.Json;
using Stonk.Core.MarketData;
using Stonk.Core.Models;
using Stonk.Core.Risk;
using Stonk.Core.Trading;
using Stonk.Core.Trading.Simulation;
using Stonk.Tests.Backtest;
using Stonk.Tests.TestDoubles;
using static Stonk.Tests.Backtest.BacktestTestKit;

namespace Stonk.Tests.Holdings;

/// <summary>
/// docs/holding-period.md H9: the risk guard's limits of multi-day holdings (held symbols, one symbol's weight, the
/// multi-day total), the daily loss limit counted from yesterday's close for a multi-day holding, and the holding fields
/// the shared account keeps (yesterday's close, days held, days without a bar). Every limit refuses buys only; a sell is
/// never refused, and with same-day holdings only every number is what it was before H9. Every price here is made up.
/// </summary>
public sealed class HoldingPeriodH9Tests
{
    private const string A = "005930";
    private const string B = "000660";
    private const string C = "035420";

    private static readonly DateOnly Friday = new(2026, 12, 18);

    private static RiskConfig Config(Action<RiskConfig>? change = null)
    {
        var config = new RiskConfig
        {
            MaxSingleOrderAmount = 100_000_000m,
            MaxDailyLoss = 100_000m,
            MaxOrdersPerDay = 0,
            MaxOrdersPerMinute = 0,
            DuplicateOrderCooldown = TimeSpan.Zero,
            MarketSession = new MarketSessionConfig { TimeZoneId = "Asia/Seoul", AllowWeekends = false }
        };
        change?.Invoke(config);
        return config;
    }

    // Wednesday 2026-12-16 10:00 KST: the market is open and new buys are allowed.
    private static RiskGuard Guard(RiskConfig config) => new(config, FakeTimeProvider.FromKst(2026, 12, 16, 10, 0));

    private static OrderRequest Buy(string symbol, int quantity, HoldingStyle holding = HoldingStyle.Days, string? id = null) =>
        new(symbol, OrderSide.Buy, OrderType.Market, quantity, ClientOrderId: id ?? $"buy-{symbol}-{quantity}") { Holding = holding };

    private static OrderRequest Sell(string symbol, int quantity, string? id = null) =>
        new(symbol, OrderSide.Sell, OrderType.Market, quantity, ClientOrderId: id ?? $"sell-{symbol}-{quantity}");

    private static Position Held(string symbol, int quantity, decimal average, decimal price, HoldingStyle? holding) =>
        new(symbol, string.Empty, quantity, average, price, price * quantity, (price - average) * quantity, 0m) { Holding = holding };

    private static AccountBalance Balance(decimal cash, params Position[] positions) =>
        new(cash, cash, cash + positions.Sum(p => p.EvaluationAmount), 0m, positions.Sum(p => p.UnrealizedPnL), positions, DateTimeOffset.UnixEpoch);

    private static SimulatedAccount NewAccount(decimal cash = 10_000_000m) =>
        new(cash, new CostSettings(), new FillSettings { SpreadTicks = 0, SlippageTicks = 0 }, SaleProceedsUse.SameDay);

    /// <summary>Buys (or sells) at <paramref name="price"/> on the next bar, as the backtest and the virtual account fill.</summary>
    private static void Trade(SimulatedAccount account, DateOnly day, string time, OrderRequest request, decimal price)
    {
        account.MarkBar(Flat(request.Symbol, day, time, price));
        var next = T(time).AddMinutes(1);
        Assert.Null(account.Submit(request, day, next, out _, holding: request.Side == OrderSide.Buy ? request.Holding : HoldingStyle.SameDay));
        var fills = account.FillOn(day, next, new Dictionary<string, MinuteBar> { [request.Symbol] = Flat(request.Symbol, day, next.ToString("HH:mm"), price) });
        Assert.IsType<SimulatedFill>(Assert.Single(fills));
    }

    // ---- each limit refuses a multi-day buy, never a sell, and never a same-day buy ----

    public static TheoryData<string> Limits => ["held-positions", "position-weight", "overnight-exposure"];

    [Theory]
    [MemberData(nameof(Limits))]
    public void EachLimit_BlocksAMultiDayBuy_ButNeverASell_NorASameDayBuy(string limit)
    {
        // 10,000,000 won: A (multi-day) 900,000 and B (same-day) 500,000 held, the rest in cash.
        var balance = Balance(8_600_000m, Held(A, 90, 10_000m, 10_000m, HoldingStyle.Days), Held(B, 50, 10_000m, 10_000m, HoldingStyle.SameDay));
        var config = Config(c =>
        {
            c.MaxHeldPositions = limit == "held-positions" ? 2 : 0;
            c.MaxPositionWeightPercent = limit == "position-weight" ? 10m : 0m;
            c.MaxOvernightExposurePercent = limit == "overnight-exposure" ? 15m : 0m;
        });
        var guard = Guard(config);

        // The multi-day buy that crosses the limit: C, 610,000 won (a third symbol; 15.1% overnight).
        // For the weight: A, 200,000 won more makes 1,100,000 = 11%.
        var buy = limit == "position-weight" ? Buy(A, 20) : Buy(C, 61);
        var refused = guard.EvaluateOrder(buy, 10_000m, balance);
        Assert.False(refused.IsAllowed);
        Assert.Contains("multi-day buy", refused.RejectionReason, StringComparison.Ordinal);
        Assert.Contains("sells are not", refused.RejectionReason, StringComparison.Ordinal);

        // A smaller one within the limit goes (a held symbol for the count; 9.9%; 14%).
        var within = limit switch
        {
            "held-positions" => Buy(A, 60),
            "position-weight" => Buy(A, 9),
            _ => Buy(C, 50)
        };
        Assert.True(guard.EvaluateOrder(within, 10_000m, balance).IsAllowed);

        // The same buy as a same-day buy is checked as before H9: allowed.
        Assert.True(guard.EvaluateOrder(buy with { Holding = HoldingStyle.SameDay }, 10_000m, balance).IsAllowed);

        // Sells of everything held are never refused by it.
        Assert.True(guard.EvaluateOrder(Sell(A, 90), 10_000m, balance).IsAllowed);
        Assert.True(guard.EvaluateOrder(Sell(B, 50), 10_000m, balance).IsAllowed);
    }

    [Fact]
    public void TheLimits_CountBuysThatHaveNotFilledYet()
    {
        var config = Config(c =>
        {
            c.MaxHeldPositions = 2;
            c.MaxPositionWeightPercent = 10m;
            c.MaxOvernightExposurePercent = 100m;
        });
        var guard = Guard(config);
        var balance = Balance(10_000_000m) with
        {
            PendingBuys = [new PendingBuy(A, 600_000m, HoldingStyle.Days), new PendingBuy(B, 100_000m, HoldingStyle.SameDay)]
        };

        // Two symbols are being bought: a third is refused, a held one is not.
        Assert.False(guard.EvaluateOrder(Buy(C, 10), 10_000m, balance).IsAllowed);
        Assert.True(guard.EvaluateOrder(Buy(B, 10), 10_000m, balance).IsAllowed);

        // A's waiting 600,000 plus 500,000 more is 11%.
        var weight = guard.EvaluateOrder(Buy(A, 50), 10_000m, balance);
        Assert.False(weight.IsAllowed);
        Assert.Contains("Position weight limit", weight.RejectionReason, StringComparison.Ordinal);
    }

    [Fact]
    public void TheDefaults_AreTheDocumentsNumbers()
    {
        var config = new RiskConfig();
        Assert.Equal(30, config.MaxHeldPositions);
        Assert.Equal(10m, config.MaxPositionWeightPercent);
        Assert.Equal(100m, config.MaxOvernightExposurePercent);
        Assert.Equal(20, config.OrphanHoldingMaxDays);
    }

    [Fact]
    public void WithDefaultLimits_ASameDayBuy_IsDecidedExactlyAsBefore_WhateverTheHoldings()
    {
        // 40 symbols held, one of them 50% of the account: no new limit touches a same-day buy.
        var positions = Enumerable.Range(0, 40).Select(i => Held($"{100000 + i}", 10, 10_000m, 10_000m, HoldingStyle.SameDay)).ToList();
        positions[0] = Held(positions[0].Symbol, 1_000, 10_000m, 10_000m, HoldingStyle.SameDay);
        var balance = Balance(5_000_000m, [.. positions]);
        var config = Config();
        var guard = Guard(config);
        foreach (var quantity in new[] { 1, 100, 1_000 })
        {
            var request = Buy(positions[0].Symbol, quantity, HoldingStyle.SameDay);
            Assert.Equal(guard.EvaluateOrder(request, 10_000m, 0m, balance.UnrealizedPnL), guard.EvaluateOrder(request, 10_000m, balance));
        }
    }

    // ---- the daily loss limit ----

    [Fact]
    public void WithSameDayHoldingsOnly_TheDailyLossIsWhatItWas_RealizedPlusUnrealized_OverDays()
    {
        var account = NewAccount();
        var guard = Guard(Config(c => c.MaxDailyLoss = 30_000m));
        var days = new[] { Wednesday, Thursday, Friday };
        var prices = new[] { 10_000m, 9_700m, 9_650m, 10_150m, 9_900m };
        foreach (var day in days)
        {
            account.StartDay();
            Trade(account, day, "09:00", Buy(A, 30, HoldingStyle.SameDay, $"a-{day}"), 10_000m);
            Trade(account, day, "09:10", Buy(B, 20, HoldingStyle.SameDay, $"b-{day}"), 20_000m);
            Trade(account, day, "09:20", Sell(B, 20, $"sb-{day}"), 19_500m);
            foreach (var (price, i) in prices.Select((p, i) => (p, i)))
            {
                account.MarkBar(Flat(A, day, $"10:{i:00}", price));
                var balance = account.BuildBalance(DateTimeOffset.UnixEpoch);
                Assert.Equal(0m, balance.PnLBeforeToday);
                Assert.Null(balance.Positions.Single().PreviousClose);
                var request = Buy(C, 1, HoldingStyle.SameDay);
                Assert.Equal(
                    guard.EvaluateOrder(request, 10_000m, balance.RealizedPnL ?? 0m, balance.UnrealizedPnL),
                    guard.EvaluateOrder(request, 10_000m, balance));
            }

            // The flatten sells A at the day's last close; nothing is carried.
            account.CloseDay(day, new TimeOnly(15, 30), flatten: true, sameDayOnly: true);
            Assert.Empty(account.Positions);
            Assert.Empty(account.Carried);
        }

        // A same-day holding left over night (flatten off) still counts from its purchase price, as before H9.
        account.StartDay();
        Trade(account, Friday, "11:00", Buy(A, 10, HoldingStyle.SameDay, "left"), 10_000m);
        account.CloseDay(Friday, new TimeOnly(15, 30), flatten: false);
        account.StartDay();
        Assert.Empty(account.Carried);
        Assert.Equal(0m, account.BuildBalance(DateTimeOffset.UnixEpoch).PnLBeforeToday);
    }

    [Fact]
    public void AMultiDayHolding_CountsFromYesterdaysClose_SoAnOldLossDoesNotBlockBuysEveryDay()
    {
        var account = NewAccount();
        var guard = Guard(Config(c => c.MaxDailyLoss = 100_000m));
        account.StartDay();
        Trade(account, Wednesday, "09:00", Buy(A, 100), 10_000m);
        account.MarkBar(Flat(A, Wednesday, "15:29", 8_500m)); // -150,000 won by the close
        account.CloseDay(Wednesday, new TimeOnly(15, 30), flatten: true, sameDayOnly: true);

        // Thursday: A opens where it closed. The old meaning (realized + unrealized) would block every buy.
        account.StartDay();
        account.MarkBar(Flat(A, Thursday, "09:00", 8_500m));
        var balance = account.BuildBalance(DateTimeOffset.UnixEpoch);
        Assert.Equal(-150_000m, balance.UnrealizedPnL);
        Assert.Equal(-150_000m, balance.PnLBeforeToday);
        var held = Assert.Single(balance.Positions);
        Assert.Equal((8_500m, 1, 0), (held.PreviousClose, held.DaysHeld, held.DaysWithoutBar));
        Assert.False(guard.EvaluateOrder(Buy(B, 1), 10_000m, 0m, balance.UnrealizedPnL).IsAllowed); // before H9
        Assert.True(guard.EvaluateOrder(Buy(B, 1), 10_000m, balance).IsAllowed);

        // Today's own loss still counts: from 8,500 to 7,500 is -100,000.
        account.MarkBar(Flat(A, Thursday, "10:00", 7_500m));
        var down = guard.EvaluateOrder(Buy(B, 1), 10_000m, account.BuildBalance(DateTimeOffset.UnixEpoch));
        Assert.False(down.IsAllowed);
        Assert.Contains("Daily loss limit", down.RejectionReason, StringComparison.Ordinal);
        Assert.Contains("before today", down.RejectionReason, StringComparison.Ordinal);
    }

    [Fact]
    public void OnAnOvernightGapPastTheLimit_BuysAreBlocked_AndTheStopLossSellStillGoes_ThenSellingKeepsTheDaysLossTheSame()
    {
        var account = NewAccount();
        var guard = Guard(Config(c => c.MaxDailyLoss = 100_000m));
        account.StartDay();
        Trade(account, Wednesday, "09:00", Buy(A, 50, HoldingStyle.Days, "a"), 10_000m);
        Trade(account, Wednesday, "09:05", Buy(B, 10, HoldingStyle.Open, "b"), 20_000m);
        account.MarkBar(Flat(A, Wednesday, "15:29", 10_200m));
        account.CloseDay(Wednesday, new TimeOnly(15, 30), flatten: true, sameDayOnly: true);

        // Thursday A opens 30% down from yesterday's 10,200 (the lower price limit): -153,000 won since yesterday.
        account.StartDay();
        account.MarkBar(Flat(A, Thursday, "09:00", 7_140m));
        var balance = account.BuildBalance(DateTimeOffset.UnixEpoch);
        var dailyPnL = balance.RealizedPnL!.Value + balance.UnrealizedPnL - balance.PnLBeforeToday;
        Assert.Equal(-153_000m, dailyPnL);

        // Every buy is blocked, same-day or multi-day.
        Assert.False(guard.EvaluateOrder(Buy(C, 1, HoldingStyle.SameDay), 10_000m, balance).IsAllowed);
        Assert.False(guard.EvaluateOrder(Buy(C, 1), 10_000m, balance).IsAllowed);

        // The stop loss sells A (and B could be sold too): never refused.
        Assert.True(guard.EvaluateOrder(Sell(A, 50), 7_140m, balance).IsAllowed);
        Assert.True(guard.EvaluateOrder(Sell(B, 10), 20_000m, balance).IsAllowed);

        // Once A is sold at 7,140 the loss is realized: the day's loss is the same plus the sale's costs, not the old
        // gain since the purchase price, nor yesterday's buy commission.
        Trade(account, Thursday, "09:01", Sell(A, 50, "stop"), 7_140m);
        var after = account.BuildBalance(DateTimeOffset.UnixEpoch);
        var costs = new CostModel(new CostSettings());
        var saleCosts = costs.Commission(7_140m * 50) + costs.SellTax(7_140m * 50);
        Assert.Equal(-153_000m - saleCosts, after.RealizedPnL!.Value + after.UnrealizedPnL - after.PnLBeforeToday);
        Assert.Equal(-153_000m - saleCosts, account.RealizedToday - account.PnLBeforeToday + after.UnrealizedPnL);
        Assert.DoesNotContain(A, account.Carried.Keys);
        Assert.False(guard.EvaluateOrder(Buy(C, 1), 10_000m, after).IsAllowed);
    }

    [Fact]
    public void BuyingMoreAndSellingPartOfACarriedHolding_KeepsTheDayStartBasis()
    {
        var account = NewAccount();
        account.StartDay();
        Trade(account, Wednesday, "09:00", Buy(A, 10, HoldingStyle.Days, "a1"), 10_000m);
        account.MarkBar(Flat(A, Wednesday, "15:29", 9_000m));
        account.CloseDay(Wednesday, new TimeOnly(15, 30), flatten: true, sameDayOnly: true);

        account.StartDay();
        Trade(account, Thursday, "09:00", Buy(A, 10, HoldingStyle.Days, "a2"), 9_500m); // more of it today
        Trade(account, Thursday, "09:10", Sell(A, 5, "s1"), 9_600m);
        account.MarkBar(Flat(A, Thursday, "09:20", 9_400m));

        // From the day's start: 10 carried at 9,000 and 10 bought at 9,500 (185,000), 5 of 20 sold, 15 left.
        var reference = 185_000m * 15 / 20;
        var balance = account.BuildBalance(DateTimeOffset.UnixEpoch);
        var costs = new CostModel(new CostSettings());
        var buyCommission = costs.Commission(95_000m);
        // Only today's buy commission counts today (a quarter of it went with the sale); yesterday's was before today.
        var saleNet = 9_600m * 5 - 185_000m / 4 - costs.Commission(48_000m) - costs.SellTax(48_000m) - buyCommission / 4;
        Assert.Equal(saleNet + (9_400m * 15 - reference), balance.RealizedPnL!.Value + balance.UnrealizedPnL - balance.PnLBeforeToday);
        Assert.Equal(reference, account.Carried[A].ReferenceCost);
    }

    [Fact]
    public void OnAFactorDay_TheCarriedHoldingIsWorthTheSame_SoTheDaysLossStartsAtZero()
    {
        var account = NewAccount();
        account.StartDay();
        Trade(account, Wednesday, "09:00", Buy(A, 7, HoldingStyle.Days), 15_000m);
        account.MarkBar(Flat(A, Wednesday, "15:29", 15_000m));
        account.CloseDay(Wednesday, new TimeOnly(15, 30), flatten: true, sameDayOnly: true);

        // A 1:1.5 bonus issue on Thursday (base price 10,000): 7 shares become 10, half a share is paid in cash.
        var bonus = new PriceAdjustment(A, Thursday, Wednesday, 15_000m, 10_000m, PriceAdjustmentFile.RoundFactor(10_000m / 15_000m),
            1.5m, null, PriceAdjustmentKind.Rights, []);
        account.StartDay();
        account.ApplyPriceAdjustments(new PriceAdjustments([bonus]).AsOf(Thursday), Wednesday);
        var balance = account.BuildBalance(DateTimeOffset.UnixEpoch);
        var held = Assert.Single(balance.Positions);
        Assert.Equal(10, held.Quantity);
        Assert.InRange(Math.Abs(held.PreviousClose!.Value - 10_000m), 0m, 0.0001m);

        // Half a share paid at the base price (5,000) is what it was worth at yesterday's close (7,500 × 2/3). What the
        // fraction realized against the purchase price (its part of yesterday's buy commission) was earned before today:
        // the day starts at zero.
        var dailyPnL = balance.RealizedPnL!.Value + balance.UnrealizedPnL - balance.PnLBeforeToday;
        Assert.True(account.RealizedToday < 0m);
        Assert.InRange(Math.Abs(dailyPnL), 0m, 0.01m);
    }

    // ---- the holding fields: days held, days without a bar, saved and read back ----

    [Fact]
    public void DaysHeld_AndDaysWithoutABar_AreCounted_AndKeptOverARestart_AndASameDayAccountSavesNoNewField()
    {
        var account = NewAccount();
        account.StartDay();
        Trade(account, Wednesday, "09:00", Buy(A, 10, HoldingStyle.Open), 10_000m);
        Trade(account, Wednesday, "09:05", Buy(B, 10, HoldingStyle.SameDay), 10_000m);
        Assert.Equal(0, account.BuildBalance(DateTimeOffset.UnixEpoch).Positions.Single(p => p.Symbol == A).DaysHeld);
        Assert.Null(account.BuildBalance(DateTimeOffset.UnixEpoch).Positions.Single(p => p.Symbol == B).DaysHeld);
        account.CloseDay(Wednesday, new TimeOnly(15, 30), flatten: true, sameDayOnly: true);

        account.StartDay(); // Thursday: A is halted, no bar all day
        account.StartDay(); // Friday
        var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        var loaded = new SimulatedAccount(
            JsonSerializer.Deserialize<SimulatedAccountState>(JsonSerializer.Serialize(account.ToState(), options), options)!,
            new CostSettings(), new FillSettings(), SaleProceedsUse.SameDay);
        var held = Assert.Single(loaded.BuildBalance(DateTimeOffset.UnixEpoch).Positions);
        Assert.Equal((2, 1), (held.DaysHeld, held.DaysWithoutBar));
        Assert.Equal(account.PnLBeforeToday, loaded.PnLBeforeToday);

        // It trades again on Friday: the next day starts with 0 days without a bar.
        loaded.MarkBar(Flat(A, Friday, "09:00", 10_100m));
        loaded.StartDay();
        Assert.Equal((3, 0), (loaded.Carried[A].DaysHeld, loaded.Carried[A].DaysWithoutBar));

        // An account with same-day holdings only writes neither "carried" nor "realizedBeforeToday".
        var sameDay = NewAccount();
        sameDay.StartDay();
        Trade(sameDay, Wednesday, "09:00", Buy(A, 10, HoldingStyle.SameDay), 10_000m);
        Trade(sameDay, Wednesday, "09:05", Sell(A, 10), 9_000m);
        sameDay.StartDay();
        var json = JsonSerializer.Serialize(sameDay.ToState(), options);
        Assert.DoesNotContain("carried", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("realizedBeforeToday", json, StringComparison.Ordinal);
    }
}
