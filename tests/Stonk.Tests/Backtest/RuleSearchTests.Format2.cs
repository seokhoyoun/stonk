using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Stonk.Backtest;
using Stonk.Backtest.Cli;
using Stonk.Backtest.Data;
using Stonk.Backtest.Reporting;
using Stonk.Backtest.Search;
using Stonk.Core.MarketData;
using Stonk.Core.Rules;
using Stonk.Core.Rules.Blocks;
using Stonk.Tests.TestDoubles;
using Stonk.Worker.Recipes;

namespace Stonk.Tests.Backtest;

/// <summary>
/// Step 9 of docs/rule-blocks.md: the structure search writes its choice as a format 2
/// recipe (a block combination) that both <c>recipe verify</c> commands accept and that
/// trades as the search said; no-trade stays a format 1 recipe; <c>--recipe-format 1</c>
/// keeps the old way. Made-up bars only.
/// </summary>
public sealed partial class RuleSearchTests
{
    /// <summary>
    /// The planted bars and a structure search of them whose choice is a gap-down block
    /// (seed 4): a combination no old rule type is. For the virtual fill test.
    /// </summary>
    internal static async Task<(InMemoryMinuteBarSource Data, SearchOutcome Outcome, BacktestSettings Backtest)> PlantedBlockSearchAsync()
    {
        var data = Planted(28);
        return (data, await Search(data, SmallBlocks(seed: 4)), Backtest());
    }

    [Fact]
    public async Task Blocks_TheRecipe_IsFormat2_AndTradesAsTheSearchSaid()
    {
        // Seeds 3 and 5 choose a lone opening-range-breakout block, seed 4 a gap-down block: all are written as blocks.
        var data = Planted(28);
        var structures = new List<string>();
        foreach (var seed in new[] { 3, 4, 5 })
        {
            var outcome = await Search(data, SmallBlocks(seed: seed));
            var chosen = Assert.IsType<SearchCandidate>(outcome.Chosen);
            var blocks = Assert.IsType<BlockRuleSetting>(chosen.Blocks);
            structures.Add(chosen.Structure);

            var read = RecipeFile.Parse(SearchReportWriter.FormatRecipe(outcome, Stamp()));
            Assert.Null(read.Problem);
            var recipe = read.Recipe!;
            Assert.Equal((RecipeFile.BlocksFormatVersion, BlockCatalog.RuleType), (recipe.FormatVersion, recipe.RuleType));

            // The combination read back is the one chosen: blocks, numbers, exits.
            var back = Assert.IsType<BlockRuleSetting>(recipe.Blocks);
            Assert.Equal(blocks.Entry.Select(e => (e.Block, Sorted(e.Numbers))), back.Entry.Select(e => (e.Block, Sorted(e.Numbers))));
            Assert.Equal(Sorted(blocks.ExitNumbers), Sorted(back.ExitNumbers));
            Assert.Equal(blocks.OptionalExits.Order(StringComparer.Ordinal), back.OptionalExits.Order(StringComparer.Ordinal));
            Assert.Equal(Sorted(RuleSearch.FlatNumbers(blocks)), Sorted(recipe.Numbers));

            // The ranking and the report name what the recipe carries; the evidence is the chosen one's.
            using (var ranking = JsonDocument.Parse(SearchReportWriter.FormatRanking(outcome)))
            {
                Assert.Equal(chosen.Key, ranking.RootElement.GetProperty("chosen").GetString());
                Assert.False(ranking.RootElement.TryGetProperty("noTradeReason", out _));
            }

            Assert.Contains("레시피 (형식 2, 블록 조합): ", SearchReportWriter.FormatReport(outcome, Stamp()), StringComparison.Ordinal);
            using (var evidence = JsonDocument.Parse(recipe.Evidence!))
            {
                Assert.False(evidence.RootElement.TryGetProperty("reason", out _));
                Assert.Equal(
                    outcome.Holdout!.TotalReturnRate,
                    evidence.RootElement.GetProperty("holdout").GetProperty("totalReturnRate").GetDecimal(),
                    6);
            }

            // The rule the recipe makes does on the check and held-back days what the search said.
            foreach (var stretch in new[] { chosen.Check!, outcome.Holdout! })
            {
                var engine = new BacktestEngine(data, new AllDataSymbolsWatchlist(), Backtest() with { From = stretch.From, To = stretch.To });
                var result = await engine.RunAsync(recipe.CreateRule(RuleSettings.FromRisk(Backtest().Risk)), Ct);
                Assert.Equal(stretch, PartResult.Of(result, stretch.From, stretch.To));
                Assert.All(result.Signals, s => Assert.StartsWith("recipe search-test (blocks): ", s.Reason, StringComparison.Ordinal));
            }
        }

        Assert.Equal([BlockCatalog.OpeningRangeBreakout, BlockCatalog.GapDown, BlockCatalog.OpeningRangeBreakout], structures);
    }

