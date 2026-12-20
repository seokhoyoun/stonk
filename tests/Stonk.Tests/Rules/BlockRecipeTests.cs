using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Stonk.Backtest;
using Stonk.Backtest.Cli;
using Stonk.Backtest.Data;
using Stonk.Core.Models;
using Stonk.Core.Rules;
using Stonk.Core.Rules.Blocks;
using Stonk.Core.Trading;
using Stonk.Tests.TestDoubles;
using Stonk.Worker.Recipes;
using static Stonk.Tests.Backtest.BacktestTestKit;
using static Stonk.Tests.Rules.BlockRecipeTestKit;
using static Stonk.Tests.Rules.RecipeTestKit;

namespace Stonk.Tests.Rules;

/// <summary>
/// Step 4 of docs/rule-blocks.md: recipe format 2 (a block combination). It is read
/// and checked by the same <see cref="RecipeFile"/> as format 1, passes or fails
/// <c>recipe verify</c> the same way, runs the block interpreter through
/// <see cref="Recipe.CreateRule"/>, and the worker's <see cref="RecipeStrategy"/>
/// uses it (DryRun only) or refuses it without trading. Every number here is made up.
/// </summary>
public sealed class BlockRecipeTests : IDisposable
{
    private static readonly RuleSettings Settings1M = new(1_000_000m, new TimeOnly(9, 0));

    private readonly string _folder = Path.Combine(Path.GetTempPath(), $"stonk-block-recipes-{Guid.NewGuid():N}");
    private readonly LogCollector _logs = new();
    private readonly List<MinuteBar> _a = WaveDay(A, Wednesday, 10_000m, 10m);
    private readonly List<MinuteBar> _b = WaveDay(B, Wednesday, 60_000m, 100m, phase: 1.6);

    public BlockRecipeTests()
    {
        Directory.CreateDirectory(_folder);
    }

