using System.Globalization;
using System.Text;
using System.Text.Json;
using Stonk.Backtest;
using Stonk.Backtest.Cli;
using Stonk.Backtest.LongHistory;
using Stonk.Backtest.Search;
using Stonk.Core.MarketData;
using Stonk.Core.Models;
using Stonk.Core.Rules;
using Stonk.Core.Rules.Blocks;
using Stonk.Core.Strategies;

namespace Stonk.Tests.Backtest;

/// <summary>
/// Daily-base search (<c>search --holding on --base daily</c>, docs/daily-base-search.md D5) on made-up daily bars only:
/// same seed matches across thread counts, interrupt &amp; resume produces byte-identical outputs, runs without any minute-bar
/// folder, excludes minute blocks and same-day candidates, produces no-trade on noisy markets, ranks a planted daily
/// pattern #1, uses pre-2011 days as lookback-only, defaults holdout to 12 calendar months, isolates trial ledger stage
/// <c>daily</c>, shows 2020/2022 stress regimes for reference without reading holdout, and matches full vs watched-symbol
/// memory loading byte for byte.
/// </summary>
public sealed class DailyBaseSearchTests : IDisposable
{
    private const int SymbolCount = 10;
    private static readonly JsonSerializerOptions CamelJson = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"stonk-daily-base-search-{Guid.NewGuid():N}");

    public DailyBaseSearchTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Symbol(int s) => (100_000 + s * 10).ToString(CultureInfo.InvariantCulture);

    private static decimal Tick(decimal price) => KrxTickSize.AlignDown(Math.Max(price, 1_000m));

    private static List<DateOnly> Weekdays(DateOnly from, DateOnly to)
    {
        var days = new List<DateOnly>();
        for (var d = from; d <= to; d = d.AddDays(1))
        {
            if (d.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday))
            {
                days.Add(d);
            }
        }

        return days;
    }

    private static double Noise(int s, int d, int salt)
    {
        var x = unchecked((uint)(s * 73_856_093 ^ d * 19_349_663 ^ salt * 83_492_791));
        x ^= x << 13;
        x ^= x >> 17;
        x ^= x << 5;
        return x / (double)uint.MaxValue * 2.0 - 1.0;
    }

    private sealed record DailyMarket(
        DailyBarHistory Daily,
        RankedWatchlist Watchlist,
        IReadOnlyList<DateOnly> Dates,
        Dictionary<DateOnly, Dictionary<string, DailyBar>> RawBars);

    private static DailyMarket Build(
        DateOnly from,
        DateOnly to,
        Func<int, int, DateOnly, decimal, (decimal Open, decimal Close)> day,
        int symbols = SymbolCount,
        int? topN = null)
    {
        var dates = Weekdays(from, to);
        var raw = new Dictionary<DateOnly, Dictionary<string, DailyBar>>(dates.Count);
        var ranks = new Dictionary<DateOnly, IReadOnlyDictionary<string, int>>(dates.Count);
        var close = Enumerable.Range(0, symbols).Select(s => 10_000m + 500m * s).ToArray();
        for (var d = 0; d < dates.Count; d++)
        {
            var date = dates[d];
            var bars = new Dictionary<string, DailyBar>(symbols, StringComparer.Ordinal);
            for (var s = 0; s < symbols; s++)
            {
                var (open, end) = day(s, d, date, close[s]);
                open = Tick(open);
                end = Tick(end);
                bars[Symbol(s)] = new DailyBar(Symbol(s), date, open, Math.Max(open, end), Math.Min(open, end), end, 1_000_000);
                close[s] = end;
            }

            raw[date] = bars;
            ranks[date] = Enumerable.Range(0, symbols).ToDictionary(Symbol, s => s + 1, StringComparer.Ordinal);
        }

        var history = new DailyBarHistory(dates, d => raw.TryGetValue(d, out var b) ? b : null);
        return new DailyMarket(history, new RankedWatchlist(ranks, topN ?? symbols), dates, raw);
    }

    private static SearchSettings Settings(int seed = 3, int threads = 4, int population = 16, int generations = 4, IReadOnlyList<string>? types = null) => new()
    {
        Seed = seed,
        Population = population,
        Generations = generations,
        Folds = 1,
        CheckShare = 0.3m,
        MinTrades = 5,
        MinTradedDays = 3,
        MinTradedSymbols = 3,
        KeepPerType = 2,
        StallGenerations = 0,
        TimeLimit = null,
        Threads = threads,
        Blocks = true,
        Holding = true,
        DailyBase = true,
        BaselineTopN = SymbolCount,
        RuleTypes = types
    };

    private static BacktestSettings Backtest(DateOnly? from = null, DateOnly? to = null, decimal cash = 10_000_000m) => new()
    {
        InitialCash = cash,
        From = from,
        To = to,
        Risk = new RiskConfig { MaxSingleOrderAmount = cash, MaxDailyLoss = 1_000_000_000_000m, MaxPositionWeightPercent = 100m }
    };

    private static RecipeStamp Stamp() => new(
        "daily-base-test",
        new DateTimeOffset(2026, 12, 27, 18, 0, 0, TimeSpan.FromHours(9)),
        new DateOnly(2026, 12, 28),
        new DateOnly(2027, 1, 10));

    private static DailyMarket NoisyMarket(int salt, DateOnly? from = null, DateOnly? to = null) => Build(
        from ?? new DateOnly(2022, 1, 3),
        to ?? new DateOnly(2024, 12, 30),
        (s, d, _, prev) =>
        {
            var open = prev * (decimal)(1 + 0.006 * Noise(s, d, salt));
            return (open, open * (decimal)(1 + 0.012 * Noise(s, d, salt + 1)));
        });

    /// <summary>
    /// Every 60 days per symbol (staggered): an 8% gap-up followed by 40 rising days, then a drop back below start.
    /// Holding on loses; buying the daily breakout/momentum and holding N days wins.
    /// </summary>
    private static DailyMarket PlantedNDaysMarket(DateOnly? from = null, DateOnly? to = null) => Build(
        from ?? new DateOnly(2021, 1, 4),
        to ?? new DateOnly(2024, 12, 30),
        (s, d, _, prev) =>
        {
            var phase = (d + s * 6) % 60;
            var turn = (d + s * 6) / 60;
            var rise = 0.002 + 0.006 * (Noise(s, turn, 17) + 1.0);
            var grown = 1.0;
            for (var i = 0; i < 40; i++)
            {
                grown *= 1.0 + rise;
            }

            var fall = (decimal)(0.97 / 1.08 / grown);
            var quiet = (decimal)(1.0 + 0.001 * Noise(s, d, 13));
            return phase switch
            {
                0 => (prev * 1.08m, prev * 1.08m),
                <= 40 => (prev, prev * (decimal)(1.0 + rise)),
                41 => (prev * fall, prev * fall),
                _ => (prev * quiet, prev * quiet)
            };
        });

    private static void AssertOnlyDailyMultiDayCandidates(SearchOutcome outcome)
    {
        var dailyNames = BlockCatalog.DailyEntries.Select(b => b.Name).ToHashSet(StringComparer.Ordinal);
        Assert.Equal(SearchSettings.DefaultDailyHoldoutMonths, outcome.Settings.HoldoutMonths);
        Assert.All(outcome.Settings.EntryBlocks(), b => Assert.Contains(b.Name, dailyNames));

        foreach (var candidate in outcome.Ranked.Concat(outcome.Excluded))
        {
            Assert.NotNull(candidate.Blocks);
            Assert.NotNull(candidate.Blocks!.Holding);
            Assert.True(candidate.Blocks.Holding!.IsMultiDay, $"Candidate {candidate.Key} must not use same-day holding.");
            Assert.NotEqual(HoldingStyle.SameDay, candidate.Blocks.Holding.Kind);
            Assert.All(candidate.Blocks.Entry, e => Assert.Contains(e.Block, dailyNames));
            Assert.Equal("daily", candidate.Search.Engine);
            if (candidate.Check is { } check)
            {
                Assert.Equal("daily", check.Engine);
            }
        }

        foreach (var structure in outcome.FoldStructures)
        {
            var at = structure.Structure.Split('@');
            Assert.Equal(2, at.Length);
            Assert.Contains(at[1], new[] { "days", "rebalance", "open" });
            foreach (var part in at[0].Split('&', StringSplitOptions.TrimEntries))
            {
                Assert.Contains(part, dailyNames);
            }
        }

        if (outcome.Holdout is { } held)
        {
            Assert.Equal("daily", held.Engine);
        }
    }

    [Fact]
    public async Task SameSeed_MatchesAcrossThreadCounts_AndExcludesMinuteAndSameDay()
    {
        var market = PlantedNDaysMarket(new DateOnly(2022, 7, 1), new DateOnly(2024, 12, 30));

        // Runs with source: null (no minute-bar folder at all).
        var oneThread = await new RuleSearch(null, market.Watchlist, Backtest(), Settings(seed: 5, threads: 1, population: 10, generations: 3), dailyBars: market.Daily)
            .RunAsync(null, Ct);
        var fourThreads = await new RuleSearch(null, market.Watchlist, Backtest(), Settings(seed: 5, threads: 4, population: 10, generations: 3), dailyBars: market.Daily)
            .RunAsync(null, Ct);

        AssertOnlyDailyMultiDayCandidates(oneThread);
        AssertOnlyDailyMultiDayCandidates(fourThreads);
        Assert.NotEmpty(oneThread.Ranked);
        Assert.Equal(SearchReportWriter.FormatRanking(oneThread), SearchReportWriter.FormatRanking(fourThreads));
        Assert.Equal(SearchReportWriter.FormatRecipe(oneThread, Stamp()), SearchReportWriter.FormatRecipe(fourThreads, Stamp()));

        // Holdout spans 12 calendar months (2024-01-01 .. 2024-12-30).
        Assert.Equal(new DateOnly(2024, 1, 1), oneThread.HoldoutFrom);
        Assert.Equal(new DateOnly(2024, 12, 30), oneThread.HoldoutTo);
    }

    [Fact]
    public async Task InterruptAndResume_ProducesByteIdenticalOutputs()
    {
        var market = PlantedNDaysMarket(new DateOnly(2022, 1, 3), new DateOnly(2024, 12, 30));
        var settings = Settings(seed: 7, threads: 2, population: 12, generations: 4);
        var backtest = Backtest();

        var fresh = await new RuleSearch(null, market.Watchlist, backtest, settings, dailyBars: market.Daily)
            .RunAsync(null, Ct);

        var checkpointPath = Path.Combine(_root, "resume-checkpoint.json");
        var fingerprint = new RuleSearch(null, market.Watchlist, backtest, settings, dailyBars: market.Daily).Fingerprint();
        var checkpoint = SearchCheckpoint.Create(checkpointPath, fingerprint);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var progressLines = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await new RuleSearch(null, market.Watchlist, backtest, settings, checkpoint, dailyBars: market.Daily)
                .RunAsync(_ =>
                {
                    if (++progressLines >= 2)
                    {
                        cts.Cancel();
                    }
                }, cts.Token);
        });

        var reopened = SearchCheckpoint.Open(checkpointPath, fingerprint, out var start);
        Assert.Equal(CheckpointStart.Resumed, start);
        Assert.True(reopened.Count > 0);

        var resumedRunner = new RuleSearch(null, market.Watchlist, backtest, settings, reopened, dailyBars: market.Daily);
        var resumed = await resumedRunner.RunAsync(null, Ct);

        Assert.True(resumedRunner.BacktestsReused > 0);
        Assert.Equal(SearchReportWriter.FormatRanking(fresh), SearchReportWriter.FormatRanking(resumed));
        Assert.Equal(SearchReportWriter.FormatRecipe(fresh, Stamp()), SearchReportWriter.FormatRecipe(resumed, Stamp()));
    }

    [Theory]
    [InlineData(11)]
    [InlineData(29)]
    public async Task NoisyDailyMarket_GivesNoTrade(int salt)
    {
        var market = NoisyMarket(salt);
        var outcome = await new RuleSearch(null, market.Watchlist, Backtest(), Settings(seed: salt, threads: 4, population: 16, generations: 3), dailyBars: market.Daily)
            .RunAsync(null, Ct);

        AssertOnlyDailyMultiDayCandidates(outcome);
        Assert.Null(outcome.Chosen);
        var recipeBytes = SearchReportWriter.FormatRecipe(outcome, Stamp());
        var parsed = RecipeFile.Parse(recipeBytes, acceptHoldingFormat: true);
        Assert.NotNull(parsed.Recipe);
        Assert.Equal(RuleCatalog.NoTrade, parsed.Recipe!.RuleType);
    }

    [Fact]
    public async Task PlantedDailyPattern_RanksFirstAndPassesCriteria()
    {
        // Planted daily pattern: top-5 ranked symbols rise steadily (+0.5%/day), bottom-5 fall (-0.5%/day).
        // Baselines buy all 10 symbols (flat/losing); daily blocks (mf-rank / above-ma / momentum) isolate the winners.
        var market = Build(
            new DateOnly(2022, 1, 3),
            new DateOnly(2024, 12, 30),
            (s, d, _, prev) =>
            {
                var drift = s < 5 ? 1.005 : 0.995;
                var open = prev * (decimal)(drift + 0.003 * Noise(d, s < 5 ? 0 : 1, 7));
                return (open, open);
            });
        var settings = Settings(seed: 3, threads: 4, population: 20, generations: 4);
        var outcome = await new RuleSearch(null, market.Watchlist, Backtest(), settings, dailyBars: market.Daily)
            .RunAsync(null, Ct);

        AssertOnlyDailyMultiDayCandidates(outcome);
        Assert.NotNull(outcome.Chosen);
        Assert.Null(outcome.Chosen!.Baseline);
        Assert.True(outcome.Chosen.Blocks!.Holding!.IsMultiDay);
        Assert.True(outcome.Holdout!.TotalReturnRate > 0m);
        Assert.All(outcome.Criteria, c => Assert.True(c.Met));

        var recipeBytes = SearchReportWriter.FormatRecipe(outcome, Stamp());
        var parsed = RecipeFile.Parse(recipeBytes, acceptHoldingFormat: true);
        Assert.Null(parsed.Problem);
        Assert.NotNull(parsed.Recipe);
        Assert.Equal(RecipeFile.HoldingFormatVersion, parsed.Recipe!.FormatVersion);
        Assert.NotEqual(RuleCatalog.NoTrade, parsed.Recipe.RuleType);
    }

    [Fact]
    public async Task Pre2011Dates_AreLookbackOnly_AndHoldoutDefaultsTo12Months()
    {
        // 2010-01-04 .. 2013-12-30: 2010 is lookback-only, 2011-01-03 .. 2013-12-30 is traded, 2013 is 12-month holdout.
        var market = PlantedNDaysMarket(new DateOnly(2010, 1, 4), new DateOnly(2013, 12, 30));
        var outcome = await new RuleSearch(null, market.Watchlist, Backtest(from: null, to: null), Settings(seed: 2, threads: 2, population: 10, generations: 2), dailyBars: market.Daily)
            .RunAsync(null, Ct);

        Assert.Equal(new DateOnly(2011, 1, 3), outcome.From);
        Assert.Equal(new DateOnly(2013, 12, 30), outcome.To);
        Assert.Equal(new DateOnly(2010, 1, 4), outcome.LookbackFrom);
        Assert.Equal(new DateOnly(2010, 12, 31), outcome.LookbackTo);
        Assert.True(outcome.LookbackDays > 250);
        Assert.Equal(new DateOnly(2013, 1, 1), outcome.HoldoutFrom);
        Assert.Equal(new DateOnly(2013, 12, 30), outcome.HoldoutTo);
        Assert.All(outcome.WatchlistDays, d => Assert.True(d.Date >= outcome.From));

        var report = SearchReportWriter.FormatReport(outcome, Stamp());
        Assert.Contains("되돌아보기만 (매매하지 않음): 2010-01-04 ~ 2010-12-31", report, StringComparison.Ordinal);
        Assert.Contains("2010~2014년 재무 피드는 연간 결산 기준 TTM입니다", report, StringComparison.Ordinal);

        using var rankingDoc = JsonDocument.Parse(SearchReportWriter.FormatRanking(outcome));
        Assert.Equal("daily", rankingDoc.RootElement.GetProperty("settings").GetProperty("base").GetString());
        Assert.Equal(TrialLedger.StageDaily, rankingDoc.RootElement.GetProperty("settings").GetProperty("ledgerStage").GetString());
        Assert.Equal(outcome.LookbackDays, rankingDoc.RootElement.GetProperty("lookbackDays").GetInt32());
        Assert.Equal("2010-01-04", rankingDoc.RootElement.GetProperty("lookbackPeriod")[0].GetString());
    }

    [Fact]
    public async Task TrialLedger_AccumulatesDailyStageSeparatelyFromLegacyAndAddon()
    {
        var market = PlantedNDaysMarket(new DateOnly(2022, 1, 3), new DateOnly(2024, 12, 30));
        var ledgerPath = Path.Combine(_root, TrialLedger.FileName);
        var ledger = TrialLedger.Open(ledgerPath);
        var periodFrom = new DateOnly(2022, 1, 3);
        var periodTo = new DateOnly(2024, 12, 30);
        var holdoutFrom = new DateOnly(2024, 1, 1);
        var holdoutTo = new DateOnly(2024, 12, 30);

        // Pre-record a legacy (null stage) search and an addon stage search on the exact same holdout window.
        ledger.RecordTrials("legacy-fp", periodFrom, periodTo, holdoutFrom, holdoutTo, candidatesTried: 500, stage: null);
        ledger.RecordHoldoutRead("legacy-fp", periodFrom, periodTo, holdoutFrom, holdoutTo, "picked-legacy", stage: null);
        ledger.RecordTrials("addon-fp", periodFrom, periodTo, holdoutFrom, holdoutTo, candidatesTried: 300, stage: TrialLedger.StageAddon);
        ledger.RecordHoldoutRead("addon-fp", periodFrom, periodTo, holdoutFrom, holdoutTo, "picked-addon", stage: TrialLedger.StageAddon);
        ledger.Save();

        // Legacy entry must not serialize a "Stage" field (byte-compatible with existing ledgers).
        using (var rawLedger = JsonDocument.Parse(File.ReadAllText(ledgerPath)))
        {
            var searches = rawLedger.RootElement.GetProperty("Searches");
            Assert.False(searches[0].TryGetProperty("Stage", out _));
            Assert.Equal(TrialLedger.StageAddon, searches[1].GetProperty("Stage").GetString());
        }

        // First daily-base search sees 0 earlier daily trials (legacy & addon are isolated).
        var first = await new RuleSearch(null, market.Watchlist, Backtest(), Settings(seed: 1, threads: 2, population: 10, generations: 2), ledger: ledger, dailyBars: market.Daily)
            .RunAsync(null, Ct);
        Assert.Equal(0, first.EarlierTrials);
        Assert.Equal(0, first.EarlierSearches);

        // Second daily-base search (different seed) accumulates N₁ from the first daily search only.
        var reloaded = TrialLedger.Open(ledgerPath);
        var second = await new RuleSearch(null, market.Watchlist, Backtest(), Settings(seed: 2, threads: 2, population: 10, generations: 2), ledger: reloaded, dailyBars: market.Daily)
            .RunAsync(null, Ct);
        Assert.Equal(first.CandidatesTried, second.EarlierTrials);
        Assert.Equal(1, second.EarlierSearches);

        // Legacy stage still only counts the legacy entry, not daily or addon.
        Assert.Equal(500, reloaded.EarlierTrials("other-legacy", holdoutFrom, holdoutTo, stage: null));
        Assert.Equal(300, reloaded.EarlierTrials("other-addon", holdoutFrom, holdoutTo, stage: TrialLedger.StageAddon));
    }

    [Fact]
    public async Task StressRegimes2020And2022_AreReportedForReferenceWithoutReadingHoldout()
    {
        // Full coverage: 2019-06-03 .. 2024-06-28 (holdout is 2023-07 .. 2024-06; both 2020 and 2022 are before holdout).
        var market = Build(
            new DateOnly(2019, 6, 3),
            new DateOnly(2024, 6, 28),
            (s, d, date, prev) =>
            {
                // Deliberate drawdowns in March 2020 and June 2022 on top of a rising market so regimes show measurable MDD.
                if (date >= new DateOnly(2020, 3, 2) && date <= new DateOnly(2020, 3, 20))
                {
                    return (prev * 0.985m, prev * 0.985m);
                }

                if (date >= new DateOnly(2022, 6, 1) && date <= new DateOnly(2022, 6, 30))
                {
                    return (prev * 0.99m, prev * 0.99m);
                }

                var open = prev * (decimal)(1.003 + 0.002 * Noise(s, d, 5));
                return (open, open);
            });

        var outcome = await new RuleSearch(null, market.Watchlist, Backtest(), Settings(seed: 3, threads: 2, population: 10, generations: 2), dailyBars: market.Daily)
            .RunAsync(null, Ct);

        Assert.Equal(2, outcome.Regimes.Count);
        var covid = Assert.Single(outcome.Regimes, r => r.Key == "covid");
        var bear2022 = Assert.Single(outcome.Regimes, r => r.Key == "bear-2022");
        Assert.False(string.IsNullOrEmpty(covid.Scope));
        Assert.False(string.IsNullOrEmpty(bear2022.Scope));
        Assert.Null(covid.NotAvailable);
        Assert.Null(bear2022.NotAvailable);
        Assert.Equal(new DateOnly(2020, 1, 2), covid.CoveredFrom);
        Assert.Equal(new DateOnly(2020, 6, 30), covid.CoveredTo);
        Assert.Equal(new DateOnly(2022, 1, 3), bear2022.CoveredFrom);
        Assert.Equal(new DateOnly(2022, 11, 22), bear2022.CoveredTo);
        Assert.True(covid.MaxDrawdownRate > 0m);
        Assert.True(bear2022.MaxDrawdownRate > 0m);
        Assert.NotNull(covid.DrawdownPeak);
        Assert.NotNull(covid.DrawdownTrough);
        Assert.True(covid.DrawdownPeak <= covid.DrawdownTrough);
        Assert.True(covid.CoveredTo < outcome.HoldoutFrom);
        Assert.True(bear2022.CoveredTo < outcome.HoldoutFrom);

        var report = SearchReportWriter.FormatReport(outcome, Stamp());
        Assert.Contains("국면 구간 (1등 참고용", report, StringComparison.Ordinal);
        Assert.Contains("2020년 폭락", report, StringComparison.Ordinal);
        Assert.Contains("2022년 하락장", report, StringComparison.Ordinal);

        using var rankingDoc = JsonDocument.Parse(SearchReportWriter.FormatRanking(outcome));
        var regimes = rankingDoc.RootElement.GetProperty("regimes");
        Assert.Equal(2, regimes.GetArrayLength());
        Assert.True(regimes[0].GetProperty("referenceOnly").GetBoolean());
        Assert.True(regimes[1].GetProperty("referenceOnly").GetBoolean());

        // When 2022 overlaps holdout (e.g. ending 2023-03-31 -> holdout starts 2022-04-01), 2022 must be clamped before holdoutFrom.
        var clamped = await new RuleSearch(
                null,
                market.Watchlist,
                Backtest(to: new DateOnly(2023, 3, 31)),
                Settings(seed: 3, threads: 2, population: 10, generations: 2),
                dailyBars: market.Daily)
            .RunAsync(null, Ct);
        var clamped2022 = Assert.Single(clamped.Regimes, r => r.Key == "bear-2022");
        Assert.NotNull(clamped2022.CoveredTo);
        Assert.True(clamped2022.CoveredTo < clamped.HoldoutFrom);
        Assert.True(clamped2022.CoveredTo < clamped2022.To);
    }

    [Fact]
    public async Task Cli_RunsWithoutMinuteData_AppliesD4Delistings_AndWatchedFilterMatchesFullLoad()
    {
        var searchFolder = Path.Combine(_root, "search-daily");
        var outDir = Path.Combine(_root, "cli-out");
        var dates = Weekdays(new DateOnly(2022, 1, 3), new DateOnly(2024, 12, 30));

        // 8 watched symbols + 4 unwatched decoy symbols; symbol 0 is delisted after 2023-06-30.
        var watchedSymbols = Enumerable.Range(0, 8).Select(Symbol).ToList();
        var decoySymbols = Enumerable.Range(8, 4).Select(Symbol).ToList();
        var allSymbols = watchedSymbols.Concat(decoySymbols).ToList();
        var delistedSymbol = watchedSymbols[0];
        var delistedLastBar = new DateOnly(2023, 6, 30);

        var dailyDir = Path.Combine(searchFolder, LongDailyBuild.DailyFolder);
        Directory.CreateDirectory(dailyDir);
        var krxStore = new DailyBarStore(dailyDir, LongDailyBuild.SourceKrxDaily);
        var datagoStore = new DailyBarStore(dailyDir, DailyBarFile.SourceDataGoKr);
        var seam = SearchDailyJoin.SeamLast;

        var closes = allSymbols.Select((_, i) => 10_000m + 500m * i).ToArray();
        for (var d = 0; d < dates.Count; d++)
        {
            var date = dates[d];
            var dayBars = new List<DailyBar>(allSymbols.Count);
            for (var s = 0; s < allSymbols.Count; s++)
            {
                if (allSymbols[s] == delistedSymbol && date > delistedLastBar)
                {
                    continue;
                }

                var open = Tick(closes[s] * (decimal)(1.001 + 0.004 * Noise(s, d, 31)));
                var close = Tick(open * (decimal)(1.0 + 0.008 * Noise(s, d, 37)));
                dayBars.Add(new DailyBar(allSymbols[s], date, open, Math.Max(open, close), Math.Min(open, close), close, 500_000));
                closes[s] = close;
            }

            if (date <= seam)
            {
                krxStore.Write(date, dayBars);
            }
            else
            {
                datagoStore.Write(date, dayBars);
            }
        }

        // Write an empty v2 factor table and KIND delisted.csv.
        File.WriteAllBytes(Path.Combine(searchFolder, LongDailyBuild.FactorsFile), PriceAdjustmentFile.ToBytes([]));
        File.WriteAllText(
            Path.Combine(searchFolder, DelistingList.FileName),
            $"{DelistingList.Header}\n{delistedSymbol},2023-07-05\n",
            new UTF8Encoding(false));

        var listed = allSymbols.Where(s => s != delistedSymbol).ToList();
        var krxDays = dates.Where(d => d <= seam).ToList();
        var datagoDays = dates.Where(d => d > seam).ToList();
        var meta = new SearchDailyMeta(
            SearchDailyJoin.FormatName,
            SearchDailyJoin.FormatVersion,
            dates[0],
            dates[^1],
            seam,
            dates.Count,
            [
                new SearchDailySegment(SearchDailyJoin.InputLong, LongDailyBuild.SourceKrxDaily, krxDays[0], krxDays[^1], krxDays.Count),
                new SearchDailySegment(SearchDailyJoin.InputNow, DailyBarFile.SourceDataGoKr, datagoDays[0], datagoDays[^1], datagoDays.Count)
            ],
            FactorRows: 0,
            ManualFactorRows: 0,
            CashDividendRows: 0,
            CashDividendFrom: new DateOnly(2023, 1, 2),
            ListedOn: dates[^1],
            Listed: listed,
            DelistingEvents: 1,
            LongDataVersion: "test-long-v1",
            DataVersion: "test-search-daily-v1");
        File.WriteAllText(Path.Combine(searchFolder, SearchDailyJoin.MetaFile), JsonSerializer.Serialize(meta, CamelJson), new UTF8Encoding(false));

        // 1. Run CLI without --data at all.
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var exit = await BacktestCommandLine.RunAsync(
            [
                "search",
                "--holding", "on",
                "--base", "daily",
                "--daily", searchFolder,
                "--out", outDir,
                "--cash", "10000000",
                "--symbols", string.Join(",", watchedSymbols),
                "--seed", "3",
                "--population", "10",
                "--generations", "2",
                "--folds", "1",
                "--min-trades", "5",
                "--min-traded-days", "3",
                "--min-traded-symbols", "3",
                "--threads", "2",
                "--time-limit", "off"
            ],
            stdout,
            stderr,
            cancellationToken: Ct);

        Assert.Equal(BacktestCommandLine.ExitOk, exit);
        Assert.Equal(string.Empty, stderr.ToString());
        var outText = stdout.ToString();
        Assert.Contains("감시 종목만 올림", outText, StringComparison.Ordinal);
        Assert.Contains("상장폐지 0원 대상 종목(D4): 1개", outText, StringComparison.Ordinal);

        Assert.True(File.Exists(Path.Combine(outDir, SearchReportWriter.ReportFile)));
        Assert.True(File.Exists(Path.Combine(outDir, SearchReportWriter.RankingFile)));
        Assert.True(File.Exists(Path.Combine(outDir, SearchReportWriter.RecipeFileName)));
        Assert.True(File.Exists(Path.Combine(outDir, SearchReportWriter.DailyFile)));
        Assert.True(File.Exists(Path.Combine(outDir, TrialLedger.FileName)));

        using (var rankingDoc = JsonDocument.Parse(File.ReadAllText(Path.Combine(outDir, SearchReportWriter.RankingFile))))
        {
            Assert.Equal("daily", rankingDoc.RootElement.GetProperty("settings").GetProperty("base").GetString());
            var dailyData = rankingDoc.RootElement.GetProperty("dailyData");
            Assert.Equal(8, dailyData.GetProperty("loadedSymbols").GetInt32());
            Assert.Equal(12, dailyData.GetProperty("totalFolderSymbols").GetInt32());
            Assert.Equal("test-search-daily-v1", dailyData.GetProperty("dataVersion").GetString());
        }

        // 2. Prove watched-symbol memory filtering produces byte-identical ranking & recipe vs loading all symbols.
        var fullLoaded = SearchDailyFolder.Load(searchFolder, keepSymbols: null);
        var filteredLoaded = SearchDailyFolder.Load(searchFolder, keepSymbols: watchedSymbols.ToHashSet(StringComparer.Ordinal));
        Assert.Equal(12, fullLoaded.LoadedSymbols);
        Assert.Equal(8, filteredLoaded.LoadedSymbols);
        Assert.Equal(fullLoaded.Delistings.Delisted.Count, filteredLoaded.Delistings.Delisted.Count);

        var fixedWatchlist = new FixedWatchlist(watchedSymbols);
        var settings = Settings(seed: 9, threads: 2, population: 10, generations: 2);
        var fullOutcome = await new RuleSearch(
                null,
                FrozenWatchlist.Freeze(fixedWatchlist, fullLoaded.DailyBars, dates),
                Backtest(),
                settings,
                adjustments: fullLoaded.Adjustments,
                dailyBars: fullLoaded.DailyBars,
                delistings: fullLoaded.Delistings)
            .RunAsync(null, Ct);
        var filteredOutcome = await new RuleSearch(
                null,
                FrozenWatchlist.Freeze(fixedWatchlist, filteredLoaded.DailyBars, dates),
                Backtest(),
                settings,
                adjustments: filteredLoaded.Adjustments,
                dailyBars: filteredLoaded.DailyBars,
                delistings: filteredLoaded.Delistings)
            .RunAsync(null, Ct);

        Assert.Equal(SearchReportWriter.FormatRanking(fullOutcome), SearchReportWriter.FormatRanking(filteredOutcome));
        Assert.Equal(SearchReportWriter.FormatRecipe(fullOutcome, Stamp()), SearchReportWriter.FormatRecipe(filteredOutcome, Stamp()));
    }

    [Fact]
    public async Task Cli_RejectsInvalidDailyBaseOptionsAndWrongFolders()
    {
        var emptyDir = Directory.CreateDirectory(Path.Combine(_root, "empty")).FullName;
        var outDir = Path.Combine(_root, "err-out");
        var adjFile = Path.Combine(_root, "factors.csv");
        File.WriteAllText(adjFile, "symbol,date\n");

        var longDir = Directory.CreateDirectory(Path.Combine(_root, "long-only")).FullName;
        File.WriteAllText(Path.Combine(longDir, LongDailyBuild.MetaFile), "{}");

        var synthDir = Directory.CreateDirectory(Path.Combine(_root, "synth-only")).FullName;
        File.WriteAllText(Path.Combine(synthDir, SyntheticDelisted.MetaFile), "{}");

        var searchStubDir = Directory.CreateDirectory(Path.Combine(_root, "search-stub")).FullName;
        File.WriteAllText(Path.Combine(searchStubDir, SearchDailyJoin.MetaFile), "{}");

        async Task<(int Exit, string Err)> Run(params string[] args)
        {
            var err = new StringWriter();
            var exit = await BacktestCommandLine.RunAsync(args, new StringWriter(), err, cancellationToken: Ct);
            return (exit, err.ToString());
        }

        // Invalid --base value
        var (e1, m1) = await Run("search", "--base", "weekly", "--data", emptyDir, "--out", outDir, "--cash", "10000000");
        Assert.Equal(BacktestCommandLine.ExitUsage, e1);
        Assert.Contains("--base", m1, StringComparison.Ordinal);

        // --base daily without --holding on
        var (e2, m2) = await Run("search", "--base", "daily", "--daily", searchStubDir, "--out", outDir, "--cash", "10000000");
        Assert.Equal(BacktestCommandLine.ExitUsage, e2);
        Assert.Contains("--holding on", m2, StringComparison.Ordinal);

        // --addon-types without --data (D6 requires --base daily + --data)
        var (e3, m3) = await Run("search", "--holding", "on", "--base", "daily", "--daily", searchStubDir, "--addon-types", "vwap-below", "--out", outDir, "--cash", "10000000");
        Assert.Equal(BacktestCommandLine.ExitUsage, e3);
        Assert.Contains("--addon-types", m3, StringComparison.Ordinal);

        // --base daily with --adjustments
        var (e4, m4) = await Run("search", "--holding", "on", "--base", "daily", "--daily", searchStubDir, "--adjustments", adjFile, "--out", outDir, "--cash", "10000000");
        Assert.Equal(BacktestCommandLine.ExitUsage, e4);
        Assert.Contains("--adjustments", m4, StringComparison.Ordinal);

        // --base daily with --holdout-months < 12
        var (e5, m5) = await Run("search", "--holding", "on", "--base", "daily", "--daily", searchStubDir, "--holdout-months", "6", "--out", outDir, "--cash", "10000000");
        Assert.Equal(BacktestCommandLine.ExitUsage, e5);
        Assert.Contains("12", m5, StringComparison.Ordinal);

        // --base daily with a minute entry block in --types
        var (e6, m6) = await Run("search", "--holding", "on", "--base", "daily", "--daily", searchStubDir, "--types", "open-range-breakout", "--out", outDir, "--cash", "10000000");
        Assert.Equal(BacktestCommandLine.ExitUsage, e6);
        Assert.Contains("open-range-breakout", m6, StringComparison.Ordinal);

        // --base daily with long-daily.json (part-A gate folder)
        var (e7, m7) = await Run("search", "--holding", "on", "--base", "daily", "--daily", longDir, "--out", outDir, "--cash", "10000000");
        Assert.Equal(BacktestCommandLine.ExitUsage, e7);
        Assert.Contains(LongDailyBuild.MetaFile, m7, StringComparison.Ordinal);

        // --base daily with synthetic.json folder
        var (e8, m8) = await Run("search", "--holding", "on", "--base", "daily", "--daily", synthDir, "--out", outDir, "--cash", "10000000");
        Assert.Equal(BacktestCommandLine.ExitUsage, e8);
        Assert.Contains(SyntheticDelisted.MetaFile, m8, StringComparison.Ordinal);
    }
}
