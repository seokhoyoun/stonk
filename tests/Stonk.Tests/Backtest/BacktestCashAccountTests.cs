using Stonk.Backtest;
using Stonk.Backtest.Baselines;
using Stonk.Backtest.Data;
using Stonk.Core.Models;
using static Stonk.Tests.Backtest.BacktestTestKit;

namespace Stonk.Tests.Backtest;

/// <summary>Cash-account rules: whole shares, no buying beyond cash, no short selling, sale proceeds.</summary>
public sealed class BacktestCashAccountTests
{
    [Fact]
    public async Task AShareThatCostsMoreThanTheBudget_IsNotBoughtByTheBaseline()
    {
        var data = new InMemoryMinuteBarSource().Add(A, Wednesday,
        [
            Flat(A, Wednesday, "09:00", 612_000),
            Flat(A, Wednesday, "09:01", 612_000),
            Flat(A, Wednesday, "09:02", 612_000)
        ]);

        // floor(500,000 / 612,000) = 0 shares: nothing to order.
        var result = await RunAsync(data, new FrameworkCheckOpenToCloseStrategy(500_000m), Settings());

        Assert.Empty(result.Signals);
        Assert.Empty(result.Fills);
        Assert.Equal(1_000_000m, result.Days[0].EndEquity);
    }

