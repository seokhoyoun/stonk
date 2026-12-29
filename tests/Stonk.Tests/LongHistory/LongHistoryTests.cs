using System.Text.Json;
using Stonk.Backtest;
using Stonk.Backtest.LongHistory;
using Stonk.Backtest.Search;
using Stonk.Core.MarketData;
using Stonk.Core.Models;
using Stonk.Core.Rules;

namespace Stonk.Tests.LongHistory;

/// <summary>
/// The long daily folder (docs/long-history.md L4, L5) and the gate (L6) on a made-up market from 2000 to 2023: six
/// symbols listed today (in the Toss history) and one delisted one (only in data.go.kr's part B). Every number is made up.
/// </summary>
public sealed class LongHistoryTests(LongHistoryTests.Market market) : IDisposable, IClassFixture<LongHistoryTests.Market>
{
    /// <summary>The made-up market and its long daily folders, built once for the class (a build writes ~6,000 day files).</summary>
    public sealed class Market : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), $"stonk-long-history-market-{Guid.NewGuid():N}");
        private readonly Lazy<(string, LongDailyBuildResult)> _rising;
        private readonly Lazy<(string, LongDailyBuildResult)> _crash;

        public Market()
        {
            _rising = new(() => Build(Path.Combine(_root, "rising"), crash: false));
            _crash = new(() => Build(Path.Combine(_root, "crash"), crash: true));
        }

        public (string Folder, LongDailyBuildResult Result) Rising => _rising.Value;

        public (string Folder, LongDailyBuildResult Result) Crash => _crash.Value;

        public void Dispose()
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
    }

    private static readonly string[] Survivors = ["100010", "100020", "100030", "100040", "100050", "100060"];
    private const string Delisted = "199990";
    private static readonly DateOnly Boundary = new(2020, 1, 2);
    private static readonly DateOnly SplitInA = new(2005, 3, 2);
    private static readonly DateOnly SplitInB = new(2021, 3, 2);
    private static readonly DateOnly JumpBefore2015 = new(2010, 6, 1);
    private static readonly DateOnly JumpAfter2015 = new(2016, 6, 1);

    private const string Recipe = """
        {
          "kind": "stonk-recipe",
          "formatVersion": 3,
          "id": "test-gate-hold-0001",
          "createdAt": "2026-12-20T18:00:00+09:00",
          "validFrom": "2027-01-04",
          "validTo": "2027-03-31",
          "rule": {
            "type": "blocks",
            "holding": { "kind": "open", "numbers": { "decisionMinute": 30, "targetPositions": 6 } },
            "entry": [ { "block": "daily-breakout", "numbers": { "lookbackDays": 20 } } ],
            "exit": { "numbers": { "stopLossPercent": 50 } }
          },
          "evidence": { "note": "made up for a test" }
        }
        """;

    private const string SameDayRecipe = """
        {
          "kind": "stonk-recipe",
          "formatVersion": 3,
          "id": "test-gate-sameday-0001",
          "createdAt": "2026-12-20T18:00:00+09:00",
          "validFrom": "2027-01-04",
          "validTo": "2027-03-31",
          "rule": {
            "type": "blocks",
            "holding": { "kind": "same-day", "numbers": { "decisionMinute": 30, "targetPositions": 5 } },
            "entry": [ { "block": "daily-breakout", "numbers": { "lookbackDays": 20 } } ],
            "exit": { "numbers": { "stopLossPercent": 8.0, "exitByMinute": 300 } }
          },
          "evidence": { "note": "made up for a test" }
        }
        """;

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"stonk-long-history-{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static IEnumerable<DateOnly> Weekdays(DateOnly from, DateOnly to)
    {
        for (var d = from; d <= to; d = d.AddDays(1))
        {
            if (d.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday))
            {
                yield return d;
            }
        }
    }

    /// <summary>The value of a symbol on its i-th day: a steady rise, or with a 60% fall through 2008 when <paramref name="crash"/>.</summary>
    private static decimal Value(int symbol, int i, DateOnly date, bool crash)
    {
        var v = 10_000.0 * (1 + 0.01 * symbol) * Math.Pow(1.0012, i);
        if (crash && date >= new DateOnly(2007, 10, 1))
        {
            var fall = date <= new DateOnly(2009, 3, 31) ? (date.DayNumber - new DateOnly(2007, 10, 1).DayNumber) / 547.0 : 1.0;
            v *= 1 - 0.6 * fall;
        }

        if (date >= JumpBefore2015 && symbol == 3)
        {
            v *= 1.2; // a 20% jump: beyond the ±15% of its day
        }

        if (date >= JumpAfter2015 && symbol == 4)
        {
            v *= 1.2; // the same jump after 2015-06-15 (±30%): not beyond
        }

        return Math.Round((decimal)v, 0);
    }

    private static DailyBar Bar(string symbol, DateOnly date, decimal price) =>
        new(symbol, date, Math.Round(price * 0.995m, 0), price, Math.Round(price * 0.99m, 0), price, 1_000); // closes at its high: a rise breaks out

    /// <summary>Writes the Toss bundle, data.go.kr's part B and its factors, then builds the long daily folder.</summary>
    private static (string Folder, LongDailyBuildResult Result) Build(string root, bool crash)
    {
        var toss = Path.Combine(root, "toss-history");
        var days = Weekdays(new DateOnly(2000, 1, 4), new DateOnly(2023, 1, 31)).ToList();
        var dataGo = new DailyBarStore(Path.Combine(root, "datago"), DailyBarFile.SourceDataGoKr);
        var dataGoDays = new SortedDictionary<DateOnly, List<DailyBar>>();
        for (var s = 0; s < Survivors.Length; s++)
        {
            var symbol = Survivors[s];
            var raw = new List<DailyBar>();
            var adjusted = new List<DailyBar>();
            for (var i = 0; i < days.Count; i++)
            {
                var date = days[i];
                var value = Value(s, i, date, crash);
                // Symbol 0 split 1:5 in part A, symbol 1 in part B: before its split the raw price is five times the value.
                var split = s == 0 ? SplitInA : s == 1 ? SplitInB : DateOnly.MaxValue;
                var rawPrice = date < split ? value * 5m : value;
                raw.Add(Bar(symbol, date, rawPrice));
                adjusted.Add(Bar(symbol, date, value));
                if (date >= Boundary)
                {
                    (dataGoDays.TryGetValue(date, out var list) ? list : dataGoDays[date] = []).Add(Bar(symbol, date, rawPrice));
                }
            }

            DailyHistoryFile.Write(Path.Combine(toss, "raw", symbol + ".csv"), symbol, false, "toss-daily", raw);
            DailyHistoryFile.Write(Path.Combine(toss, "adjusted", symbol + ".csv"), symbol, true, "toss-daily", adjusted);
        }

        // The delisted symbol: only data.go.kr has it, and it falls.
        var bDays = days.Where(d => d >= Boundary).ToList();
        for (var i = 0; i < bDays.Count; i++)
        {
            dataGoDays[bDays[i]].Add(Bar(Delisted, bDays[i], Math.Max(100m, Math.Round(20_000m * (decimal)Math.Pow(0.995, i), 0))));
        }

        foreach (var (date, bars) in dataGoDays)
        {
            dataGo.Write(date, bars);
        }

        var dataGoFactors = Path.Combine(root, "factors.csv");
        var before = days[days.IndexOf(SplitInB) - 1];
        var previousClose = Value(1, days.IndexOf(before), before, crash) * 5m;
        File.WriteAllBytes(dataGoFactors, PriceAdjustmentFile.ToBytes(
        [
            new PriceAdjustment(Survivors[1], SplitInB, before, previousClose, previousClose * 0.2m, 0.2m, 5m, null, PriceAdjustmentKind.SplitMerge, []),
            new PriceAdjustment(Delisted, new DateOnly(2021, 5, 3), new DateOnly(2021, 4, 30), 10_000m, 5_000m, 0.5m, 1m, null, PriceAdjustmentKind.Rights, []),
            new PriceAdjustment(Survivors[2], new DateOnly(2022, 12, 1), new DateOnly(2022, 11, 30), 10_000m, 5_000m, 0.5m, 2m, null, PriceAdjustmentKind.SplitMerge, [])
        ]));

        var bundle = Path.Combine(root, "toss.tar.gz");
        DailyHistoryBundle.Pack(toss, Survivors, new HashSet<string>(), new DateOnly(2000, 1, 4), new DateOnly(2023, 1, 31), "toss-daily", bundle);
        var folder = Path.Combine(root, "long");
        return (folder, LongDailyBuild.Build(bundle, dataGo.RootDirectory, dataGoFactors, folder));
    }

    private static BacktestSettings Settings() => new()
    {
        InitialCash = 10_000_000m,
        Costs = new CostSettings { CommissionRate = 0.0005m, SellTaxRate = 0.0020m, Rounding = CostRounding.Ceiling },
        Fills = new FillSettings { SpreadTicks = 1, SlippageTicks = 0 },
        Risk = new RiskConfig { MaxDailyLoss = 1_000_000_000m, MaxSingleOrderAmount = 10_000_000m, MaxPositionWeightPercent = 0 }
    };

    private static GateCandidate Candidate(string json = Recipe)
    {
        var read = RecipeFile.Parse(json, acceptHoldingFormat: true);
        Assert.True(read.Recipe is not null, read.Problem);
        return new("1등", read.Recipe!, json.Length.ToString(System.Globalization.CultureInfo.InvariantCulture) + "-sha");
    }

    [Fact]
    public void TheBuild_PutsPartAFromTossAndPartBFromDataGo_AndNothingAfterTheGate()
    {
        var (folder, result) = market.Rising;
        var meta = LongDailyBuild.ReadMeta(folder);
        var store = new DailyBarStore(Path.Combine(folder, LongDailyBuild.DailyFolder), DailyBarFile.SourceTossDaily);
        var dates = store.ListDates();

        Assert.Equal(Boundary, meta.Boundary);
        Assert.Equal(new DateOnly(2000, 1, 4), dates[0]);
        Assert.Equal(LongHistoryRules.LongDailyTo, dates[^1]); // data.go.kr had days into 2023: none of them is here
        Assert.Equal(DailyBarFile.SourceTossDaily, DailyBarFile.TryRead(store.GetPath(new DateOnly(2019, 12, 31)))!.Source);
        Assert.Equal(DailyBarFile.SourceDataGoKr, DailyBarFile.TryRead(store.GetPath(Boundary))!.Source);
        Assert.DoesNotContain(DailyBarFile.TryRead(store.GetPath(new DateOnly(2019, 12, 31)))!.Bars, b => b.Symbol == Delisted);
        Assert.Contains(DailyBarFile.TryRead(store.GetPath(Boundary))!.Bars, b => b.Symbol == Delisted);
        Assert.Equal(Survivors, meta.Survivors);
        Assert.True(result.PartBMissingSymbolDays > 0); // the delisted symbol's days
        Assert.Equal(result.PartBMissingSymbolDays * 7, result.PartBSymbolDays);
    }

    [Fact]
    public void TheTossRatio_FindsTheSplit_AsAnEstimatedRow_IgnoresRounding_AndMatchesDataGoOnPartB()
    {
        var (folder, result) = market.Rising;
        var rows = PriceAdjustmentFile.Read(Path.Combine(folder, LongDailyBuild.FactorsFile));

        var estimated = Assert.Single(rows, r => r.Flags.Contains(LongDailyBuild.EstimatedFlag));
        Assert.Equal((Survivors[0], SplitInA, 0.2m, PriceAdjustmentKind.SplitMerge), (estimated.Symbol, estimated.Date, estimated.Factor, estimated.Kind));
        Assert.Contains(rows, r => r.Symbol == Survivors[1] && r.Date == SplitInB && !r.Flags.Contains(LongDailyBuild.EstimatedFlag)); // part B: data.go.kr's
        Assert.DoesNotContain(rows, r => r.Date > LongHistoryRules.LongDailyTo);
        Assert.Equal(new LongDailyOverlap(DataGoRows: 1, EstimatedRows: 1, Matched: 1), result.Overlap);
    }

    [Fact]
    public void AGapBeyondTheDaysPriceLimit_IsCounted_WithTheNarrowerLimitBefore2015()
    {
        var (_, result) = market.Rising;

        Assert.Equal(0.15m, LongHistoryRules.PriceLimitOn(new DateOnly(2015, 6, 12)));
        Assert.Equal(0.30m, LongHistoryRules.PriceLimitOn(new DateOnly(2015, 6, 15)));
        Assert.Equal([(Survivors[3], JumpBefore2015)], result.GapsOverLimit); // the 2016 jump of 20% is within ±30%
    }

    [Fact]
    public async Task ARisingMarket_PassesG1AndG2_FailsG3WithItsFewHoldings_AndTheReportShowsPartARegimesWithoutReadingAfter2009()
    {
        var (folder, _) = market.Rising;
        var ledger = TrialLedger.Open(Path.Combine(_root, "ledger.json"));
        var latest = DateOnly.MinValue;

        var report = await LongHistoryGate.RunAsync(
            Candidate(), [], folder, ledger, "search-1", Settings(), new Stonk.Backtest.AllDataSymbolsWatchlist(), Path.Combine(_root, "gate"),
            (date, day) =>
            {
                latest = date > latest ? date : latest;
                return day;
            },
            Ct);

        // A recipe that buys the six symbols once and keeps them: the rise is a gain and no fall is deep, but six
        // holding intervals are too few to tell (G3), so it fails all the same.
        var g = report.Criteria.ToDictionary(c => c.Key, c => c.Passed);
        Assert.True(g["G1"] && g["G2"] && !g["G3"], string.Join("; ", report.Criteria.Select(c => $"{c.Key} {c.Value}")));
        Assert.Equal(LongHistoryGate.VerdictFail, report.Verdict);
        Assert.True(latest <= LongHistoryRules.GateTo);
        Assert.Equal(LongHistoryRules.GateTo, latest);
        Assert.Equal(LongHistoryRules.GateTo, report.ReadTo);
        Assert.Equal(["dotcom", "gfc"], report.Regimes.Select(r => r.Key));
        Assert.All(report.Regimes, r => Assert.NotEmpty(r.Rows));
        Assert.Contains(LongHistoryRules.SurvivorLabel, report.Regimes[0].Rows[0].Source, StringComparison.Ordinal);
        Assert.Contains(LongHistoryRules.SurvivorLabel, report.Regimes[1].Rows[0].Source, StringComparison.Ordinal);
        Assert.Null(report.SurvivorEstimate); // Part B (2010–2022) is outside the 2000–2009 gate period (D7)
        Assert.Equal(1, report.GateReads);
        var text = File.ReadAllText(Path.Combine(_root, "gate", LongHistoryGate.ReportFile));
        Assert.Contains("2000년 닷컴 붕괴", text, StringComparison.Ordinal);
        Assert.Contains("2008년 금융위기", text, StringComparison.Ordinal);
        Assert.DoesNotContain("2020년 폭락", text, StringComparison.Ordinal);
        Assert.DoesNotContain("2022년 하락장", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ACrashThrough2008_FailsOnTheDrawdown_AndTheVerdictIsNoTrade()
    {
        var (folder, _) = market.Crash;
        var ledger = TrialLedger.Open(Path.Combine(_root, "ledger.json"));

        var report = await LongHistoryGate.RunAsync(
            Candidate(), [], folder, ledger, "search-crash", Settings(), new Stonk.Backtest.AllDataSymbolsWatchlist(), Path.Combine(_root, "gate"), cancellationToken: Ct);

        Assert.False(report.Passed);
        Assert.Equal(LongHistoryGate.VerdictFail, report.Verdict);
        Assert.False(report.Criteria.Single(c => c.Key == "G2").Passed);
        Assert.Contains("no-trade", File.ReadAllText(Path.Combine(_root, "gate", LongHistoryGate.ReportFile)), StringComparison.Ordinal);
        var gfc = report.Regimes.Single(r => r.Key == "gfc").Rows.Single();
        Assert.True(gfc.MaxDrawdown > 0.30m);
    }

    [Fact]
    public async Task TheRecipesPositionWeightPercent_ReplacesTheDefaultTenPercentLimit_InTheGate()
    {
        var (folder, _) = market.Rising;
        var defaults = Settings();
        defaults.Risk.MaxPositionWeightPercent = new RiskConfig().MaxPositionWeightPercent; // 10%: one sixth of the cash is refused
        var withWeight = Recipe
            .Replace("test-gate-hold-0001", "test-gate-hold-0002", StringComparison.Ordinal)
            .Replace("\"targetPositions\": 6 }", "\"targetPositions\": 6, \"positionWeightPercent\": 20 }", StringComparison.Ordinal);
        Assert.NotEqual(Recipe, withWeight);

        var refused = await LongHistoryGate.RunAsync(
            Candidate(), [], folder, TrialLedger.Open(Path.Combine(_root, "ledger-a.json")), "search-1", defaults,
            new Stonk.Backtest.AllDataSymbolsWatchlist(), Path.Combine(_root, "gate-a"), cancellationToken: Ct);
        var bought = await LongHistoryGate.RunAsync(
            Candidate(withWeight), [], folder, TrialLedger.Open(Path.Combine(_root, "ledger-b.json")), "search-1", defaults,
            new Stonk.Backtest.AllDataSymbolsWatchlist(), Path.Combine(_root, "gate-b"), cancellationToken: Ct);

        Assert.Equal(0, refused.Whole!.HoldingIntervals);
        Assert.True(bought.Whole!.HoldingIntervals > 0);
    }

    [Theory]
    [InlineData(0.01, 0.30, 30, 0.20, true, true)]
    [InlineData(0.01, 0.30, 30, 0.20, false, true)]
    [InlineData(0.00, 0.10, 99, 0.25, true, false)] // G1: not above 0
    [InlineData(5.00, 0.3001, 99, 0.25, true, false)] // G2
    [InlineData(5.00, 0.10, 29, 0.25, true, false)] // G3
    [InlineData(5.00, 0.10, 99, 0.1999, true, false)] // G4: the owner's decision makes 20% a condition
    public void TheFourCriteria_AllMustPass_AndAPassWithPartAKeepsTheSurvivorMark(
        double total, double drawdown, int intervals, double annual, bool partA, bool passes)
    {
        var whole = new GateNumbers(LongHistoryRules.GateFrom, LongHistoryRules.GateTo, 5_000, (decimal)total, (decimal)annual, (decimal)drawdown, null, null, intervals, 100, "x");

        var (criteria, passed, verdict) = LongHistoryGate.Judge(whole, partA);

        Assert.Equal(["G1", "G2", "G3", "G4"], criteria.Select(c => c.Key));
        Assert.Equal(passes, passed);
        Assert.Equal(!passes ? LongHistoryGate.VerdictFail : partA ? LongHistoryGate.VerdictPassWithBias : LongHistoryGate.VerdictPass, verdict);
    }

    [Fact]
    public async Task TheLedger_IsWrittenBeforeTheFirstRead_ACutReadCounts_AndAFinishedOneIsNeverReadAgain()
    {
        var (folder, _) = market.Rising;
        var path = Path.Combine(_root, "ledger.json");

        await Assert.ThrowsAsync<IOException>(() => LongHistoryGate.RunAsync(
            Candidate(), [], folder, TrialLedger.Open(path), "search-1", Settings(), new Stonk.Backtest.AllDataSymbolsWatchlist(), Path.Combine(_root, "g1"),
            (_, _) => throw new IOException("cut"), Ct));

        var afterCut = TrialLedger.Open(path);
        Assert.Equal(1, afterCut.GateReadCount(LongHistoryRules.GateFrom, LongHistoryRules.GateTo)); // written before the read, counted though cut
        Assert.Contains("\"Verdict\": null", File.ReadAllText(path), StringComparison.Ordinal);

        var second = await LongHistoryGate.RunAsync(
            Candidate(), [], folder, TrialLedger.Open(path), "search-1", Settings(), new Stonk.Backtest.AllDataSymbolsWatchlist(), Path.Combine(_root, "g2"), cancellationToken: Ct);
        Assert.Equal(2, second.GateReads);

        var reads = 0;
        var third = await LongHistoryGate.RunAsync(
            Candidate(), [], folder, TrialLedger.Open(path), "search-1", Settings(), new Stonk.Backtest.AllDataSymbolsWatchlist(), Path.Combine(_root, "g3"),
            (_, day) =>
            {
                reads++;
                return day;
            },
            Ct);
        Assert.True(third.AlreadyRead);
        Assert.Equal(second.Verdict, third.Verdict);
        Assert.Equal(0, reads);
        Assert.Equal(2, TrialLedger.Open(path).GateReadCount(LongHistoryRules.GateFrom, LongHistoryRules.GateTo));
    }

    [Fact]
    public async Task ASameDayCandidate_IsNotApplicable_AndNothingIsReadOrWrittenToTheLedger()
    {
        var (folder, _) = market.Rising;
        var path = Path.Combine(_root, "ledger.json");

        var report = await LongHistoryGate.RunAsync(
            Candidate(SameDayRecipe), [], folder, TrialLedger.Open(path), "search-1", Settings(), new Stonk.Backtest.AllDataSymbolsWatchlist(), Path.Combine(_root, "gate"),
            (_, _) => throw new InvalidOperationException("must not read"), Ct);

        Assert.False(report.Applicable);
        Assert.Equal(LongHistoryGate.VerdictNotApplicable, report.Verdict);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task TheSameInputs_WriteTheSameBytes()
    {
        var (folder, _) = market.Rising;
        for (var i = 0; i < 2; i++)
        {
            await LongHistoryGate.RunAsync(
                Candidate(), [], folder, TrialLedger.Open(Path.Combine(_root, $"ledger-{i}.json")), "search-1", Settings(),
                new Stonk.Backtest.AllDataSymbolsWatchlist(), Path.Combine(_root, $"gate-{i}"), cancellationToken: Ct);
        }

        Assert.Equal(File.ReadAllBytes(Path.Combine(_root, "gate-0", LongHistoryGate.JsonFile)), File.ReadAllBytes(Path.Combine(_root, "gate-1", LongHistoryGate.JsonFile)));
        Assert.Equal(File.ReadAllBytes(Path.Combine(_root, "gate-0", LongHistoryGate.ReportFile)), File.ReadAllBytes(Path.Combine(_root, "gate-1", LongHistoryGate.ReportFile)));
        using var json = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(_root, "gate-0", LongHistoryGate.JsonFile)));
        Assert.Equal("2026-12-22", json.RootElement.GetProperty("criteriaVersion").GetString());
    }
}
