using System.Text.Json;
using Stonk.Backtest;
using Stonk.Backtest.Cli;
using Stonk.Backtest.Data;
using Stonk.Backtest.Search;
using Stonk.Core.MarketData;
using Stonk.Core.Rules;

namespace Stonk.Tests.Backtest;

/// <summary>
/// The search's guards against fitting the past (docs/rule-blocks.md 3, 5.4, step 7): the
/// deflated Sharpe ratio, the trial ledger, the trade, day and symbol counts, the conditions
/// a recipe must meet, and the time limit. Made-up bars only, kept tiny like the rest.
/// </summary>
public sealed partial class RuleSearchTests
{
    private static readonly TimeSpan Minute = TimeSpan.FromMinutes(1);

    [Fact]
    public void TheDeflatedSharpeRatio_MatchesKnownValues()
    {
        Assert.Equal(0.5, DeflatedSharpe.NormalCdf(0d), 12);
        Assert.Equal(0.975, DeflatedSharpe.NormalCdf(1.959963984540054), 10);
        Assert.Equal(0.15865525393145707, DeflatedSharpe.NormalCdf(-1d), 10);
        Assert.Equal(0.9986501019683699, DeflatedSharpe.NormalCdf(3d), 10);
        Assert.Equal(9.865876450377e-10, DeflatedSharpe.NormalCdf(-6d), 15);
        Assert.Equal(1.959963984540054, DeflatedSharpe.InverseNormal(0.975), 8);
        Assert.Equal(-2.3263478740408408, DeflatedSharpe.InverseNormal(0.01), 8);
        Assert.Equal(-4.753424308822899, DeflatedSharpe.InverseNormal(1e-6), 7);
        foreach (var p in new[] { 1e-9, 0.001, 0.2, 0.5, 0.77, 0.999, 1 - 1e-9 })
        {
            Assert.Equal(p, DeflatedSharpe.NormalCdf(DeflatedSharpe.InverseNormal(p)), 12);
        }

        // The expected best of N standard normals: 0 for one, about 3.25 for a thousand, rising with N.
        Assert.Equal(0d, DeflatedSharpe.ExpectedMaxSharpe(1, 1d));
        Assert.InRange(DeflatedSharpe.ExpectedMaxSharpe(1000, 1d), 3.2, 3.3);
        Assert.Equal(2 * DeflatedSharpe.ExpectedMaxSharpe(1000, 1d), DeflatedSharpe.ExpectedMaxSharpe(1000, 4d), 12);
        Assert.True(DeflatedSharpe.ExpectedMaxSharpe(10_000, 1d) > DeflatedSharpe.ExpectedMaxSharpe(100, 1d));
        Assert.Equal(1d / 9, DeflatedSharpe.NullVariance(10), 15);

        // Returns that never vary, or average zero, have no Sharpe ratio to speak of.
        Assert.Equal(new ReturnShape(5, 0d, 0d, 3d), ReturnShape.Of([0.01m, 0.01m, 0.01m, 0.01m, 0.01m]));
        var swing = ReturnShape.Of([0.01m, -0.01m, 0.01m, -0.01m]);
        Assert.Equal((0d, 0d, 1d), (swing.Sharpe, swing.Skewness, swing.Kurtosis));
        var shape = ReturnShape.Of([0.02m, 0.01m, -0.005m, 0.015m, 0m, 0.01m]);
        Assert.Equal(0.05 / 6 / Math.Sqrt(0.00043333333333 / 5), shape.Sharpe, 6);

        // Against a bar of zero (one trial), a positive Sharpe ratio is more likely real the longer it held.
        var shortRun = DeflatedSharpe.Probability(shape, 0d);
        Assert.InRange(shortRun, 0.9, 0.99);
        Assert.True(DeflatedSharpe.Probability(shape with { Days = 60 }, 0d) > shortRun);
        Assert.True(DeflatedSharpe.Probability(shape, DeflatedSharpe.ExpectedMaxSharpe(1000, DeflatedSharpe.NullVariance(6))) < 0.5);
        Assert.Equal(0d, DeflatedSharpe.Probability(shape with { Days = 1 }, 0d));
    }

