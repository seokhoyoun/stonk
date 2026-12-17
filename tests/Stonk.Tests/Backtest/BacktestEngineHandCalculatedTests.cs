using Stonk.Backtest;
using Stonk.Backtest.Baselines;
using Stonk.Backtest.Data;
using Stonk.Core.Models;
using static Stonk.Tests.Backtest.BacktestTestKit;

namespace Stonk.Tests.Backtest;

/// <summary>
/// The backtest checked against numbers worked out by hand, to the won.
/// Every expected value below is derived in the comment next to it.
/// </summary>
public sealed class BacktestEngineHandCalculatedTests
{
    private const decimal StartingCash = 5_000_000m;

    private static BacktestSettings Settings() => BacktestTestKit.Settings(cash: StartingCash);

    // One symbol, four bars, prices in the 10-won tick band.
    private static InMemoryMinuteBarSource FourBars() => new InMemoryMinuteBarSource().Add(A, Wednesday,
    [
        Bar(A, Wednesday, "09:00", 9_950, 10_000, 9_950, 10_000),
        Bar(A, Wednesday, "09:01", 10_000, 10_100, 10_000, 10_050),
        Bar(A, Wednesday, "09:02", 10_050, 10_200, 10_050, 10_200),
        Bar(A, Wednesday, "09:03", 10_200, 10_300, 10_150, 10_300)
    ]);

    [Fact]
    public async Task DoNothingBaseline_HasNoFillsNoCostsAndZeroReturn()
    {
        var result = await RunAsync(FourBars(), new FrameworkCheckDoNothingStrategy(), Settings());
        var summary = BacktestSummary.From(result);

        Assert.Empty(result.Fills);
        Assert.Empty(result.Trades);
        Assert.Empty(result.Signals);
        Assert.Empty(result.RejectedOrders);
        var day = Assert.Single(result.Days);
        Assert.Equal(5_000_000m, day.StartEquity);
        Assert.Equal(5_000_000m, day.EndEquity);
        Assert.Equal(0m, day.NetPnL);
        Assert.Equal(0m, day.ReturnRate);
        Assert.Equal(0m, summary.TotalCost);
        Assert.Equal(0m, summary.NetPnL);
        Assert.Equal(5_000_000m, summary.MinimumCash);
    }

