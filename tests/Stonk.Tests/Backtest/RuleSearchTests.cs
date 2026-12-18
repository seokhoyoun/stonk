using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using Stonk.Backtest;
using Stonk.Backtest.Cli;
using Stonk.Backtest.Data;
using Stonk.Backtest.Reporting;
using Stonk.Backtest.Search;
using Stonk.Backtest.Synthetic;
using Stonk.Core.MarketData;
using Stonk.Core.Models;
using Stonk.Core.Rules;

namespace Stonk.Tests.Backtest;

/// <summary>
/// The rule search (docs/rule-search.md), on made-up bars only. The searches here
/// are kept tiny so the suite stays fast; they check the method, not any rule.
/// </summary>
public sealed class RuleSearchTests : IDisposable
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

    private static InMemoryMinuteBarSource Planted(int days)
    {
        var source = new InMemoryMinuteBarSource();
        var dates = Weekdays(days);
        for (var d = 0; d < dates.Count; d++)
        {
            for (var s = 0; s < Symbols.Length; s++)
            {
                source.Add(Symbols[s], dates[d], PlantedDay(Symbols[s], dates[d], d, s), MinuteBarFile.SourceSynthetic);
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
    public async Task TheSameSeed_GivesTheSameRanking_WhateverTheNumberOfThreads()
    {
        var data = Planted(15);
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
    public async Task WhileSearching_TheCheckDaysAreNeverRead()
    {
        var log = new ConcurrentQueue<(string Marker, DateOnly Date)>();
        var data = new RecordingSource(Planted(25), log);

        var outcome = await Search(data, Small(folds: 2, checkShare: 0.4m) with { Population = 6, Generations = 2 }, e =>
        {
            if (e.Kind is SearchEventKind.FoldSearchStarted or SearchEventKind.FoldSearchFinished or SearchEventKind.FoldCheckStarted)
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
    }

    [Fact]
    public async Task OnPureNoise_NothingBeatsDoingNothing_AndTheRecipeIsNoTrade()
    {
        var outcome = await Search(Noise(20, seed: 5), Small());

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
        var outcome = await Search(Planted(20), Small());

        var chosen = Assert.IsType<SearchCandidate>(outcome.Chosen);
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
    public async Task TheCommand_ReadsAnImportedDataFolder_AndItsRecipe_GivesTheSameResultWithRunRecipe()
    {
        var bars = Path.Combine(_root, "bars");
        var store = new MinuteBarStore(bars);
        var dates = Weekdays(20);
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
        Assert.Equal(top.GetProperty("ruleType").GetString(), recipe.RuleType);
        Assert.Equal(("search-test-1", new DateOnly(2026, 2, 2), new DateOnly(2026, 2, 13)), (recipe.Id, recipe.ValidFrom, recipe.ValidTo));
        using var evidence = JsonDocument.Parse(recipe.Evidence!);
        Assert.Equal(
            top.GetProperty("check").GetProperty("totalReturnRate").GetDecimal(),
            evidence.RootElement.GetProperty("check").GetProperty("totalReturnRate").GetDecimal());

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
        var empty = await Cli("search", "--data", bars, "--out", _root, "--cash", "1000000");
        Assert.Equal(BacktestCommandLine.ExitFailed, empty.ExitCode);
        Assert.Contains("너무 짧습니다", empty.Error, StringComparison.Ordinal);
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
