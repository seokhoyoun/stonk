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
/// Long-history gate narrowing and automatic search integration (docs/daily-base-search.md 2.2 &amp; D7,
/// docs/long-history.md 7 L7) on made-up daily and minute bars only:
/// 1. Gate never reads past 2009-12-30 (<see cref="LongHistoryRules.GateTo"/>), reports 2000–2009 regimes only, and
///    resets K when <see cref="LongHistoryRules.CriteriaVersion"/> changes.
/// 2. Attaching <see cref="LongHistoryCandidateGate"/> never alters the search ranking, folds gate data/criteria into
///    the resume fingerprint, writes structured <c>evidence.longHistoryGate</c> on pass, turns recipe to <c>no-trade</c>
///    on fail (never promoting rank #2), and reuses the ledger verdict on repeat without re-reading bars.
/// 3. When D6 accepts <c>R+A</c>, the gate still runs on daily-only <c>R</c> (setting <c>measuredOnDailyBaseOnly</c>)
///    and keeps the <c>R+A</c> recipe on pass or drops to <c>no-trade</c> on fail.
/// 4. Not-applicable candidates (<c>Applicable == false</c>) keep their recipe without writing to the gate ledger.
/// 5. CLI end-to-end with <c>--gate-long-daily</c> and rejection of invalid gate option combinations.
/// </summary>
public sealed class DailyGateIntegrationTests : IDisposable
{
    private const int SymbolCount = 10;
    private static readonly JsonSerializerOptions CamelJson = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private static readonly string[] Symbols = Enumerable.Range(0, SymbolCount).Select(Symbol).ToArray();

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"stonk-daily-gate-d7-{Guid.NewGuid():N}");

    public DailyGateIntegrationTests()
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

    private static BacktestSettings Backtest() => new()
    {
        InitialCash = 10_000_000m,
        Costs = new CostSettings { CommissionRate = 0.0005m, SellTaxRate = 0.0020m, Rounding = CostRounding.Ceiling },
        Fills = new FillSettings { SpreadTicks = 1, SlippageTicks = 0 },
        Risk = new RiskConfig { MaxSingleOrderAmount = 2_000_000m, MaxDailyLoss = 1_000_000_000m, MaxPositionWeightPercent = 25m }
    };

    private static SearchSettings DailySearchSettings(int seed = 11) => new()
    {
        Seed = seed,
        Population = 12,
        Generations = 2,
        Folds = 2,
        CheckShare = 0.30m,
        HoldoutMonths = 12,
        MinTrades = 5,
        MinTradedDays = 3,
        MinTradedSymbols = 2,
        KeepPerType = 3,
        StallGenerations = 0,
        TimeLimit = null,
        Threads = 2,
        Blocks = true,
        Holding = true,
        DailyBase = true,
        BaselineTopN = 5
    };

    private static RecipeStamp Stamp() => new(
        "d7-gate-test",
        new DateTimeOffset(2026, 12, 22, 18, 0, 0, TimeSpan.FromHours(9)),
        new DateOnly(2026, 12, 23),
        new DateOnly(2027, 1, 5));

    private static RankedWatchlist MonthlyRanks(DateOnly from, DateOnly to, int topN = 5)
    {
        var ranks = new Dictionary<DateOnly, IReadOnlyDictionary<string, int>>();
        foreach (var date in Weekdays(from, to))
        {
            var groupA = (date.Year * 12 + date.Month) % 2 == 0;
            var day = new Dictionary<string, int>(SymbolCount, StringComparer.Ordinal);
            var w = 1;
            var l = 6;
            for (var s = 0; s < SymbolCount; s++)
            {
                var isWinner = groupA ? s < 5 : s >= 5;
                day[Symbol(s)] = isWinner ? w++ : l++;
            }

            ranks[date] = day;
        }

        return new RankedWatchlist(ranks, topN);
    }

    private sealed record DualMarket(
        DailyBarHistory Daily,
        InMemoryMinuteBarSource Minutes,
        IReadOnlyDictionary<DateOnly, Dictionary<string, DailyBar>> RawDaily,
        IReadOnlyList<DateOnly> Dates);

    private static DualMarket BuildSearchMarket(
        DateOnly from,
        DateOnly to,
        DateOnly minuteFrom,
        bool intradayDip,
        int salt = 7)
    {
        var dates = Weekdays(from, to);
        var raw = new Dictionary<DateOnly, Dictionary<string, DailyBar>>(dates.Count);
        var minutes = new InMemoryMinuteBarSource();
        var close = Enumerable.Range(0, SymbolCount).Select(s => 10_000m + 500m * s).ToArray();

        for (var d = 0; d < dates.Count; d++)
        {
            var date = dates[d];
            var groupA = (date.Year * 12 + date.Month) % 2 == 0;
            var bars = new Dictionary<string, DailyBar>(SymbolCount, StringComparer.Ordinal);
            for (var s = 0; s < SymbolCount; s++)
            {
                var isWinner = groupA ? s < 5 : s >= 5;
                var drift = isWinner ? 1.005 : 0.995;
                var open = Tick(close[s] * (decimal)(drift + 0.002 * Noise(s, d, salt)));
                var end = open;
                List<MinuteBar>? minuteBars = null;
                if (date >= minuteFrom)
                {
                    minuteBars = intradayDip
                        ? DipIntraday(Symbol(s), date, open, end)
                        : FlatIntraday(Symbol(s), date, open, end);
                }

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
        }

        var history = new DailyBarHistory(dates, d => raw.TryGetValue(d, out var b) ? b : null);
        return new DualMarket(history, minutes, raw, dates);
    }

    private static List<MinuteBar> FlatIntraday(string symbol, DateOnly date, decimal open, decimal close)
    {
        var list = new List<MinuteBar>(78);
        for (var m = 9 * 60; m < 15 * 60 + 30; m += 5)
        {
            var p = m == 9 * 60 ? open : close;
            list.Add(new MinuteBar(symbol, date, new TimeOnly(m / 60, m % 60), p, p, p, p, 10_000));
        }

        return list;
    }

    private static List<MinuteBar> DipIntraday(string symbol, DateOnly date, decimal open, decimal close)
    {
        var dip = Tick(open * 0.94m);
        var list = new List<MinuteBar>(78);
        for (var m = 9 * 60; m < 15 * 60 + 30; m += 5)
        {
            var p = m is 11 * 60 or 11 * 60 + 5 ? dip : close;
            var vol = m < 11 * 60 ? 20_000L : 5_000L;
            list.Add(new MinuteBar(symbol, date, new TimeOnly(m / 60, m % 60), p, p, p, p, vol));
        }

        return list;
    }

    /// <summary>
    /// Builds a valid <c>long-daily build</c> folder covering 2008-01-02 ~ 2009-12-30 (Part A, Toss) and
    /// 2010-01-04 ~ 2010-03-31 (Part B, data.go.kr) so tests verify the gate stops strictly at 2009-12-30.
    /// When <paramref name="crash2008"/> is true, every symbol crashes sharply in late 2008 to trip G2 (&gt;30% DD).
    /// </summary>
    private string BuildLongDailyFolder(string name, bool crash2008, bool steadyRising = false)
    {
        var work = Path.Combine(_root, "build-" + name);
        var toss = Path.Combine(work, "toss");
        var dataGo = new DailyBarStore(Path.Combine(work, "datago"), DailyBarFile.SourceDataGoKr);
        var from = new DateOnly(2008, 1, 2);
        var boundary = new DateOnly(2010, 1, 4);
        var to = new DateOnly(2010, 3, 31);
        var days = Weekdays(from, to);

        var dataGoDays = new SortedDictionary<DateOnly, List<DailyBar>>();
        foreach (var d in days.Where(d => d >= boundary))
        {
            dataGoDays[d] = [];
        }

        var close = Enumerable.Range(0, SymbolCount).Select(s => 10_000m + 500m * s).ToArray();
        var perSymbol = Symbols.ToDictionary(s => s, _ => new List<DailyBar>(), StringComparer.Ordinal);
        for (var d = 0; d < days.Count; d++)
        {
            var date = days[d];
            var groupA = (date.Year * 12 + date.Month) % 2 == 0;
            for (var s = 0; s < SymbolCount; s++)
            {
                var isWinner = groupA ? s < 5 : s >= 5;
                var waveA = (d / 40) % 2 == 0;
                var steadyWinner = waveA ? s < 5 : s >= 5;
                var drift = crash2008 ? 0.996 : steadyRising ? (steadyWinner ? 1.008 : 0.998) : isWinner ? 1.004 : 0.999;
                var p = Tick(close[s] * (decimal)drift);
                var bar = new DailyBar(Symbol(s), date, p, p, p, p, 100_000);
                perSymbol[Symbol(s)].Add(bar);
                if (dataGoDays.TryGetValue(date, out var list))
                {
                    list.Add(bar);
                }

                close[s] = p;
            }
        }

        foreach (var symbol in Symbols)
        {
            DailyHistoryFile.Write(Path.Combine(toss, "raw", symbol + ".csv"), symbol, false, "toss-daily", perSymbol[symbol]);
            DailyHistoryFile.Write(Path.Combine(toss, "adjusted", symbol + ".csv"), symbol, true, "toss-daily", perSymbol[symbol]);
        }

        foreach (var (date, bars) in dataGoDays)
        {
            dataGo.Write(date, bars);
        }

        var bundle = Path.Combine(work, "toss.tar.gz");
        DailyHistoryBundle.Pack(toss, Symbols, new HashSet<string>(), from, to, "toss-daily", bundle);

        var outFolder = Path.Combine(_root, "long-daily-" + name);
        LongDailyBuild.Build(bundle, dataGo.RootDirectory, null, outFolder);
        return outFolder;
    }

    private string WriteSearchDailyFolder(string name, DualMarket market)
    {
        var folder = Path.Combine(_root, "search-daily-" + name);
        var store = new DailyBarStore(Path.Combine(folder, LongDailyBuild.DailyFolder), DailyBarFile.SourceDataGoKr);
        foreach (var date in market.Dates)
        {
            store.Write(date, market.RawDaily[date].Values.OrderBy(b => b.Symbol, StringComparer.Ordinal));
        }

        File.WriteAllBytes(Path.Combine(folder, LongDailyBuild.FactorsFile), PriceAdjustmentFile.ToBytes([]));
        var meta = new SearchDailyMeta(
            SearchDailyJoin.FormatName,
            SearchDailyJoin.FormatVersion,
            market.Dates[0],
            market.Dates[^1],
            new DateOnly(2022, 11, 22),
            market.Dates.Count,
            [new SearchDailySegment(SearchDailyJoin.InputNow, DailyBarFile.SourceDataGoKr, market.Dates[0], market.Dates[^1], market.Dates.Count)],
            0, 0, 0, null,
            market.Dates[^1],
            Symbols,
            null,
            "test-long-v1",
            "test-search-v1");
        File.WriteAllText(Path.Combine(folder, SearchDailyJoin.MetaFile), JsonSerializer.Serialize(meta, CamelJson));
        return folder;
    }

    private string WriteFeedHistory(string name, DateOnly from, DateOnly to)
    {
        var dir = Path.Combine(_root, "feeds-" + name);
        Directory.CreateDirectory(dir);
        foreach (var date in Weekdays(from, to))
        {
            var groupA = (date.Year * 12 + date.Month) % 2 == 0;
            var items = new List<Stonk.Core.Feeds.MagicFormulaFeedItem>(SymbolCount);
            var w = 1;
            var l = 6;
            for (var s = 0; s < SymbolCount; s++)
            {
                var isWinner = groupA ? s < 5 : s >= 5;
                var rank = isWinner ? w++ : l++;
                var symbol = Symbol(s);
                items.Add(new Stonk.Core.Feeds.MagicFormulaFeedItem(
                    rank, symbol, "T" + symbol, "KOSPI", null, rank * 2, rank, rank,
                    20m, 10m, 100_000_000, null, null, 500_000_000, 1_000_000_000, null, null, 1_000_000_000));
            }

            var ordered = items.OrderBy(i => i.Rank).ToList();
            var feed = new Stonk.Core.Feeds.MagicFormulaFeed(
                "1.0",
                "test",
                "magic-formula",
                date,
                new DateTimeOffset(date.Year, date.Month, date.Day, 8, 0, 0, TimeSpan.FromHours(9)),
                $"test-{date:yyyyMMdd}",
                null,
                ordered);
            File.WriteAllText(Path.Combine(dir, $"{date:yyyy-MM-dd}.json"), JsonSerializer.Serialize(feed, CamelJson));
        }

        return dir;
    }

    [Fact]
    public async Task GatePeriod_NeverReadsAfter2009_12_30_AndCriteriaVersionBump_ResetsGateReadCountK()
    {
        Assert.Equal(new DateOnly(2000, 1, 4), LongHistoryRules.GateFrom);
        Assert.Equal(new DateOnly(2009, 12, 30), LongHistoryRules.GateTo);
        Assert.Equal(new DateOnly(2022, 11, 22), LongHistoryRules.LongDailyTo);
        Assert.Equal("2026-12-22", LongHistoryRules.CriteriaVersion);
        Assert.Equal(["dotcom", "gfc"], LongHistoryRules.Regimes.Select(r => r.Key));
        Assert.Equal(["covid", "bear-2022"], LongHistoryRules.SearchRegimes.Select(r => r.Key));

        var longDaily = BuildLongDailyFolder("k-reset", crash2008: false);
        var ledgerPath = Path.Combine(_root, "ledger-k-reset.json");
        var ledger = TrialLedger.Open(ledgerPath);
        // Seed prior reads under the old criteria version 2026-12-20 (both old GateTo and new GateTo).
        ledger.RecordGateRead("old-1|v1|2026-12-20", "sha1", LongHistoryRules.GateFrom, LongHistoryRules.LongDailyTo, "v1", "2026-12-20");
        ledger.RecordGateVerdict("old-1|v1|2026-12-20", LongHistoryGate.VerdictFail);
        ledger.RecordGateRead("old-2|v1|2026-12-20", "sha2", LongHistoryRules.GateFrom, LongHistoryRules.GateTo, "v1", "2026-12-20");
        ledger.RecordGateVerdict("old-2|v1|2026-12-20", LongHistoryGate.VerdictFail);
        ledger.Save();

        var recipeJson = """
            {
              "kind": "stonk-recipe",
              "formatVersion": 3,
              "id": "d7-k-reset-0001",
              "createdAt": "2026-12-22T18:00:00+09:00",
              "validFrom": "2027-01-04",
              "validTo": "2027-03-31",
              "rule": {
                "type": "blocks",
                "holding": { "kind": "rebalance", "rebalance": "monthly", "numbers": { "decisionMinute": 30, "targetPositions": 5 } },
                "entry": [ { "block": "mf-rank", "numbers": { "topN": 5 } } ],
                "exit": { "numbers": { "stopLossPercent": 50 } }
              },
              "evidence": { "note": "made up" }
            }
            """;
        var recipe = RecipeFile.Parse(recipeJson, acceptHoldingFormat: true).Recipe!;
        var readDates = new List<DateOnly>();
        var watchlist = MonthlyRanks(new DateOnly(2008, 1, 2), new DateOnly(2010, 3, 31));

        var first = await LongHistoryGate.RunAsync(
            new GateCandidate("1등", recipe, "sha-a"), [], longDaily, TrialLedger.Open(ledgerPath), "search-new-1",
            Backtest(), watchlist, Path.Combine(_root, "gate-1"),
            (d, day) =>
            {
                readDates.Add(d);
                return day;
            },
            Ct);

        Assert.NotEmpty(readDates);
        Assert.All(readDates, d => Assert.True(d <= LongHistoryRules.GateTo, $"Read {d:yyyy-MM-dd} past 2009-12-30"));
        Assert.Equal(new DateOnly(2009, 12, 30), readDates.Max());
        Assert.Equal(LongHistoryRules.GateTo, first.ReadTo);
        Assert.True(first.Passed, string.Join("; ", first.Criteria.Select(c => $"{c.Key}={c.Value}({c.Passed})")));
        Assert.Equal(LongHistoryGate.VerdictPassWithBias, first.Verdict);
        Assert.Equal(1, first.GateReads); // K starts fresh from 1 for CriteriaVersion 2026-12-22

        var second = await LongHistoryGate.RunAsync(
            new GateCandidate("1등", recipe, "sha-b"), [], longDaily, TrialLedger.Open(ledgerPath), "search-new-2",
            Backtest(), watchlist, Path.Combine(_root, "gate-2"), cancellationToken: Ct);
        Assert.Equal(2, second.GateReads);
        Assert.Equal(2, TrialLedger.Open(ledgerPath).GateReadCount(LongHistoryRules.GateFrom, LongHistoryRules.GateTo, LongHistoryRules.CriteriaVersion));
        Assert.Equal(1, TrialLedger.Open(ledgerPath).GateReadCount(LongHistoryRules.GateFrom, LongHistoryRules.GateTo, "2026-12-20"));
    }

    [Fact]
    public async Task DailyBaseSearch_WithGatePassAndFail_DoesNotChangeRanking_AndWritesEvidenceAndNoTrade()
    {
        var searchFrom = new DateOnly(2023, 1, 2);
        var searchTo = new DateOnly(2025, 12, 30);
        var market = BuildSearchMarket(searchFrom, searchTo, minuteFrom: new DateOnly(2099, 1, 1), intradayDip: false);
        var searchWatchlist = MonthlyRanks(searchFrom, searchTo);
        var gateWatchlist = MonthlyRanks(new DateOnly(2008, 1, 2), new DateOnly(2010, 3, 31));
        var passFolder = BuildLongDailyFolder("pass", crash2008: false);
        var failFolder = BuildLongDailyFolder("fail", crash2008: true);
        var settings = DailySearchSettings();

        // 1. Baseline search without gate.
        var noGateRunner = new RuleSearch(null, searchWatchlist, Backtest(), settings, ledger: TrialLedger.InMemory(), dailyBars: market.Daily);
        var fpNoGate = noGateRunner.Fingerprint();
        var noGate = await noGateRunner.RunAsync(null, Ct);
        Assert.NotNull(noGate.Chosen);
        Assert.Null(noGate.Gate);

        // 2. Same search with passing gate.
        var passLedgerPath = Path.Combine(_root, "ledger-pass.json");
        var passReads = new List<DateOnly>();
        var passGate = new LongHistoryCandidateGate(
            passFolder, TrialLedger.Open(passLedgerPath), Backtest(), gateWatchlist, Path.Combine(_root, "out-pass", "gate"),
            onRead: (d, day) => { passReads.Add(d); return day; });
        var passRunner = new RuleSearch(null, searchWatchlist, Backtest(), settings, ledger: TrialLedger.Open(passLedgerPath), dailyBars: market.Daily, gate: passGate);
        var fpPassGate = passRunner.Fingerprint();
        var passOutcome = await passRunner.RunAsync(null, Ct);

        // 3. Same search with failing (2008 crash) gate.
        var failLedgerPath = Path.Combine(_root, "ledger-fail.json");
        var failGate = new LongHistoryCandidateGate(
            failFolder, TrialLedger.Open(failLedgerPath), Backtest(), gateWatchlist, Path.Combine(_root, "out-fail", "gate"));
        var failRunner = new RuleSearch(null, searchWatchlist, Backtest(), settings, ledger: TrialLedger.Open(failLedgerPath), dailyBars: market.Daily, gate: failGate);
        var fpFailGate = failRunner.Fingerprint();
        var failOutcome = await failRunner.RunAsync(null, Ct);

        // Fingerprints reflect gate attachment and data version (L7).
        Assert.NotEqual(fpNoGate, fpPassGate);
        Assert.NotEqual(fpPassGate, fpFailGate);

        // Gate NEVER changes the ranking!
        Assert.Equal(noGate.Ranked.Select(c => c.Key), passOutcome.Ranked.Select(c => c.Key));
        Assert.Equal(noGate.Ranked.Select(c => c.Key), failOutcome.Ranked.Select(c => c.Key));
        Assert.Equal(noGate.Ranked.Select(c => c.Check?.AverageDailyReturnRate), passOutcome.Ranked.Select(c => c.Check?.AverageDailyReturnRate));

        // Passing gate: keeps recipe, writes structured evidence + gate report files, never reads > 2009-12-30.
        Assert.NotEmpty(passReads);
        Assert.All(passReads, d => Assert.True(d <= LongHistoryRules.GateTo));
        Assert.NotNull(passOutcome.Chosen);
        Assert.Equal(noGate.Chosen.Key, passOutcome.Chosen.Key);
        Assert.NotNull(passOutcome.Gate);
        Assert.True(passOutcome.Gate.Applicable && passOutcome.Gate.Passed);
        Assert.Equal(LongHistoryGate.VerdictPassWithBias, passOutcome.Gate.Verdict);
        Assert.Equal(1, passOutcome.Gate.GateReads);
        Assert.True(File.Exists(Path.Combine(_root, "out-pass", "gate", LongHistoryGate.ReportFile)));
        Assert.True(File.Exists(Path.Combine(_root, "out-pass", "gate", LongHistoryGate.JsonFile)));

        var passRecipeBytes = SearchReportWriter.FormatRecipe(passOutcome, Stamp());
        var parsedPass = RecipeFile.Parse(passRecipeBytes, acceptHoldingFormat: true);
        Assert.NotNull(parsedPass.Recipe);
        Assert.Equal(RecipeFile.HoldingFormatVersion, parsedPass.Recipe.FormatVersion);
        using (var doc = JsonDocument.Parse(passRecipeBytes))
        {
            var gateJson = doc.RootElement.GetProperty("evidence").GetProperty("longHistoryGate");
            Assert.True(gateJson.GetProperty("passed").GetBoolean());
            Assert.Equal(LongHistoryGate.VerdictPassWithBias, gateJson.GetProperty("verdict").GetString());
            Assert.Equal("2000-01-04", gateJson.GetProperty("period")[0].GetString());
            Assert.Equal("2009-12-30", gateJson.GetProperty("period")[1].GetString());
            Assert.True(gateJson.GetProperty("survivorBias").GetBoolean());
            Assert.Equal(1, gateJson.GetProperty("gateReads").GetInt32());
            Assert.Equal(LongHistoryRules.CriteriaVersion, gateJson.GetProperty("criteriaVersion").GetString());
        }

        // Failing gate: turns recipe into no-trade and does NOT promote rank #2.
        Assert.NotNull(failOutcome.PassedHoldout);
        Assert.Null(failOutcome.Chosen);
        Assert.NotNull(failOutcome.Gate);
        Assert.True(failOutcome.Gate.Applicable && !failOutcome.Gate.Passed);
        Assert.Equal(LongHistoryGate.VerdictFail, failOutcome.Gate.Verdict);
        Assert.Equal(1, failOutcome.Gate.GateReads);

        var failRecipeBytes = SearchReportWriter.FormatRecipe(failOutcome, Stamp());
        var parsedFail = RecipeFile.Parse(failRecipeBytes, acceptHoldingFormat: true);
        Assert.NotNull(parsedFail.Recipe);
        Assert.Equal(RuleCatalog.NoTrade, parsedFail.Recipe.RuleType);
        using (var doc = JsonDocument.Parse(failRecipeBytes))
        {
            var evidence = doc.RootElement.GetProperty("evidence");
            Assert.Contains("long-history", evidence.GetProperty("reason").GetString(), StringComparison.Ordinal);
            var gateJson = evidence.GetProperty("longHistoryGate");
            Assert.False(gateJson.GetProperty("passed").GetBoolean());
            Assert.Equal(LongHistoryGate.VerdictFail, gateJson.GetProperty("verdict").GetString());
            Assert.Equal(1, gateJson.GetProperty("gateReads").GetInt32());
        }

        // Repeat with the same ledger: reuses verdict without re-reading any gate bar or incrementing K.
        var repeatReads = 0;
        var repeatLedger = TrialLedger.Open(failLedgerPath);
        var repeatGate = new LongHistoryCandidateGate(
            failFolder, repeatLedger, Backtest(), gateWatchlist, Path.Combine(_root, "out-fail-repeat", "gate"),
            onRead: (_, day) => { repeatReads++; return day; });
        var repeatOutcome = await new RuleSearch(null, searchWatchlist, Backtest(), settings, ledger: repeatLedger, dailyBars: market.Daily, gate: repeatGate).RunAsync(null, Ct);
        Assert.Equal(0, repeatReads);
        Assert.Null(repeatOutcome.Chosen);
        Assert.True(repeatOutcome.Gate!.AlreadyRead);
        Assert.Equal(1, repeatOutcome.Gate.GateReads);
    }

    [Fact]
    public async Task MinuteAddonAccepted_GateRunsOnDailyBaseRecipeROnly_AndKeepsRPlusARecipeWhenGatePasses()
    {
        var searchFrom = new DateOnly(2023, 1, 2);
        var searchTo = new DateOnly(2025, 12, 30);
        var market = BuildSearchMarket(searchFrom, searchTo, minuteFrom: new DateOnly(2023, 7, 3), intradayDip: true);
        var searchWatchlist = MonthlyRanks(searchFrom, searchTo);
        var gateWatchlist = MonthlyRanks(new DateOnly(2008, 1, 2), new DateOnly(2010, 3, 31));
        var passFolder = BuildLongDailyFolder("addon-pass", crash2008: false);
        var failFolder = BuildLongDailyFolder("addon-fail", crash2008: true);

        var settings = DailySearchSettings(seed: 19) with
        {
            AddonTypes = [BlockCatalog.VwapBelow]
        };

        // Pass case: R+A accepted by D6, gate runs on daily-only R, passes, and exports R+A recipe!
        var passLedger = TrialLedger.Open(Path.Combine(_root, "ledger-addon-pass.json"));
        var passGate = new LongHistoryCandidateGate(passFolder, passLedger, Backtest(), gateWatchlist, Path.Combine(_root, "addon-pass-gate"));
        var passOutcome = await new RuleSearch(
            market.Minutes, searchWatchlist, Backtest(), settings, ledger: passLedger, dailyBars: market.Daily, gate: passGate).RunAsync(null, Ct);

        Assert.NotNull(passOutcome.Addon);
        Assert.True(passOutcome.Addon.Accepted, $"Expected R+A accepted, got: {passOutcome.Addon.DecisionReason}");
        Assert.NotNull(passOutcome.BaseChosen);
        Assert.NotNull(passOutcome.Chosen);
        Assert.Contains(passOutcome.Chosen.Blocks!.Entry, e => e.Block == BlockCatalog.VwapBelow);
        Assert.DoesNotContain(passOutcome.BaseChosen.Blocks!.Entry, e => e.Block == BlockCatalog.VwapBelow);

        // Gate ran on daily-only R (not R+A, which DailyBacktest would reject as minute-block rule).
        Assert.NotNull(passOutcome.Gate);
        Assert.True(passOutcome.Gate.Applicable);
        Assert.True(passOutcome.Gate.Passed);
        Assert.True(passOutcome.Gate.MeasuredOnDailyBaseOnly);
        Assert.Equal(LongHistoryRules.GateTo, passGate.LastReport!.ReadTo);

        var recipeBytes = SearchReportWriter.FormatRecipe(passOutcome, Stamp());
        var parsed = RecipeFile.Parse(recipeBytes, acceptHoldingFormat: true);
        Assert.NotNull(parsed.Recipe);
        Assert.Contains(parsed.Recipe.Blocks!.Entry, e => e.Block == BlockCatalog.VwapBelow);
        using (var doc = JsonDocument.Parse(recipeBytes))
        {
            var gateJson = doc.RootElement.GetProperty("evidence").GetProperty("longHistoryGate");
            Assert.True(gateJson.GetProperty("passed").GetBoolean());
            Assert.True(gateJson.GetProperty("measuredOnDailyBaseOnly").GetBoolean());
        }

        var reportText = SearchReportWriter.FormatReport(passOutcome, Stamp());
        Assert.Contains("관문은 분봉 블록을 뺀 일봉 부분 R로 잽니다", reportText, StringComparison.Ordinal);

        // Fail case: R+A accepted by D6, gate runs on R, fails -> recipe becomes no-trade!
        var failLedger = TrialLedger.Open(Path.Combine(_root, "ledger-addon-fail.json"));
        var failGate = new LongHistoryCandidateGate(failFolder, failLedger, Backtest(), gateWatchlist, Path.Combine(_root, "addon-fail-gate"));
        var failOutcome = await new RuleSearch(
            market.Minutes, searchWatchlist, Backtest(), settings, ledger: failLedger, dailyBars: market.Daily, gate: failGate).RunAsync(null, Ct);

        Assert.True(failOutcome.Addon!.Accepted);
        Assert.NotNull(failOutcome.Gate);
        Assert.True(failOutcome.Gate.Applicable && !failOutcome.Gate.Passed);
        Assert.True(failOutcome.Gate.MeasuredOnDailyBaseOnly);
        Assert.Null(failOutcome.Chosen);
        Assert.Equal(RuleCatalog.NoTrade, RecipeFile.Parse(SearchReportWriter.FormatRecipe(failOutcome, Stamp()), acceptHoldingFormat: true).Recipe!.RuleType);
    }

    private sealed class NotApplicableStubGate : IChosenCandidateGate
    {
        public string Name => "long-history";

        public Task<GateVerdict> RunAsync(SearchCandidate chosen, SearchOutcome outcome, CancellationToken cancellationToken) =>
            Task.FromResult(new GateVerdict(
                Name,
                Passed: false,
                Summary: "해당 없음: 일봉만으로 돌 수 없는 후보",
                Applicable: false,
                Verdict: LongHistoryGate.VerdictNotApplicable,
                GateFrom: LongHistoryRules.GateFrom,
                GateTo: LongHistoryRules.GateTo,
                GateReads: 0,
                CriteriaVersion: LongHistoryRules.CriteriaVersion));
    }

    [Fact]
    public async Task NotApplicableGateVerdict_KeepsRecipe_AndMarksApplicableFalseInEvidence()
    {
        var searchFrom = new DateOnly(2023, 1, 2);
        var searchTo = new DateOnly(2025, 12, 30);
        var market = BuildSearchMarket(searchFrom, searchTo, minuteFrom: new DateOnly(2099, 1, 1), intradayDip: false);
        var watchlist = MonthlyRanks(searchFrom, searchTo);
        var ledger = TrialLedger.InMemory();

        var outcome = await new RuleSearch(
            null, watchlist, Backtest(), DailySearchSettings(), ledger: ledger, dailyBars: market.Daily, gate: new NotApplicableStubGate()).RunAsync(null, Ct);

        Assert.NotNull(outcome.Chosen);
        Assert.NotNull(outcome.Gate);
        Assert.False(outcome.Gate.Applicable);
        Assert.Equal(0, ledger.GateReadCount(LongHistoryRules.GateFrom, LongHistoryRules.GateTo, LongHistoryRules.CriteriaVersion));

        var recipeBytes = SearchReportWriter.FormatRecipe(outcome, Stamp());
        Assert.NotEqual(RuleCatalog.NoTrade, RecipeFile.Parse(recipeBytes, acceptHoldingFormat: true).Recipe!.RuleType);
        using var doc = JsonDocument.Parse(recipeBytes);
        var gateJson = doc.RootElement.GetProperty("evidence").GetProperty("longHistoryGate");
        Assert.False(gateJson.GetProperty("applicable").GetBoolean());
        Assert.Equal(JsonValueKind.Null, gateJson.GetProperty("passed").ValueKind);
        Assert.Equal(LongHistoryGate.VerdictNotApplicable, gateJson.GetProperty("verdict").GetString());
        Assert.Contains("해당 없음 (레시피 유지)", SearchReportWriter.FormatReport(outcome, Stamp()), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Cli_SearchWithGateLongDaily_RunsEndToEnd_AndRejectsInvalidGateOptions()
    {
        var searchFrom = new DateOnly(2023, 1, 2);
        var searchTo = new DateOnly(2025, 12, 30);
        var market = BuildSearchMarket(searchFrom, searchTo, minuteFrom: new DateOnly(2099, 1, 1), intradayDip: false);
        var searchDaily = WriteSearchDailyFolder("cli", market);
        var feeds = WriteFeedHistory("cli", new DateOnly(2008, 1, 2), searchTo);
        var longDaily = BuildLongDailyFolder("cli-pass", crash2008: false);
        var outDir = Path.Combine(_root, "cli-out");

        var output = new StringWriter();
        var error = new StringWriter();
        var exit = await BacktestCommandLine.RunAsync(
            [
                "search",
                "--holding", "on",
                "--base", "daily",
                "--daily", searchDaily,
                "--gate-long-daily", longDaily,
                "--feed-history", feeds,
                "--top-n", "5",
                "--cash", "10000000",
                "--out", outDir,
                "--seed", "11",
                "--population", "12",
                "--generations", "2",
                "--folds", "2",
                "--min-trades", "5",
                "--min-traded-days", "3",
                "--min-traded-symbols", "2",
                "--keep", "3",
                "--stall-generations", "off",
                "--time-limit", "off",
                "--threads", "2"
            ],
            output,
            error,
            cancellationToken: Ct);

        Assert.Equal(BacktestCommandLine.ExitOk, exit);
        Assert.Empty(error.ToString());
        Assert.True(File.Exists(Path.Combine(outDir, SearchReportWriter.RecipeFileName)));
        Assert.True(File.Exists(Path.Combine(outDir, "gate", LongHistoryGate.ReportFile)));
        Assert.True(File.Exists(Path.Combine(outDir, "gate", LongHistoryGate.JsonFile)));
        Assert.Contains("gate/gate-report.md", output.ToString(), StringComparison.Ordinal);

        using (var gateDoc = JsonDocument.Parse(await File.ReadAllBytesAsync(Path.Combine(outDir, "gate", LongHistoryGate.JsonFile), Ct)))
        {
            Assert.Equal("2009-12-30", gateDoc.RootElement.GetProperty("gateTo").GetString());
            Assert.Equal(LongHistoryRules.CriteriaVersion, gateDoc.RootElement.GetProperty("criteriaVersion").GetString());
            Assert.Equal(1, gateDoc.RootElement.GetProperty("gateReads").GetInt32());
        }

        // Invalid option combinations must be rejected cleanly.
        var err1 = new StringWriter();
        var e1 = await BacktestCommandLine.RunAsync(
            ["search", "--holding", "on", "--base", "daily", "--daily", searchDaily, "--gate-synthetic", longDaily, "--cash", "10000000", "--out", Path.Combine(_root, "e1")],
            new StringWriter(), err1, cancellationToken: Ct);
        Assert.Equal(BacktestCommandLine.ExitUsage, e1);
        Assert.Contains("--gate-synthetic", err1.ToString(), StringComparison.Ordinal);

        var err2 = new StringWriter();
        var e2 = await BacktestCommandLine.RunAsync(
            ["search", "--data", searchDaily, "--gate-long-daily", longDaily, "--cash", "10000000", "--out", Path.Combine(_root, "e2")],
            new StringWriter(), err2, cancellationToken: Ct);
        Assert.Equal(BacktestCommandLine.ExitUsage, e2);
        Assert.Contains("--holding on", err2.ToString(), StringComparison.Ordinal);

        var err3 = new StringWriter();
        var e3 = await BacktestCommandLine.RunAsync(
            ["search", "--holding", "on", "--base", "daily", "--daily", searchDaily, "--gate-long-daily", Path.Combine(_root, "missing"), "--cash", "10000000", "--out", Path.Combine(_root, "e3")],
            new StringWriter(), err3, cancellationToken: Ct);
        Assert.Equal(BacktestCommandLine.ExitUsage, e3);

        // Passing a search-daily folder as --gate-long-daily must fail fast before loading bars.
        var err4 = new StringWriter();
        var e4 = await BacktestCommandLine.RunAsync(
            ["search", "--holding", "on", "--base", "daily", "--daily", searchDaily, "--gate-long-daily", searchDaily, "--cash", "10000000", "--out", Path.Combine(_root, "e4")],
            new StringWriter(), err4, cancellationToken: Ct);
        Assert.Equal(BacktestCommandLine.ExitFailed, e4);
        Assert.Contains(SearchDailyJoin.MetaFile, err4.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task FeedHistoryStartingAfter2009_MfRankOrExitRankCandidate_IsNotApplicable_WithoutTouchingLedger()
    {
        var longDaily = BuildLongDailyFolder("no-feed-mfrank", crash2008: false);
        var feeds2010 = WriteFeedHistory("from-2010", new DateOnly(2010, 4, 1), new DateOnly(2010, 4, 15));
        var kst = MarketTimeZone.Resolve("Asia/Seoul");
        var open = new TimeOnly(9, 0);
        var feedWatchlist = await DatedFeedWatchlist.LoadAsync(feeds2010, 5, fallback: null, kst, open, Ct);
        var feedWithSymbolsFallback = await DatedFeedWatchlist.LoadAsync(feeds2010, 5, new FixedWatchlist([Symbols[0]]), kst, open, Ct);

        const string mfRankRecipeJson = """
            {
              "kind": "stonk-recipe",
              "formatVersion": 3,
              "id": "d7-nofeed-mfrank-0001",
              "createdAt": "2026-12-22T18:00:00+09:00",
              "validFrom": "2027-01-04",
              "validTo": "2027-03-31",
              "rule": {
                "type": "blocks",
                "holding": { "kind": "rebalance", "rebalance": "monthly", "numbers": { "decisionMinute": 30, "targetPositions": 5 } },
                "entry": [ { "block": "mf-rank", "numbers": { "topN": 5 } } ],
                "exit": { "numbers": { "stopLossPercent": 50 } }
              }
            }
            """;

        const string exitRankOnlyRecipeJson = """
            {
              "kind": "stonk-recipe",
              "formatVersion": 3,
              "id": "d7-nofeed-exitrank-0001",
              "createdAt": "2026-12-22T18:00:00+09:00",
              "validFrom": "2027-01-04",
              "validTo": "2027-03-31",
              "rule": {
                "type": "blocks",
                "holding": { "kind": "open", "numbers": { "decisionMinute": 30, "targetPositions": 5 } },
                "entry": [ { "block": "above-ma", "numbers": { "period": 10 } } ],
                "exit": { "numbers": { "exitRank": 20 } }
              }
            }
            """;

        var mfRankRead = RecipeFile.Parse(mfRankRecipeJson, acceptHoldingFormat: true);
        var exitRankRead = RecipeFile.Parse(exitRankOnlyRecipeJson, acceptHoldingFormat: true);
        Assert.True(mfRankRead.Recipe is not null, mfRankRead.Problem);
        Assert.True(exitRankRead.Recipe is not null, exitRankRead.Problem);
        var mfRankRecipe = mfRankRead.Recipe!;
        var exitRankRecipe = exitRankRead.Recipe!;
        Assert.True(LongHistoryGate.UsesFeedRanks(mfRankRecipe));
        Assert.True(LongHistoryGate.UsesFeedRanks(exitRankRecipe));

        var ledgerPath = Path.Combine(_root, "ledger-no-feed-mfrank.json");
        var ledger = TrialLedger.Open(ledgerPath);

        // 1. mf-rank candidate with feeds starting 2010-04-01 -> NotApplicable, zero bar reads, ledger untouched.
        var mfReport = await LongHistoryGate.RunAsync(
            new GateCandidate("1등", mfRankRecipe, "sha-mfrank"),
            [],
            longDaily,
            ledger,
            "search-mfrank",
            Backtest(),
            feedWatchlist,
            Path.Combine(_root, "gate-nofeed-mfrank"),
            onRead: (_, _) => throw new InvalidOperationException("must not read bars when gate has no feed ranks"),
            cancellationToken: Ct);

        Assert.False(mfReport.Applicable);
        Assert.False(mfReport.Passed);
        Assert.Equal(LongHistoryGate.VerdictNotApplicable, mfReport.Verdict);
        Assert.Contains("mf-rank/exitRank", mfReport.NotApplicableReason, StringComparison.Ordinal);
        Assert.Equal(0, mfReport.GateReads);
        Assert.False(File.Exists(ledgerPath));

        // 2. exitRank-only candidate with explicit --symbols fallback -> still NotApplicable (no ranks in 2000–2009).
        var exitRankReport = await LongHistoryGate.RunAsync(
            new GateCandidate("1등", exitRankRecipe, "sha-exitrank"),
            [],
            longDaily,
            ledger,
            "search-exitrank",
            Backtest(),
            feedWithSymbolsFallback,
            Path.Combine(_root, "gate-nofeed-exitrank"),
            onRead: (_, _) => throw new InvalidOperationException("must not read bars when gate has no feed ranks"),
            cancellationToken: Ct);

        Assert.False(exitRankReport.Applicable);
        Assert.Equal(LongHistoryGate.VerdictNotApplicable, exitRankReport.Verdict);
        Assert.Equal(0, ledger.GateReadCount(LongHistoryRules.GateFrom, LongHistoryRules.GateTo, LongHistoryRules.CriteriaVersion));

        // 3. Full RuleSearch + LongHistoryCandidateGate with feeds starting after 2009: mf-rank winner is NOT rejected into no-trade.
        var searchFrom = new DateOnly(2023, 1, 2);
        var searchTo = new DateOnly(2025, 12, 30);
        var market = BuildSearchMarket(searchFrom, searchTo, minuteFrom: new DateOnly(2099, 1, 1), intradayDip: false);
        var searchFeedsDir = WriteFeedHistory("search-2023-2025", searchFrom, searchTo);
        var searchFeedWatchlist = await DatedFeedWatchlist.LoadAsync(searchFeedsDir, 5, fallback: null, kst, open, Ct);
        var searchLedger = TrialLedger.Open(Path.Combine(_root, "ledger-search-nofeed.json"));
        var gate = new LongHistoryCandidateGate(longDaily, searchLedger, Backtest(), searchFeedWatchlist, Path.Combine(_root, "gate-search-nofeed"));
        var settings = DailySearchSettings() with { RuleTypes = [BlockCatalog.MfRank] };

        var outcome = await new RuleSearch(
            null, searchFeedWatchlist, Backtest(), settings, ledger: searchLedger, dailyBars: market.Daily, gate: gate).RunAsync(null, Ct);

        Assert.NotNull(outcome.Chosen);
        Assert.NotNull(outcome.Gate);
        Assert.False(outcome.Gate.Applicable);
        Assert.Equal(LongHistoryGate.VerdictNotApplicable, outcome.Gate.Verdict);
        Assert.Equal(0, searchLedger.GateReadCount(LongHistoryRules.GateFrom, LongHistoryRules.GateTo, LongHistoryRules.CriteriaVersion));

        var recipeBytes = SearchReportWriter.FormatRecipe(outcome, Stamp());
        Assert.NotEqual(RuleCatalog.NoTrade, RecipeFile.Parse(recipeBytes, acceptHoldingFormat: true).Recipe!.RuleType);
        using var recipeDoc = JsonDocument.Parse(recipeBytes);
        var gateJson = recipeDoc.RootElement.GetProperty("evidence").GetProperty("longHistoryGate");
        Assert.False(gateJson.GetProperty("applicable").GetBoolean());
        Assert.Equal(JsonValueKind.Null, gateJson.GetProperty("passed").ValueKind);
        Assert.Contains("해당 없음 (레시피 유지)", SearchReportWriter.FormatReport(outcome, Stamp()), StringComparison.Ordinal);
    }

    [Fact]
    public async Task FeedHistoryStartingAfter2009_PureDailyBlockCandidate_FallsBackToAllDataSymbols_AndPreservesExplicitSymbols()
    {
        var passFolder = BuildLongDailyFolder("no-feed-daily-pass", crash2008: false, steadyRising: true);
        var failFolder = BuildLongDailyFolder("no-feed-daily-fail", crash2008: true);
        var feeds2010 = WriteFeedHistory("daily-from-2010", new DateOnly(2010, 4, 1), new DateOnly(2010, 4, 15));
        var kst = MarketTimeZone.Resolve("Asia/Seoul");
        var open = new TimeOnly(9, 0);
        var feedWatchlist = await DatedFeedWatchlist.LoadAsync(feeds2010, 5, fallback: null, kst, open, Ct);
        var singleSymbolFallback = await DatedFeedWatchlist.LoadAsync(feeds2010, 5, new FixedWatchlist([Symbols[0]]), kst, open, Ct);

        const string pureDailyRecipeJson = """
            {
              "kind": "stonk-recipe",
              "formatVersion": 3,
              "id": "d7-nofeed-daily-0001",
              "createdAt": "2026-12-22T18:00:00+09:00",
              "validFrom": "2027-01-04",
              "validTo": "2027-03-31",
              "rule": {
                "type": "blocks",
                "holding": { "kind": "days", "numbers": { "decisionMinute": 30, "maxHoldDays": 10, "targetPositions": 5 } },
                "entry": [ { "block": "momentum", "numbers": { "lookbackDays": 20, "minReturnPercent": 0 } } ],
                "exit": { "numbers": { "stopLossPercent": 50 } }
              }
            }
            """;

        const string mfBaselineJson = """
            {
              "kind": "stonk-recipe",
              "formatVersion": 3,
              "id": "d7-nofeed-baseline-mf",
              "createdAt": "2026-12-22T18:00:00+09:00",
              "validFrom": "2027-01-04",
              "validTo": "2027-03-31",
              "rule": {
                "type": "blocks",
                "holding": { "kind": "rebalance", "rebalance": "monthly", "numbers": { "decisionMinute": 30, "targetPositions": 5 } },
                "entry": [ { "block": "mf-rank", "numbers": { "topN": 5 } } ],
                "exit": { "numbers": { "stopLossPercent": 30, "exitRank": 20 } }
              }
            }
            """;

        var pureDailyRead = RecipeFile.Parse(pureDailyRecipeJson, acceptHoldingFormat: true);
        var mfBaselineRead = RecipeFile.Parse(mfBaselineJson, acceptHoldingFormat: true);
        Assert.True(pureDailyRead.Recipe is not null, pureDailyRead.Problem);
        Assert.True(mfBaselineRead.Recipe is not null, mfBaselineRead.Problem);
        var pureDailyRecipe = pureDailyRead.Recipe!;
        var mfBaselineRecipe = mfBaselineRead.Recipe!;
        Assert.False(LongHistoryGate.UsesFeedRanks(pureDailyRecipe));

        // 1. Rising 2008–2009 market with feeds starting 2010: falls back to all symbols with daily bars, trades > 0, passes,
        //    records K = 1, notes the fallback, and marks mf-rank baseline NotAvailable instead of 0.00%.
        var passLedger = TrialLedger.Open(Path.Combine(_root, "ledger-daily-pass.json"));
        var passOut = Path.Combine(_root, "gate-daily-pass");
        var passReport = await LongHistoryGate.RunAsync(
            new GateCandidate("1등", pureDailyRecipe, "sha-daily-pass"),
            [new GateCandidate("마법공식 레시피 (9절)", mfBaselineRecipe, "sha-base-mf")],
            passFolder,
            passLedger,
            "search-daily-pass",
            Backtest(),
            feedWatchlist,
            passOut,
            cancellationToken: Ct);

        Assert.True(passReport.Applicable);
        Assert.True(passReport.Passed, string.Join("; ", passReport.Criteria.Select(c => $"{c.Key}={c.Value}({c.Passed})")));
        Assert.Equal(1, passReport.GateReads);
        Assert.True(passReport.Whole!.HoldingIntervals >= LongHistoryRules.MinIntervals);
        Assert.Contains(passReport.Notes, n => n.Contains("모든 종목을 감시 종목으로 썼다", StringComparison.Ordinal));
        var baseline = Assert.Single(passReport.Baselines);
        Assert.Null(baseline.Whole);
        Assert.Contains("마법공식 피드 없음", baseline.NotAvailable, StringComparison.Ordinal);

        var passMd = await File.ReadAllTextAsync(Path.Combine(passOut, LongHistoryGate.ReportFile), Ct);
        Assert.Contains("관문 기간에 피드가 없는 날은 그날 일봉이 있는 모든 종목으로 대체", passMd, StringComparison.Ordinal);
        Assert.Contains("마법공식 레시피 (9절): 해당 없음 (관문 기간에 마법공식 피드 없음)", passMd, StringComparison.Ordinal);

        // 2. Crashing 2008–2009 market with feeds starting 2010: fallback evaluates and genuinely fails the gate.
        var failLedger = TrialLedger.Open(Path.Combine(_root, "ledger-daily-fail.json"));
        var failReport = await LongHistoryGate.RunAsync(
            new GateCandidate("1등", pureDailyRecipe, "sha-daily-fail"),
            [],
            failFolder,
            failLedger,
            "search-daily-fail",
            Backtest(),
            feedWatchlist,
            Path.Combine(_root, "gate-daily-fail"),
            cancellationToken: Ct);

        Assert.True(failReport.Applicable);
        Assert.False(failReport.Passed);
        Assert.Equal(LongHistoryGate.VerdictFail, failReport.Verdict);
        Assert.Equal(1, failReport.GateReads);

        // 3. Explicit --symbols fallback (1 symbol only) must NOT be overridden to AllDataSymbolsWatchlist.
        var fixedLedger = TrialLedger.Open(Path.Combine(_root, "ledger-daily-fixed.json"));
        var fixedReport = await LongHistoryGate.RunAsync(
            new GateCandidate("1등", pureDailyRecipe, "sha-daily-fixed"),
            [],
            passFolder,
            fixedLedger,
            "search-daily-fixed",
            Backtest(),
            singleSymbolFallback,
            Path.Combine(_root, "gate-daily-fixed"),
            cancellationToken: Ct);

        Assert.True(fixedReport.Applicable);
        Assert.DoesNotContain(fixedReport.Notes, n => n.Contains("모든 종목을 감시 종목으로 썼다", StringComparison.Ordinal));
        // With only 1 symbol in the explicit fallback vs 10 symbols in all-data fallback, holding intervals are strictly fewer.
        Assert.True(fixedReport.Whole!.HoldingIntervals < passReport.Whole!.HoldingIntervals);
    }

    [Fact]
    public async Task Cli_SearchWithGateLongDaily_RealisticPost2009Feeds_HandlesMfRankNotApplicable()
    {
        var searchFrom = new DateOnly(2023, 1, 2);
        var searchTo = new DateOnly(2025, 12, 30);
        var market = BuildSearchMarket(searchFrom, searchTo, minuteFrom: new DateOnly(2099, 1, 1), intradayDip: false);
        var searchDaily = WriteSearchDailyFolder("cli-post2009", market);
        var feeds = WriteFeedHistory("cli-post2009", searchFrom, searchTo); // realistic: zero feeds in 2000–2009
        var longDaily = BuildLongDailyFolder("cli-post2009", crash2008: false);
        var outDir = Path.Combine(_root, "cli-post2009-out");

        var output = new StringWriter();
        var error = new StringWriter();
        var exit = await BacktestCommandLine.RunAsync(
            [
                "search",
                "--holding", "on",
                "--base", "daily",
                "--daily", searchDaily,
                "--gate-long-daily", longDaily,
                "--feed-history", feeds,
                "--types", BlockCatalog.MfRank,
                "--top-n", "5",
                "--cash", "10000000",
                "--out", outDir,
                "--seed", "11",
                "--population", "12",
                "--generations", "2",
                "--folds", "2",
                "--min-trades", "5",
                "--min-traded-days", "3",
                "--min-traded-symbols", "2",
                "--keep", "3",
                "--stall-generations", "off",
                "--time-limit", "off",
                "--threads", "2"
            ],
            output,
            error,
            cancellationToken: Ct);

        Assert.Equal(BacktestCommandLine.ExitOk, exit);
        Assert.Empty(error.ToString());

        var recipeBytes = await File.ReadAllBytesAsync(Path.Combine(outDir, SearchReportWriter.RecipeFileName), Ct);
        var parsed = RecipeFile.Parse(recipeBytes, acceptHoldingFormat: true);
        Assert.NotNull(parsed.Recipe);
        Assert.NotEqual(RuleCatalog.NoTrade, parsed.Recipe!.RuleType);

        using var gateDoc = JsonDocument.Parse(await File.ReadAllBytesAsync(Path.Combine(outDir, "gate", LongHistoryGate.JsonFile), Ct));
        Assert.False(gateDoc.RootElement.GetProperty("applicable").GetBoolean());
        Assert.Equal(LongHistoryGate.VerdictNotApplicable, gateDoc.RootElement.GetProperty("verdict").GetString());
        Assert.Equal(0, gateDoc.RootElement.GetProperty("gateReads").GetInt32());
    }
}
