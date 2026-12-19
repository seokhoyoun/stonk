using Stonk.Backtest;
using Stonk.Backtest.Data;
using Stonk.Core.Interfaces;
using Stonk.Core.Models;
using Stonk.Core.Rules;
using Stonk.Core.Trading;
using Stonk.Tests.Rules;
using Stonk.Tests.TestDoubles;
using static Stonk.Tests.Rules.BlockRecipeTestKit;

namespace Stonk.Tests.Virtual;

/// <summary>
/// A format 2 recipe (a block combination) through the live loop's virtual fills and
/// through the backtest, on the same scripted bars: the same orders and fills, as for
/// format 1. With DryRun off the loop ignores it and nothing is ordered.
/// </summary>
public sealed partial class VirtualFillTests
{
    private static readonly DateOnly Tuesday = new(2026, 12, 15);

    /// <summary>The worker's previous close, from the same recorded day the backtest reads.</summary>
    private sealed class RecordedDayClose(Dictionary<string, List<MinuteBar>> previousDay) : IPreviousCloseProvider
    {
        public decimal? GetPreviousClose(string symbol, DateOnly today) =>
            today == Wednesday && previousDay.TryGetValue(symbol, out var bars) ? bars[^1].Close : null;
    }

    private static string BlockRecipe(string which) => which switch
    {
        // Gap down from Tuesday's close and a dip under the VWAP; sells at the previous close (never reached here),
        // the take profit or the stop.
        "gap-vwap" => BlocksJson(
            entry: [Block("gap-down", ("gapPercent", 1.0m)), Block("vwap-below", ("distancePercent", 0.3m))],
            exitNumbers: ExitNumbers(1.0m, 0.8m, 330),
            previousCloseTarget: true,
            vwapTarget: false),

        // An oversold fall that rebounds while still under the VWAP; sells back at the VWAP.
        "rebound-vwap" => BlocksJson(),

        // The RSI rising through 40 inside the first four hours.
        _ => BlocksJson(
            entry: [Block("rsi-rebound", ("period", 10), ("level", 40)), Block("time-window", ("startMinute", 0), ("lengthMinutes", 240))],
            exitNumbers: ExitNumbers(0.8m, 0.8m, 330),
            vwapTarget: false)
    };

