using Microsoft.Extensions.Logging;
using Stonk.Core.Models;
using Stonk.Core.Rules;
using Stonk.Tests.TestDoubles;
using Stonk.Worker.Recipes;

namespace Stonk.Tests.Holdings;

/// <summary>
/// docs/holding-period.md H9 on the live loop of H8 (DryRun, virtual fills): a multi-day buy past a limit is refused by
/// RiskGuard on the order road, and a multi-day holding no rule sells (its rule retired with no exit, or its rule cannot
/// be found) is sold by the server after <c>Risk:OrphanHoldingMaxDays</c>, also across a restart. Every price here is
/// made up.
/// </summary>
public sealed partial class HoldingPeriodH8Tests
{
    [Fact]
    public async Task H9_AMultiDayBuyPastTheWeightLimit_IsRefusedByRiskGuard_AndNothingIsBought()
    {
        WriteHistory();
        var recipePath = WriteRecipe(SwingJson());
        var time = FakeTimeProvider.FromKst(2027, 1, 4, 9, 0);
        var logs = new LogCollector();

        // The rule buys A for 1,000,000 won (the single-order limit) of 10,000,000: 10%, over a 5% limit.
        using var loop = NewLoop(time, recipePath, logs, risk: new RiskConfig { MaxPositionWeightPercent = 5m });
        await RunAsync(loop, time, Days[0], MinuteBars(Days[0]), new TimeOnly(10, 0));

        Assert.Contains(loop.Orders.Journal.Signals, s => s is { Symbol: A, Side: OrderSide.Buy, Holding: HoldingStyle.Days });
        var refused = Assert.Single(loop.Orders.Journal.Orders, o => o.Request.Symbol == A);
        Assert.False(refused.RiskCheck!.IsAllowed);
        Assert.Contains("Position weight limit", refused.RiskCheck.RejectionReason, StringComparison.Ordinal);
        Assert.Empty(loop.Orders.Virtual!.Positions);
        Assert.Empty(loop.Orders.Ledger.Orders); // refused before it was written down
    }

    [Fact]
    public async Task H9_TheVirtualResult_GivesAMultiDayPositionItsHoldingFields_AndTheOvernightExposure()
    {
        WriteHistory();
        var recipePath = WriteRecipe(SwingJson());
        var time = FakeTimeProvider.FromKst(2027, 1, 4, 9, 0);
        var logs = new LogCollector();
        using var loop = NewLoop(time, recipePath, logs);
        await RunAsync(loop, time, Days[0], MinuteBars(Days[0]), new TimeOnly(15, 30, 30));
        time.SetKst(2027, 1, 4, 15, 45);
        var result = loop.Orders.Virtual!.CloseDayIfOver()!;

        Assert.Equal(3, result.SchemaVersion);
        var left = Assert.Single(result.PositionsLeft);
        Assert.Equal((A, "days", Days[0], 0), (left.Symbol, left.Holding, left.BoughtOn, left.DaysHeld));
        Assert.NotNull(left.Recipe);
        Assert.Null(left.PreviousClose); // bought today
        Assert.Equal((left.LastPrice!.Value - left.AveragePrice) * left.Quantity, left.UnrealizedPnL);
        Assert.NotNull(result.Overnight);
        Assert.Equal(1, result.Overnight.Positions);
        Assert.Equal(left.LastPrice.Value * left.Quantity, result.Overnight.Amount);
        Assert.Equal(decimal.Round(result.Overnight.Amount / result.EndEquity * 100m, 2), result.Overnight.PercentOfEquity);

        // Read back from the file, as the status page does.
        var read = Stonk.Worker.Virtual.VirtualAccount.ReadResult(loop.Orders.Virtual.ResultPath(Days[0])!);
        Assert.Equal(result.Overnight, read.Overnight);
        Assert.Equal(left, Assert.Single(read.PositionsLeft));
    }

