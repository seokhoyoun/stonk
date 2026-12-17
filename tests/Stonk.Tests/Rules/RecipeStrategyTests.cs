using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Stonk.Core.Models;
using Stonk.Core.Rules;
using Stonk.Core.Trading;
using Stonk.Tests.TestDoubles;
using Stonk.Worker.Recipes;
using static Stonk.Tests.Backtest.BacktestTestKit;
using static Stonk.Tests.Rules.RecipeTestKit;

namespace Stonk.Tests.Rules;

/// <summary>
/// The worker's recipe-driven rule on fakes: a recipe it cannot use trades nothing
/// and says why once, DryRun off ignores recipes, a changed file is read again
/// without a restart, and a rule is not swapped while what it bought is held.
/// </summary>
public sealed class RecipeStrategyTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), $"stonk-recipes-{Guid.NewGuid():N}");
    private readonly LogCollector _logs = new();
    private readonly List<MinuteBar> _a = WaveDay(A, Wednesday, 10_000m, 10m);
    private readonly List<MinuteBar> _b = WaveDay(B, Wednesday, 60_000m, 100m, phase: 0.2);

    public RecipeStrategyTests()
    {
        Directory.CreateDirectory(_folder);
    }

    private string RecipePath => Path.Combine(_folder, "current.json");

    public void Dispose()
    {
        Directory.Delete(_folder, recursive: true);
    }

    private RecipeStrategy Strategy(OrderSubmissionGate? gate = null, string? path = null) => new(
        Options.Create(new RecipeOptions { FilePath = path ?? RecipePath }),
        gate ?? OrderSubmissionGate.DryRun,
        Options.Create(new RiskConfig()),
        _logs.For<RecipeStrategy>());

    private void WriteRecipe(string text, int version)
    {
        File.WriteAllText(RecipePath, text);
        File.SetLastWriteTimeUtc(RecipePath, new DateTime(2026, 12, 16, 0, version, 0, DateTimeKind.Utc));
    }

    /// <summary>Asks the rule about every bar of the day, as if nothing were ever bought.</summary>
    private async Task<List<TradeSignal>> RunDay(RecipeStrategy strategy, IReadOnlyList<MinuteBar> bars)
    {
        var signals = new List<TradeSignal>();
        for (var n = 1; n <= bars.Count; n++)
        {
            if (await strategy.EvaluateAsync(Context(bars.Take(n).ToList()), TestContext.Current.CancellationToken) is { } signal)
            {
                signals.Add(signal);
            }
        }

        return signals;
    }

    [Fact]
    public async Task AGoodRecipe_DrivesItsRule_AndSaysWhichRecipeOnce()
    {
        WriteRecipe(Json(), 1);
        var strategy = Strategy();

        var signals = await RunDay(strategy, _a);

        var buy = Assert.Single(signals);
        Assert.Equal(OrderSide.Buy, buy.Side);
        Assert.Contains("recipe test-recipe-1 (opening-range-breakout)", buy.Reason, StringComparison.Ordinal);
        Assert.Equal("test-recipe-1", strategy.Active!.Id);
        var line = Assert.Single(_logs.Entries, e => e.Message.StartsWith("Recipe in use:", StringComparison.Ordinal));
        Assert.Contains("rule=opening-range-breakout", line.Message, StringComparison.Ordinal);
        Assert.Contains("rangeMinutes=15", line.Message, StringComparison.Ordinal);
    }

    public static TheoryData<string, string?, string> Unusable => new()
    {
        { "no path set", "", "no recipe path is set" },
        { "no file", "missing", "no recipe file" },
        { "unreadable", "{ not json", "not valid JSON" },
        { "unknown type", Json("follow-the-volume"), "is not known" },
        { "unknown version", Json(formatVersion: 7), "format version 7 is not known" },
        { "number out of range", Json(numbers: OrbNumbers.With("stopLossPercent", 50)), "stopLossPercent must be between" },
        { "not yet valid", Json(validFrom: "2026-12-17", validTo: "2026-12-31"), "not on 2026-12-16" },
        { "no longer valid", Json(validFrom: "2026-12-01", validTo: "2026-12-15"), "not on 2026-12-16" },
        { "the do-nothing recipe", Json("no-trade"), "" }
    };

    [Theory]
    [MemberData(nameof(Unusable))]
    public async Task ARecipeThatCannotBeUsed_TradesNothing_AndSaysWhyInOneLine(string what, string? content, string reason)
    {
        string path = RecipePath;
        if (content == "")
        {
            path = "";
        }
        else if (content == "missing")
        {
            path = Path.Combine(_folder, "nothing-here.json");
        }
        else
        {
            WriteRecipe(content!, 1);
        }

        var strategy = Strategy(path: path);

        Assert.Empty(await RunDay(strategy, _a));
        Assert.Empty(await RunDay(strategy, _b));
        if (reason.Length > 0)
        {
            var line = Assert.Single(_logs.Entries, e => e.Level == LogLevel.Warning);
            Assert.StartsWith("Recipe: none in use:", line.Message, StringComparison.Ordinal);
            Assert.Contains(reason, line.Message, StringComparison.Ordinal);
            Assert.EndsWith("The rule trades nothing.", line.Message, StringComparison.Ordinal);
        }

        Assert.False(string.IsNullOrEmpty(what));
    }

    [Fact]
    public async Task WithDryRunOff_ARecipeIsIgnored_NotEvenRead_AndNothingIsSignalled()
    {
        WriteRecipe(Json(), 1);
        var strategy = Strategy(OrderSubmissionGate.LiveForTests());

        Assert.Empty(await RunDay(strategy, _a));
        Assert.Empty(await RunDay(strategy, _b));
        Assert.Null(strategy.Active);
        var line = Assert.Single(_logs.Entries);
        Assert.Contains("DryRun is off", line.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(_logs.Entries, e => e.Message.Contains("Recipe in use", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AChangedFile_IsReadAgainWithoutARestart()
    {
        WriteRecipe(Json("no-trade", id: "first"), 1);
        var strategy = Strategy();
        Assert.Empty(await RunDay(strategy, _a[..30]));
        Assert.Equal("first", strategy.Active!.Id);

        WriteRecipe(Json("oversold-rebound", id: "second"), 2);
        var signals = new List<TradeSignal>();
        for (var n = 31; n <= _a.Count; n++)
        {
            if (await strategy.EvaluateAsync(Context(_a[..n]), TestContext.Current.CancellationToken) is { } s)
            {
                signals.Add(s);
            }
        }

        Assert.Equal("second", strategy.Active!.Id);
        Assert.NotEmpty(signals);
        Assert.All(signals, s => Assert.Contains("recipe second (oversold-rebound)", s.Reason, StringComparison.Ordinal));

        // Broken now: no new rule; the old one stays only while it holds something. Here nothing is held.
        WriteRecipe("{", 3);
        Assert.Null(await strategy.EvaluateAsync(Context(_b[..200]), TestContext.Current.CancellationToken));
        Assert.Null(strategy.Active);
    }

    [Fact]
    public async Task ARule_IsNotSwapped_WhileWhatItBoughtIsHeld_ButItMayOnlySellUntilThen()
    {
        var ct = TestContext.Current.CancellationToken;
        WriteRecipe(Json(id: "orb"), 1);
        var strategy = Strategy();

        // A breaks its opening range at 09:15; the rule buys.
        StrategyContext? bought = null;
        for (var n = 1; n <= 30 && bought is null; n++)
        {
            var context = Context(_a[..n]);
            if (await strategy.EvaluateAsync(context, ct) is { Side: OrderSide.Buy })
            {
                bought = context;
            }
        }

        Assert.NotNull(bought);

        // A new recipe arrives while the buy is waiting to fill (nothing in the balance yet).
        WriteRecipe(Json("no-trade", id: "next"), 2);
        var waiting = Context(_b[..(_a.IndexOf(bought.LastBar) + 2)]);
        Assert.Null(await strategy.EvaluateAsync(waiting, ct));
        Assert.Equal("orb", strategy.Active!.Id);

        // Filled and held: still the old rule. It buys nothing new, though C breaks its range ...
        var held = Held(A, 99, 10_160m);
        var c = WaveDay(C, Wednesday, 10_000m, 10m, phase: 1.6); // falls first, breaks its opening high late
        var lone = new OpeningRangeBreakoutRule(15, 1m, 0.8m, 300, new RuleSettings(1_000_000m, new TimeOnly(9, 0)));
        List<MinuteBar>? breakOfC = null;
        for (var n = 1; n <= c.Count && breakOfC is null; n++)
        {
            if (await lone.EvaluateAsync(Context(c[..n]), ct) is not null)
            {
                breakOfC = c[..n];
            }
        }

        Assert.NotNull(breakOfC);
        var withA = Context(breakOfC);
        Assert.Null(await strategy.EvaluateAsync(withA with { Balance = withA.Balance with { Positions = [held] } }, ct));
        Assert.Equal("orb", strategy.Active!.Id);

        // ... but it still sells what it holds when its exit comes.
        StrategyContext? sold = null;
        for (var n = _a.IndexOf(bought.LastBar) + 2; n <= _a.Count && sold is null; n++)
        {
            var context = Context(_a[..n], position: held);
            if (await strategy.EvaluateAsync(context, ct) is { Side: OrderSide.Sell })
            {
                sold = context;
            }
        }

        Assert.NotNull(sold);
        Assert.Equal("orb", strategy.Active!.Id);

        // Sold and nothing held: the new recipe takes over.
        var after = _a[..(_a.IndexOf(sold.LastBar) + 2)];
        Assert.Null(await strategy.EvaluateAsync(Context(after), ct));
        Assert.Equal("next", strategy.Active!.Id);
        Assert.Contains(_logs.Entries, e => e.Message.Contains("takes over once nothing the current rule (orb) bought is held", StringComparison.Ordinal));
    }

    [Fact]
    public async Task OnANewDay_AWaitingRecipeTakesOver_AfterTheFlattenLeftNothing()
    {
        var ct = TestContext.Current.CancellationToken;
        WriteRecipe(Json(id: "orb"), 1);
        var strategy = Strategy();
        Assert.NotEmpty(await RunDay(strategy, _a[..17])); // bought A (09:16 bar) on the last bar: its fill is not seen today

        WriteRecipe(Json("oversold-rebound", id: "next"), 2);
        Assert.Null(await strategy.EvaluateAsync(Context(_b[..100]), ct));
        Assert.Equal("orb", strategy.Active!.Id); // A's buy may have filled: wait

        var thursday = WaveDay(A, Thursday, 10_000m, 10m);
        await strategy.EvaluateAsync(Context(thursday[..1]), ct);
        Assert.Equal("next", strategy.Active!.Id);
    }
}
