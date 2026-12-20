using Microsoft.Extensions.Options;
using Stonk.Backtest;
using Stonk.Backtest.Data;
using Stonk.Core.Models;
using Stonk.Core.Risk;
using Stonk.Core.Rules;
using Stonk.Core.Rules.Blocks;
using Stonk.Core.Strategies;
using Stonk.Tests.TestDoubles;
using Stonk.Worker.MarketData;

namespace Stonk.Tests.Holdings;

/// <summary>
/// Decision 18 of docs/holding-period.md (the owner: "한도를 레시피가 정하게 한다"): a format 3 recipe's
/// <c>holding.numbers.positionWeightPercent</c> takes the place of <c>Risk:MaxPositionWeightPercent</c> for its multi-day
/// buys, the same in the minute backtest, the fast daily engine and the server's virtual fills. Without it, and for
/// formats 1 and 2, nothing changes. Sells are never refused. Every price here is made up.
/// </summary>
public sealed partial class HoldingPeriodH8Tests
{
    private const string Weight20 = ", \"positionWeightPercent\": 20";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Weight_TheRecipesPositionWeightPercent_ReplacesTheServersLimit_InTheBacktestTheFastEngineAndVirtualFills(bool recipeSetsIt)
    {
        WriteHistory();
        var recipePath = WriteRecipe(SwingJson(extraHolding: recipeSetsIt ? Weight20 : ""));
        var recipe = RecipeFile.Read(recipePath, acceptHoldingFormat: true).Recipe!;
        Assert.Equal(recipeSetsIt ? 20m : null, recipe.Blocks!.Holding!.PositionWeightPercent);

        // The server allows 5% per symbol; the rule buys A for 1,000,000 won of 10,000,000 (10%).
        var risk = new RiskConfig { MaxPositionWeightPercent = 5m };
        var time = FakeTimeProvider.FromKst(2027, 1, 4, 9, 0);
        var logs = new LogCollector();
        var day0 = MinuteBars(Days[0]);
        using (var loop = NewLoop(time, recipePath, logs, risk: risk))
        {
            await RunAsync(loop, time, Days[0], day0, new TimeOnly(10, 0));
            Assert.Equal(recipeSetsIt, loop.Orders.Virtual!.Positions.Any(p => p.Symbol == A));
            var buy = Assert.Single(loop.Orders.Journal.Orders, o => o.Request.Symbol == A);
            Assert.Equal(recipeSetsIt ? 20m : null, buy.Request.PositionWeightPercent);
            Assert.Equal(recipeSetsIt, buy.RiskCheck!.IsAllowed);
            if (!recipeSetsIt)
            {
                Assert.Contains("Risk:MaxPositionWeightPercent", buy.RiskCheck.RejectionReason, StringComparison.Ordinal);
            }
        }

        // The minute backtest and the fast daily engine of the same day, under the same server settings.
        WriteDailyBars(Days[0], day0);
        var data = new InMemoryMinuteBarSource();
        foreach (var (symbol, list) in day0)
        {
            data.Add(symbol, Days[0], list);
        }

        var store = new MarketDataStorage(Options.Create(new MarketDataOptions { DataDirectory = MarketDataFolder })).DailyStore;
        var settings = new BacktestSettings { InitialCash = 10_000_000m, FlattenAt = new TimeOnly(15, 15), From = Days[0], To = Days[0], Risk = risk };
        var minute = await new BacktestEngine(data, new ByDayWatchlist(), settings, DailyBarHistory.FromStore(store))
            .RunAsync(recipe.CreateRule(RuleSettings.FromRisk(risk)), Ct);
        var fast = await DailyBacktest.RunAsync(DailyBarHistory.FromStore(store), new ByDayWatchlist(), settings, recipe.CreateRule(RuleSettings.FromRisk(risk)), cancellationToken: Ct);

        Assert.Equal(recipeSetsIt, minute.Fills.Any(f => f is { Symbol: A, Side: OrderSide.Buy }));
        Assert.Equal(recipeSetsIt, fast.Fills.Any(f => f is { Symbol: A, Side: OrderSide.Buy }));
    }

