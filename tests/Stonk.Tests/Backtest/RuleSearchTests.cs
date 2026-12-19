using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using Stonk.Backtest;
using Stonk.Backtest.Cli;
using Stonk.Backtest.Data;
using Stonk.Backtest.Reporting;
using Stonk.Backtest.Search;
using Stonk.Backtest.Synthetic;
using Stonk.Core.Interfaces;
using Stonk.Core.MarketData;
using Stonk.Core.Models;
using Stonk.Core.Rules;

namespace Stonk.Tests.Backtest;

/// <summary>
/// The rule search (docs/rule-search.md), on made-up bars only. The searches here
/// are kept tiny so the suite stays fast; they check the method, not any rule.
/// </summary>
public sealed partial class RuleSearchTests : IDisposable
{
    private static readonly string[] Symbols = ["005930", "000660", "035420"];
    private static readonly DateOnly FirstDay = new(2026, 1, 5);

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"stonk-search-{Guid.NewGuid():N}");

    public RuleSearchTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        Directory.Delete(_root, recursive: true);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static SearchSettings Small(int seed = 3, int threads = 4, int folds = 1, decimal checkShare = 0.3m) => new()
    {
        Seed = seed,
        Population = 8,
        Generations = 3,
        Folds = folds,
        CheckShare = checkShare,
        MinTrades = 5,
        KeepPerType = 3,
        Threads = threads
    };

    private static BacktestSettings Backtest() => new()
    {
        InitialCash = 10_000_000m,
        Risk = new RiskConfig { MaxSingleOrderAmount = 1_000_000m }
    };

    private static List<DateOnly> Weekdays(int count)
    {
        var days = new List<DateOnly>();
        for (var day = FirstDay; days.Count < count; day = day.AddDays(1))
        {
            if (day.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday))
            {
                days.Add(day);
            }
        }

        return days;
    }

    /// <summary>
    /// A planted pattern: each day the price wobbles in a narrow band for the first
    /// half hour, then climbs about 4% in an hour and stays there. Buying the break
    /// of the opening high and selling a couple of percent higher wins every day.
    /// </summary>
    private static List<MinuteBar> PlantedDay(string symbol, DateOnly date, int dayIndex, int symbolIndex)
    {
        const decimal tick = 10m;
        var basePrice = 10_000m + 1_000m * symbolIndex + 100m * (dayIndex % 5);
        var bars = new List<MinuteBar>();
        decimal Price(int minute) => minute switch
        {
            < 30 => basePrice + tick * ((minute + symbolIndex) % 3 - 1),
            < 90 => basePrice + tick * 2 + tick * Math.Round((minute - 30) * 40m / 60m),
            _ => basePrice + tick * 42 + tick * (minute % 2)
        };

        for (var minute = 0; minute < 390; minute++)
        {
            var open = Price(minute);
            var close = Price(minute + 1);
            bars.Add(new MinuteBar(
                symbol, date, new TimeOnly(9, 0).AddMinutes(minute), open, Math.Max(open, close), Math.Min(open, close), close, 50_000));
        }

        return bars;
    }

    /// <summary>
    /// A trap: the same quiet first half hour, then one tick above its high and a steady
    /// fall of about 5%. Buying the break loses every day.
    /// </summary>
    private static List<MinuteBar> TrapDay(string symbol, DateOnly date, int dayIndex, int symbolIndex)
    {
        const decimal tick = 10m;
        var basePrice = 10_000m + 1_000m * symbolIndex + 100m * (dayIndex % 5);
        var bars = new List<MinuteBar>();
        decimal Price(int minute) => minute switch
        {
            < 30 => basePrice + tick * ((minute + symbolIndex) % 3 - 1),
            < 33 => basePrice + tick * 2,
            < 93 => basePrice + tick * 2 - tick * Math.Round((minute - 33) * 50m / 60m),
            _ => basePrice - tick * 48 + tick * (minute % 2)
        };

        for (var minute = 0; minute < 390; minute++)
        {
            var open = Price(minute);
            var close = Price(minute + 1);
            bars.Add(new MinuteBar(
                symbol, date, new TimeOnly(9, 0).AddMinutes(minute), open, Math.Max(open, close), Math.Min(open, close), close, 50_000));
        }

        return bars;
    }

    /// <param name="trapDays">The last this many days are traps instead of the planted pattern.</param>
    private static InMemoryMinuteBarSource Planted(int days, int trapDays = 0)
    {
        var source = new InMemoryMinuteBarSource();
        var dates = Weekdays(days);
        for (var d = 0; d < dates.Count; d++)
        {
            for (var s = 0; s < Symbols.Length; s++)
            {
                var bars = d >= dates.Count - trapDays ? TrapDay(Symbols[s], dates[d], d, s) : PlantedDay(Symbols[s], dates[d], d, s);
                source.Add(Symbols[s], dates[d], bars, MinuteBarFile.SourceSynthetic);
            }
        }

        return source;
    }

    private static InMemoryMinuteBarSource Noise(int days, int seed)
    {
        var source = new InMemoryMinuteBarSource();
        var settings = new SyntheticDataSettings { Seed = seed, Symbols = Symbols, From = FirstDay, Days = days };
        foreach (var (date, symbol, bars) in SyntheticBarGenerator.Generate(settings))
        {
            source.Add(symbol, date, bars, MinuteBarFile.SourceSynthetic);
        }

        return source;
    }

    private static Task<SearchOutcome> Search(IMinuteBarSource source, SearchSettings settings, Action<SearchEvent>? progress = null) =>
        new RuleSearch(source, new AllDataSymbolsWatchlist(), Backtest(), settings).RunAsync(progress, Ct);

    [Fact]
    public void Folds_SearchEarlierDays_AndCheckOnlyLaterOnes()
    {
        var dates = Weekdays(36);
        var folds = FoldPlan.Plan(dates, folds: 3, checkShare: 0.3m);

        // 11 check days: room for two windows of at least 5 days, not three.
        Assert.Equal(2, folds.Count);
        Assert.Equal((dates[0], dates[24], dates[25], dates[^1]), (folds[0].SearchFrom, folds[0].SearchTo, folds[0].CheckFrom, folds[0].CheckTo));
        Assert.Equal((dates[0], dates[30], dates[31], dates[^1]), (folds[1].SearchFrom, folds[1].SearchTo, folds[1].CheckFrom, folds[1].CheckTo));
        Assert.All(folds, f => Assert.True(f.SearchTo < f.CheckFrom));
        Assert.Throws<ArgumentException>(() => FoldPlan.Plan(Weekdays(12), 1, 0.3m));
    }

    [Fact]
    public void TheLastStretch_IsHeldBack_BeforeTheFoldsAreCut()
    {
        var dates = Weekdays(45);
        var plan = FoldPlan.Plan(dates, folds: 3, checkShare: 0.3m, holdoutShare: 0.2m);

        // 9 days held back; the folds are cut from the 36 days before, as above.
        Assert.Equal((dates[36], dates[^1], 9), (plan.HoldoutFrom, plan.HoldoutTo, plan.HoldoutDays));
        Assert.Equal(dates[35], plan.RankingEnd);
        Assert.Equal(FoldPlan.Plan(dates.Take(36).ToList(), 3, 0.3m), plan.Folds);
        Assert.All(plan.Folds, f => Assert.True(f.CheckTo < plan.HoldoutFrom));

        Assert.Throws<ArgumentException>(() => FoldPlan.Plan(Weekdays(20), 1, 0.3m, 0.2m)); // 4 days held back
        Assert.Throws<ArgumentException>(() => FoldPlan.Plan(Weekdays(20), 1, 0.3m, 0m));
    }

    [Fact]
    public async Task TheSameSeed_GivesTheSameRanking_WhateverTheNumberOfThreads()
    {
        var data = Planted(25);
        var tiny = Small() with { Population = 6, Generations = 2 };

        var first = await Search(data, tiny with { Seed = 11, Threads = 4 });
        var second = await Search(data, tiny with { Seed = 11, Threads = 1 });
        var other = await Search(data, tiny with { Seed = 12, Threads = 4 });

        Assert.NotEmpty(first.Ranked);
        Assert.Equal(SearchReportWriter.FormatRanking(first), SearchReportWriter.FormatRanking(second));
        Assert.NotEqual(SearchReportWriter.FormatRanking(first), SearchReportWriter.FormatRanking(other));
        Assert.True(first.CandidatesTried > first.Ranked.Count);
    }

    [Fact]
    public async Task WhileSearching_TheCheckDaysAreNeverRead_AndTheHeldBackDaysOnlyAfterTheChoice()
    {
        var log = new ConcurrentQueue<(string Marker, DateOnly Date)>();
        var data = new RecordingSource(Planted(31), log);

        var outcome = await Search(data, Small(folds: 2, checkShare: 0.4m) with { Population = 6, Generations = 2 }, e =>
        {
            if (e.Kind is SearchEventKind.FoldSearchStarted or SearchEventKind.FoldSearchFinished or SearchEventKind.FoldCheckStarted
                or SearchEventKind.HoldoutStarted)
            {
                log.Enqueue(($"{e.Kind}:{e.Fold}", default));
            }
        });

        Assert.Equal(2, outcome.Folds.Count);
        var entries = log.ToList();
        foreach (var fold in outcome.Folds)
        {
            var start = entries.IndexOf(($"{SearchEventKind.FoldSearchStarted}:{fold.Number}", default));
            var end = entries.IndexOf(($"{SearchEventKind.FoldSearchFinished}:{fold.Number}", default));
            var reads = entries.Skip(start + 1).Take(end - start - 1).ToList();
            Assert.NotEmpty(reads);
            Assert.All(reads, r => Assert.True(r.Date <= fold.SearchTo, $"fold {fold.Number} read {r.Date} while searching"));
            Assert.All(reads, r => Assert.True(r.Date < fold.CheckFrom));
        }

        // The check does read the later days, after the search of its fold finished.
        var checkStart = entries.IndexOf(($"{SearchEventKind.FoldCheckStarted}:1", default));
        Assert.Contains(entries.Skip(checkStart), r => r.Date >= outcome.Folds[0].CheckFrom);

        // Nothing reads a held-back day before the choice is made; then only the one run does.
        Assert.NotNull(outcome.Picked);
        var holdoutStart = entries.IndexOf(($"{SearchEventKind.HoldoutStarted}:0", default));
        Assert.True(holdoutStart > 0);
        Assert.All(entries.Take(holdoutStart), r => Assert.True(r.Date < outcome.HoldoutFrom, $"read held-back day {r.Date} before the choice"));
        Assert.Contains(entries.Skip(holdoutStart), r => r.Date >= outcome.HoldoutFrom);
        Assert.Equal(outcome.HoldoutFrom, outcome.Holdout!.From);
        Assert.Equal(outcome.HoldoutDays, outcome.Holdout.Days);
    }

    [Fact]
    public async Task OnPureNoise_NothingBeatsDoingNothing_AndTheRecipeIsNoTrade()
    {
        var outcome = await Search(Noise(25, seed: 5), Small());

        Assert.Null(outcome.Chosen);
        Assert.True(outcome.CandidatesTried > 0);
        var recipe = RecipeFile.Parse(SearchReportWriter.FormatRecipe(outcome, Stamp()));
        Assert.Null(recipe.Problem);
        Assert.Equal(RuleCatalog.NoTrade, recipe.Recipe!.RuleType);
        Assert.Contains("\"reason\"", recipe.Recipe.Evidence, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OnAPlantedPattern_ARuleThatTradesItRanksFirst()
    {
        var outcome = await Search(Planted(28), Small());

        var chosen = Assert.IsType<SearchCandidate>(outcome.Chosen);
        Assert.Same(outcome.Picked, chosen);
        Assert.True(outcome.Holdout!.TotalReturnRate > 0m);
        Assert.Equal(RuleCatalog.OpeningRangeBreakout, chosen.RuleType);
        Assert.True(chosen.Numbers["rangeMinutes"] < 90); // the climb ends 90 minutes after the open
        Assert.True(chosen.Check!.TotalReturnRate > 0m);
        Assert.True(chosen.Check.Trades >= 5);
        Assert.Same(chosen, outcome.Ranked[0]);

        // Ranked by the check part, best first, all with enough trades.
        Assert.All(outcome.Ranked, c => Assert.True(c.Check!.Trades >= 5));
        Assert.Equal(
            outcome.Ranked.Select(c => c.Check!.AverageDailyReturnRate).OrderByDescending(r => r),
            outcome.Ranked.Select(c => c.Check!.AverageDailyReturnRate));
    }

    [Fact]
    public async Task TheSearch_WritesDailyCsv_AndTheShareOfWatchedSymbolsWithBars()
    {
        // The planted bars, but the third symbol has no file on the first three days.
        var full = Planted(28);
        var source = new InMemoryMinuteBarSource();
        var dates = full.ListDates();
        for (var d = 0; d < dates.Count; d++)
        {
            foreach (var symbol in Symbols.Where(s => d >= 3 || s != Symbols[2]))
            {
                source.Add(symbol, dates[d], full.TryRead(dates[d], symbol)!.Bars, MinuteBarFile.SourceSynthetic);
            }
        }

        var outcome = await new RuleSearch(source, new FixedWatchlist(Symbols), Backtest(), Small()).RunAsync(null, Ct);

        Assert.Equal(28, outcome.WatchlistDays.Count);
        Assert.Equal(dates, outcome.WatchlistDays.Select(d => d.Date));
        Assert.All(outcome.WatchlistDays.Take(3), d => Assert.Equal((3, 2, "fixed"), (d.Watched, d.WithData, d.Origin)));
        Assert.All(outcome.WatchlistDays.Skip(3), d => Assert.Equal((3, 3), (d.Watched, d.WithData)));

        var report = SearchReportWriter.FormatReport(outcome, Stamp());
        Assert.Contains("감시 종목 가운데 시세가 있는 몫: 81 / 84 (종목·날, 96.4%), 시세가 빠진 종목이 있는 날 3일 / 28일.", report, StringComparison.Ordinal);

        var folder = Path.Combine(_root, "out");
        SearchReportWriter.WriteAll(folder, outcome, Stamp());
        var daily = File.ReadAllLines(Path.Combine(folder, SearchReportWriter.DailyFile));
        Assert.Equal("date,watched_symbols,watched_symbols_with_data,watchlist_origin", daily[0]);
        Assert.Equal(29, daily.Length);
        Assert.Equal($"{dates[0]:yyyy-MM-dd},3,2,fixed", daily[1]);
        Assert.Equal($"{dates[3]:yyyy-MM-dd},3,3,fixed", daily[4]);
    }

    [Fact]
    public async Task WhenThePickDoesNotMakeMoneyOnTheHeldBackDays_TheRecipeIsNoTrade()
    {
        // The planted pattern until the held-back stretch, then days where buying the break loses.
        var outcome = await Search(Planted(28, trapDays: 6), Small());

        var picked = Assert.IsType<SearchCandidate>(outcome.Picked);
        Assert.Equal(RuleCatalog.OpeningRangeBreakout, picked.RuleType);
        Assert.True(picked.Check!.TotalReturnRate > 0m);
        Assert.Equal(6, outcome.HoldoutDays);
        Assert.True(outcome.Holdout!.TotalReturnRate <= 0m);
        Assert.Null(outcome.Chosen);

        var recipe = RecipeFile.Parse(SearchReportWriter.FormatRecipe(outcome, Stamp()));
        Assert.Equal(RuleCatalog.NoTrade, recipe.Recipe!.RuleType);
        using var evidence = JsonDocument.Parse(recipe.Recipe.Evidence!);
        Assert.Contains("held-back", evidence.RootElement.GetProperty("reason").GetString(), StringComparison.Ordinal);
        Assert.Equal(
            Math.Round(outcome.Holdout.TotalReturnRate, 6),
            evidence.RootElement.GetProperty("holdout").GetProperty("totalReturnRate").GetDecimal());
        Assert.Contains("no-trade", SearchReportWriter.FormatReport(outcome, Stamp()), StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheCommand_ReadsAnImportedDataFolder_AndItsRecipe_GivesTheSameResultWithRunRecipe()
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

            // As import-days leaves it: the symbols the worker watched that day (here two of the three).
            var watched = d % 2 == 0 ? new[] { Symbols[0], Symbols[1] } : new[] { Symbols[1], Symbols[2] };
            TradingDayRecordFile.Write(
                Path.Combine(bars, dates[d].ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), TradingDayRecord.FileName),
                TradingDayRecord.Create(
                    dates[d],
                    new TradingDaySession(TradingDaySession.StatusOpen, "09:00", "15:30", null, "Asia/Seoul"),
                    new TradingDayWatchlist(watched, "watch-symbols", new DateTimeOffset(dates[d], new TimeOnly(9, 0), TimeSpan.FromHours(9)), [])));
        }

        var outDirectory = Path.Combine(_root, "search");
        var (exitCode, output, error) = await Cli(
            "search", "--data", bars, "--out", outDirectory, "--cash", "10000000", "--seed", "3",
            "--population", "8", "--generations", "3", "--folds", "1", "--min-trades", "5", "--keep", "3", "--threads", "4",
            "--valid-from", "2026-02-02", "--valid-to", "2026-02-13", "--recipe-id", "search-test-1");

        Assert.Equal(string.Empty, error);
        Assert.Equal(BacktestCommandLine.ExitOk, exitCode);
        Assert.Contains("서버가 기록한 그날의 감시 종목", output, StringComparison.Ordinal);
        Assert.Contains("접기 1/1 opening-range-breakout 세대 3/3", output, StringComparison.Ordinal);
        var report = File.ReadAllText(Path.Combine(outDirectory, SearchReportWriter.ReportFile));
        Assert.Contains("과거의 좋은 성적은 앞으로의 성적을 약속하지 않습니다", report, StringComparison.Ordinal);
        Assert.Contains("가짜 시세", report, StringComparison.Ordinal);
        Assert.Contains("남겨 둔 기간의 결과 (가장 믿을 만한 숫자)", report, StringComparison.Ordinal);

        using var ranking = JsonDocument.Parse(File.ReadAllText(Path.Combine(outDirectory, SearchReportWriter.RankingFile)));
        var top = ranking.RootElement.GetProperty("ranked")[0];
        Assert.True(ranking.RootElement.GetProperty("candidatesTried").GetInt32() > 0);
        foreach (var field in new[] { "ruleType", "numbers", "search", "check" })
        {
            Assert.True(top.TryGetProperty(field, out _), field);
        }

        // The written recipe is one the worker accepts, with the evidence and the dates asked for.
        var recipePath = Path.Combine(outDirectory, SearchReportWriter.RecipeFileName);
        var read = RecipeFile.Read(recipePath);
        Assert.Null(read.Problem);
        var recipe = read.Recipe!;
        Assert.Contains($"recipe.json sha256={recipe.Sha256}", output, StringComparison.Ordinal); // what the server will log
        Assert.Equal(top.GetProperty("ruleType").GetString(), recipe.RuleType);
        Assert.Equal(("search-test-1", new DateOnly(2026, 2, 2), new DateOnly(2026, 2, 13)), (recipe.Id, recipe.ValidFrom, recipe.ValidTo));
        using var evidence = JsonDocument.Parse(recipe.Evidence!);
        Assert.Equal(
            top.GetProperty("check").GetProperty("totalReturnRate").GetDecimal(),
            evidence.RootElement.GetProperty("check").GetProperty("totalReturnRate").GetDecimal());
        var holdout = ranking.RootElement.GetProperty("holdout");
        Assert.Equal(
            holdout.GetProperty("totalReturnRate").GetDecimal(),
            evidence.RootElement.GetProperty("holdout").GetProperty("totalReturnRate").GetDecimal());
        Assert.StartsWith("holdout", evidence.RootElement.GetProperty("trustMost").GetString(), StringComparison.Ordinal);

        // Run on the check part with run --recipe: the same result the ranking reports.
        var check = top.GetProperty("check");
        var period = check.GetProperty("period");
        var runOut = Path.Combine(_root, "run");
        var run = await Cli(
            "run", "--data", bars, "--out", runOut, "--recipe", recipePath, "--cash", "10000000",
            "--from", period[0].GetString()!, "--to", period[1].GetString()!);
        Assert.Equal(BacktestCommandLine.ExitOk, run.ExitCode);
        using var summary = JsonDocument.Parse(File.ReadAllText(Path.Combine(runOut, ReportWriter.SummaryJsonFile)));
        var totals = summary.RootElement.GetProperty("summary");
        Assert.Equal(check.GetProperty("totalReturnRate").GetDecimal(), Math.Round(totals.GetProperty("totalReturnRate").GetDecimal(), 6));
        Assert.Equal(check.GetProperty("maxDrawdownRate").GetDecimal(), Math.Round(totals.GetProperty("maxDrawdownRate").GetDecimal(), 6));
        Assert.Equal(check.GetProperty("trades").GetInt32(), totals.GetProperty("closedTradeCount").GetInt32());
        Assert.Equal(check.GetProperty("days").GetInt32(), totals.GetProperty("tradingDays").GetInt32());

        // And on the held-back stretch: the figure the recipe's evidence trusts most.
        var heldPeriod = holdout.GetProperty("period");
        var heldOut = Path.Combine(_root, "run-holdout");
        var heldRun = await Cli(
            "run", "--data", bars, "--out", heldOut, "--recipe", recipePath, "--cash", "10000000",
            "--from", heldPeriod[0].GetString()!, "--to", heldPeriod[1].GetString()!);
        Assert.Equal(BacktestCommandLine.ExitOk, heldRun.ExitCode);
        using var heldSummary = JsonDocument.Parse(File.ReadAllText(Path.Combine(heldOut, ReportWriter.SummaryJsonFile)));
        var heldTotals = heldSummary.RootElement.GetProperty("summary");
        Assert.Equal(holdout.GetProperty("totalReturnRate").GetDecimal(), Math.Round(heldTotals.GetProperty("totalReturnRate").GetDecimal(), 6));
        Assert.Equal(holdout.GetProperty("trades").GetInt32(), heldTotals.GetProperty("closedTradeCount").GetInt32());
    }

    [Fact]
    public async Task TheCommand_RefusesBadSearchOptions()
    {
        var bars = Path.Combine(_root, "bars");
        Directory.CreateDirectory(bars);

        var population = await Cli("search", "--data", bars, "--out", _root, "--cash", "1000000", "--population", "1");
        Assert.Equal(BacktestCommandLine.ExitUsage, population.ExitCode);
        var type = await Cli("search", "--data", bars, "--out", _root, "--cash", "1000000", "--types", "no-trade");
        Assert.Equal(BacktestCommandLine.ExitUsage, type.ExitCode);
        var recipe = await Cli("search", "--data", bars, "--out", _root, "--cash", "1000000", "--strategy", "x");
        Assert.Equal(BacktestCommandLine.ExitUsage, recipe.ExitCode);
        var id = await Cli("search", "--data", bars, "--out", _root, "--cash", "1000000", "--recipe-id", "a b");
        Assert.Equal(BacktestCommandLine.ExitUsage, id.ExitCode);
        var holdout = await Cli("search", "--data", bars, "--out", _root, "--cash", "1000000", "--holdout-share", "1");
        Assert.Equal(BacktestCommandLine.ExitUsage, holdout.ExitCode);
        var empty = await Cli("search", "--data", bars, "--out", _root, "--cash", "1000000");
        Assert.Equal(BacktestCommandLine.ExitFailed, empty.ExitCode);
        Assert.Contains("너무 짧습니다", empty.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WhenTheLeaderStalls_TheSearchOfThatTypeStopsEarly_AndTheSameSeedStillGivesTheSameRanking()
    {
        var data = Planted(25);
        var settings = Small() with { Population = 6, Generations = 12, StallGenerations = 2 };

        var events = new List<SearchEvent>();
        var first = await Search(data, settings with { Threads = 4 }, events.Add);
        var second = await Search(data, settings with { Threads = 1 });
        var everyGeneration = await Search(data, settings with { StallGenerations = 0 });

        Assert.Equal(SearchReportWriter.FormatRanking(first), SearchReportWriter.FormatRanking(second));
        Assert.Contains(first.FoldTypes, f => f.Generations < settings.Generations);
        Assert.All(everyGeneration.FoldTypes, f => Assert.Equal(settings.Generations, f.Generations));
        Assert.True(first.BacktestsRun < everyGeneration.BacktestsRun);

        // It stops right after the leader's score has not risen for two generations.
        foreach (var stop in events.Where(e => e.Kind == SearchEventKind.StoppedEarly))
        {
            var generations = events.Where(e => e.Kind == SearchEventKind.GenerationDone && e.Fold == stop.Fold && e.RuleType == stop.RuleType).ToList();
            Assert.Equal(stop.Generation, generations.Count);
            Assert.Equal(first.FoldTypes.Single(f => f.Fold == stop.Fold && f.RuleType == stop.RuleType).Generations, stop.Generation);
        }

        Assert.Contains(events, e => e.Kind == SearchEventKind.StoppedEarly);
        using var ranking = JsonDocument.Parse(SearchReportWriter.FormatRanking(first));
        Assert.Equal(2, ranking.RootElement.GetProperty("settings").GetProperty("stallGenerations").GetInt32());
        Assert.True(ranking.RootElement.GetProperty("searchByFoldAndType")[0].TryGetProperty("generations", out _));
    }

    /// <summary>
    /// The search of the two old rule types gives, to the byte, the ranking and the recipe it
    /// gave before the structure search came in (docs/rule-blocks.md step 6). The hashes were
    /// taken from the search as it was before that step, on these settings and made-up bars, with
    /// line ends made <c>\n</c> (the indented JSON writer uses the platform's own).
    /// Step 7 added fields (the deflated Sharpe ratio, the export conditions, the time limit) and
    /// reworded the no-trade reasons; the hashes were taken again after checking that, with those
    /// left out, every field of both files was as before and every chosen recipe the same.
    /// </summary>
    [Fact]
    public async Task TheOldRuleTypes_GiveTheSameRankingAndRecipe_AsTheSearchBeforeTheStructureSearch()
    {
        var cases = new (string Name, Func<InMemoryMinuteBarSource> Data, SearchSettings Settings, string Expected)[]
        {
            ("planted", () => Planted(28), Small(), "c753fc5006213632301dbf4caaf2b53ef4f495b39b08d68a6fe65c716fe70294"),
            ("noise", () => Noise(25, seed: 5), Small(), "b875e1e6900b6c54809f567672712ddeece4e02d57185f1a950f3a6d2724014c"),
            ("two-folds", () => Planted(31), Small(folds: 2, checkShare: 0.4m) with { Population = 6, Generations = 4 }, "5ef5287f01bd125bfc98e0e68569015bf655753c2472fb18b4e85a2f2fda3b4e"),
            ("stall", () => Planted(25), Small() with { Population = 6, Generations = 12, StallGenerations = 2 }, "ce05a2485ce4077eeaa9d011142b49ae4af87abee4861ac6f3c03f41cd99a40b"),
            ("rebound-only", () => Noise(30, seed: 8), Small(seed: 9) with { RuleTypes = [RuleCatalog.OversoldRebound], MinTrades = 2 }, "bf53a88f4789040a8b7be93d3fa59b6274758695439406b9ac54e97d2ba30bdc"),
            ("traps", () => Planted(30, trapDays: 6), Small(seed: 21) with { Population = 10, Generations = 4 }, "f6fd8cbaf6652a599e6c9c3698710d382effe9de187f5bda7411a8670c93b5b7")
        };

        var actual = new List<string>();
        foreach (var (name, data, settings, _) in cases)
        {
            var outcome = await Search(data(), settings);
            var bytes = System.Text.Encoding.UTF8.GetBytes(SearchReportWriter.FormatRanking(outcome).ReplaceLineEndings("\n"))
                .Concat(System.Text.Encoding.UTF8.GetBytes(System.Text.Encoding.UTF8.GetString(SearchReportWriter.FormatRecipe(outcome, Stamp())).ReplaceLineEndings("\n")))
                .ToArray();
            actual.Add(name + "=" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes)));
        }

        Assert.Equal(cases.Select(c => c.Name + "=" + c.Expected), actual);
    }

    [Fact]
    public async Task TheEntryScreen_ChangesNoBacktest_AndNoRanking()
    {
        // Every candidate's whole backtest (signals, fills, trades, days) is the same with the screen and without.
        var noise = Noise(12, seed: 21);
        var random = new Random(4);
        var ruleSettings = RuleSettings.FromRisk(Backtest().Risk);
        for (var i = 0; i < 30; i++)
        {
            ITradingStrategy rule = i % 2 == 0
                ? new OpeningRangeBreakoutRule(random.Next(5, 121), 0.1m * random.Next(5, 80), 0.1m * random.Next(5, 80), random.Next(30, 390), ruleSettings)
                : new OversoldReboundRule(0.1m * random.Next(5, 60), 0.1m * random.Next(1, 30), 0.1m * random.Next(5, 80), 0.1m * random.Next(5, 80), random.Next(30, 390), ruleSettings);
            var engine = new BacktestEngine(noise, new AllDataSymbolsWatchlist(), Backtest());
            var plain = await engine.RunAsync(rule, Ct);
            var screened = await engine.RunAsync(EntryScreen.Wrap(rule), Ct);
            Assert.NotSame(rule, EntryScreen.Wrap(rule));
            Assert.Equal(plain.Signals, screened.Signals);
            Assert.Equal(plain.Fills, screened.Fills);
            Assert.Equal(plain.Trades, screened.Trades);
            Assert.Equal(plain.RejectedOrders, screened.RejectedOrders);
            Assert.Equal(plain.Days, screened.Days);
            Assert.Equal(plain.Notes, screened.Notes);
        }

        // And the whole search, to the byte, on noise and on the planted pattern.
        foreach (var data in new[] { Noise(25, seed: 5), Planted(25) })
        {
            var on = await Search(data, Small() with { ScreenEntries = true });
            var off = await Search(data, Small() with { ScreenEntries = false });
            Assert.Equal(SearchReportWriter.FormatRanking(off), SearchReportWriter.FormatRanking(on));
            Assert.Equal(SearchReportWriter.FormatRecipe(off, Stamp()), SearchReportWriter.FormatRecipe(on, Stamp()));
        }
    }

    [Fact]
    public async Task ASearchCutOff_AndResumed_GivesTheSameRankingAsOneNeverCutOff()
    {
        var data = Planted(31);
        var settings = Small(folds: 2, checkShare: 0.4m) with { Population = 6, Generations = 4 };
        var whole = await Search(data, settings);
        var path = Path.Combine(_root, "resume", SearchCheckpoint.FileName);
        var fingerprint = new RuleSearch(data, new AllDataSymbolsWatchlist(), Backtest(), settings).Fingerprint();

        // Cut off after the fifth generation, as a restarted machine would.
        using (var cut = CancellationTokenSource.CreateLinkedTokenSource(Ct))
        {
            var generations = 0;
            var checkpoint = SearchCheckpoint.Open(path, fingerprint, out var start);
            Assert.Equal(CheckpointStart.Fresh, start);
            var search = new RuleSearch(data, new AllDataSymbolsWatchlist(), Backtest(), settings, checkpoint);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => search.RunAsync(
                e =>
                {
                    if (e.Kind == SearchEventKind.GenerationDone && ++generations == 5)
                    {
                        cut.Cancel();
                    }
                },
                cut.Token));
        }

        Assert.True(File.Exists(path));
        Assert.False(File.Exists(path + ".tmp"));
        var resumed = SearchCheckpoint.Open(path, fingerprint, out var again);
        Assert.Equal(CheckpointStart.Resumed, again);
        Assert.True(resumed.Count > 0);
        var saved = resumed.Count;

        var rest = new RuleSearch(data, new AllDataSymbolsWatchlist(), Backtest(), settings with { Threads = 1 }, resumed);
        var outcome = await rest.RunAsync(null, Ct);

        Assert.Equal(saved, rest.BacktestsReused);
        Assert.Equal(SearchReportWriter.FormatRanking(whole), SearchReportWriter.FormatRanking(outcome));
        Assert.Equal(SearchReportWriter.FormatRecipe(whole, Stamp()), SearchReportWriter.FormatRecipe(outcome, Stamp()));
        Assert.Equal(whole.BacktestsRun, outcome.BacktestsRun);

        // Run again on the finished state: nothing is run, the same ranking comes out.
        var done = new RuleSearch(data, new AllDataSymbolsWatchlist(), Backtest(), settings, SearchCheckpoint.Open(path, fingerprint, out _));
        var replay = await done.RunAsync(null, Ct);
        Assert.Equal(whole.BacktestsRun, done.BacktestsReused);
        Assert.Equal(SearchReportWriter.FormatRanking(whole), SearchReportWriter.FormatRanking(replay));
    }

    [Fact]
    public async Task ASavedState_IsNotUsed_WithOtherSettingsOrOtherData()
    {
        var data = Planted(25);
        var settings = Small() with { Population = 6, Generations = 2 };
        string Fingerprint(IMinuteBarSource source, SearchSettings s, BacktestSettings? backtest = null) =>
            new RuleSearch(source, new AllDataSymbolsWatchlist(), backtest ?? Backtest(), s).Fingerprint();

        var path = Path.Combine(_root, SearchCheckpoint.FileName);
        var fingerprint = Fingerprint(data, settings);
        var checkpoint = SearchCheckpoint.Open(path, fingerprint, out _);
        await new RuleSearch(data, new AllDataSymbolsWatchlist(), Backtest(), settings, checkpoint).RunAsync(null, Ct);

        // The number of threads and the entry screen change no result: still the same search.
        Assert.Equal(fingerprint, Fingerprint(data, settings with { Threads = 1, ScreenEntries = false }));
        Assert.Equal(fingerprint, Fingerprint(Planted(25), settings));
        SearchCheckpoint.Open(path, Fingerprint(data, settings with { Threads = 1 }), out var same);
        Assert.Equal(CheckpointStart.Resumed, same);

        // Another seed, another early stop, other costs, other bars: not used.
        var changedBar = Planted(25);
        var day = changedBar.ListDates()[3];
        var bars = changedBar.TryRead(day, Symbols[0])!.Bars.ToList();
        bars[100] = bars[100] with { Close = bars[100].Close + 10m, High = Math.Max(bars[100].High, bars[100].Close + 10m) };
        changedBar.Add(Symbols[0], day, bars, MinuteBarFile.SourceSynthetic);
        foreach (var other in new[]
        {
            Fingerprint(data, settings with { Seed = 4 }),
            Fingerprint(data, settings with { StallGenerations = 1 }),
            Fingerprint(data, settings, Backtest() with { InitialCash = 5_000_000m }),
            Fingerprint(Planted(26), settings),
            Fingerprint(changedBar, settings)
        })
        {
            Assert.NotEqual(fingerprint, other);
            var fresh = SearchCheckpoint.Open(path, other, out var start);
            Assert.Equal(CheckpointStart.Mismatch, start);
            Assert.Equal(0, fresh.Count);
        }

        // A factor table changes the previous close a rule gets (docs/holding-period.md 5.5, H4): another search.
        var day0 = data.ListDates()[1];
        PriceAdjustments Table(decimal basePrice) => new([new PriceAdjustment(Symbols[0], day0, data.ListDates()[0], 10_000m, basePrice, basePrice / 10_000m, null, null, PriceAdjustmentKind.Rights, [])]);
        string WithTable(PriceAdjustments table) => new RuleSearch(data, new AllDataSymbolsWatchlist(), Backtest(), settings, adjustments: table).Fingerprint();
        Assert.NotEqual(fingerprint, WithTable(Table(8_000m)));
        Assert.NotEqual(WithTable(Table(8_000m)), WithTable(Table(5_000m)));
        Assert.Equal(WithTable(Table(8_000m)), WithTable(Table(8_000m)));

        File.WriteAllText(path, "{ not json");
        SearchCheckpoint.Open(path, fingerprint, out var broken);
        Assert.Equal(CheckpointStart.Unreadable, broken);
    }

    [Fact]
    public async Task TheCommand_ResumesTheSameSearch_AndSaysSoWhenItCannot()
    {
        var bars = Path.Combine(_root, "bars");
        var store = new MinuteBarStore(bars);
        var dates = Weekdays(25);
        for (var d = 0; d < dates.Count; d++)
        {
            for (var s = 0; s < Symbols.Length; s++)
            {
                store.Write(dates[d], Symbols[s], MinuteBarFile.SourceSynthetic, PlantedDay(Symbols[s], dates[d], d, s));
            }
        }

        var outDirectory = Path.Combine(_root, "search");
        string[] Args(string seed, params string[] more) =>
        [
            "search", "--data", bars, "--out", outDirectory, "--cash", "10000000", "--seed", seed, "--population", "6",
            "--generations", "3", "--folds", "1", "--min-trades", "5", "--keep", "3", "--threads", "2",
            "--valid-from", "2026-02-02", "--recipe-id", "resume-test", .. more
        ];

        var first = await Cli(Args("3"));
        Assert.Equal(BacktestCommandLine.ExitOk, first.ExitCode);
        Assert.Contains("상태를 세대마다", first.Output, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(outDirectory, SearchCheckpoint.FileName)));
        var ranking = File.ReadAllText(Path.Combine(outDirectory, SearchReportWriter.RankingFile));

        var second = await Cli(Args("3"));
        Assert.Equal(BacktestCommandLine.ExitOk, second.ExitCode);
        Assert.Contains("이어 하기: 같은 설정, 같은 시세로", second.Output, StringComparison.Ordinal);
        Assert.Equal(ranking, File.ReadAllText(Path.Combine(outDirectory, SearchReportWriter.RankingFile)));

        var other = await Cli(Args("4"));
        Assert.Equal(BacktestCommandLine.ExitOk, other.ExitCode);
        Assert.Contains("이어 하지 않습니다: ", other.Output, StringComparison.Ordinal);
        Assert.Contains("다른 설정이나 다른 시세", other.Output, StringComparison.Ordinal);

        var off = await Cli(Args("4", "--resume", "off", "--stall-generations", "off"));
        Assert.Equal(BacktestCommandLine.ExitOk, off.ExitCode);
        Assert.Contains("--resume off", off.Output, StringComparison.Ordinal);

        var bad = await Cli(Args("4", "--resume", "maybe"));
        Assert.Equal(BacktestCommandLine.ExitUsage, bad.ExitCode);
        var badStall = await Cli(Args("4", "--stall-generations", "-1"));
        Assert.Equal(BacktestCommandLine.ExitUsage, badStall.ExitCode);
    }

    [Fact]
    public void TheDefaultThreads_FollowTheCgroupQuota()
    {
        Assert.Equal(4, CpuBudget.Detect(4, null).Threads);
        Assert.Equal(2, CpuBudget.Detect(4, 1.5m).Threads);
        Assert.Contains("cgroup", CpuBudget.Detect(4, 1.5m).Reason, StringComparison.Ordinal);
        Assert.Equal(1, CpuBudget.Detect(4, 0.5m).Threads);
        Assert.Equal(4, CpuBudget.Detect(4, 8m).Threads);

        // cgroup v2: the tightest of the process's own cgroup and those above it.
        var files = new Dictionary<string, string>
        {
            ["/sys/fs/cgroup/cpu.max"] = "max 100000\n",
            ["/sys/fs/cgroup/research.slice/cpu.max"] = "150000 100000\n",
            ["/sys/fs/cgroup/research.slice/search.scope/cpu.max"] = "max 100000\n"
        };
        Assert.Equal(1.5m, CpuBudget.TightestQuota(["0::/research.slice/search.scope"], files.ContainsKey, f => files[f]));

        // cgroup v1, seen from inside a container (its cgroup mounted as the root); -1 is no limit.
        var v1 = new Dictionary<string, string>
        {
            ["/sys/fs/cgroup/cpu,cpuacct/cpu.cfs_quota_us"] = "200000",
            ["/sys/fs/cgroup/cpu,cpuacct/cpu.cfs_period_us"] = "100000"
        };
        Assert.Equal(2m, CpuBudget.TightestQuota(["4:cpu,cpuacct:/docker/abc", "1:name=systemd:/x"], v1.ContainsKey, f => v1[f]));
        v1["/sys/fs/cgroup/cpu,cpuacct/cpu.cfs_quota_us"] = "-1";
        Assert.Null(CpuBudget.TightestQuota(["4:cpu,cpuacct:/docker/abc"], v1.ContainsKey, f => v1[f]));
        Assert.Null(CpuBudget.TightestQuota([], _ => false, _ => ""));
    }

    private static RecipeStamp Stamp() =>
        new("search-test", new DateTimeOffset(2026, 2, 1, 18, 0, 0, TimeSpan.FromHours(9)), new DateOnly(2026, 2, 2), new DateOnly(2026, 2, 13));

    private static async Task<(int ExitCode, string Output, string Error)> Cli(params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var exitCode = await BacktestCommandLine.RunAsync(args, output, error, cancellationToken: Ct);
        return (exitCode, output.ToString(), error.ToString());
    }

    /// <summary>Notes every day that is read, in the same queue as the search's progress markers.</summary>
    private sealed class RecordingSource(IMinuteBarSource inner, ConcurrentQueue<(string Marker, DateOnly Date)> log) : IMinuteBarSource
    {
        public IReadOnlyList<DateOnly> ListDates() => inner.ListDates();

        public IReadOnlyList<string> ListSymbols(DateOnly date)
        {
            log.Enqueue(("read", date));
            return inner.ListSymbols(date);
        }

        public MinuteBarFileContent? TryRead(DateOnly date, string symbol)
        {
            log.Enqueue(("read", date));
            return inner.TryRead(date, symbol);
        }
    }
}