    [Fact]
    public async Task OnPureNoise_TheResultIsAlwaysNoTrade_EvenWithTheTradeCountsMet()
    {
        // Counts low enough that noise meets them: what stops it is the money and the deflated Sharpe ratio.
        var loose = Small() with { MinTrades = 2, MinTradedDays = 1, MinTradedSymbols = 1 };
        var looked = 0;
        foreach (var noise in new[] { 5, 6, 7, 8, 9 })
        {
            var data = Noise(30, seed: noise);
            foreach (var settings in new[] { loose with { Seed = noise }, SmallBlocks(seed: noise) with { MinTrades = 2, MinTradedDays = 1, MinTradedSymbols = 1 } })
            {
                var outcome = await Search(data, settings);
                Assert.Null(outcome.Chosen);
                Assert.Contains(outcome.Criteria, c => c.Met == false || outcome.Ranked.Count == 0);
                var recipe = RecipeFile.Parse(SearchReportWriter.FormatRecipe(outcome, Stamp()));
                Assert.Equal(RuleCatalog.NoTrade, recipe.Recipe!.RuleType);
                if (outcome.CheckDeflatedSharpe is not null)
                {
                    looked++;
                }
            }
        }

        // The conditions were looked at, not just skipped for want of a ranked candidate.
        Assert.True(looked >= 3, $"only {looked} searches had a ranked candidate");
    }

    [Fact]
    public async Task OnAPlantedPattern_ThePatternMeetsEveryCondition()
    {
        foreach (var settings in new[] { Small(), SmallBlocks() })
        {
            var outcome = await Search(Planted(28), settings);

            var chosen = Assert.IsType<SearchCandidate>(outcome.Chosen);
            Assert.Equal(10, outcome.Criteria.Count);
            Assert.All(outcome.Criteria, c => Assert.True(c.Met, $"{c.Name}: {c.Actual} (needs {c.Required})"));
            Assert.True(outcome.CheckDeflatedSharpe!.Passes);
            Assert.Equal(outcome.CandidatesTried, outcome.CheckDeflatedSharpe.Trials);
            Assert.True(outcome.CheckDeflatedSharpe.ExpectedMaxSharpe > 0d);
            Assert.True(outcome.HoldoutDeflatedSharpe!.Passes);
            Assert.Equal(1, outcome.HoldoutDeflatedSharpe.Trials);
            Assert.True(chosen.Check!.TradedSymbols >= 3 && chosen.Check.TradedDays >= 5);
            Assert.True(outcome.Holdout!.TradedSymbols >= 3 && outcome.Holdout.TradedDays >= 5);

            var report = SearchReportWriter.FormatReport(outcome, Stamp());
            Assert.Contains("못 미친 기준: 없음.", report, StringComparison.Ordinal);
            Assert.Contains("[만족] 남겨 둔 기간의 deflated Sharpe", report, StringComparison.Ordinal);
            Assert.Equal(RuleCatalog.OpeningRangeBreakout, SearchReportWriter.FormatOneRule(chosen)?.RuleType);
            using var ranking = JsonDocument.Parse(SearchReportWriter.FormatRanking(outcome));
            Assert.Equal(0, ranking.RootElement.GetProperty("criteriaNotMet").GetArrayLength());
            Assert.True(ranking.RootElement.GetProperty("deflatedSharpe").GetProperty("check").GetProperty("passes").GetBoolean());
        }
    }