    [Fact]
    public void Weight_ARecipesLimit_CanBeTighterOrLooser_NeverStopsASell_AndASameDayBuyMeetsNoWeightLimit()
    {
        var guard = new RiskGuard(new RiskConfig { MaxPositionWeightPercent = 10m, DuplicateOrderCooldown = TimeSpan.Zero }, FakeTimeProvider.FromKst(2026, 12, 16, 10, 0));
        var held = new Position(A, string.Empty, 100, 10_000m, 10_000m, 1_000_000m, 0m, 0m) { Holding = HoldingStyle.Days };
        var balance = new AccountBalance(9_000_000m, 9_000_000m, 10_000_000m, 0m, 0m, [held], DateTimeOffset.UnixEpoch);
        OrderRequest Buy(decimal? weight, HoldingStyle style = HoldingStyle.Days) =>
            new(A, OrderSide.Buy, OrderType.Market, 50, ClientOrderId: "b") { Holding = style, PositionWeightPercent = weight };

        // A would be 1,500,000 = 15% after the buy.
        Assert.False(guard.EvaluateOrder(Buy(null), 10_000m, balance).IsAllowed);  // the server's 10%
        Assert.True(guard.EvaluateOrder(Buy(20m), 10_000m, balance).IsAllowed);    // the recipe's 20%
        var tighter = guard.EvaluateOrder(Buy(12m), 10_000m, balance);             // the recipe's 12%
        Assert.False(tighter.IsAllowed);
        Assert.Contains("the recipe's positionWeightPercent", tighter.RejectionReason, StringComparison.Ordinal);
        Assert.True(guard.EvaluateOrder(Buy(1m, HoldingStyle.SameDay), 10_000m, balance).IsAllowed); // a same-day buy: no weight limit

        // A sell is never refused, whatever the limit.
        var sell = new OrderRequest(A, OrderSide.Sell, OrderType.Market, 100, ClientOrderId: "s");
        Assert.True(guard.EvaluateOrder(sell, 10_000m, balance).IsAllowed);

        // The overnight total stays the server's: 100% at most, whatever the recipe says.
        var full = new RiskGuard(new RiskConfig { MaxOvernightExposurePercent = 50m, MaxSingleOrderAmount = 100_000_000m, DuplicateOrderCooldown = TimeSpan.Zero }, FakeTimeProvider.FromKst(2026, 12, 16, 10, 0));
        var big = new OrderRequest(B, OrderSide.Buy, OrderType.Market, 450, ClientOrderId: "big") { Holding = HoldingStyle.Days, PositionWeightPercent = 100m };
        Assert.Contains("Overnight exposure limit", full.EvaluateOrder(big, 10_000m, balance).RejectionReason, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("days", ", \"positionWeightPercent\": 20", null)]
    [InlineData("days", ", \"positionWeightPercent\": 100", null)]
    [InlineData("days", ", \"positionWeightPercent\": 0.5", "positionWeightPercent must be between 1 and 100")]
    [InlineData("days", ", \"positionWeightPercent\": 101", "positionWeightPercent must be between 1 and 100")]
    [InlineData("same-day", ", \"positionWeightPercent\": 20", "takes no number(s) positionWeightPercent")]
    public void Weight_TheRecipeNumber_IsForMultiDayStylesOnly_From1To100(string kind, string extra, string? problem)
    {
        var numbers = kind == "days"
            ? $"\"maxHoldDays\": 5, \"decisionMinute\": 30, \"targetPositions\": 5{extra}"
            : $"\"decisionMinute\": 30{extra}";
        var exit = kind == "days" ? "{ \"stopLossPercent\": 8.0 }" : "{ \"exitByMinute\": 300 }";
        var path = WriteRecipe($$"""
            {
              "kind": "stonk-recipe",
              "formatVersion": 3,
              "id": "test-weight",
              "createdAt": "2026-12-20T18:00:00+09:00",
              "validFrom": "2027-01-04",
              "validTo": "2027-03-31",
              "rule": {
                "type": "blocks",
                "holding": { "kind": "{{kind}}", "numbers": { {{numbers}} } },
                "entry": [ { "block": "daily-breakout", "numbers": { "lookbackDays": 20 } } ],
                "exit": { "numbers": {{exit}} }
              }
            }
            """, "weight.json");
        var read = RecipeFile.Read(path, acceptHoldingFormat: true);
        if (problem is null)
        {
            Assert.NotNull(read.Recipe);
        }
        else
        {
            Assert.Null(read.Recipe);
            Assert.Contains(problem, read.Problem, StringComparison.Ordinal);
        }

        Assert.Equal(1m, HoldingCatalog.PositionWeightPercent.Min);
        Assert.Equal(100m, HoldingCatalog.PositionWeightPercent.Max);
    }
}