    [Fact]
    public async Task Blocks_WhenTheGuardsFail_TheRecipeIsStillFormat1NoTrade()
    {
        // The pick fails on the held-back stretch (traps), or nothing is worth checking (noise).
        var cases = new[]
        {
            (Data: Planted(30, trapDays: 6), Settings: SmallBlocks(seed: 21) with { Population = 20, Generations = 3 }, Picked: true),
            (Data: Noise(25, seed: 5), Settings: SmallBlocks(seed: 4), Picked: false)
        };
        foreach (var (data, settings, picked) in cases)
        {
            var outcome = await Search(data, settings);
            Assert.Null(outcome.Chosen);
            Assert.Equal(picked, outcome.Picked is not null);
            Assert.Null(SearchReportWriter.RuleToWrite(outcome));

            var recipe = RecipeFile.Parse(SearchReportWriter.FormatRecipe(outcome, Stamp())).Recipe!;
            Assert.Equal((RecipeFile.FormatVersion, RuleCatalog.NoTrade), (recipe.FormatVersion, recipe.RuleType));
            Assert.Null(recipe.Blocks);
            using var evidence = JsonDocument.Parse(recipe.Evidence!);
            Assert.DoesNotContain("--recipe-format", evidence.RootElement.GetProperty("reason").GetString(), StringComparison.Ordinal);
            Assert.Contains("레시피: no-trade (매매하지 않음).", SearchReportWriter.FormatReport(outcome, Stamp()), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task TheOldRuleTypes_WriteFormat1_UnlessAskedForFormat2_ThenTheirOwnBlockTradesTheSame()
    {
        var data = Planted(28);
        var format1 = await Search(data, Small());
        var format2 = await Search(data, Small() with { RecipeFormat = 2 });
        var chosen = Assert.IsType<SearchCandidate>(format1.Chosen);
        Assert.Equal(SearchReportWriter.FormatRanking(format1), SearchReportWriter.FormatRanking(format2));

        var one = RecipeFile.Parse(SearchReportWriter.FormatRecipe(format1, Stamp())).Recipe!;
        var two = RecipeFile.Parse(SearchReportWriter.FormatRecipe(format2, Stamp())).Recipe!;
        Assert.Equal((RecipeFile.FormatVersion, chosen.RuleType), (one.FormatVersion, one.RuleType));
        Assert.Equal((RecipeFile.BlocksFormatVersion, BlockCatalog.RuleType), (two.FormatVersion, two.RuleType));
        Assert.Equal([chosen.RuleType], two.Blocks!.Entry.Select(e => e.Block));
        Assert.Empty(two.Blocks.OptionalExits);

        var stretch = format2.Holdout!;
        foreach (var recipe in new[] { one, two })
        {
            var engine = new BacktestEngine(data, new AllDataSymbolsWatchlist(), Backtest() with { From = stretch.From, To = stretch.To });
            var result = await engine.RunAsync(recipe.CreateRule(RuleSettings.FromRisk(Backtest().Risk)), Ct);
            Assert.Equal(stretch, PartResult.Of(result, stretch.From, stretch.To));
        }
    }

    [Fact]
    public void TheRecipeFormat_Is1Or2()
    {
        Assert.Equal(1, new SearchSettings().WrittenRecipeFormat);
        Assert.Equal(2, new SearchSettings { Blocks = true }.WrittenRecipeFormat);
        Assert.Equal(1, new SearchSettings { Blocks = true, RecipeFormat = 1 }.WrittenRecipeFormat);
        Assert.Equal(2, new SearchSettings { RecipeFormat = 2 }.WrittenRecipeFormat);
        Assert.Throws<ArgumentException>(() => new SearchSettings { RecipeFormat = 3 }.Validate());
    }

    [Fact]
    public async Task SearchCommand_WithBlocksOn_WritesAFormat2Recipe_BothRecipeVerifiesAccept_AndRunRecipeRepeats()
    {
        var bars = Path.Combine(_root, "bars");
        var store = new MinuteBarStore(bars);
        var dates = Weekdays(28);
        for (var d = 0; d < dates.Count; d++)
        {
            for (var s = 0; s < Symbols.Length; s++)
            {
                store.Write(dates[d], Symbols[s], MinuteBarFile.SourceSynthetic, PlantedDay(Symbols[s], dates[d], d, s));
            }
        }

        var outDirectory = Path.Combine(_root, "search");
        var (exitCode, output, error) = await Cli(
            "search", "--data", bars, "--out", outDirectory, "--cash", "10000000", "--seed", "4", "--blocks", "on",
            "--population", "16", "--generations", "4", "--folds", "1", "--min-trades", "5", "--keep", "2", "--threads", "4",
            "--valid-from", "2026-02-16", "--valid-to", "2026-02-27", "--recipe-id", "search-blocks-1");
        Assert.Equal(string.Empty, error);
        Assert.Equal(BacktestCommandLine.ExitOk, exitCode);

        var recipePath = Path.Combine(outDirectory, SearchReportWriter.RecipeFileName);
        var recipe = RecipeFile.Read(recipePath).Recipe!;
        Assert.Equal((RecipeFile.BlocksFormatVersion, BlockCatalog.RuleType), (recipe.FormatVersion, recipe.RuleType));
        Assert.Contains($"recipe.json sha256={recipe.Sha256}", output, StringComparison.Ordinal);
        Assert.Contains("레시피 (형식 2, 블록 조합): ", output, StringComparison.Ordinal);
        using var ranking = JsonDocument.Parse(File.ReadAllText(Path.Combine(outDirectory, SearchReportWriter.RankingFile)));
        Assert.Equal(RuleSearch.KeyOf(recipe.Blocks!), ranking.RootElement.GetProperty("chosen").GetString());

        // The check the server's recipe fetch runs, in the worker and in the research tool: the same "ok" line.
        var time = FakeTimeProvider.FromKst(2026, 2, 13, 20, 0);
        var services = new ServiceCollection().AddSingleton<TimeProvider>(time).BuildServiceProvider();
        var worker = new StringWriter();
        Assert.Equal(RecipeCommand.ExitOk, RecipeCommand.Run(["verify", recipePath], worker, new StringWriter(), services));
        var research = new StringWriter();
        Assert.Equal(RecipeVerifyCommand.ExitOk, RecipeVerifyCommand.Run(["verify", recipePath], research, new StringWriter(), time));
        Assert.Equal(
            $"ok id=search-blocks-1 sha256={recipe.Sha256} rule=blocks valid=2026-02-16..2026-02-27",
            worker.ToString().TrimEnd());
        Assert.Equal(worker.ToString(), research.ToString());

        // run --recipe on the held-back stretch: the result the recipe's evidence trusts most.
        var holdout = ranking.RootElement.GetProperty("holdout");
        var period = holdout.GetProperty("period");
        var runOut = Path.Combine(_root, "run-holdout");
        var run = await Cli(
            "run", "--data", bars, "--out", runOut, "--recipe", recipePath, "--cash", "10000000",
            "--from", period[0].GetString()!, "--to", period[1].GetString()!);
        Assert.Equal(BacktestCommandLine.ExitOk, run.ExitCode);
        Assert.Contains("rule=blocks", run.Output, StringComparison.Ordinal);
        using var summary = JsonDocument.Parse(File.ReadAllText(Path.Combine(runOut, ReportWriter.SummaryJsonFile)));
        var totals = summary.RootElement.GetProperty("summary");
        Assert.Equal(holdout.GetProperty("totalReturnRate").GetDecimal(), Math.Round(totals.GetProperty("totalReturnRate").GetDecimal(), 6));
        Assert.Equal(holdout.GetProperty("trades").GetInt32(), totals.GetProperty("closedTradeCount").GetInt32());
        Assert.True(holdout.GetProperty("trades").GetInt32() > 0);

        // --recipe-format 1 on the same search: format 1, or no-trade when the choice is no old type.
        var formatOne = Path.Combine(_root, "search-format1");
        var old = await Cli(
            "search", "--data", bars, "--out", formatOne, "--cash", "10000000", "--seed", "4", "--blocks", "on", "--recipe-format", "1",
            "--population", "16", "--generations", "4", "--folds", "1", "--min-trades", "5", "--keep", "2", "--threads", "4");
        Assert.Equal(BacktestCommandLine.ExitOk, old.ExitCode);
        Assert.Equal(RecipeFile.FormatVersion, RecipeFile.Read(Path.Combine(formatOne, SearchReportWriter.RecipeFileName)).Recipe!.FormatVersion);

        var bad = await Cli("search", "--data", bars, "--out", Path.Combine(_root, "bad"), "--cash", "10000000", "--recipe-format", "3");
        Assert.Equal(BacktestCommandLine.ExitUsage, bad.ExitCode);
    }

    private static SortedDictionary<string, decimal> Sorted(IReadOnlyDictionary<string, decimal> numbers) => new(numbers.ToDictionary(), StringComparer.Ordinal);
}
