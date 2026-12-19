using System.Text.Json;
using Stonk.Backtest;
using Stonk.Backtest.Cli;
using Stonk.Backtest.Data;
using Stonk.Backtest.Search;
using Stonk.Core.MarketData;
using Stonk.Core.Rules;
using Stonk.Core.Rules.Blocks;

namespace Stonk.Tests.Backtest;

/// <summary>
/// The structure search (docs/rule-blocks.md 2.1, 2.2, step 6): block combinations,
/// structure and numbers together, on made-up bars only. Kept tiny, like the rest.
/// </summary>
public sealed partial class RuleSearchTests
{
    private static SearchSettings SmallBlocks(int seed = 3, int threads = 4, int folds = 1, decimal checkShare = 0.3m) =>
        Small(seed, threads, folds, checkShare) with { Blocks = true, Population = 16, Generations = 4, KeepPerType = 2 };

    /// <summary>Every candidate the outcome names, checked or not.</summary>
    private static IEnumerable<SearchCandidate> AllCandidates(SearchOutcome outcome) => outcome.Ranked.Concat(outcome.Excluded);

    [Fact]
    public async Task Blocks_TheSameSeed_GivesTheSameRanking_WhateverTheNumberOfThreads()
    {
        var data = Planted(28);
        var first = await Search(data, SmallBlocks(seed: 11, threads: 4));
        var second = await Search(data, SmallBlocks(seed: 11, threads: 1));
        var other = await Search(data, SmallBlocks(seed: 12, threads: 4));

        Assert.NotEmpty(first.Ranked);
        Assert.Equal(SearchReportWriter.FormatRanking(first), SearchReportWriter.FormatRanking(second));
        Assert.Equal(SearchReportWriter.FormatRecipe(first, Stamp()), SearchReportWriter.FormatRecipe(second, Stamp()));
        Assert.NotEqual(SearchReportWriter.FormatRanking(first), SearchReportWriter.FormatRanking(other));
    }

    [Fact]
    public async Task Blocks_EveryCandidate_IsAValidCombination_OfAtMostMaxEntryBlocks_AndSeveralStructuresAreTried()
    {
        foreach (var max in new[] { 1, 2, 3 })
        {
            var outcome = await Search(Planted(28), SmallBlocks() with { MaxEntryBlocks = max, Population = 24 });

            Assert.NotEmpty(AllCandidates(outcome));
            Assert.All(AllCandidates(outcome), c =>
            {
                Assert.Equal(BlockCatalog.RuleType, c.RuleType);
                var blocks = Assert.IsType<BlockRuleSetting>(c.Blocks);
                Assert.Null(BlockCatalog.Check(blocks));
                Assert.InRange(blocks.Entry.Count, 1, max);
                Assert.Equal(RuleSearch.StructureOf(blocks.Entry.Select(e => e.Block)), c.Structure);
            });

            var sizes = outcome.FoldStructures.Select(f => f.Structure.Split('&').Length).Distinct().Order().ToList();
            Assert.Equal(Enumerable.Range(1, max), sizes);
            Assert.True(outcome.FoldStructures.Count > max * 3, $"only {outcome.FoldStructures.Count} structures tried");
            Assert.Equal(outcome.CandidatesTried, outcome.FoldStructures.Sum(f => f.Evaluated));
        }
    }

    [Fact]
    public async Task Blocks_AtMostKeepCandidatesOfEachStructure_GoOnToTheCheck_PerFold()
    {
        var outcome = await Search(Planted(31), SmallBlocks(folds: 2, checkShare: 0.4m) with { Population = 24, KeepPerType = 1, MinTrades = 3 });

        var checkedPerFoldAndStructure = AllCandidates(outcome).GroupBy(c => (c.Fold, c.Structure)).ToList();
        Assert.All(checkedPerFoldAndStructure, g => Assert.Single(g));
        Assert.True(checkedPerFoldAndStructure.Select(g => g.Key.Structure).Distinct().Count() >= 2, "a single structure took every place");
        foreach (var summary in outcome.FoldStructures)
        {
            Assert.InRange(summary.KeptForCheck, 0, 1);
        }

        Assert.Equal(outcome.FoldTypes.Sum(f => f.KeptForCheck), outcome.FoldStructures.Sum(f => f.KeptForCheck));
    }

    [Fact]
    public async Task Blocks_OnlyTheGivenEntryBlocks_AreUsed()
    {
        string[] allowed = [BlockCatalog.OpeningRangeBreakout, BlockCatalog.VwapAbove, BlockCatalog.TimeWindow];
        var outcome = await Search(Planted(28), SmallBlocks() with { RuleTypes = allowed, Population = 20 });

        Assert.NotEmpty(outcome.FoldStructures);
        Assert.All(outcome.FoldStructures, f => Assert.All(f.Structure.Split('&'), b => Assert.Contains(b, allowed)));
        Assert.DoesNotContain(outcome.FoldStructures, f => f.Structure == BlockCatalog.TimeWindow); // it cannot stand alone
    }