    [Fact]
    public async Task TheReport_ListsTheConditionsNotMet()
    {
        // The pick fails on the held-back stretch: the report, the ranking and the recipe say which conditions.
        var traps = await Search(Planted(28, trapDays: 6), Small());
        Assert.NotNull(traps.Picked);
        Assert.Null(traps.Chosen);
        var report = SearchReportWriter.FormatReport(traps, Stamp());
        Assert.Contains("[못 미침] 남겨 둔 기간의 세후 수익", report, StringComparison.Ordinal);
        Assert.Contains("[못 미침] 남겨 둔 기간의 deflated Sharpe", report, StringComparison.Ordinal);
        Assert.Contains("못 미친 기준: 남겨 둔 기간의 세후 수익 (holdout-return)", report, StringComparison.Ordinal);
        Assert.Contains("[만족] 확인 기간의 deflated Sharpe", report, StringComparison.Ordinal);
        using (var evidence = JsonDocument.Parse(RecipeFile.Parse(SearchReportWriter.FormatRecipe(traps, Stamp())).Recipe!.Evidence!))
        {
            var notMet = evidence.RootElement.GetProperty("criteriaNotMet").EnumerateArray().Select(c => c.GetProperty("name").GetString()).ToList();
            Assert.Contains("holdout-return", notMet);
            Assert.DoesNotContain("check-return", notMet);
            Assert.Contains("holdout-return", evidence.RootElement.GetProperty("reason").GetString(), StringComparison.Ordinal);
        }

        // Too few symbols on the check part: no pick, and the held-back stretch is never read.
        var events = new List<SearchEvent>();
        var narrow = await Search(Planted(28), Small() with { MinTradedSymbols = 4 }, events.Add);
        Assert.Null(narrow.Picked);
        Assert.Null(narrow.Holdout);
        Assert.Null(narrow.HoldoutDeflatedSharpe);
        Assert.DoesNotContain(events, e => e.Kind == SearchEventKind.HoldoutStarted);
        Assert.Equal(["check-traded-symbols"], narrow.Criteria.Where(c => c.Met == false).Select(c => c.Name));
        Assert.All(narrow.Criteria.Where(c => c.Name.StartsWith("holdout-", StringComparison.Ordinal)), c => Assert.Null(c.Met));
        report = SearchReportWriter.FormatReport(narrow, Stamp());
        Assert.Contains("[못 미침] 확인 기간의 거래한 종목: 3 (기준 >= 4)", report, StringComparison.Ordinal);
        Assert.Contains("[보지 않음] 남겨 둔 기간의 세후 수익: 1등이 확인 기간의 기준을 못 넘어 남겨 둔 기간을 읽지 않았습니다", report, StringComparison.Ordinal);
        Assert.Contains("남겨 둔 기간을 읽지 않았습니다 (위의 못 미친 기준)", report, StringComparison.Ordinal);
        using var ranking = JsonDocument.Parse(SearchReportWriter.FormatRanking(narrow));
        Assert.Equal("check-traded-symbols", Assert.Single(ranking.RootElement.GetProperty("criteriaNotMet").EnumerateArray()).GetProperty("name").GetString());
        Assert.Equal(JsonValueKind.Null, ranking.RootElement.GetProperty("deflatedSharpe").GetProperty("holdout").ValueKind);
    }

    [Fact]
    public async Task TheTrialLedger_CountsEverySearchOfTheSameHeldBackStretch()
    {
        var path = Path.Combine(_root, "ledger", TrialLedger.FileName);
        var data = Planted(28);
        Task<SearchOutcome> Run(IMinuteBarSource source, int seed) =>
            new RuleSearch(source, new AllDataSymbolsWatchlist(), Backtest(), Small(seed: seed), ledger: TrialLedger.Open(path)).RunAsync(null, Ct);

        var first = await Run(data, 3);
        Assert.Equal((0, 0), (first.EarlierTrials, first.EarlierSearches));
        Assert.Equal(first.CandidatesTried, first.CheckDeflatedSharpe!.Trials);
        Assert.Equal(1, first.HoldoutDeflatedSharpe!.Trials);
        Assert.True(File.Exists(path));

        // Another seed on the same days: the first search's candidates count too, and so does its look at the held-back stretch.
        var second = await Run(data, 4);
        Assert.Equal((first.CandidatesTried, 1), (second.EarlierTrials, second.EarlierSearches));
        Assert.Equal(first.CandidatesTried + second.CandidatesTried, second.CheckDeflatedSharpe!.Trials);
        Assert.True(second.CheckDeflatedSharpe.ExpectedMaxSharpe > first.CheckDeflatedSharpe.ExpectedMaxSharpe);
        Assert.Equal(2, second.HoldoutDeflatedSharpe!.Trials);
        Assert.Contains(Inv($"이전 탐색 1번의 {first.CandidatesTried}개"), SearchReportWriter.FormatReport(second, Stamp()), StringComparison.Ordinal);

        // The same search again is not another search: only the other one counts.
        var again = await Run(data, 3);
        Assert.Equal((second.CandidatesTried, 1), (again.EarlierTrials, again.EarlierSearches));
        Assert.Equal(2, again.HoldoutDeflatedSharpe!.Trials);
        Assert.Equal(2, TrialLedger.Open(path).Count);

        // A day more pushes the held-back stretch forward: the count starts over.
        var later = await Run(Planted(29), 3);
        Assert.NotEqual(first.HoldoutTo, later.HoldoutTo);
        Assert.Equal((0, 0), (later.EarlierTrials, later.EarlierSearches));
        Assert.Equal(1, later.HoldoutDeflatedSharpe!.Trials);
        Assert.Equal(3, TrialLedger.Open(path).Count);

        // A ledger that cannot be read is not silently started over.
        File.WriteAllText(path, "{ not json");
        Assert.Throws<InvalidDataException>(() => TrialLedger.Open(path));
        File.WriteAllText(path, """{ "Kind": "something-else", "Version": 1, "Searches": [] }""");
        Assert.Throws<InvalidDataException>(() => TrialLedger.Open(path));
    }