    [Fact]
    public async Task AnOrderBeyondOrderableCash_IsRefusedWhenPlaced()
    {
        var data = new InMemoryMinuteBarSource().Add(A, Wednesday,
        [
            Flat(A, Wednesday, "09:00", 612_000),
            Flat(A, Wednesday, "09:01", 612_000)
        ]);
        var strategy = ScriptedStrategy.At(new() { ["09:00"] = c => Buy(c, 1) });

        // 612,000 + commission 306 = 612,306 is more than the 500,000 in the account.
        var result = await RunAsync(data, strategy, Settings(cash: 500_000m));

        Assert.Empty(result.Fills);
        var rejected = Assert.Single(result.RejectedOrders);
        Assert.Equal(RejectionStage.Submission, rejected.Stage);
        Assert.Contains("orderable cash", rejected.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(500_000m, result.MinimumCash);
    }

    [Fact]
    public async Task AGapUpBetweenSignalAndFill_ShrinksTheOrderInsteadOfOverdrawing()
    {
        var data = new InMemoryMinuteBarSource().Add(A, Wednesday,
        [
            Flat(A, Wednesday, "09:00", 10_000),
            Flat(A, Wednesday, "09:01", 10_300) // opens 3% higher than the close the order was sized on
        ]);
        var strategy = ScriptedStrategy.At(new() { ["09:00"] = c => Buy(c, 99) });

        var result = await RunAsync(data, strategy, Settings());

        // Placed: 99 x 10,000 + ceil(495) = 990,495 <= 1,000,000, accepted.
        // Fill price 10,300 + 10 = 10,310. 99 shares would cost 1,020,690 + 511: more than the cash.
        // 97 x 10,310 = 1,000,070 is still too much; 96 x 10,310 = 989,760, commission ceil(494.88) = 495.
        var fill = Assert.Single(result.Fills);
        Assert.Equal(99, fill.RequestedQuantity);
        Assert.Equal(96, fill.Quantity);
        Assert.Equal(10_310m, fill.Price);
        Assert.Equal(989_760m, fill.Amount);
        Assert.Equal(495m, fill.Commission);
        Assert.Equal(9_745m, fill.CashAfter);
        Assert.Equal(9_745m, result.MinimumCash);
        Assert.Equal(1, BacktestSummary.From(result).QuantityReducedFills);
    }

    [Fact]
    public async Task WhenNotEvenOneShareIsAffordableAtTheFillPrice_TheOrderIsDropped()
    {
        var data = new InMemoryMinuteBarSource().Add(A, Wednesday,
        [
            Flat(A, Wednesday, "09:00", 10_000),
            Flat(A, Wednesday, "09:01", 12_000)
        ]);
        var strategy = ScriptedStrategy.At(new() { ["09:00"] = c => Buy(c, 1) });

        // Placed against 10,000 + 5 = 10,005 <= 10,500. Fill price 12,010 is more than the cash.
        var result = await RunAsync(data, strategy, Settings(cash: 10_500m));

        Assert.Empty(result.Fills);
        Assert.Equal(RejectionStage.Fill, Assert.Single(result.RejectedOrders).Stage);
        Assert.Equal(10_500m, result.Days[0].EndEquity);
    }

    [Fact]
    public async Task SecondBuyInTheSameMinute_CannotSpendCashTheFirstAlreadyReserved()
    {
        // After the first buy is accepted, the second symbol in the same minute sees the reduced orderable cash.
        var data = new InMemoryMinuteBarSource()
            .Add(A, Wednesday, [Flat(A, Wednesday, "09:00", 10_000), Flat(A, Wednesday, "09:01", 10_000)])
            .Add(B, Wednesday, [Flat(B, Wednesday, "09:00", 10_000), Flat(B, Wednesday, "09:01", 10_000)]);
        var strategy = ScriptedStrategy.At(new() { ["09:00"] = c => Buy(c, 60) });

        var result = await RunAsync(data, strategy, Settings(), new FixedWatchlist([A, B]));

        // The first saw 1,000,000 orderable and reserved 600,300; the second saw 399,700 left,
        // still asked for 60 x 10,000, and was refused at submission.
        Assert.Equal(2, result.Signals.Count);
        Assert.Equal([1_000_000m, 399_700m], strategy.Contexts.Take(2).Select(c => c.Balance.OrderableCash));
        var fill = Assert.Single(result.Fills);
        Assert.Equal(A, fill.Symbol);
        var rejected = Assert.Single(result.RejectedOrders);
        Assert.Equal(B, rejected.Symbol);
        Assert.Equal(RejectionStage.Submission, rejected.Stage);
    }

    [Fact]
    public async Task SellingMoreThanHeld_IsRefused_NoShortSelling()
    {
        var data = new InMemoryMinuteBarSource().Add(A, Wednesday,
        [
            Flat(A, Wednesday, "09:00", 10_000),
            Flat(A, Wednesday, "09:01", 10_000),
            Flat(A, Wednesday, "09:02", 10_000),
            Flat(A, Wednesday, "09:03", 10_000)
        ]);
        var strategy = ScriptedStrategy.At(new()
        {
            ["09:00"] = c => Sell(c, 5),   // nothing held
            ["09:01"] = c => Buy(c, 10),
            ["09:02"] = c => Sell(c, 11)   // one more than held
        });

        var result = await RunAsync(data, strategy, Settings());

        Assert.Single(result.Fills); // only the buy
        Assert.Equal(2, result.RejectedOrders.Count);
        Assert.All(result.RejectedOrders, r =>
        {
            Assert.Equal(RejectionStage.Submission, r.Stage);
            Assert.Contains("no short selling", r.Reason, StringComparison.OrdinalIgnoreCase);
        });
    }

    [Fact]
    public async Task TwoSellsOfTheSameShares_AreNotBothAccepted()
    {
        var data = new InMemoryMinuteBarSource()
            .Add(A, Wednesday,
            [
                Flat(A, Wednesday, "09:00", 10_000),
                Flat(A, Wednesday, "09:01", 10_000),
                Flat(A, Wednesday, "09:02", 10_000),
                // no 09:03 bar for A, so the first sell is still waiting when the second is placed
                Flat(A, Wednesday, "09:04", 10_000)
            ])
            .Add(B, Wednesday,
            [
                Flat(B, Wednesday, "09:00", 5_000),
                Flat(B, Wednesday, "09:01", 5_000),
                Flat(B, Wednesday, "09:02", 5_000),
                Flat(B, Wednesday, "09:03", 5_000),
                Flat(B, Wednesday, "09:04", 5_000)
            ]);

        // A's rule sells on 09:02; B's rule, one minute later, also asks to sell A.
        var strategy = new ScriptedStrategy(c => (c.Symbol, c.LastBar.Time.ToString("HH\\:mm")) switch
        {
            (A, "09:00") => Buy(c, 10),
            (A, "09:02") => Sell(c, 10),
            (B, "09:03") => new TradeSignal(A, OrderSide.Sell, OrderType.Market, 10, null, "second sell of the same shares", c.AsOf),
            _ => null
        });

        var result = await RunAsync(data, strategy, Settings(), new FixedWatchlist([A, B]));

        Assert.Equal(2, result.Fills.Count); // one buy, one sell
        var rejected = Assert.Single(result.RejectedOrders);
        Assert.Contains("0 shares free to sell", rejected.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SaleProceeds_SameDay_CanPayForANewBuyRightAway()
    {
        var result = await RunAsync(RoundTripThenRebuyData(), RoundTripThenRebuy(), Settings() with { To = Wednesday });

        // Buy 90 -> sell 90 -> buy 90 again: the second buy needs the money from the sale.
        // After the sale: 98,649 + 896,851 = 995,500, enough for 90 x 10,000 + 450.
        Assert.Equal(3, result.Fills.Count);
        Assert.Empty(result.RejectedOrders);
    }

    [Fact]
    public async Task SaleProceeds_NextDay_AreNotOrderableUntilTheNextTradingDay()
    {
        var settings = Settings() with { ProceedsUse = SaleProceedsUse.NextTradingDay };
        var strategy = RoundTripThenRebuy();

        var result = await RunAsync(RoundTripThenRebuyData(), strategy, settings);

        // Day 1: buy 90 at 10,010 = 900,900 + 451 -> cash 98,649. The sale's money is not usable yet,
        // so the second buy (90 x 10,000 + 450 = 900,450) is refused.
        var wednesdayFills = result.Fills.Where(f => f.Date == Wednesday).ToList();
        Assert.Equal(2, wednesdayFills.Count);
        var rejected = Assert.Single(result.RejectedOrders, r => r.Date == Wednesday);
        Assert.Equal(RejectionStage.Submission, rejected.Stage);

        // The rule saw only the unspent cash as orderable after the sale...
        var afterSale = strategy.Contexts.First(c => c.AsOf.Day == 16 && c.LastBar.Time == T("09:03"));
        Assert.Equal(98_649m, afterSale.Balance.OrderableCash);

        // ...but the money still counts as equity, and is orderable on Thursday.
        // Sale: 90 x 9,990 = 899,100, commission ceil(449.55) = 450, tax ceil(1,798.2) = 1,799 -> 896,851.
        Assert.Equal(98_649m + 896_851m, result.Days[0].EndEquity);
        var thursdayFirst = strategy.Contexts.First(c => c.AsOf.Day == 17);
        Assert.Equal(995_500m, thursdayFirst.Balance.OrderableCash);
        Assert.Contains(result.Fills, f => f.Date == Thursday && f.Side == OrderSide.Buy);
    }

    private static InMemoryMinuteBarSource RoundTripThenRebuyData()
    {
        var times = new[] { "09:00", "09:01", "09:02", "09:03", "09:04", "09:05" };
        return new InMemoryMinuteBarSource()
            .Add(A, Wednesday, times.Select(t => Flat(A, Wednesday, t, 10_000)))
            .Add(A, Thursday, times.Select(t => Flat(A, Thursday, t, 10_000)));
    }

    private static ScriptedStrategy RoundTripThenRebuy() => ScriptedStrategy.At(new()
    {
        ["09:00"] = c => Buy(c, 90),
        ["09:02"] = c => c.Position is null ? null : Sell(c, c.Position.Quantity),
        ["09:03"] = c => Buy(c, 90)
    });

    [Fact]
    public async Task Positions_AreReportedToTheRuleWithQuantityAndAveragePrice()
    {
        var data = new InMemoryMinuteBarSource().Add(A, Wednesday,
        [
            Flat(A, Wednesday, "09:00", 10_000),
            Flat(A, Wednesday, "09:01", 10_000),
            Flat(A, Wednesday, "09:02", 10_100),
            Flat(A, Wednesday, "09:03", 10_200)
        ]);
        var strategy = ScriptedStrategy.At(new()
        {
            ["09:00"] = c => Buy(c, 10),
            ["09:01"] = c => Buy(c, 10)
        });

        await RunAsync(data, strategy, Settings());

        // Fills: 10 at 10,010 (09:01 bar) and 10 at 10,110 (09:02 bar). Average (100,100 + 101,100) / 20 = 10,060.
        var last = strategy.Contexts[^1];
        Assert.NotNull(last.Position);
        Assert.Equal(20, last.Position.Quantity);
        Assert.Equal(10_060m, last.Position.AveragePurchasePrice);
        Assert.Equal(10_200m, last.Position.CurrentPrice);
        Assert.Equal(2_800m, last.Position.UnrealizedPnL); // 20 x (10,200 - 10,060)
        Assert.Equal(2_800m, last.Balance.UnrealizedPnL);

        // Cash: 1,000,000 - 100,100 - ceil(50.05)=51 - 101,100 - ceil(50.55)=51 = 798,698.
        Assert.Equal(798_698m, last.Balance.OrderableCash);
        Assert.Equal(798_698m + 204_000m, last.Balance.TotalEvaluationAmount);
    }
}