    [Fact]
    public async Task Blocks_ASearchCutOff_AndResumed_GivesTheSameRankingToTheByte()
    {
        var data = Planted(31);
        var settings = SmallBlocks(folds: 2, checkShare: 0.4m);
        var whole = await Search(data, settings);
        var path = Path.Combine(_root, "resume-blocks", SearchCheckpoint.FileName);
        var fingerprint = new RuleSearch(data, new AllDataSymbolsWatchlist(), Backtest(), settings).Fingerprint();

        using (var cut = CancellationTokenSource.CreateLinkedTokenSource(Ct))
        {
            var generations = 0;
            var search = new RuleSearch(data, new AllDataSymbolsWatchlist(), Backtest(), settings, SearchCheckpoint.Open(path, fingerprint, out _));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => search.RunAsync(
                e =>
                {
                    if (e.Kind == SearchEventKind.GenerationDone && ++generations == 6)
                    {
                        cut.Cancel();
                    }
                },
                cut.Token));
        }

        var resumed = SearchCheckpoint.Open(path, fingerprint, out var start);
        Assert.Equal(CheckpointStart.Resumed, start);
        var saved = resumed.Count;
        Assert.True(saved > 0);

        var rest = new RuleSearch(data, new AllDataSymbolsWatchlist(), Backtest(), settings with { Threads = 1 }, resumed);
        var outcome = await rest.RunAsync(null, Ct);

        Assert.Equal(saved, rest.BacktestsReused);
        Assert.Equal(SearchReportWriter.FormatRanking(whole), SearchReportWriter.FormatRanking(outcome));
        Assert.Equal(SearchReportWriter.FormatRecipe(whole, Stamp()), SearchReportWriter.FormatRecipe(outcome, Stamp()));
        Assert.Equal(whole.BacktestsRun, outcome.BacktestsRun);