    public void Dispose()
    {
        Directory.Delete(_folder, recursive: true);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string RecipePath => Path.Combine(_folder, "current.json");

    private string WriteRecipe(string text, int version = 1, string? path = null)
    {
        path ??= RecipePath;
        File.WriteAllText(path, text);
        File.SetLastWriteTimeUtc(path, new DateTime(2026, 12, 16, 0, version, 0, DateTimeKind.Utc));
        return path;
    }

    // ---- reading ----

    [Fact]
    public void AGoodFormat2Recipe_IsRead_WithItsBlocks_AndMakesTheBlockInterpreter()
    {
        var text = BlocksJson(
            entry:
            [
                Block("gap-down", ("gapPercent", 3.0m)),
                Block("vwap-below", ("distancePercent", 1.0m))
            ],
            exitNumbers: ExitNumbers(2.0m, 1.0m, 300),
            previousCloseTarget: true,
            vwapTarget: false);

        var read = RecipeFile.Parse(text);

        Assert.Null(read.Problem);
        var recipe = Assert.IsType<Recipe>(read.Recipe);
        Assert.Equal(2, recipe.FormatVersion);
        Assert.Equal("test-blocks-1", recipe.Id);
        Assert.Equal(BlockCatalog.RuleType, recipe.RuleType);
        Assert.Equal(new DateOnly(2026, 12, 1), recipe.ValidFrom);
        Assert.Equal(64, recipe.Sha256.Length);
        Assert.Contains("made-up numbers", recipe.Evidence, StringComparison.Ordinal);

        var blocks = Assert.IsType<BlockRuleSetting>(recipe.Blocks);
        Assert.Equal(["gap-down", "vwap-below"], blocks.Entry.Select(e => e.Block));
        Assert.Equal(3.0m, blocks.Entry[0].Numbers["gapPercent"]);
        Assert.Equal(1.0m, blocks.Entry[1].Numbers["distancePercent"]);
        Assert.Equal(300m, blocks.ExitNumbers["exitByMinute"]);
        Assert.Equal([BlockCatalog.PreviousCloseTarget], blocks.OptionalExits);

        // Flat, for the log, the status page and the day's virtual result.
        Assert.Equal(
            new Dictionary<string, decimal>
            {
                ["gap-down.gapPercent"] = 3.0m,
                ["vwap-below.distancePercent"] = 1.0m,
                ["takeProfitPercent"] = 2.0m,
                ["stopLossPercent"] = 1.0m,
                ["exitByMinute"] = 300m
            },
            recipe.Numbers);

        Assert.Equal(
            $"id=test-blocks-1, rule=blocks, entry=[gap-down{{gapPercent=3.0}} & vwap-below{{distancePercent=1.0}}], " +
            $"exit=[exitByMinute=300, stopLossPercent=1.0, takeProfitPercent=2.0], optionalExits=[previous-close-target], " +
            $"valid=2026-12-01..2026-12-31, sha256={recipe.Sha256[..12]}",
            recipe.Describe());

        var rule = Assert.IsType<BlockRule>(recipe.CreateRule(Settings1M));
        Assert.Equal("recipe test-blocks-1 (blocks)", rule.Name);
        Assert.Equal(2, rule.Entries.Count);
        Assert.Equal(4, rule.Exits.Count); // latest holding time, take profit, stop loss, previous close
        Assert.Equal(new TimeOnly(14, 0), rule.ExitBy);
    }

    [Fact]
    public void TheOptionalExits_AreOffWhenLeftOut_AndAskedInTheCatalogsOrder()
    {
        var neither = RecipeFile.Parse(BlocksJson(previousCloseTarget: null, vwapTarget: null)).Recipe!;
        Assert.Empty(neither.Blocks!.OptionalExits);
        Assert.Contains("optionalExits=[none]", neither.Describe(), StringComparison.Ordinal);

        var both = RecipeFile.Parse(BlocksJson(
            previousCloseTarget: null,
            vwapTarget: null,
            editExit: e =>
            {
                e["vwapTarget"] = true; // written first, asked second
                e["previousCloseTarget"] = true;
            })).Recipe!;
        Assert.Equal([BlockCatalog.PreviousCloseTarget, BlockCatalog.VwapTarget], both.Blocks!.OptionalExits);
    }

    public static TheoryData<string, string, string> Refused => new()
    {
        { "a version the program does not know", BlocksJson(formatVersion: 3), "format version 3 is not known" },
        { "an old rule type in version 2", BlocksJson(type: "opening-range-breakout"), "format version 2 is not known with rule type opening-range-breakout" },
        { "blocks in version 1", BlocksJson(formatVersion: 1), "recipe rule has unknown field(s) entry, exit" },
        { "no type", BlocksJson(editRule: r => r.Remove("type")), "no type" },
        { "an unknown block", BlocksJson(entry: [Block("follow-the-volume", ("x", 1))]), "entry block follow-the-volume is not known" },
        { "no entry", BlocksJson(editRule: r => r.Remove("entry")), "entry must be a list" },
        { "an entry that is not a list", BlocksJson(editRule: r => r["entry"] = Block("vwap-below", ("distancePercent", 1))), "entry must be a list" },
        { "no entry block", BlocksJson(entry: []), "needs 1 to 3 entry blocks (got 0)" },
        {
            "four entry blocks", BlocksJson(entry:
            [
                Block("gap-down", ("gapPercent", 1)), Block("vwap-below", ("distancePercent", 1)),
                Block("rsi-rebound", ("period", 14), ("level", 30)), Block("time-window", ("startMinute", 0), ("lengthMinutes", 60))
            ]),
            "needs 1 to 3 entry blocks (got 4)"
        },
        { "two of one family", BlocksJson(entry: [Block("gap-down", ("gapPercent", 1)), Block("gap-up", ("gapPercent", 1))]), "of one family" },
        { "one block twice", BlocksJson(entry: [Block("vwap-below", ("distancePercent", 1)), Block("vwap-below", ("distancePercent", 2))]), "of one family" },
        { "a time window alone", BlocksJson(entry: [Block("time-window", ("startMinute", 0), ("lengthMinutes", 60))]), "cannot be used alone" },
        { "a block number out of range", BlocksJson(entry: [Block("gap-down", ("gapPercent", 11))]), "gapPercent must be between" },
        { "a block number missing", BlocksJson(entry: [Block("rsi-rebound", ("period", 14))]), "needs the number(s) level" },
        { "an unknown block number", BlocksJson(entry: [Block("gap-down", ("gapPercent", 1), ("maxDailyLoss", 5))]), "has no number(s) maxDailyLoss" },
        { "a fraction where a whole number is due", BlocksJson(entry: [Block("rsi-rebound", ("period", 14.5), ("level", 30))]), "whole number" },
        { "a number written as text", BlocksJson(entry: [Block("gap-down", ("gapPercent", "1"))]), "not a number" },
        { "a block without numbers", BlocksJson(entry: [new Dictionary<string, object?> { ["block"] = "gap-down" }]), "has no numbers" },
        { "a block without a name", BlocksJson(entry: [new Dictionary<string, object?> { ["numbers"] = new Dictionary<string, object?>() }]), "has no block name" },
        { "an entry that is not an object", BlocksJson(editRule: r => r["entry"] = new[] { "gap-down" }), "must hold objects" },
        { "code in an entry block", BlocksJson(entry: [new Dictionary<string, object?> { ["block"] = "gap-down", ["numbers"] = new Dictionary<string, object?> { ["gapPercent"] = 1 }, ["expression"] = "close > open" }]), "unknown field(s) expression" },
        { "code in a rule", BlocksJson(editRule: r => r["expression"] = "close > open"), "unknown field(s) expression" },
        { "numbers on the rule itself", BlocksJson(editRule: r => r["numbers"] = ExitNumbers()), "unknown field(s) numbers" },
        { "no exit", BlocksJson(editRule: r => r.Remove("exit")), "no exit object" },
        { "an exit without numbers", BlocksJson(editExit: e => e.Remove("numbers")), "exit has no numbers" },
        { "an exit number out of range", BlocksJson(exitNumbers: ExitNumbers(takeProfit: 25m)), "takeProfitPercent must be between" },
        { "an exit number missing", BlocksJson(exitNumbers: new Dictionary<string, object?> { ["takeProfitPercent"] = 1, ["stopLossPercent"] = 1 }), "needs the number(s) exitByMinute" },
        { "a limit in the exit", BlocksJson(editExit: e => e["maxSingleOrderAmount"] = 1), "unknown field(s) maxSingleOrderAmount" },
        { "a limit in the exit numbers", BlocksJson(exitNumbers: new Dictionary<string, object?>(ExitNumbers()) { ["maxDailyLoss"] = 5 }), "has no number(s) maxDailyLoss" },
        { "an unknown optional exit", BlocksJson(editExit: e => e["trailingStop"] = true), "unknown field(s) trailingStop" },
        { "an optional exit that is not true or false", BlocksJson(editExit: e => e["vwapTarget"] = 1), "vwapTarget must be true or false" },
        { "an exit time that can never buy", BlocksJson(entry: [Block("opening-range-breakout", ("rangeMinutes", 60))], exitNumbers: ExitNumbers(exitBy: 60)), "exitByMinute must be later" },
        { "a window the exit closes before", BlocksJson(entry: [Block("vwap-below", ("distancePercent", 1)), Block("time-window", ("startMinute", 200), ("lengthMinutes", 60))], exitNumbers: ExitNumbers(exitBy: 200)), "exitByMinute must be later than startMinute" },
        { "DryRun in a recipe", BlocksJson(edit: r => r["dryRun"] = false), "unknown field(s) dryRun" },
        { "a field twice", BlocksJson().Replace("\"type\": \"blocks\",", "\"type\": \"blocks\", \"type\": \"blocks\",", StringComparison.Ordinal), "twice" },
        { "a block field twice", BlocksJson().Replace("\"block\": \"vwap-below\",", "\"block\": \"vwap-below\", \"block\": \"gap-down\",", StringComparison.Ordinal), "twice" },
        { "dates the wrong way round", BlocksJson(validFrom: "2026-12-31", validTo: "2026-12-01"), "validTo is before validFrom" },
        { "a bad id", BlocksJson(id: "has space"), "id must be" }
    };

    [Theory]
    [MemberData(nameof(Refused))]
    public void AFormat2RecipeThatIsNotFullyUnderstood_IsRefused_WithAReason(string what, string text, string reason)
    {
        var read = RecipeFile.Parse(text);

        Assert.Null(read.Recipe);
        Assert.NotNull(read.Problem);
        Assert.Contains(reason, read.Problem, StringComparison.Ordinal);
        Assert.False(string.IsNullOrWhiteSpace(what));
    }

    [Fact]
    public void EveryEntryBlock_CanBeWrittenInARecipe()
    {
        foreach (var type in BlockCatalog.Entries)
        {
            var numbers = type.Numbers.Select(n => (n.Name, (object)n.Min)).ToArray();
            var entry = new List<Dictionary<string, object?>> { Block(type.Name, numbers) };
            if (!type.StandsAlone)
            {
                entry.Add(Block("vwap-below", ("distancePercent", 1)));
            }

            var read = RecipeFile.Parse(BlocksJson(entry: entry, exitNumbers: ExitNumbers(exitBy: 375)));
            Assert.True(read.Recipe is not null, $"{type.Name}: {read.Problem}");
            Assert.IsType<BlockRule>(read.Recipe.CreateRule(Settings1M));
        }
    }

    // ---- the example and recipe verify ----

    private static IEnumerable<string> BlockExamples() =>
        Directory.GetFiles(Path.Combine(RecipeFileTests.RepositoryRoot(), "docs", "recipe-examples", "blocks"), "*.json");

    [Fact]
    public void TheFormat2Examples_AreReadAsTheyAre_AndSayTheirNumbersAreMadeUp()
    {
        var files = BlockExamples().ToList();
        Assert.NotEmpty(files);
        foreach (var file in files)
        {
            var read = RecipeFile.Read(file);
            Assert.True(read.Recipe is not null, $"{file}: {read.Problem}");
            Assert.Equal(2, read.Recipe.FormatVersion);
            Assert.NotNull(read.Recipe.Blocks);
            Assert.StartsWith("example-", read.Recipe.Id, StringComparison.Ordinal);
            Assert.Contains("made-up", read.Recipe.Evidence, StringComparison.Ordinal);
            Assert.IsType<BlockRule>(read.Recipe.CreateRule(Settings1M));
        }
    }

    [Fact]
    public void TheFormat2Example_PassesRecipeVerify_InTheWorkerAndTheResearchTool_WithTheSameLine()
    {
        var time = FakeTimeProvider.FromKst(2026, 12, 20, 20, 0);
        var services = new ServiceCollection().AddSingleton<TimeProvider>(time).BuildServiceProvider();
        foreach (var file in BlockExamples())
        {
            var worker = new StringWriter();
            Assert.Equal(RecipeCommand.ExitOk, RecipeCommand.Run(["verify", file], worker, new StringWriter(), services));
            var research = new StringWriter();
            Assert.Equal(RecipeVerifyCommand.ExitOk, RecipeVerifyCommand.Run(["verify", file], research, new StringWriter(), time));

            var sha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(file)));
            Assert.Equal($"ok id=example-blocks-0001 sha256={sha} rule=blocks valid=2026-12-21..2026-12-31", worker.ToString().TrimEnd());
            Assert.Equal(worker.ToString(), research.ToString());
        }
    }

    [Fact]
    public void RecipeVerify_RefusesABadFormat2Recipe_InOneLine()
    {
        var time = FakeTimeProvider.FromKst(2026, 12, 16, 20, 0);
        var services = new ServiceCollection().AddSingleton<TimeProvider>(time).BuildServiceProvider();
        var refused = new[]
        {
            WriteRecipe(BlocksJson(entry: [Block("follow-the-volume", ("x", 1))]), path: Path.Combine(_folder, "unknown.json")),
            WriteRecipe(BlocksJson(entry: [Block("gap-down", ("gapPercent", 1)), Block("gap-up", ("gapPercent", 1))]), path: Path.Combine(_folder, "family.json")),
            WriteRecipe(BlocksJson(formatVersion: 4), path: Path.Combine(_folder, "version.json")),
            WriteRecipe(BlocksJson(validFrom: "2026-12-01", validTo: "2026-12-15"), path: Path.Combine(_folder, "ended.json"))
        };
        foreach (var path in refused)
        {
            var worker = new StringWriter();
            Assert.Equal(RecipeCommand.ExitNotUsable, RecipeCommand.Run(["verify", path], worker, new StringWriter(), services));
            var research = new StringWriter();
            Assert.Equal(RecipeVerifyCommand.ExitNotUsable, RecipeVerifyCommand.Run(["verify", path], research, new StringWriter(), time));
            Assert.StartsWith("refused: ", worker.ToString(), StringComparison.Ordinal);
            Assert.Single(worker.ToString().TrimEnd().Split('\n'));
            Assert.Equal(worker.ToString(), research.ToString());
        }
    }

    // ---- what the rule does ----

    public static TheoryData<string> OldTypes => new() { "opening-range-breakout", "oversold-rebound" };

    /// <summary>A format 2 recipe of an old type's block trades as the format 1 recipe of that type (docs/rule-blocks.md 1.5).</summary>
    [Theory]
    [MemberData(nameof(OldTypes))]
    public async Task AnOldTypeWrittenAsBlocks_TradesAsItsFormat1Recipe(string type)
    {
        var old = RecipeFile.Parse(Json(type)).Recipe!;
        var entryNumbers = old.Numbers.Where(n => BlockCatalog.ExitNumbers.All(e => e.Name != n.Key)).Select(n => (n.Key, (object)n.Value)).ToArray();
        var exit = old.Numbers.Where(n => BlockCatalog.ExitNumbers.Any(e => e.Name == n.Key)).ToDictionary(n => n.Key, n => (object?)n.Value);
        var blocks = RecipeFile.Parse(BlocksJson(entry: [Block(type, entryNumbers)], exitNumbers: exit, vwapTarget: false)).Recipe!;

        var data = new InMemoryMinuteBarSource().Add(A, Wednesday, _a).Add(B, Wednesday, _b)
            .Add(A, Thursday, WaveDay(A, Thursday, 10_100m, 10m, phase: 2.0)).Add(B, Thursday, WaveDay(B, Thursday, 59_000m, 100m, phase: 0.4));
        var settings = RuleSettings.FromRisk(new RiskConfig());
        var expected = await RunAsync(data, old.CreateRule(settings), Settings(cash: 3_000_000m, flatten: true));
        var actual = await RunAsync(data, blocks.CreateRule(settings), Settings(cash: 3_000_000m, flatten: true));

        Assert.True(expected.Signals.Count(s => s.Side == OrderSide.Buy) >= 2, $"{type} should buy more than once on these days");
        Assert.Equal(
            expected.Signals.Select(s => (s.Date, s.Time, s.Symbol, s.Side, s.Quantity)),
            actual.Signals.Select(s => (s.Date, s.Time, s.Symbol, s.Side, s.Quantity)));
        Assert.Equal(
            expected.Fills.Select(f => (f.Date, f.Time, f.Symbol, f.Side, f.Quantity, f.Price, f.CashAfter)),
            actual.Fills.Select(f => (f.Date, f.Time, f.Symbol, f.Side, f.Quantity, f.Price, f.CashAfter)));
        Assert.All(actual.Signals, s => Assert.StartsWith("recipe test-blocks-1 (blocks): ", s.Reason, StringComparison.Ordinal));
    }

    private static InMemoryMinuteBarSource GappedWaves()
    {
        var source = new InMemoryMinuteBarSource();
        var dates = new[] { new DateOnly(2026, 12, 15), Wednesday, Thursday };
        for (var d = 0; d < dates.Length; d++)
        {
            source.Add(A, dates[d], WaveDay(A, dates[d], new[] { 10_600m, 10_000m, 9_500m }[d], 10m, phase: 0.3 * d));
            source.Add(B, dates[d], WaveDay(B, dates[d], new[] { 66_000m, 60_000m, 64_000m }[d], 100m, phase: 0.7 + d));
        }

        return source;
    }

    public static TheoryData<string, string> Probes => new()
    {
        { "gap-vwap", "09:20" }, { "gap-vwap", "11:40" },
        { "rebound-vwap", "10:00" }, { "rebound-vwap", "13:00" },
        { "rsi-window", "09:40" }, { "rsi-window", "12:30" }
    };

    private static string ProbeRecipe(string which) => which switch
    {
        "gap-vwap" => BlocksJson(
            entry: [Block("gap-down", ("gapPercent", 1.0m)), Block("vwap-below", ("distancePercent", 0.3m))],
            previousCloseTarget: true,
            vwapTarget: false),
        "rebound-vwap" => BlocksJson(),
        _ => BlocksJson(
            entry: [Block("rsi-rebound", ("period", 14), ("level", 30)), Block("time-window", ("startMinute", 0), ("lengthMinutes", 240))],
            vwapTarget: true)
    };

    [Theory]
    [MemberData(nameof(Probes))]
    public async Task AFormat2RecipesRule_DoesNotLookAhead(string which, string cut)
    {
        var recipe = RecipeFile.Parse(ProbeRecipe(which)).Recipe!;
        var settings = RuleSettings.FromRisk(new RiskConfig());

        var probe = await LookAheadProbe.RunAsync(
            GappedWaves(), Wednesday, T(cut),
            _ => recipe.CreateRule(settings),
            new AllDataSymbolsWatchlist(), Settings(cash: 3_000_000m, flatten: true), Ct);

        Assert.True(probe.IsConsistent, string.Join("; ", probe.Differences));

        // The probe means something only when the recipe trades on these days.
        var result = await RunAsync(GappedWaves(), recipe.CreateRule(settings), Settings(cash: 3_000_000m, flatten: true));
        Assert.Contains(result.Signals, s => s.Side == OrderSide.Buy);
    }

    // ---- the worker's recipe rule ----

    private RecipeStrategy Strategy(OrderSubmissionGate? gate = null) => new(
        Options.Create(new RecipeOptions { FilePath = RecipePath }),
        gate ?? OrderSubmissionGate.DryRun,
        Options.Create(new RiskConfig()),
        _logs.For<RecipeStrategy>());

    private static async Task<List<TradeSignal>> RunDay(RecipeStrategy strategy, IReadOnlyList<MinuteBar> bars)
    {
        var signals = new List<TradeSignal>();
        for (var n = 1; n <= bars.Count; n++)
        {
            if (await strategy.EvaluateAsync(Context(bars.Take(n).ToList()), Ct) is { } signal)
            {
                signals.Add(signal);
            }
        }

        return signals;
    }

    [Fact]
    public async Task AFormat2Recipe_DrivesTheBlockInterpreter_InTheWorker_AndSaysWhichRecipeOnce()
    {
        WriteRecipe(BlocksJson());
        var strategy = Strategy();

        var signals = await RunDay(strategy, _a);

        Assert.NotEmpty(signals);
        Assert.All(signals, s => Assert.Equal(OrderSide.Buy, s.Side)); // nothing is held in this run
        Assert.All(signals, s => Assert.StartsWith(
            "recipe test-blocks-1 (blocks): oversold-rebound(dropPercent=2, reboundPercent=0.5): ", s.Reason, StringComparison.Ordinal));
        Assert.All(signals, s => Assert.Contains(" & vwap-below(distancePercent=0.3): ", s.Reason, StringComparison.Ordinal));
        Assert.Equal(2, strategy.Active!.FormatVersion);
        var line = Assert.Single(_logs.Entries, e => e.Message.StartsWith("Recipe in use:", StringComparison.Ordinal));
        Assert.Contains("rule=blocks, entry=[oversold-rebound{dropPercent=2.0, reboundPercent=0.5} & vwap-below{distancePercent=0.3}]", line.Message, StringComparison.Ordinal);
        Assert.Contains("optionalExits=[vwap-target]", line.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(_logs.Entries, e => e.Level >= LogLevel.Warning);

        // The worker's signals are the interpreter's own.
        var direct = BlockCatalog.Create(strategy.Active.Blocks!, RuleSettings.FromRisk(new RiskConfig()) with { RecipeId = "test-blocks-1" });
        var expected = new List<TradeSignal>();
        for (var n = 1; n <= _a.Count; n++)
        {
            if (await direct.EvaluateAsync(Context(_a[..n]), Ct) is { } signal)
            {
                expected.Add(signal);
            }
        }

        Assert.Equal(expected, signals);
    }

    public static TheoryData<string, string> Unusable => new()
    {
        { BlocksJson(entry: [Block("follow-the-volume", ("x", 1))]), "entry block follow-the-volume is not known" },
        { BlocksJson(entry: [Block("gap-down", ("gapPercent", 1)), Block("gap-up", ("gapPercent", 1))]), "of one family" },
        { BlocksJson(entry: [Block("time-window", ("startMinute", 0), ("lengthMinutes", 60))]), "cannot be used alone" },
        { BlocksJson(entry: [Block("vwap-below", ("distancePercent", 50))]), "distancePercent must be between" },
        { BlocksJson(editExit: e => e["dryRun"] = false), "unknown field(s) dryRun" },
        { BlocksJson(formatVersion: 4), "format version 4 is not known (this program reads versions 1, 2 and 3)" },
        { BlocksJson(type: "oversold-rebound"), "format version 2 is not known with rule type oversold-rebound" },
        { BlocksJson().Replace("\"exit\"", "\"exit\": {}, \"exit\"", StringComparison.Ordinal), "twice" },
        { BlocksJson()[..200], "not valid JSON" }
    };

    [Theory]
    [MemberData(nameof(Unusable))]
    public async Task ABadFormat2Recipe_TradesNothing_AndSaysWhyInOneLine(string content, string reason)
    {
        WriteRecipe(content);
        var strategy = Strategy();

        Assert.Empty(await RunDay(strategy, _a));
        Assert.Empty(await RunDay(strategy, _b));
        Assert.Null(strategy.Active);
        var line = Assert.Single(_logs.Entries, e => e.Level == LogLevel.Warning);
        Assert.StartsWith("Recipe: none in use:", line.Message, StringComparison.Ordinal);
        Assert.Contains(reason, line.Message, StringComparison.Ordinal);
        Assert.EndsWith("The rule trades nothing.", line.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(_logs.Entries, e => e.Exception is not null);
    }

    [Fact]
    public async Task WithDryRunOff_AFormat2RecipeIsIgnored_NotEvenRead_AndNothingIsSignalled()
    {
        WriteRecipe(BlocksJson());
        var strategy = Strategy(OrderSubmissionGate.LiveForTests());

        Assert.Empty(await RunDay(strategy, _a));
        Assert.Empty(await RunDay(strategy, _b));
        Assert.Null(strategy.Active);
        var line = Assert.Single(_logs.Entries);
        Assert.Contains("DryRun is off", line.Message, StringComparison.Ordinal);

        // Even a format 2 file that is not a recipe at all makes no other line: it is not read.
        WriteRecipe("{ \"formatVersion\": 2, \"rule\": ", version: 2);
        Assert.Empty(await RunDay(strategy, _b));
        Assert.Single(_logs.Entries);
    }

    [Fact]
    public async Task ABadFormat2File_ArrivingWhileHolding_LeavesTheCurrentRuleToSell_ThenNothingTrades()
    {
        WriteRecipe(Json(id: "orb"));
        var strategy = Strategy();

        // The format 1 rule buys A on its opening range break.
        StrategyContext? bought = null;
        for (var n = 1; n <= 30 && bought is null; n++)
        {
            var context = Context(_a[..n]);
            if (await strategy.EvaluateAsync(context, Ct) is { Side: OrderSide.Buy })
            {
                bought = context;
            }
        }

        Assert.NotNull(bought);

        // A broken format 2 file arrives. While A is held the old rule stays, and only sells.
        WriteRecipe(BlocksJson(entry: [Block("gap-down", ("gapPercent", 1)), Block("gap-up", ("gapPercent", 1))]), version: 2);
        var held = Held(A, 99, 10_160m);
        StrategyContext? sold = null;
        for (var n = _a.IndexOf(bought.LastBar) + 2; n <= _a.Count && sold is null; n++)
        {
            var context = Context(_a[..n], position: held);
            var signal = await strategy.EvaluateAsync(context, Ct);
            Assert.NotEqual(OrderSide.Buy, signal?.Side);
            if (signal is { Side: OrderSide.Sell })
            {
                sold = context;
            }
        }

        Assert.NotNull(sold);
        Assert.Equal("orb", strategy.Active!.Id);

        // Flat: the broken file is refused, nothing takes over and nothing is bought for the rest of the day.
        Assert.Null(await strategy.EvaluateAsync(Context(_a[..(_a.IndexOf(sold.LastBar) + 2)]), Ct));
        Assert.Null(strategy.Active);
        Assert.Empty(await RunDay(strategy, _b));
        Assert.Null(strategy.Active);
        Assert.Contains(_logs.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("of one family", StringComparison.Ordinal));
    }
}