    [Theory]
    [InlineData("gap-vwap", false)]
    [InlineData("gap-vwap", true)]
    [InlineData("rebound-vwap", false)]
    [InlineData("rebound-vwap", true)]
    [InlineData("rsi-window", false)]
    [InlineData("rsi-window", true)]
    public async Task AFormat2Recipe_GivesTheSameOrdersAndFills_InTheBacktestAndInVirtualFills(string which, bool restartAtEleven)
    {
        var bars = new Dictionary<string, List<MinuteBar>>
        {
            [A] = RecipeTestKit.WaveDay(A, Wednesday, 10_000m, 10m),
            [B] = RecipeTestKit.WaveDay(B, Wednesday, 60_000m, 100m, phase: 1.6)
        };
        var tuesday = new Dictionary<string, List<MinuteBar>>
        {
            [A] = RecipeTestKit.WaveDay(A, Tuesday, 10_500m, 10m, phase: 0.5),
            [B] = RecipeTestKit.WaveDay(B, Tuesday, 63_000m, 100m, phase: 2.2)
        };
        var path = WriteRecipeFile(BlockRecipe(which));
        const decimal cash = 3_000_000m;

        // The backtest, with the rule the recipe file describes. Tuesday is there only for its close.
        var recipe = RecipeFile.Read(path).Recipe!;
        Assert.Equal(2, recipe.FormatVersion);
        var data = new InMemoryMinuteBarSource()
            .Add(A, Tuesday, tuesday[A]).Add(B, Tuesday, tuesday[B])
            .Add(A, Wednesday, bars[A]).Add(B, Wednesday, bars[B]);
        var settings = new BacktestSettings { InitialCash = cash, FlattenAt = new TimeOnly(15, 15), From = Wednesday, To = Wednesday };
        var backtest = await new BacktestEngine(data, new FixedWatchlist([A, B]), settings)
            .RunAsync(recipe.CreateRule(RuleSettings.FromRisk(new RiskConfig())), Ct);

        // The live loop in DryRun, reading the same file.
        var previousClose = new RecordedDayClose(tuesday);
        var logs = new LogCollector();
        var useLog = new LateUseLog();
        var loop = LiveLoop.Create(this, RecipeRule(path, OrderSubmissionGate.DryRun, logs, useLog), OrderSubmissionGate.DryRun, [A, B],
            start: (9, 0), cash: cash, previousClose: previousClose);
        useLog.Target = loop.Orders.Virtual;
        var signalsBeforeRestart = new List<TradeSignal>();
        try
        {
            loop.Bars.Today[A] = bars[A];
            loop.Bars.Today[B] = bars[B];
            if (restartAtEleven)
            {
                await loop.RunUntilAsync(11, 0, 30);
                var time = loop.Time;
                signalsBeforeRestart.AddRange(loop.Orders.Journal.Signals);
                loop.Dispose();
                useLog = new LateUseLog();
                loop = LiveLoop.Create(this, RecipeRule(path, OrderSubmissionGate.DryRun, logs, useLog), OrderSubmissionGate.DryRun, [A, B],
                    time: time, cash: cash, previousClose: previousClose);
                useLog.Target = loop.Orders.Virtual;
                loop.Bars.Today[A] = bars[A];
                loop.Bars.Today[B] = bars[B];
            }

            await loop.RunUntilAsync(15, 30, 30);
            loop.Time.SetKst(2026, 12, 16, 15, 45);
            var result = loop.Orders.Virtual!.CloseDayIfOver();

            Assert.NotNull(result);
            Assert.Empty(loop.Orders.Broker.Orders); // nothing real

            // The same orders: what the rule asked for, in the same minutes.
            var expectedOrders = backtest.Signals
                .Select(s => (s.Symbol, s.Side, s.Quantity, s.Date.ToDateTime(s.Time)))
                .ToList();
            var actualOrders = signalsBeforeRestart.Concat(loop.Orders.Journal.Signals)
                .Select(s => (s.Symbol, s.Side, s.Quantity, s.GeneratedAt.ToOffset(TimeSpan.FromHours(9)).DateTime))
                .ToList();
            Assert.Equal(expectedOrders, actualOrders);
            Assert.All(loop.Orders.Ledger.Orders.Where(o => o.Purpose == OrderPurpose.Signal),
                o => Assert.StartsWith("recipe test-blocks-1 (blocks)", o.Reason, StringComparison.Ordinal));

            // And the same fills, to the won.
            var expectedFills = backtest.Fills
                .Select(f => (f.Symbol, f.Side, f.Time, f.SignalTime, f.Quantity, f.ReferencePrice, f.Price, f.Commission, f.Tax, f.CashAfter))
                .ToList();
            var actualFills = result.Fills
                .Select(f => (f.Symbol, f.Side, f.Time, f.SignalTime, f.Quantity, f.ReferencePrice, f.Price, f.Commission, f.Tax, f.CashAfter))
                .ToList();
            Assert.Equal(expectedFills, actualFills);
            Assert.True(actualFills.Count(f => f.Side == OrderSide.Buy) >= 2, $"the scripted day should make {which} buy more than once");
            Assert.Equal(backtest.Trades.Sum(t => t.NetPnL), result.RealizedPnL);
            Assert.Equal(backtest.Days[0].EndCash, result.EndCash);
            Assert.Empty(result.PositionsLeft);

            // The day's virtual result names the recipe: id, file hash, "blocks" and the flat numbers.
            var used = Assert.Single(result.Recipes!);
            Assert.Equal(("test-blocks-1", recipe.Sha256, "blocks"), (used.Id, used.Sha256, used.RuleType));
            Assert.Equal(recipe.Numbers, used.Numbers);
            var written = Stonk.Worker.Virtual.VirtualAccount.ReadResult(loop.Orders.Virtual.ResultPath(Wednesday)!);
            Assert.Equal(recipe.Sha256, Assert.Single(written.Recipes!).Sha256);
        }
        finally
        {
            loop.Dispose();
        }
    }

    [Fact]
    public async Task WithDryRunOff_TheLoopIgnoresAFormat2Recipe_AndNoOrderIsMade()
    {
        var path = WriteRecipeFile(BlockRecipe("rebound-vwap"));
        var logs = new LogCollector();
        var strategy = RecipeRule(path, OrderSubmissionGate.LiveForTests(), logs);
        using var loop = LiveLoop.Create(this, strategy, OrderSubmissionGate.LiveForTests(), [A, B], start: (9, 0));
        loop.Bars.Today[A] = RecipeTestKit.WaveDay(A, Wednesday, 10_000m, 10m);
        loop.Bars.Today[B] = RecipeTestKit.WaveDay(B, Wednesday, 60_000m, 100m, phase: 1.6);

        await loop.RunUntilAsync(12, 0);

        Assert.Empty(loop.Orders.Broker.Orders);
        Assert.Empty(loop.Orders.Journal.Signals);
        Assert.Empty(loop.Orders.Ledger.Orders);
        Assert.Null(strategy.Active);
        Assert.Single(logs.Entries, e => e.Message.Contains("not applied because DryRun is off", StringComparison.Ordinal));
    }
}