    [Fact]
    public async Task OpenToCloseBaseline_MatchesTheHandCalculation()
    {
        // Budget 500,000 per symbol; sell on the close of the first bar at or after 09:02.
        var strategy = new FrameworkCheckOpenToCloseStrategy(500_000m, T("09:02"));

        var result = await RunAsync(FourBars(), strategy, Settings());

        // Decision on the close of 09:00 (10,000): floor(500,000 / 10,000) = 50 shares.
        // Fill on the NEXT bar (09:01), at its open 10,000 plus one 10-won tick = 10,010.
        //   amount     = 50 x 10,010          = 500,500
        //   commission = ceil(500,500 x 0.05%) = ceil(250.25) = 251
        //   cash       = 5,000,000 - 500,500 - 251 = 4,499,249
        Assert.Equal(2, result.Fills.Count);
        var buy = result.Fills[0];
        Assert.Equal(OrderSide.Buy, buy.Side);
        Assert.Equal(T("09:01"), buy.SignalTime);
        Assert.Equal(T("09:01"), buy.Time);
        Assert.Equal(50, buy.Quantity);
        Assert.Equal(10_000m, buy.ReferencePrice);
        Assert.Equal(10_010m, buy.Price);
        Assert.Equal(500_500m, buy.Amount);
        Assert.Equal(251m, buy.Commission);
        Assert.Equal(0m, buy.Tax);
        Assert.Equal(500m, buy.SpreadSlippageCost); // 50 x one 10-won tick
        Assert.Equal(4_499_249m, buy.CashAfter);

        // Sell decided on the close of 09:02, filled on 09:03 at its open 10,200 minus one tick = 10,190.
        //   amount     = 50 x 10,190          = 509,500
        //   commission = ceil(509,500 x 0.05%) = ceil(254.75) = 255
        //   tax        = ceil(509,500 x 0.20%) = 1,019
        //   cash       = 4,499,249 + 509,500 - 255 - 1,019 = 5,007,475
        var sell = result.Fills[1];
        Assert.Equal(OrderSide.Sell, sell.Side);
        Assert.Equal(T("09:03"), sell.SignalTime);
        Assert.Equal(T("09:03"), sell.Time);
        Assert.Equal(50, sell.Quantity);
        Assert.Equal(10_200m, sell.ReferencePrice);
        Assert.Equal(10_190m, sell.Price);
        Assert.Equal(509_500m, sell.Amount);
        Assert.Equal(255m, sell.Commission);
        Assert.Equal(1_019m, sell.Tax);
        Assert.Equal(500m, sell.SpreadSlippageCost);
        Assert.Equal(5_007_475m, sell.CashAfter);

        // Closed trade: gross 509,500 - 500,500 = 9,000; net 9,000 - 251 - 255 - 1,019 = 7,475.
        var trade = Assert.Single(result.Trades);
        Assert.Equal(50, trade.Quantity);
        Assert.Equal(10_010m, trade.AverageBuyPrice);
        Assert.Equal(10_190m, trade.SellPrice);
        Assert.Equal(9_000m, trade.GrossPnL);
        Assert.Equal(251m, trade.BuyCommission);
        Assert.Equal(255m, trade.SellCommission);
        Assert.Equal(1_019m, trade.Tax);
        Assert.Equal(7_475m, trade.NetPnL);

        var day = Assert.Single(result.Days);
        Assert.Equal(5_000_000m, day.StartEquity);
        Assert.Equal(5_007_475m, day.EndEquity);
        Assert.Equal(7_475m, day.NetPnL);
        Assert.Equal(0.001495m, day.ReturnRate); // 7,475 / 5,000,000
        Assert.Equal(0.001495m, day.CumulativeReturnRate);
        Assert.Equal(1_010_000m, day.TradedAmount);
        Assert.Equal(506m, day.Commission);
        Assert.Equal(1_019m, day.Tax);
        Assert.Equal(1_000m, day.SpreadSlippageCost);
        Assert.Equal(0, day.OpenPositions);

        var summary = BacktestSummary.From(result);
        Assert.Equal(7_475m, summary.NetPnL);
        Assert.Equal(2_525m, summary.TotalCost); // 506 + 1,019 + 1,000

        // With every cost added back the profit is the move between the two opens: 50 x (10,200 - 10,000).
        Assert.Equal(10_000m, summary.PnLBeforeCosts);
        Assert.Equal(4_499_249m, summary.MinimumCash);
        Assert.Equal(1, summary.WinningTradeCount);
        Assert.Equal(1m, summary.WinRate);
        Assert.Equal(7_475m, summary.AverageWin);
        Assert.Equal(0, summary.DaysAtOrAboveTarget); // 0.1495% is under the 1% target
        Assert.Equal(0.001495m - 0.01m, summary.AverageDailyReturnMinusTarget);
    }

    [Fact]
    public async Task OpenToCloseBaseline_WithFloorRounding_DropsTheFractions()
    {
        var settings = Settings() with { Costs = new CostSettings { CommissionRate = 0.0005m, SellTaxRate = 0.0020m, Rounding = CostRounding.Floor } };

        var result = await RunAsync(FourBars(), new FrameworkCheckOpenToCloseStrategy(500_000m, T("09:02")), settings);

        // commission floor(250.25) = 250 and floor(254.75) = 254; tax 1,019 (already whole).
        Assert.Equal(250m, result.Fills[0].Commission);
        Assert.Equal(254m, result.Fills[1].Commission);
        Assert.Equal(1_019m, result.Fills[1].Tax);
        Assert.Equal(5_000_000m - 500_500m - 250m + 509_500m - 254m - 1_019m, result.Days[0].EndEquity); // 5,007,477
        Assert.Equal(5_007_477m, result.Days[0].EndEquity);
    }