        var done = new RuleSearch(data, new AllDataSymbolsWatchlist(), Backtest(), settings, SearchCheckpoint.Open(path, fingerprint, out _));
        var replay = await done.RunAsync(null, Ct);
        Assert.Equal(whole.BacktestsRun, done.BacktestsReused);
        Assert.Equal(SearchReportWriter.FormatRanking(whole), SearchReportWriter.FormatRanking(replay));
    }

    [Fact]
    public void Blocks_TheFingerprint_CoversTheStructureSettings_AndLeavesTheOldSearchAlone()
    {
        var data = Planted(20);
        string Of(SearchSettings settings) => new RuleSearch(data, new AllDataSymbolsWatchlist(), Backtest(), settings).Fingerprint();

        var old = Of(Small());
        var blocks = Of(SmallBlocks());
        Assert.NotEqual(old, blocks);
        Assert.NotEqual(blocks, Of(SmallBlocks() with { MaxEntryBlocks = 3 }));
        Assert.NotEqual(blocks, Of(SmallBlocks() with { RuleTypes = [BlockCatalog.GapDown, BlockCatalog.VwapBelow] }));
        Assert.Equal(blocks, Of(SmallBlocks() with { Threads = 1 }));

        // The old search does not read the structure settings.
        Assert.Equal(old, Of(Small() with { MaxEntryBlocks = 3 }));
    }

    [Fact]
    public async Task Blocks_WhenTheLeadersStall_TheSearchStopsEarly_AndTheSameSeedStillGivesTheSameRanking()
    {
        var data = Planted(25);
        var settings = SmallBlocks() with { Population = 8, Generations = 15, StallGenerations = 2, RuleTypes = [BlockCatalog.OpeningRangeBreakout, BlockCatalog.TimeWindow] };

        var events = new List<SearchEvent>();
        var first = await Search(data, settings with { Threads = 4 }, events.Add);
        var second = await Search(data, settings with { Threads = 1 });
        var everyGeneration = await Search(data, settings with { StallGenerations = 0 });

        Assert.Equal(SearchReportWriter.FormatRanking(first), SearchReportWriter.FormatRanking(second));
        var stop = Assert.Single(events, e => e.Kind == SearchEventKind.StoppedEarly);
        Assert.Equal(BlockCatalog.RuleType, stop.RuleType);
        Assert.Equal(stop.Generation, Assert.Single(first.FoldTypes).Generations);
        Assert.True(stop.Generation < settings.Generations);
        Assert.Equal(settings.Generations, Assert.Single(everyGeneration.FoldTypes).Generations);
    }

    [Fact]
    public async Task Blocks_WithRecipeFormat1_TheRecipeIsFormat1_AChosenCombinationItCannotCarryIsNoTrade()
    {
        // A combination of one old rule type's block and no optional exit is that type.
        var orb = new BlockRuleSetting(
            [new EntryBlockSetting(BlockCatalog.OpeningRangeBreakout, new Dictionary<string, decimal> { ["rangeMinutes"] = 30m })],
            new Dictionary<string, decimal> { ["takeProfitPercent"] = 2m, ["stopLossPercent"] = 1m, ["exitByMinute"] = 300m },
            []);
        var part = new PartResult(FirstDay, FirstDay, 1, 0m, 0m, 0m, 0m, 0, 0m);
        var asType = SearchReportWriter.FormatOneRule(new SearchCandidate(BlockCatalog.RuleType, RuleSearch.FlatNumbers(orb), 1, part, null, null) { Blocks = orb });
        Assert.NotNull(asType);
        Assert.Equal(RuleCatalog.OpeningRangeBreakout, asType.Value.RuleType);
        Assert.Equal(
            RuleSearch.KeyOf(RuleCatalog.OpeningRangeBreakout, new Dictionary<string, decimal> { ["rangeMinutes"] = 30m, ["takeProfitPercent"] = 2m, ["stopLossPercent"] = 1m, ["exitByMinute"] = 300m }),
            RuleSearch.KeyOf(asType.Value.RuleType, asType.Value.Numbers));

        // With an optional exit, or two blocks, or a new block, it is not.
        var withExit = orb with { OptionalExits = [BlockCatalog.VwapTarget] };
        Assert.Null(SearchReportWriter.FormatOneRule(new SearchCandidate(BlockCatalog.RuleType, RuleSearch.FlatNumbers(withExit), 1, part, null, null) { Blocks = withExit }));
        var gap = orb with { Entry = [new EntryBlockSetting(BlockCatalog.GapDown, new Dictionary<string, decimal> { ["gapPercent"] = 1m })] };
        Assert.Null(SearchReportWriter.FormatOneRule(new SearchCandidate(BlockCatalog.RuleType, RuleSearch.FlatNumbers(gap), 1, part, null, null) { Blocks = gap }));

        // The key does not depend on the order the blocks are written in.
        var two = orb with { Entry = [orb.Entry[0], new EntryBlockSetting(BlockCatalog.VwapAbove, new Dictionary<string, decimal> { ["distancePercent"] = 0.5m })] };
        var swapped = two with { Entry = [two.Entry[1], two.Entry[0]] };
        Assert.Equal(RuleSearch.KeyOf(two), RuleSearch.KeyOf(swapped));
        Assert.NotEqual(RuleSearch.KeyOf(two), RuleSearch.KeyOf(two with { OptionalExits = [BlockCatalog.PreviousCloseTarget] }));

        // A whole search told to write format 1 (--recipe-format 1): whatever it chose, the recipe is format 1 and the worker's reader takes it.
        // Seeds 3 and 5 choose a lone opening-range-breakout block, seed 4 a gap-down block.
        var data = Planted(28);
        var asOldType = 0;
        var notWritten = 0;
        foreach (var seed in new[] { 3, 4, 5 })
        {
            var outcome = await Search(data, SmallBlocks(seed: seed) with { RecipeFormat = 1 });
            var read = RecipeFile.Parse(SearchReportWriter.FormatRecipe(outcome, Stamp()));
            Assert.Null(read.Problem);
            Assert.Equal(RecipeFile.FormatVersion, read.Recipe!.FormatVersion);
            var chosen = Assert.IsType<SearchCandidate>(outcome.Chosen);
            var rule = SearchReportWriter.FormatOneRule(chosen);
            Assert.Equal(rule?.RuleType ?? RuleCatalog.NoTrade, read.Recipe.RuleType);
            using var ranking = JsonDocument.Parse(SearchReportWriter.FormatRanking(outcome));
            if (rule is null)
            {
                notWritten++;
                Assert.Contains(SearchReportWriter.NeedsFormat2, read.Recipe.Evidence, StringComparison.Ordinal);
                Assert.Contains($"\"structure\": \"{chosen.Structure}\"", read.Recipe.Evidence, StringComparison.Ordinal);
                Assert.Contains("형식 2", SearchReportWriter.FormatReport(outcome, Stamp()), StringComparison.Ordinal);
                Assert.Equal(RuleCatalog.NoTrade, ranking.RootElement.GetProperty("chosen").GetString());
                continue;
            }

            // The old rule type the recipe names does on the check and held-back days what the combination did.
            asOldType++;
            Assert.Equal(chosen.Key, ranking.RootElement.GetProperty("chosen").GetString());
            RuleCatalog.TryGet(rule.Value.RuleType, out var type);
            foreach (var stretch in new[] { chosen.Check!, outcome.Holdout! })
            {
                var engine = new BacktestEngine(data, new AllDataSymbolsWatchlist(), Backtest() with { From = stretch.From, To = stretch.To });
                var result = await engine.RunAsync(type.Create(rule.Value.Numbers, RuleSettings.FromRisk(Backtest().Risk)), Ct);
                Assert.Equal(stretch, PartResult.Of(result, stretch.From, stretch.To));
            }
        }

        Assert.Equal((2, 1), (asOldType, notWritten));
    }

    [Fact]
    public async Task Blocks_TheCombinationsTheSearchRanks_DoNotLookAhead()
    {
        var data = Planted(12);
        var outcome = await Search(Planted(28), SmallBlocks() with { Population = 24 });
        var settings = RuleSettings.FromRisk(Backtest().Risk);
        var dates = data.ListDates();

        var probed = 0;
        foreach (var candidate in AllCandidates(outcome).Take(6))
        {
            foreach (var cut in new[] { new TimeOnly(9, 20), new TimeOnly(10, 0), new TimeOnly(13, 30) })
            {
                var probe = await LookAheadProbe.RunAsync(
                    data, dates[5], cut,
                    _ => EntryScreen.Wrap(BlockCatalog.Create(candidate.Blocks!, settings)),
                    new AllDataSymbolsWatchlist(), Backtest(), Ct);
                Assert.True(probe.IsConsistent, $"{candidate.Key}: {string.Join("; ", probe.Differences)}");
            }

            probed++;
        }

        Assert.True(probed >= 3);
    }

    [Fact]
    public async Task Blocks_TheCommand_SearchesStructures_AndRefusesBadOptions()
    {
        var bars = Path.Combine(_root, "bars-blocks");
        var store = new MinuteBarStore(bars);
        var dates = Weekdays(28);
        for (var d = 0; d < dates.Count; d++)
        {
            for (var s = 0; s < Symbols.Length; s++)
            {
                store.Write(dates[d], Symbols[s], MinuteBarFile.SourceSynthetic, PlantedDay(Symbols[s], dates[d], d, s));
            }
        }

        var outDirectory = Path.Combine(_root, "search-blocks");
        string[] common = ["search", "--data", bars, "--out", outDirectory, "--cash", "10000000", "--seed", "3",
            "--population", "12", "--generations", "3", "--folds", "1", "--min-trades", "5", "--keep", "2", "--threads", "2"];
        var (exitCode, output, error) = await Cli([.. common, "--blocks", "on", "--max-entry-blocks", "2"]);

        Assert.Equal(string.Empty, error);
        Assert.Equal(BacktestCommandLine.ExitOk, exitCode);
        Assert.Contains("접기 1/1 blocks 세대 3/3", output, StringComparison.Ordinal);
        Assert.Contains("진입 구조", File.ReadAllText(Path.Combine(outDirectory, SearchReportWriter.ReportFile)), StringComparison.Ordinal);
        using (var ranking = JsonDocument.Parse(File.ReadAllText(Path.Combine(outDirectory, SearchReportWriter.RankingFile))))
        {
            Assert.True(ranking.RootElement.GetProperty("settings").GetProperty("blocks").GetBoolean());
            Assert.Equal(2, ranking.RootElement.GetProperty("settings").GetProperty("maxEntryBlocks").GetInt32());
            Assert.NotEqual(0, ranking.RootElement.GetProperty("searchByFoldAndStructure").GetArrayLength());
        }

        Assert.Null(RecipeFile.Parse(File.ReadAllBytes(Path.Combine(outDirectory, SearchReportWriter.RecipeFileName))).Problem);

        foreach (var bad in new[]
                 {
                     new[] { "--max-entry-blocks", "2" },
                     ["--blocks", "on", "--max-entry-blocks", "4"],
                     ["--blocks", "on", "--max-entry-blocks", "0"],
                     ["--blocks", "on", "--types", BlockCatalog.TimeWindow],
                     ["--blocks", "on", "--types", "no-such-block"],
                     ["--types", BlockCatalog.GapDown],
                     ["--blocks", "maybe"]
                 })
        {
            var (code, _, message) = await Cli([.. common, .. bad]);
            Assert.True(BacktestCommandLine.ExitUsage == code, $"{string.Join(" ", bad)}: {code} {message}");
        }
    }
}