    [Fact]
    public async Task AtTheTimeLimit_NoNewGenerationStarts_AndTheBestSoFarMeetsTheSameConditions()
    {
        // One minute of search per generation on this clock: a limit of 3 minutes is 3 generations.
        var data = Planted(28);
        var settings = Small() with { Generations = 6, StallGenerations = 0, TimeLimit = 3 * Minute };
        var events = new List<SearchEvent>();
        var limited = await new RuleSearch(data, new AllDataSymbolsWatchlist(), Backtest(), settings, clock: new StepClock(Minute))
            .RunAsync(events.Add, Ct);

        Assert.True(limited.TimeLimitReached);
        Assert.Equal(3 * Minute, limited.SearchTime);
        var (orb, rebound) = (limited.FoldTypes[0], limited.FoldTypes[1]);
        Assert.Equal((RuleCatalog.OpeningRangeBreakout, 3, FoldTypeSummary.StoppedByTimeLimit), (orb.RuleType, orb.Generations, orb.StoppedBy));
        Assert.Equal((0, 0, FoldTypeSummary.StoppedByTimeLimit), (rebound.Generations, rebound.Evaluated, rebound.StoppedBy));
        var stop = Assert.Single(events, e => e.Kind == SearchEventKind.TimeLimitReached);
        Assert.Equal((RuleCatalog.OpeningRangeBreakout, 3), (stop.RuleType, stop.Generation));
        Assert.Equal(3, events.Count(e => e.Kind == SearchEventKind.GenerationDone));

        // What it found is what a search of those very generations finds, judged by the same conditions.
        var same = await Search(data, settings with { Generations = 3, TimeLimit = null, RuleTypes = [RuleCatalog.OpeningRangeBreakout] });
        Assert.Equal(same.CandidatesTried, limited.CandidatesTried);
        Assert.Equal(same.Ranked.Select(c => c.Key), limited.Ranked.Select(c => c.Key));
        Assert.Equal(same.Criteria, limited.Criteria);
        Assert.Equal(same.Chosen?.Key, limited.Chosen?.Key);
        Assert.NotNull(limited.Chosen);

        // And it says so, in the report, the ranking and the recipe.
        Assert.Contains("탐색 시간이 한도 3분에 닿아 멈췄습니다 (탐색 시간 3분)", SearchReportWriter.FormatReport(limited, Stamp()), StringComparison.Ordinal);
        using (var ranking = JsonDocument.Parse(SearchReportWriter.FormatRanking(limited)))
        {
            Assert.True(ranking.RootElement.GetProperty("stoppedByTimeLimit").GetBoolean());
            Assert.Equal(0.05m, ranking.RootElement.GetProperty("settings").GetProperty("timeLimitHours").GetDecimal());
            Assert.Equal([3, 0], ranking.RootElement.GetProperty("generationsAtTimeLimit").EnumerateArray().Select(g => g.GetProperty("generations").GetInt32()));
            Assert.Equal("time-limit", ranking.RootElement.GetProperty("searchByFoldAndType")[1].GetProperty("stoppedBy").GetString());
        }

        using (var evidence = JsonDocument.Parse(RecipeFile.Parse(SearchReportWriter.FormatRecipe(limited, Stamp())).Recipe!.Evidence!))
        {
            Assert.True(evidence.RootElement.GetProperty("stoppedByTimeLimit").GetBoolean());
        }

        // Without a limit every generation runs.
        var unlimited = await new RuleSearch(data, new AllDataSymbolsWatchlist(), Backtest(), settings with { TimeLimit = null }, clock: new StepClock(Minute))
            .RunAsync(null, Ct);
        Assert.False(unlimited.TimeLimitReached);
        Assert.All(unlimited.FoldTypes, f => Assert.Equal((6, null), (f.Generations, f.StoppedBy)));
        Assert.Equal(12 * Minute, unlimited.SearchTime);
    }