    [Fact]
    public async Task OpenToCloseBaseline_WithNoCostsAndNoTicks_EarnsExactlyTheOpenToOpenMove()
    {
        var settings = Settings() with
        {
            Costs = new CostSettings { CommissionRate = 0m, SellTaxRate = 0m },
            Fills = new FillSettings { SpreadTicks = 0, SlippageTicks = 0 }
        };

        var result = await RunAsync(FourBars(), new FrameworkCheckOpenToCloseStrategy(500_000m, T("09:02")), settings);

        // Buy 50 at the 09:01 open (10,000), sell 50 at the 09:03 open (10,200).
        Assert.Equal(10_000m, result.Fills[0].Price);
        Assert.Equal(10_200m, result.Fills[1].Price);
        Assert.Equal(5_010_000m, result.Days[0].EndEquity);
        Assert.Equal(0m, BacktestSummary.From(result).TotalCost);
    }

    [Fact]
    public async Task SlippageTicks_AddToSpreadTicks_AndCrossTickBands()
    {
        // Prices around 5,000, where the tick changes from 5 won to 10 won.
        var data = new InMemoryMinuteBarSource().Add(A, Wednesday,
        [
            Flat(A, Wednesday, "09:00", 4_990),
            Flat(A, Wednesday, "09:01", 4_995),
            Flat(A, Wednesday, "09:02", 5_000),
            Flat(A, Wednesday, "09:03", 5_000)
        ]);
        var strategy = ScriptedStrategy.At(new()
        {
            ["09:00"] = c => Buy(c, 10),
            ["09:02"] = c => Sell(c, 10)
        });
        var settings = Settings() with { Fills = new FillSettings { SpreadTicks = 1, SlippageTicks = 1 } };

        var result = await RunAsync(data, strategy, settings);

        // Buy: open 4,995 + 5 = 5,000 (first tick), + 10 = 5,010 (second tick, now in the 10-won band).
        Assert.Equal(5_010m, result.Fills[0].Price);
        Assert.Equal(150m, result.Fills[0].SpreadSlippageCost); // 10 x (5,010 - 4,995)

        // Sell: open 5,000 - 5 = 4,995, - 5 = 4,990 (below 5,000 the tick is 5 won).
        Assert.Equal(4_990m, result.Fills[1].Price);
        Assert.Equal(100m, result.Fills[1].SpreadSlippageCost); // 10 x (5,000 - 4,990)

        // amount 50,100, commission ceil(25.05) = 26; amount 49,900, commission ceil(24.95) = 25, tax ceil(99.8) = 100.
        Assert.Equal(26m, result.Fills[0].Commission);
        Assert.Equal(25m, result.Fills[1].Commission);
        Assert.Equal(100m, result.Fills[1].Tax);
        Assert.Equal(5_000_000m - 50_100m - 26m + 49_900m - 25m - 100m, result.Days[0].EndEquity); // 4,999,649
        Assert.Equal(4_999_649m, result.Days[0].EndEquity);
    }

