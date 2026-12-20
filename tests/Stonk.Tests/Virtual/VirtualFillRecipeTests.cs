using Microsoft.Extensions.Options;
using Stonk.Backtest;
using Stonk.Backtest.Data;
using Stonk.Core.Models;
using Stonk.Core.Rules;
using Stonk.Core.Trading;
using Stonk.Tests.Rules;
using Stonk.Tests.TestDoubles;
using Stonk.Worker.Recipes;

namespace Stonk.Tests.Virtual;

/// <summary>
/// A recipe through the live loop's virtual fills and through the backtest, on the
/// same scripted bars: the same orders and fills. And with DryRun off the loop
/// ignores the recipe and nothing is ordered.
/// </summary>
public sealed partial class VirtualFillTests
{
    private string WriteRecipeFile(string text)
    {
        var path = Path.Combine(_root, "recipe.json");
        File.WriteAllText(path, text);
        return path;
    }

    private static RecipeStrategy RecipeRule(string path, OrderSubmissionGate gate, LogCollector logs, IRecipeUseLog? useLog = null) => new(
        Options.Create(new RecipeOptions { FilePath = path }),
        gate,
        Options.Create(new RiskConfig()),
        logs.For<RecipeStrategy>(),
        useLog);

    /// <summary>The loop's virtual account is made after the rule; this hands the rule's notes on to it.</summary>
    private sealed class LateUseLog : IRecipeUseLog
    {
        public IRecipeUseLog? Target { get; set; }

        public bool RecipeInUse(DateOnly marketDate, Recipe recipe, TimeOnly barTime) =>
            Target?.RecipeInUse(marketDate, recipe, barTime) ?? false;
    }

    [Theory]
    [InlineData("opening-range-breakout", false)]
    [InlineData("opening-range-breakout", true)]
    [InlineData("oversold-rebound", false)]
    [InlineData("oversold-rebound", true)]
    public async Task ARecipe_GivesTheSameOrdersAndFills_InTheBacktestAndInVirtualFills(string type, bool restartAtEleven)
    {
        var bars = new Dictionary<string, List<MinuteBar>>
        {
            [A] = RecipeTestKit.WaveDay(A, Wednesday, 10_000m, 10m),
            [B] = RecipeTestKit.WaveDay(B, Wednesday, 60_000m, 100m, phase: 1.6)
        };
        var path = WriteRecipeFile(RecipeTestKit.Json(type));
        const decimal cash = 3_000_000m;

        // The backtest, with the rule the recipe file describes.
        var recipe = RecipeFile.Read(path).Recipe!;
        var data = new InMemoryMinuteBarSource().Add(A, Wednesday, bars[A]).Add(B, Wednesday, bars[B]);
        var settings = new BacktestSettings { InitialCash = cash, FlattenAt = new TimeOnly(15, 15) };
        var backtest = await new BacktestEngine(data, new FixedWatchlist([A, B]), settings)
            .RunAsync(recipe.CreateRule(RuleSettings.FromRisk(new RiskConfig())), Ct);

        // The live loop in DryRun, reading the same file.
        var logs = new LogCollector();
        var useLog = new LateUseLog();
        var loop = LiveLoop.Create(this, RecipeRule(path, OrderSubmissionGate.DryRun, logs, useLog), OrderSubmissionGate.DryRun, [A, B], start: (9, 0), cash: cash);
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
                loop = LiveLoop.Create(this, RecipeRule(path, OrderSubmissionGate.DryRun, logs, useLog), OrderSubmissionGate.DryRun, [A, B], time: time, cash: cash);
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
                o => Assert.StartsWith($"recipe test-recipe-1 ({type})", o.Reason, StringComparison.Ordinal));

            // And the same fills, to the won.
            var expectedFills = backtest.Fills
                .Select(f => (f.Symbol, f.Side, f.Time, f.SignalTime, f.Quantity, f.ReferencePrice, f.Price, f.Commission, f.Tax, f.CashAfter))
                .ToList();
            var actualFills = result.Fills
                .Select(f => (f.Symbol, f.Side, f.Time, f.SignalTime, f.Quantity, f.ReferencePrice, f.Price, f.Commission, f.Tax, f.CashAfter))
                .ToList();
            Assert.Equal(expectedFills, actualFills);
            Assert.True(actualFills.Count(f => f.Side == OrderSide.Buy) >= 2, $"the scripted day should make {type} buy more than once");
            Assert.Equal(backtest.Trades.Sum(t => t.NetPnL), result.RealizedPnL);
            Assert.Equal(backtest.Days[0].EndCash, result.EndCash);
            Assert.Empty(result.PositionsLeft);

            // The day's virtual result names the recipe it was traded by: its id and the file's hash,
            // once, also across the restart.
            var used = Assert.Single(result.Recipes!);
            Assert.Equal(("test-recipe-1", recipe.Sha256, type), (used.Id, used.Sha256, used.RuleType));
            Assert.Equal(recipe.Numbers, used.Numbers);
            Assert.Equal(new TimeOnly(9, 0), used.FirstBar);
            var written = Stonk.Worker.Virtual.VirtualAccount.ReadResult(loop.Orders.Virtual.ResultPath(Wednesday)!);
            Assert.Equal(3, written.SchemaVersion);
            Assert.Equal(recipe.Sha256, Assert.Single(written.Recipes!).Sha256);
        }
        finally
        {
            loop.Dispose();
        }
    }

    [Fact]
    public async Task WithDryRunOff_TheLoopIgnoresARecipe_AndNoOrderIsMade()
    {
        var path = WriteRecipeFile(RecipeTestKit.Json());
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