    [Fact]
    public async Task ASearchCutOffAndResumed_CountsOnlyRealSearchTime_AndStopsWhereTheLimitStopsIt()
    {
        var data = Planted(28);
        var settings = Small() with { Generations = 4, StallGenerations = 0, TimeLimit = 6 * Minute };
        var fingerprint = new RuleSearch(data, new AllDataSymbolsWatchlist(), Backtest(), settings).Fingerprint();
        RuleSearch Make(string path, SearchSettings s, TimeProvider clock) =>
            new(data, new AllDataSymbolsWatchlist(), Backtest(), s, SearchCheckpoint.Open(path, fingerprint, out _), clock: clock);

        var whole = await Make(Path.Combine(_root, "whole", SearchCheckpoint.FileName), settings, new StepClock(Minute)).RunAsync(null, Ct);
        Assert.Equal(6 * Minute, whole.SearchTime);
        Assert.Equal([4, 2], whole.FoldTypes.Select(f => f.Generations));

        // Cut off after the third generation.
        var path = Path.Combine(_root, "cut", SearchCheckpoint.FileName);
        using (var cut = CancellationTokenSource.CreateLinkedTokenSource(Ct))
        {
            var generations = 0;
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Make(path, settings, new StepClock(Minute)).RunAsync(
                e =>
                {
                    if (e.Kind == SearchEventKind.GenerationDone && ++generations == 3)
                    {
                        cut.Cancel();
                    }
                },
                cut.Token));
        }

        Assert.True(SearchCheckpoint.Open(path, fingerprint, out _).TryGetSearchTime(2, out var saved));
        Assert.Equal(3 * Minute, saved);

        // Resumed days later (a clock far ahead): the time the process was off does not count, nor do
        // the generations taken from the file; it stops where the uncut search stopped, with the same ranking.
        var resumed = await Make(path, settings, new StepClock(Minute, start: TimeSpan.FromDays(3))).RunAsync(null, Ct);
        Assert.Equal(6 * Minute, resumed.SearchTime);
        Assert.Equal(whole.FoldTypes, resumed.FoldTypes);
        Assert.Equal(SearchReportWriter.FormatRanking(whole), SearchReportWriter.FormatRanking(resumed));
        Assert.Equal(SearchReportWriter.FormatRecipe(whole, Stamp()), SearchReportWriter.FormatRecipe(resumed, Stamp()));

        // Run again with the same limit, on a clock ten times slower: the same generations, the same result, at once.
        var replay = await Make(path, settings, new StepClock(5 * Minute)).RunAsync(null, Ct);
        Assert.Equal(6 * Minute, replay.SearchTime);
        Assert.Equal(SearchReportWriter.FormatRanking(whole), SearchReportWriter.FormatRanking(replay));