    [Fact]
    public async Task PartialSells_SplitCostAndBuyCommissionByAverageCost_AndAddUpExactly()
    {
        var data = new InMemoryMinuteBarSource().Add(A, Wednesday,
        [
            Flat(A, Wednesday, "09:00", 10_000),
            Flat(A, Wednesday, "09:01", 10_000),
            Flat(A, Wednesday, "09:02", 10_500),
            Flat(A, Wednesday, "09:03", 10_500),
            Flat(A, Wednesday, "09:04", 9_800),
            Flat(A, Wednesday, "09:05", 9_800)
        ]);
        var strategy = ScriptedStrategy.At(new()
        {
            ["09:00"] = c => Buy(c, 30),
            ["09:02"] = c => Sell(c, 10),
            ["09:04"] = c => Sell(c, 20)
        });

        var result = await RunAsync(data, strategy, Settings());

        // Buy 30 at 10,010: amount 300,300, commission ceil(150.15) = 151.
        Assert.Equal(151m, result.Fills[0].Commission);

        // Sell 10 at 10,500 - 10 = 10,490: amount 104,900, commission ceil(52.45) = 53, tax ceil(209.8) = 210.
        //   cost out 300,300 x 10/30 = 100,100; buy commission out 151 x 10/30 = 50.333...
        //   gross 4,800; net = 4,800 - 50.333... - 53 - 210 = 4,486.666...
        var first = result.Trades[0];
        Assert.Equal(4_800m, first.GrossPnL);
        Assert.Equal(53m, first.SellCommission);
        Assert.Equal(210m, first.Tax);

        // Sell 20 at 9,800 - 10 = 9,790: amount 195,800, commission ceil(97.9) = 98, tax ceil(391.6) = 392.
        //   cost out 200,200; buy commission out the remaining 100.666...
        //   gross -4,400; net = -4,400 - 100.666... - 98 - 392 = -4,990.666...
        var second = result.Trades[1];
        Assert.Equal(-4_400m, second.GrossPnL);
        Assert.Equal(98m, second.SellCommission);
        Assert.Equal(392m, second.Tax);

        // The two parts of the buy commission add back to exactly 151, so the closed trades
        // add up to the change in cash: 4,800 - 4,400 - 151 - 53 - 210 - 98 - 392 = -504.
        Assert.Equal(151m, first.BuyCommission + second.BuyCommission);
        Assert.Equal(-504m, first.NetPnL + second.NetPnL);
        Assert.Equal(4_999_496m, result.Days[0].EndEquity);
        Assert.Equal(-504m, result.Days[0].NetPnL);
    }

    [Fact]
    public async Task TwoDays_CompoundOnTheEquityOfThePreviousDay()
    {
        var data = FourBars().Add(A, Thursday,
        [
            Bar(A, Thursday, "09:00", 10_300, 10_300, 10_300, 10_300),
            Bar(A, Thursday, "09:01", 10_300, 10_300, 10_300, 10_300),
            Bar(A, Thursday, "09:02", 10_300, 10_300, 10_300, 10_300),
            Bar(A, Thursday, "09:03", 10_300, 10_300, 10_300, 10_300)
        ]);

        var result = await RunAsync(data, new FrameworkCheckOpenToCloseStrategy(500_000m, T("09:02")), Settings());

        // Day 2, flat prices: floor(500,000 / 10,300) = 48 shares.
        //   buy  48 x 10,310 = 494,880, commission ceil(247.44) = 248
        //   sell 48 x 10,290 = 493,920, commission ceil(246.96) = 247, tax ceil(987.84) = 988
        //   day result = 493,920 - 494,880 - 248 - 247 - 988 = -2,443: a flat day loses the costs.
        Assert.Equal(2, result.Days.Count);
        Assert.Equal(5_007_475m, result.Days[1].StartEquity);
        Assert.Equal(-2_443m, result.Days[1].NetPnL);
        Assert.Equal(5_005_032m, result.Days[1].EndEquity);
        Assert.Equal(-2_443m / 5_007_475m, result.Days[1].ReturnRate);
        Assert.Equal(0.0010064m, result.Days[1].CumulativeReturnRate); // 5,032 / 5,000,000

        var summary = BacktestSummary.From(result);
        Assert.Equal(2, summary.TradingDays);
        Assert.Equal(1, summary.PositiveDays);
        Assert.Equal(1, summary.NegativeDays);
        Assert.Equal(Thursday, summary.WorstDay!.Date);
        Assert.Equal(2_443m, summary.MaxDrawdownAmount);
        Assert.Equal(Wednesday, summary.MaxDrawdownPeakDate);
        Assert.Equal(Thursday, summary.MaxDrawdownTroughDate);
    }
}