    [Fact]
    public async Task H9_ARetiredRuleWithNoExit_ItsHoldingIsSoldByTheServer_AfterOrphanHoldingMaxDays_CountedAcrossARestart()
    {
        WriteHistory();
        var recipePath = WriteRecipe(HoldJson());
        var time = FakeTimeProvider.FromKst(2027, 1, 4, 9, 0);
        var logs = new LogCollector();
        var risk = new RiskConfig { OrphanHoldingMaxDays = 2 };
        var loop = NewLoop(time, recipePath, logs, risk: risk);
        try
        {
            // Day 0: the open recipe (no exit at all) buys A.
            var day0 = MinuteBars(Days[0]);
            await RunAsync(loop, time, Days[0], day0, new TimeOnly(15, 30, 30));
            time.SetKst(2027, 1, 4, 15, 45);
            loop.Orders.Virtual!.CloseDayIfOver();
            WriteDailyBars(Days[0], day0);
            Assert.Equal([A], loop.Orders.Virtual.Positions.Select(p => p.Symbol));

            // Day 1: a new recipe takes over; the open rule retires holding A, which it never sells. First day seen so.
            File.WriteAllText(recipePath, SwingJson("test-swing-2"));
            time.SetKst(2027, 1, 5, 9, 0);
            var day1 = MinuteBars(Days[1]);
            await RunAsync(loop, time, Days[1], day1, new TimeOnly(15, 30, 30));
            Assert.Equal("test-hold-1", loop.Rule.Retiring!.Id);
            time.SetKst(2027, 1, 5, 15, 45);
            loop.Orders.Virtual.CloseDayIfOver();
            WriteDailyBars(Days[1], day1);

            // Day 2, after a restart: the retiring rule comes back from its kept copy, and the count goes on (1 day).
            loop.Dispose();
            time.SetKst(2027, 1, 6, 9, 0);
            loop = NewLoop(time, recipePath, logs, risk: risk);
            var day2 = MinuteBars(Days[2]);
            await RunAsync(loop, time, Days[2], day2, new TimeOnly(15, 30, 30));
            Assert.Equal("test-hold-1", loop.Rule.Retiring!.Id);
            Assert.Contains(A, loop.Orders.Virtual!.Positions.Select(p => p.Symbol));
            Assert.DoesNotContain(loop.Orders.Journal.Signals, s => s is { Symbol: A, Side: OrderSide.Sell });
            Assert.True(File.Exists(Path.Combine(KeepFolder, RecipeStrategy.OrphanFileName)));
            time.SetKst(2027, 1, 6, 15, 45);
            loop.Orders.Virtual.CloseDayIfOver();
            WriteDailyBars(Days[2], day2);

            // Day 3: two trading days after the first, the server sells A at market on the order road.
            time.SetKst(2027, 1, 7, 9, 0);
            await RunAsync(loop, time, Days[3], MinuteBars(Days[3]), new TimeOnly(9, 10));
            var sale = Assert.Single(loop.Orders.Journal.Signals, s => s is { Symbol: A, Side: OrderSide.Sell });
            Assert.StartsWith("orphan-holding:", sale.Reason, StringComparison.Ordinal);
            Assert.DoesNotContain(A, loop.Orders.Virtual!.Positions.Select(p => p.Symbol));
            Assert.Contains(logs.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("no rule sells this multi-day holding", StringComparison.Ordinal));
            Assert.Null(loop.Rule.Retiring); // it holds nothing any more
        }
        finally
        {
            loop.Dispose();
        }
    }

    [Fact]
    public async Task H9_AHoldingWhoseRuleCannotBeFound_IsSoldAfterOrphanHoldingMaxDays()
    {
        WriteHistory();
        var recipePath = WriteRecipe(SwingJson(maxHoldDays: 30));
        var time = FakeTimeProvider.FromKst(2027, 1, 4, 9, 0);
        var logs = new LogCollector();
        var risk = new RiskConfig { OrphanHoldingMaxDays = 1 };
        var loop = NewLoop(time, recipePath, logs, risk: risk);
        try
        {
            var day0 = MinuteBars(Days[0]);
            await RunAsync(loop, time, Days[0], day0, new TimeOnly(15, 30, 30));
            time.SetKst(2027, 1, 4, 15, 45);
            loop.Orders.Virtual!.CloseDayIfOver();
            WriteDailyBars(Days[0], day0);

            // While the worker is down the recipe changes and its kept copy is lost: A has no rule.
            loop.Dispose();
            Directory.Delete(KeepFolder, recursive: true);
            File.WriteAllText(recipePath, HoldJson("test-hold-2"));
            time.SetKst(2027, 1, 5, 9, 0);
            loop = NewLoop(time, recipePath, logs, risk: risk);
            var day1 = MinuteBars(Days[1]);
            await RunAsync(loop, time, Days[1], day1, new TimeOnly(15, 30, 30));
            var error = Assert.Single(logs.Entries, e => e.Level == LogLevel.Error);
            Assert.Contains("The server sells a multi-day one after 1 trading days", error.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(loop.Orders.Journal.Signals, s => s is { Symbol: A, Side: OrderSide.Sell });
            time.SetKst(2027, 1, 5, 15, 45);
            loop.Orders.Virtual!.CloseDayIfOver();
            WriteDailyBars(Days[1], day1);

            // The next trading day it is sold.
            time.SetKst(2027, 1, 6, 9, 0);
            await RunAsync(loop, time, Days[2], MinuteBars(Days[2]), new TimeOnly(9, 10));
            var sale = Assert.Single(loop.Orders.Journal.Signals, s => s is { Symbol: A, Side: OrderSide.Sell });
            Assert.Contains("its rule cannot be found", sale.Reason, StringComparison.Ordinal);
            Assert.DoesNotContain(A, loop.Orders.Virtual!.Positions.Select(p => p.Symbol));
        }
        finally
        {
            loop.Dispose();
        }
    }
}