        // A larger limit goes on from there: the rule type the limit cut short gets its other generations.
        var more = await Make(path, settings with { TimeLimit = 20 * Minute }, new StepClock(Minute)).RunAsync(null, Ct);
        Assert.False(more.TimeLimitReached);
        Assert.Equal(8 * Minute, more.SearchTime);
        Assert.Equal([4, 4], more.FoldTypes.Select(f => f.Generations));
        var never = await Search(data, settings with { TimeLimit = null });
        Assert.Equal(never.Ranked.Select(c => c.Key), more.Ranked.Select(c => c.Key));
        Assert.Equal(never.Criteria, more.Criteria);
    }

    [Fact]
    public async Task TheCommand_KeepsATrialLedger_TakesATimeLimit_AndRefusesBadValues()
    {
        var bars = Path.Combine(_root, "bars-guards");
        var store = new MinuteBarStore(bars);
        var dates = Weekdays(28);
        for (var d = 0; d < dates.Count; d++)
        {
            for (var s = 0; s < Symbols.Length; s++)
            {
                store.Write(dates[d], Symbols[s], MinuteBarFile.SourceSynthetic, PlantedDay(Symbols[s], dates[d], d, s));
            }
        }

        var outDirectory = Path.Combine(_root, "search-guards");
        string[] Args(string seed, params string[] more) =>
        [
            "search", "--data", bars, "--out", outDirectory, "--cash", "10000000", "--seed", seed, "--population", "6",
            "--generations", "2", "--folds", "1", "--min-trades", "5", "--keep", "2", "--threads", "2", .. more
        ];

        var first = await Cli(Args("3"));
        Assert.Equal(BacktestCommandLine.ExitOk, first.ExitCode);
        Assert.Contains("시도 장부: ", first.Output, StringComparison.Ordinal);
        Assert.Contains("탐색 시간 한도: 6시간", first.Output, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(outDirectory, TrialLedger.FileName)));

        var second = await Cli(Args("4", "--time-limit", "90m", "--min-traded-days", "3", "--min-traded-symbols", "2"));
        Assert.Equal(BacktestCommandLine.ExitOk, second.ExitCode);
        Assert.Contains("탐색 시간 한도: 1.5시간", second.Output, StringComparison.Ordinal);
        var report = File.ReadAllText(Path.Combine(outDirectory, SearchReportWriter.ReportFile));
        Assert.Contains("같은 남겨 둔 기간의 이전 탐색 1번의", report, StringComparison.Ordinal);
        Assert.Contains("레시피를 내보내는 기준", report, StringComparison.Ordinal);
        using (var ranking = JsonDocument.Parse(File.ReadAllText(Path.Combine(outDirectory, SearchReportWriter.RankingFile))))
        {
            var settings = ranking.RootElement.GetProperty("settings");
            Assert.Equal((3, 2, 1.5m), (settings.GetProperty("minTradedDays").GetInt32(), settings.GetProperty("minTradedSymbols").GetInt32(), settings.GetProperty("timeLimitHours").GetDecimal()));
            Assert.Equal(1, ranking.RootElement.GetProperty("deflatedSharpe").GetProperty("earlierSearches").GetInt32());
        }

        var off = await Cli(Args("4", "--time-limit", "off"));
        Assert.Equal(BacktestCommandLine.ExitOk, off.ExitCode);
        Assert.Contains("탐색 시간 한도: 없음", off.Output, StringComparison.Ordinal);
        Assert.Contains("한도 없음 (--time-limit off)", File.ReadAllText(Path.Combine(outDirectory, SearchReportWriter.ReportFile)), StringComparison.Ordinal);

        foreach (var bad in new[]
                 {
                     new[] { "--time-limit", "0" }, ["--time-limit", "abc"], ["--time-limit", "5d"], ["--time-limit", "-1h"],
                     ["--min-traded-days", "0"], ["--min-traded-symbols", "0"]
                 })
        {
            var (code, _, message) = await Cli(Args("3", bad));
            Assert.True(BacktestCommandLine.ExitUsage == code, $"{string.Join(" ", bad)}: {code} {message}");
        }

        // A ledger it cannot read stops the search instead of counting from zero.
        File.WriteAllText(Path.Combine(outDirectory, TrialLedger.FileName), "{ broken");
        var broken = await Cli(Args("3"));
        Assert.Equal(BacktestCommandLine.ExitFailed, broken.ExitCode);
        Assert.Contains("시도 장부", broken.Error, StringComparison.Ordinal);
    }

    private static string Inv(FormattableString text) => text.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>A clock that moves on by <c>step</c> every time it is read: a generation's search time is one step.</summary>
    private sealed class StepClock(TimeSpan step, TimeSpan start = default) : TimeProvider
    {
        private long _now = start.Ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Interlocked.Add(ref _now, step.Ticks);
    }
}
