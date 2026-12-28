using System.Globalization;
using System.Text;
using System.Text.Json;
using Stonk.Backtest;
using Stonk.Backtest.Cli;
using Stonk.Backtest.Data;
using Stonk.Backtest.LongHistory;
using Stonk.Backtest.Search;
using Stonk.Core.MarketData;
using Stonk.Core.Models;
using Stonk.Core.Rules;
using Stonk.Core.Rules.Blocks;
using Stonk.Core.Strategies;

namespace Stonk.Tests.Backtest;

/// <summary>
/// Minute-addon stage (<c>search --holding on --base daily --data ...</c>, docs/daily-base-search.md 3, D6) on made-up
/// daily and minute bars only:
/// 1. When minute bars have no intraday edge, always emits <c>R</c> only (<c>accepted = false</c>).
/// 2. When a planted intraday dip lets a minute block buy cheaper than <c>R</c>, accepts <c>R+A</c> as format 3 with
///    verdict, <c>N₂</c>, and <c>K₂</c> in <c>evidence.minuteAddon</c>.
/// 3. <c>N₂</c> accumulates across runs with different base recipes <c>R</c> on the same holdout, isolated from <c>daily</c>.
/// 4. When addon fails check criteria, addon holdout is never read (<c>K₂ = 0</c>) while <c>R</c> still runs holdout.
/// 5. Deterministic across thread counts and byte-identical across interrupt &amp; resume.
/// 6. CLI end-to-end with <c>--base daily --daily &lt;join&gt; --data &lt;minute&gt;</c> and invalid option rejection.
/// </summary>
public sealed class MinuteAddonSearchTests : IDisposable
{
    private const int SymbolCount = 10;
    private static readonly JsonSerializerOptions CamelJson = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"stonk-minute-addon-{Guid.NewGuid():N}");

    public MinuteAddonSearchTests()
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

    private sealed record DualMarket(
        DailyBarHistory Daily,
        InMemoryMinuteBarSource Minutes,
        RankedWatchlist Watchlist,
        IReadOnlyList<DateOnly> Dates);

    /// <summary>
    /// Builds a monthly rotating-winners daily market (each calendar month the 5 rising symbols swap with the 5 falling
    /// ones, matching feed ranks 1..5 so <c>mf-rank(topN=5)</c> + monthly rebalance wins the daily stage and trades fresh
    /// positions on the first trading day of every month). Minute bars are attached from <paramref name="minuteFrom"/>.
    /// </summary>
    private static DualMarket BuildRotatingMarket(
        DateOnly from,
        DateOnly to,
        DateOnly minuteFrom,
        Func<string, DateOnly, decimal, decimal, List<MinuteBar>> intraday,
        int salt = 7)
    {
        var dates = Weekdays(from, to);
        var raw = new Dictionary<DateOnly, Dictionary<string, DailyBar>>(dates.Count);
        var ranks = new Dictionary<DateOnly, IReadOnlyDictionary<string, int>>(dates.Count);
        var minutes = new InMemoryMinuteBarSource();
        var close = Enumerable.Range(0, SymbolCount).Select(s => 10_000m + 500m * s).ToArray();

        for (var d = 0; d < dates.Count; d++)
        {
            var date = dates[d];
            var monthIndex = date.Year * 12 + date.Month;
            var groupA = monthIndex % 2 == 0;
            var bars = new Dictionary<string, DailyBar>(SymbolCount, StringComparer.Ordinal);
            var dayRanks = new Dictionary<string, int>(SymbolCount, StringComparer.Ordinal);
            var winnerRank = 1;
            var loserRank = 6;

            for (var s = 0; s < SymbolCount; s++)
            {
                var isWinner = groupA ? s < 5 : s >= 5;
                dayRanks[Symbol(s)] = isWinner ? winnerRank++ : loserRank++;

                var drift = isWinner ? 1.005 : 0.995;
                var open = Tick(close[s] * (decimal)(drift + 0.002 * Noise(s, d, salt)));
                var end = open;
                var minuteBars = date >= minuteFrom ? intraday(Symbol(s), date, open, end) : null;
                var high = minuteBars?.Max(b => b.High) ?? Math.Max(open, end);
                var low = minuteBars?.Min(b => b.Low) ?? Math.Min(open, end);
                bars[Symbol(s)] = new DailyBar(Symbol(s), date, open, high, low, end, 1_000_000);
                if (minuteBars is not null)
                {
                    minutes.Add(Symbol(s), date, minuteBars, MinuteBarFile.SourceSynthetic);
                }

                close[s] = end;
            }

            raw[date] = bars;
            ranks[date] = dayRanks;
        }

        var history = new DailyBarHistory(dates, d => raw.TryGetValue(d, out var b) ? b : null);
        return new DualMarket(history, minutes, new RankedWatchlist(ranks, 5), dates);
    }

    /// <summary>Flat intraday bars (zero intraday edge): every 5-minute bar trades at the day's open/close.</summary>
    private static List<MinuteBar> FlatIntraday(string symbol, DateOnly date, decimal open, decimal close)
    {
        var bars = new List<MinuteBar>(78);
        for (var i = 0; i < 78; i++)
        {
            var time = new TimeOnly(9, 0).AddMinutes(5 * i);
            var price = i == 77 ? close : open;
            bars.Add(new MinuteBar(symbol, date, time, price, price, price, price, 50_000));
        }

        return bars;
    }

    /// <summary>
    /// Planted midday dip intraday pattern: price trades at <paramref name="open"/> all morning, briefly drops 6% below
    /// VWAP at 11:00–11:10 (bars at 11:00 and 11:05), then recovers back to <paramref name="close"/>.
    /// Buying via <c>vwap-below</c> fills at the 11:05 bar open (-6% cheaper than <c>R</c>'s 09:30 buy).
    /// </summary>
    private static List<MinuteBar> MiddayDipIntraday(string symbol, DateOnly date, decimal open, decimal close)
    {
        var dip = Tick(open * 0.94m);
        var bars = new List<MinuteBar>(78);
        for (var i = 0; i < 78; i++)
        {
            var time = new TimeOnly(9, 0).AddMinutes(5 * i);
            decimal price;
            long volume;
            if (time == new TimeOnly(11, 0) || time == new TimeOnly(11, 5))
            {
                price = dip;
                volume = 5_000;
            }
            else
            {
                price = i == 77 ? close : open;
                volume = 100_000;
            }

            bars.Add(new MinuteBar(symbol, date, time, price, price, price, price, volume));
        }

        return bars;
    }

    private static SearchSettings Settings(
        int seed = 3,
        int threads = 4,
        int population = 12,
        int generations = 3,
        IReadOnlyList<string>? dailyTypes = null,
        IReadOnlyList<string>? addonTypes = null) => new()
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
        BaselineTopN = 5,
        RuleTypes = dailyTypes ?? [BlockCatalog.MfRank],
        AddonTypes = addonTypes
    };

    private static BacktestSettings Backtest(decimal cash = 10_000_000m) => new()
    {
        InitialCash = cash,
        Risk = new RiskConfig { MaxSingleOrderAmount = cash, MaxDailyLoss = 1_000_000_000_000m, MaxPositionWeightPercent = 100m }
    };

    private static RecipeStamp Stamp() => new(
        "minute-addon-test",
        new DateTimeOffset(2026, 12, 27, 18, 0, 0, TimeSpan.FromHours(9)),
        new DateOnly(2026, 12, 28),
        new DateOnly(2027, 1, 10));

    [Fact]
    public async Task NoIntradayEdge_KeepsBaseROnly_AndDoesNotReadAddonHoldout()
    {
        var market = BuildRotatingMarket(
            new DateOnly(2022, 1, 3),
            new DateOnly(2024, 12, 30),
            minuteFrom: new DateOnly(2022, 7, 1),
            FlatIntraday);

        var ledgerPath = Path.Combine(_root, "flat-ledger.json");
        var ledger = TrialLedger.Open(ledgerPath);
        var settings = Settings(seed: 3, threads: 4, population: 12, generations: 3, addonTypes: [BlockCatalog.VwapBelow, BlockCatalog.GapDown, BlockCatalog.OpeningRangeBreakout]);

        var outcome = await new RuleSearch(market.Minutes, market.Watchlist, Backtest(), settings, ledger: ledger, dailyBars: market.Daily)
            .RunAsync(null, Ct);

        // Daily stage found and chose R.
        Assert.NotNull(outcome.Chosen);
        Assert.NotNull(outcome.BaseChosen);
        Assert.Equal(outcome.BaseChosen!.Key, outcome.Chosen!.Key);

        // Addon stage ran, found zero intraday edge, rejected addon, and NEVER read holdout (K2 = 0).
        var addon = Assert.IsType<MinuteAddonOutcome>(outcome.Addon);
        Assert.False(addon.Accepted);
        Assert.Null(addon.Chosen);
        Assert.Equal(0, addon.HoldoutReads);
        Assert.Null(addon.BaseHoldout);
        Assert.Null(addon.AddonHoldout);
        Assert.True(addon.CandidatesTried > 0);

        // Final recipe is R (daily blocks only, no minute block).
        var recipeBytes = SearchReportWriter.FormatRecipe(outcome, Stamp());
        var parsed = RecipeFile.Parse(recipeBytes, acceptHoldingFormat: true);
        Assert.Null(parsed.Problem);
        Assert.All(parsed.Recipe!.Blocks!.Entry, e => Assert.Contains(BlockCatalog.DailyEntries, d => d.Name == e.Block));

        using var recipeDoc = JsonDocument.Parse(recipeBytes);
        var addonEvidence = recipeDoc.RootElement.GetProperty("evidence").GetProperty("minuteAddon");
        Assert.False(addonEvidence.GetProperty("accepted").GetBoolean());
        Assert.Equal(0, addonEvidence.GetProperty("holdoutReads").GetInt32());
        Assert.Equal(addon.CandidatesTried, addonEvidence.GetProperty("totalTrials").GetInt32());
    }

    [Fact]
    public async Task PlantedIntradayDip_AcceptsRPlusA_WritesFormat3RecipeAndEvidence()
    {
        var market = BuildRotatingMarket(
            new DateOnly(2022, 1, 3),
            new DateOnly(2024, 12, 30),
            minuteFrom: new DateOnly(2022, 7, 1),
            MiddayDipIntraday);

        var ledgerPath = Path.Combine(_root, "dip-ledger.json");
        var ledger = TrialLedger.Open(ledgerPath);
        var settings = Settings(seed: 3, threads: 4, population: 16, generations: 4, addonTypes: [BlockCatalog.VwapBelow]);

        var outcome = await new RuleSearch(market.Minutes, market.Watchlist, Backtest(), settings, ledger: ledger, dailyBars: market.Daily)
            .RunAsync(null, Ct);

        var addon = Assert.IsType<MinuteAddonOutcome>(outcome.Addon);
        Assert.True(addon.Accepted, SearchReportWriter.FormatReport(outcome, Stamp()));
        Assert.NotNull(addon.Chosen);
        Assert.Equal(addon.Chosen!.Key, outcome.Chosen!.Key);
        Assert.NotNull(outcome.BaseChosen);
        Assert.NotEqual(outcome.BaseChosen!.Key, outcome.Chosen.Key);
        Assert.Equal(1, addon.HoldoutReads);
        Assert.NotNull(addon.BaseHoldout);
        Assert.NotNull(addon.AddonHoldout);
        Assert.True(addon.AddonHoldout!.DiffAverageDailyReturnRate > 0m);
        Assert.True(addon.HoldoutDiffDeflatedSharpe!.Passes);
        Assert.True(addon.HoldoutSelfDeflatedSharpe!.Passes);
        Assert.All(addon.Criteria, c => Assert.True(c.Met));

        // Chosen R+A has R's daily entry block(s) + exactly 1 minute entry block, keeping holding style/exits unchanged.
        var baseBlocks = outcome.BaseChosen.Blocks!;
        var addonBlocks = outcome.Chosen.Blocks!;
        Assert.Equal(baseBlocks.Entry.Count + 1, addonBlocks.Entry.Count);
        Assert.Single(addonBlocks.Entry, e => BlockCatalog.TryGetEntry(e.Block, out _));
        Assert.Equal(baseBlocks.Holding!.Kind, addonBlocks.Holding!.Kind);
        Assert.Equal(baseBlocks.Holding.Rebalance, addonBlocks.Holding.Rebalance);
        Assert.Equal(baseBlocks.ExitNumbers, addonBlocks.ExitNumbers);

        // Recipe is valid format 3 and carries evidence.minuteAddon with accepted=true, N2, K2.
        var recipeBytes = SearchReportWriter.FormatRecipe(outcome, Stamp());
        var parsed = RecipeFile.Parse(recipeBytes, acceptHoldingFormat: true);
        Assert.Null(parsed.Problem);
        Assert.Equal(RecipeFile.HoldingFormatVersion, parsed.Recipe!.FormatVersion);
        Assert.Equal(RuleSearch.KeyOf(addonBlocks), RuleSearch.KeyOf(parsed.Recipe.Blocks!));

        using var recipeDoc = JsonDocument.Parse(recipeBytes);
        var evidenceAddon = recipeDoc.RootElement.GetProperty("evidence").GetProperty("minuteAddon");
        Assert.True(evidenceAddon.GetProperty("accepted").GetBoolean());
        Assert.Equal(TrialLedger.StageAddon, evidenceAddon.GetProperty("ledgerStage").GetString());
        Assert.Equal(addon.CandidatesTried, evidenceAddon.GetProperty("totalTrials").GetInt32());
        Assert.Equal(1, evidenceAddon.GetProperty("holdoutReads").GetInt32());

        var report = SearchReportWriter.FormatReport(outcome, Stamp());
        Assert.Contains("분봉 덧붙이기 단계 (docs/daily-base-search.md 3절, D6):", report, StringComparison.Ordinal);
        Assert.Contains("덧붙이기 판정: 받음 (R+A)", report, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LedgerN2_AccumulatesAcrossDifferentBaseRecipesR_AndIsolatesFromDailyStage()
    {
        var market = BuildRotatingMarket(
            new DateOnly(2022, 1, 3),
            new DateOnly(2024, 12, 30),
            minuteFrom: new DateOnly(2022, 7, 1),
            MiddayDipIntraday);

        var ledgerPath = Path.Combine(_root, TrialLedger.FileName);
        var ledger1 = TrialLedger.Open(ledgerPath);
        var first = await new RuleSearch(
                market.Minutes,
                market.Watchlist,
                Backtest(),
                Settings(seed: 3, threads: 4, population: 12, generations: 3, addonTypes: [BlockCatalog.VwapBelow]),
                ledger: ledger1,
                dailyBars: market.Daily)
            .RunAsync(null, Ct);

        Assert.NotNull(first.Addon);
        Assert.Equal(0, first.Addon!.EarlierTrials);
        Assert.Equal(0, first.Addon.EarlierSearches);

        // Second run with a different seed (and different base candidate / fingerprint) on the same holdout.
        var ledger2 = TrialLedger.Open(ledgerPath);
        var second = await new RuleSearch(
                market.Minutes,
                market.Watchlist,
                Backtest(),
                Settings(seed: 11, threads: 4, population: 12, generations: 3, dailyTypes: [BlockCatalog.MfRank, BlockCatalog.Momentum], addonTypes: [BlockCatalog.VwapBelow]),
                ledger: ledger2,
                dailyBars: market.Daily)
            .RunAsync(null, Ct);

        Assert.NotNull(second.Addon);
        // N₂ accumulates the first run's addon trials (NOT its daily trials!), even when R or daily types differ.
        Assert.Equal(first.Addon.CandidatesTried, second.Addon!.EarlierTrials);
        Assert.Equal(1, second.Addon.EarlierSearches);
        // Meanwhile N₁ only accumulated the first run's daily trials (NOT its addon trials!).
        Assert.Equal(first.CandidatesTried, second.EarlierTrials);
        Assert.Equal(1, second.EarlierSearches);
        // K₂ accumulates holdout reads across runs when both read holdout.
        if (first.Addon.HoldoutReads > 0 && second.Addon.HoldoutReads > 0)
        {
            Assert.Equal(first.Addon.HoldoutReads + 1, second.Addon.HoldoutReads);
        }
    }

    [Fact]
    public async Task SameSeedAcrossThreads_AndInterruptResumeMidAddon_ProduceByteIdenticalOutputs()
    {
        var market = BuildRotatingMarket(
            new DateOnly(2022, 1, 3),
            new DateOnly(2024, 12, 30),
            minuteFrom: new DateOnly(2022, 7, 1),
            MiddayDipIntraday);

        var s1 = Settings(seed: 5, threads: 1, population: 10, generations: 3, addonTypes: [BlockCatalog.VwapBelow]);
        var s4 = Settings(seed: 5, threads: 4, population: 10, generations: 3, addonTypes: [BlockCatalog.VwapBelow]);

        var oneThread = await new RuleSearch(market.Minutes, market.Watchlist, Backtest(), s1, dailyBars: market.Daily).RunAsync(null, Ct);
        var fourThreads = await new RuleSearch(market.Minutes, market.Watchlist, Backtest(), s4, dailyBars: market.Daily).RunAsync(null, Ct);

        Assert.NotNull(oneThread.Addon);
        Assert.Equal(SearchReportWriter.FormatRanking(oneThread), SearchReportWriter.FormatRanking(fourThreads));
        Assert.Equal(SearchReportWriter.FormatRecipe(oneThread, Stamp()), SearchReportWriter.FormatRecipe(fourThreads, Stamp()));

        // Interrupt mid-addon-stage (right after addon generation 1) and resume from checkpoint.
        var checkpointPath = Path.Combine(_root, "addon-resume.json");
        var fp = new RuleSearch(market.Minutes, market.Watchlist, Backtest(), s4, dailyBars: market.Daily).Fingerprint();
        var checkpoint = SearchCheckpoint.Create(checkpointPath, fp);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await new RuleSearch(market.Minutes, market.Watchlist, Backtest(), s4, checkpoint, dailyBars: market.Daily)
                .RunAsync(e =>
                {
                    if (e.RuleType == "minute-addon" && e.Kind == SearchEventKind.GenerationDone && e.Generation >= 1)
                    {
                        cts.Cancel();
                    }
                }, cts.Token);
        });

        var reopened = SearchCheckpoint.Open(checkpointPath, fp, out var start);
        Assert.Equal(CheckpointStart.Resumed, start);
        var resumedRunner = new RuleSearch(market.Minutes, market.Watchlist, Backtest(), s4, reopened, dailyBars: market.Daily);
        var resumed = await resumedRunner.RunAsync(null, Ct);

        Assert.True(resumedRunner.BacktestsReused > 0);
        Assert.Equal(SearchReportWriter.FormatRanking(fourThreads), SearchReportWriter.FormatRanking(resumed));
        Assert.Equal(SearchReportWriter.FormatRecipe(fourThreads, Stamp()), SearchReportWriter.FormatRecipe(resumed, Stamp()));
    }

    [Fact]
    public async Task Cli_RunsD5AndD6EndToEnd_AndRejectsInvalidAddonOptions()
    {
        var searchFolder = Path.Combine(_root, "search-daily");
        var minuteFolder = Path.Combine(_root, "minute-data");
        var outDir = Path.Combine(_root, "cli-out");

        var dates = Weekdays(new DateOnly(2022, 1, 3), new DateOnly(2024, 12, 30));
        var minuteFrom = new DateOnly(2022, 7, 1);
        var symbols = Enumerable.Range(0, 6).Select(Symbol).ToList();

        var dailyDir = Path.Combine(searchFolder, LongDailyBuild.DailyFolder);
        Directory.CreateDirectory(dailyDir);
        var krxStore = new DailyBarStore(dailyDir, LongDailyBuild.SourceKrxDaily);
        var datagoStore = new DailyBarStore(dailyDir, DailyBarFile.SourceDataGoKr);
        var minuteStore = new MinuteBarStore(minuteFolder);
        var seam = SearchDailyJoin.SeamLast;

        var closes = symbols.Select((_, i) => 10_000m + 500m * i).ToArray();
        for (var d = 0; d < dates.Count; d++)
        {
            var date = dates[d];
            var dayBars = new List<DailyBar>(symbols.Count);
            for (var s = 0; s < symbols.Count; s++)
            {
                var open = Tick(closes[s] * (decimal)(1.003 + 0.002 * Noise(s, d, 41)));
                var close = open;
                var mBars = date >= minuteFrom ? MiddayDipIntraday(symbols[s], date, open, close) : null;
                var high = mBars?.Max(b => b.High) ?? open;
                var low = mBars?.Min(b => b.Low) ?? open;
                dayBars.Add(new DailyBar(symbols[s], date, open, high, low, close, 500_000));
                if (mBars is not null)
                {
                    minuteStore.Write(date, symbols[s], MinuteBarFile.SourceSynthetic, mBars);
                }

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

        File.WriteAllBytes(Path.Combine(searchFolder, LongDailyBuild.FactorsFile), PriceAdjustmentFile.ToBytes([]));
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
            0, 0, 0, null, dates[^1], symbols, null, "test-long-v1", "test-search-daily-v1");
        File.WriteAllText(Path.Combine(searchFolder, SearchDailyJoin.MetaFile), JsonSerializer.Serialize(meta, CamelJson), new UTF8Encoding(false));

        // 1. CLI runs D5 + D6 end-to-end cleanly.
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var exit = await BacktestCommandLine.RunAsync(
            [
                "search",
                "--holding", "on",
                "--base", "daily",
                "--daily", searchFolder,
                "--data", minuteFolder,
                "--out", outDir,
                "--cash", "10000000",
                "--symbols", string.Join(",", symbols),
                "--types", BlockCatalog.Momentum,
                "--addon-types", BlockCatalog.VwapBelow,
                "--seed", "3",
                "--population", "8",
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
        Assert.Contains("분봉 덧붙이기 단계(D6) 시세를 메모리에 올렸습니다", stdout.ToString(), StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(outDir, SearchReportWriter.RecipeFileName)));
        Assert.True(File.Exists(Path.Combine(outDir, SearchReportWriter.RankingFile)));

        // 2. Rejects daily block name passed to --addon-types.
        var err = new StringWriter();
        var badExit = await BacktestCommandLine.RunAsync(
            [
                "search",
                "--holding", "on",
                "--base", "daily",
                "--daily", searchFolder,
                "--data", minuteFolder,
                "--out", Path.Combine(_root, "bad-out"),
                "--cash", "10000000",
                "--addon-types", BlockCatalog.MfRank
            ],
            new StringWriter(),
            err,
            cancellationToken: Ct);
        Assert.Equal(BacktestCommandLine.ExitUsage, badExit);
        Assert.Contains(BlockCatalog.MfRank, err.ToString(), StringComparison.Ordinal);
    }
}
