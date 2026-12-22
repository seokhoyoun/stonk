using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Stonk.Backtest.Cli;
using Stonk.Backtest.LongHistory;
using Stonk.Core.MarketData;
using Stonk.Core.Models;

namespace Stonk.Tests.LongHistory;

/// <summary>
/// <c>long-daily join</c> (docs/daily-base-search.md D2) on a small made-up market that trades on Mondays only until
/// 2022-11-21, then every weekday from 2022-11-22 to 2022-12-30. Every number and code is made up. Each symbol has a
/// smooth value; its traded price is the value divided by the factors still to come, so a table with every factor
/// exactly once brings every traded close back to the value.
/// </summary>
public sealed class SearchDailyJoinTests(SearchDailyJoinTests.Market market) : IDisposable, IClassFixture<SearchDailyJoinTests.Market>
{
    private const string SplitAtSeam = "100010"; // 1:5 on 2022-11-23
    private const string MergeAfterHalt = "100020"; // no bar 2022-11-14 ~ 11-25, a 10:1 merge on 2022-11-28
    private const string MissedByKrx = "100030"; // 1:5 in 2013 only the manual file has; a dividend on 2022-12-28
    private const string InBothTables = "100040"; // 1:2 on 2021-03-08: in both tables; a dividend on 2021-12-27
    private const string WrongInTable = "100050"; // 1:5 on 2021-06-07: the table says 0.5, the manual file 0.2
    private const string GapAtSeam = "100060"; // halves on 2022-11-23 with no factor anywhere
    private const string Delisted = "199990"; // last bar 2015-06-29
    private const string NewListing = "100070"; // first bar 2022-12-01

    private static readonly DateOnly DataGoFrom = new(2020, 1, 6);
    private static readonly DateOnly SeamLast = new(2022, 11, 22);
    private static readonly DateOnly SeamNext = new(2022, 11, 23);
    private static readonly DateOnly End = new(2022, 12, 30);
    private static readonly DateOnly KrxMissedDay = new(2013, 5, 6);
    private static readonly DateOnly BothDay = new(2021, 3, 8);
    private static readonly DateOnly WrongDay = new(2021, 6, 7);
    private static readonly DateOnly OldDividend = new(2021, 12, 27);
    private static readonly DateOnly HaltFrom = new(2022, 11, 14);
    private static readonly DateOnly MergeDay = new(2022, 11, 28);
    private static readonly DateOnly NewDividend = new(2022, 12, 28);

    private static readonly (string Symbol, DateOnly Date, decimal Factor)[] TrueFactors =
    [
        (SplitAtSeam, SeamNext, 0.2m), (MergeAfterHalt, MergeDay, 10m), (MissedByKrx, KrxMissedDay, 0.2m),
        (InBothTables, BothDay, 0.5m), (WrongInTable, WrongDay, 0.2m), (GapAtSeam, SeamNext, 0.5m)
    ];

    private static readonly string[] Symbols = [SplitAtSeam, MergeAfterHalt, MissedByKrx, InBothTables, WrongInTable, GapAtSeam, NewListing, Delisted];

    private static readonly List<DateOnly> Days = [.. TradingDays()];

    private static IEnumerable<DateOnly> TradingDays()
    {
        for (var d = new DateOnly(2009, 11, 2); d <= End; d = d.AddDays(1))
        {
            if (d >= SeamLast ? d.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday) : d.DayOfWeek == DayOfWeek.Monday)
            {
                yield return d;
            }
        }
    }

    private static decimal Value(string symbol, DateOnly date) => 10_000m + 10m * Array.IndexOf(Symbols, symbol) * 100m + Days.IndexOf(date) * 10m;

    private static decimal Close(string symbol, DateOnly date) =>
        TrueFactors.Where(f => f.Symbol == symbol && f.Date > date).Aggregate(Value(symbol, date), (price, f) => price / f.Factor);

    private static DailyBar? Bar(string symbol, DateOnly date)
    {
        if ((symbol == Delisted && date > new DateOnly(2015, 6, 29))
            || (symbol == NewListing && date < new DateOnly(2022, 12, 1))
            || (symbol == MergeAfterHalt && date >= HaltFrom && date < MergeDay))
        {
            return null;
        }

        var close = Close(symbol, date);
        return new DailyBar(symbol, date, close, close, close, close, 1_000);
    }

    private static List<DailyBar> Bars(DateOnly date) => [.. Symbols.Select(s => Bar(s, date)).OfType<DailyBar>()];

    private static PriceAdjustment Factor(string symbol, DateOnly date, decimal factor)
    {
        var previous = Days.Last(d => d < date && Bar(symbol, d) is not null);
        var close = Close(symbol, previous);
        return new PriceAdjustment(symbol, date, previous, close, close * factor, factor, 1m / factor, null, PriceAdjustmentKind.SplitMerge, []);
    }

    private static PriceAdjustment Dividend(string symbol, DateOnly date, decimal cash)
    {
        var previous = Days.Last(d => d < date);
        var close = Close(symbol, previous);
        return new PriceAdjustment(symbol, date, previous, close, close, 1m, 1m, cash, PriceAdjustmentKind.CashDividend, [])
        {
            DividendFactor = PriceAdjustmentFile.ComputeDividendFactor(close, cash),
            RecordDate = date.AddDays(1),
            PayDate = date.AddDays(60),
            DisclosedDate = date.AddDays(-20)
        };
    }

    /// <summary>What <c>mf-history adjustments</c> would write today: the gap at the seam is not in it, one factor is wrong.</summary>
    private static List<PriceAdjustment> Table() =>
    [
        Factor(InBothTables, BothDay, 0.5m), Factor(WrongInTable, WrongDay, 0.5m), Dividend(InBothTables, OldDividend, 300m),
        Factor(SplitAtSeam, SeamNext, 0.2m), Factor(MergeAfterHalt, MergeDay, 10m), Dividend(MissedByKrx, NewDividend, 500m)
    ];

    /// <summary>The inputs, written once: the long daily folder (long-daily build), data.go.kr's daily bars and factor table.</summary>
    public sealed class Market : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), $"stonk-search-daily-market-{Guid.NewGuid():N}");
        private readonly Lazy<(string, SearchDailyJoinResult)> _joined;

        public Market()
        {
            Daily = Path.Combine(_root, "daily");
            Factors = Path.Combine(_root, "factors.csv");
            Krx = Path.Combine(_root, "krx");
            Manual = Path.Combine(_root, "manual.csv");
            Bundle = Path.Combine(_root, "toss.tar.gz");
            Long = Path.Combine(_root, "long");
            var store = new DailyBarStore(Daily, DailyBarFile.SourceDataGoKr);
            foreach (var date in Days.Where(d => d >= DataGoFrom))
            {
                store.Write(date, Bars(date));
            }

            File.WriteAllBytes(Factors, PriceAdjustmentFile.ToBytes(Table()));
            File.WriteAllText(Manual, $"{ManualFactorFile.Header}\n{MissedByKrx},2013-05-06,0.2,,\n{WrongInTable},2021-06-07,0.2,,\n");
            var listed = Symbols.Where(s => s != Delisted).ToList();
            var toss = Path.Combine(_root, "toss-history");
            foreach (var symbol in listed)
            {
                var raw = Days.Select(d => Bar(symbol, d)).OfType<DailyBar>().ToList();
                DailyHistoryFile.Write(Path.Combine(toss, "raw", symbol + ".csv"), symbol, false, "toss-daily", raw);
                DailyHistoryFile.Write(Path.Combine(toss, "adjusted", symbol + ".csv"), symbol, true, "toss-daily", raw);
            }

            DailyHistoryBundle.Pack(toss, listed, new HashSet<string>(), Days[0], End, "toss-daily", Bundle);
            foreach (var date in Days.Where(d => d >= SearchDailyJoin.From && d < DataGoFrom))
            {
                var rows = Bars(date).Select(bar => new Dictionary<string, string>
                {
                    ["ISU_CD"] = bar.Symbol,
                    ["TDD_OPNPRC"] = Text(bar.Open),
                    ["TDD_HGPRC"] = Text(bar.High),
                    ["TDD_LWPRC"] = Text(bar.Low),
                    ["TDD_CLSPRC"] = Text(bar.Close),
                    ["CMPPREVDD_PRC"] = Text(bar.Close - Close(bar.Symbol, date.AddDays(-7))), // KRX misses the 2013 split
                    ["ACC_TRDVOL"] = "1000",
                    ["LIST_SHRS"] = "1000000"
                }).ToList();
                WriteKrx("stk_bydd_trd", date, rows);
                WriteKrx("ksq_bydd_trd", date, []);
            }

            LongDailyBuild.Build(Bundle, Daily, Factors, Long, null, Krx, null, Manual);
            _joined = new(() =>
            {
                var folder = Path.Combine(_root, "joined");
                return (folder, SearchDailyJoin.Join(Long, Daily, Factors, folder));
            });
        }

        /// <summary>The inputs joined once, for the tests that only read the folder.</summary>
        public (string Folder, SearchDailyJoinResult Result) Joined => _joined.Value;

        public string Daily { get; }

        public string Factors { get; }

        public string Krx { get; }

        public string Manual { get; }

        public string Bundle { get; }

        public string Long { get; }

        public void Dispose() => Directory.Delete(_root, recursive: true);

        private static string Text(decimal value) => value.ToString("0.####", CultureInfo.InvariantCulture);

        private void WriteKrx(string service, DateOnly date, List<Dictionary<string, string>> rows)
        {
            var path = Path.Combine(Krx, service, date.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + ".json");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, JsonSerializer.Serialize(new Dictionary<string, object> { ["OutBlock_1"] = rows }));
        }
    }

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"stonk-search-daily-{Guid.NewGuid():N}");

    private string Out => Path.Combine(_root, "search");

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Copy(string from, string to)
    {
        foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(to, Path.GetRelativePath(from, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }

        return to;
    }

    private static SortedDictionary<string, string> Hashes(string folder) =>
        new(Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).ToDictionary(
            f => Path.GetRelativePath(folder, f).Replace('\\', '/'), f => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(f)))), StringComparer.Ordinal);

    private string FactorFile(IEnumerable<PriceAdjustment> rows, int version = 2)
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, "factors.csv");
        File.WriteAllBytes(path, PriceAdjustmentFile.ToBytes(rows, version));
        return path;
    }

    /// <summary>Joins inputs that must be refused: nothing is left at the output folder.</summary>
    private string Refused(string? longDaily = null, string? daily = null, string? factors = null)
    {
        var error = Assert.Throws<InvalidDataException>(() => SearchDailyJoin.Join(longDaily ?? market.Long, daily ?? market.Daily, factors ?? market.Factors, Out));
        Assert.False(Directory.Exists(Out));
        Assert.All(Symbols, s => Assert.DoesNotContain(s, error.Message, StringComparison.Ordinal));
        return error.Message;
    }

    private string[] ProblemRows() => [.. File.ReadAllLines(Out + SearchDailyJoin.ProblemsSuffix).Skip(1)];

    [Fact]
    public void EveryDayComesFromItsInput_WithItsSource_AndPartAIsLeftOut()
    {
        var (folder, result) = market.Joined;

        var files = Directory.EnumerateFiles(Path.Combine(folder, "daily")).Select(Path.GetFileNameWithoutExtension).Order(StringComparer.Ordinal).ToList();
        Assert.Equal(Days.Where(d => d >= SearchDailyJoin.From).Select(d => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)), files);
        foreach (var date in Days.Where(d => d >= SearchDailyJoin.From))
        {
            var content = DailyBarFile.Read(Path.Combine(folder, "daily", $"{date:yyyy-MM-dd}.csv"));
            Assert.Equal((date, date < DataGoFrom ? "krx-daily" : "data-go-kr"), (content.Date, content.Source));
            Assert.Equal(Bars(date).OrderBy(b => b.Symbol, StringComparer.Ordinal), content.Bars);
        }

        var krxDays = Days.Count(d => d >= SearchDailyJoin.From && d < DataGoFrom);
        var longDataGo = Days.Count(d => d >= DataGoFrom && d <= SeamLast);
        Assert.Equal(
            [
                new SearchDailySegment("long-daily", "krx-daily", SearchDailyJoin.From, DataGoFrom.AddDays(-7), krxDays),
                new SearchDailySegment("long-daily", "data-go-kr", DataGoFrom, SeamLast, longDataGo),
                new SearchDailySegment("datago-daily", "data-go-kr", SeamNext, End, Days.Count(d => d >= SeamNext))
            ],
            SearchDailyJoin.ReadMeta(folder).Segments);
        Assert.Equal(new SearchDailyBarOverlap(longDataGo, Days.Where(d => d >= DataGoFrom && d <= SeamLast).Sum(d => Bars(d).Count), 0, 0, 0, 0), result.Bars);
        Assert.DoesNotContain(Delisted, result.Meta.Listed);
        Assert.Equal(LongDailyBuild.ReadMeta(market.Long).DataVersion, result.Meta.LongDataVersion);
    }

    [Fact]
    public void EachFactorIsInTheTableOnce_AndBringsEveryCloseBackToItsValueAcrossTheSeam()
    {
        var (folder, result) = market.Joined;

        var path = Path.Combine(folder, LongDailyBuild.FactorsFile);
        Assert.StartsWith(PriceAdjustmentFile.HeaderV2, File.ReadAllText(path), StringComparison.Ordinal);
        var rows = PriceAdjustmentFile.Read(path);
        Assert.Equal(
            [
                (MissedByKrx, KrxMissedDay, 0.2m), (InBothTables, BothDay, 0.5m), (WrongInTable, WrongDay, 0.2m), (InBothTables, OldDividend, 1m),
                (SplitAtSeam, SeamNext, 0.2m), (MergeAfterHalt, MergeDay, 10m), (MissedByKrx, NewDividend, 1m)
            ],
            rows.Select(r => (r.Symbol, r.Date, r.Factor)));
        Assert.Equal([MissedByKrx, WrongInTable], rows.Where(r => r.HasFlag(ManualFactorFile.Flag)).Select(r => r.Symbol));
        Assert.Equal(new SearchDailyFactorOverlap(Same: 2, ManualKept: 2, OnlyLongBeforeNow: 0, NowOnKrxDays: 0), result.Factors);
        Assert.Equal((2, OldDividend), (result.Meta.CashDividendRows, result.Meta.CashDividendFrom!.Value));

        var view = PriceAdjustments.Load(path).AsOf(End);
        foreach (var symbol in Symbols.Where(s => s != GapAtSeam)) // its factor is in no input
        {
            foreach (var date in Days.Where(d => d >= SearchDailyJoin.From && Bar(symbol, d) is not null))
            {
                Assert.Equal(Value(symbol, date), view.Adjust(symbol, date, Close(symbol, date)));
            }
        }

        // The morning of 2022-11-23: the previous close from the long folder times today's factor is the day's base price.
        Assert.Equal(Close(SplitAtSeam, SeamLast) * 0.2m, PriceAdjustments.Load(path).AsOf(SeamNext).BasePrice(SplitAtSeam, SeamLast, Close(SplitAtSeam, SeamLast)));
    }

    [Fact]
    public void TheSeamCheck_CountsWhatContinues_AndCodesAreOnlyInTheReviewFile()
    {
        var (folder, result) = market.Joined;
        var seam = result.Seam;

        Assert.Equal((5, 1, 1, 1), (seam.BothDays, seam.AfterPause, seam.Ended, seam.Started));
        Assert.Equal((2, 2, 0), (seam.FactorRows, seam.FactorCloseSame, seam.FactorCloseUnknown));
        var gap = Assert.Single(seam.Gaps);
        Assert.Equal((GapAtSeam, SeamNext, 0.5m, FactorReview.SplitRatio), (gap.Symbol, gap.Date, gap.NearestCommon, gap.Class));

        var report = File.ReadAllText(Path.Combine(folder, SearchDailyJoin.ReportFile));
        Assert.Contains("| 앞 거래일이 경계 앞인 계수 | 2 |", report, StringComparison.Ordinal);
        Assert.Contains("가격제한폭 밖 | 1 (split-ratio 1) |", report, StringComparison.Ordinal);
        Assert.All(Symbols, s => Assert.DoesNotContain(s, report, StringComparison.Ordinal));
        Assert.Contains($"gap,seam,{GapAtSeam},2022-11-23,", File.ReadAllText(Path.Combine(folder, SearchDailyJoin.SeamReviewFile)), StringComparison.Ordinal);
    }

    [Fact]
    public void SameInputs_SameBytes_AndTheInputsAreNotTouched()
    {
        var before = (Hashes(market.Long), Hashes(market.Daily), File.ReadAllBytes(market.Factors));

        SearchDailyJoin.Join(market.Long, market.Daily, market.Factors, Out);

        Assert.Equal(Hashes(Out), Hashes(market.Joined.Folder));
        Assert.Equal(before.Item1, Hashes(market.Long));
        Assert.Equal(before.Item2, Hashes(market.Daily));
        Assert.Equal(before.Item3, File.ReadAllBytes(market.Factors));
    }

    [Fact]
    public async Task TheGateAndSurvivorship_RefuseTheFolder_BeforeTheLedgerIsWritten()
    {
        var folder = market.Joined.Folder;
        Directory.CreateDirectory(_root);
        var recipe = Path.Combine(_root, "recipe.json");
        await File.WriteAllTextAsync(recipe, """
            {
              "kind": "stonk-recipe", "formatVersion": 3, "id": "test-join-hold-0001",
              "createdAt": "2026-12-20T18:00:00+09:00", "validFrom": "2027-01-04", "validTo": "2027-03-31",
              "rule": {
                "type": "blocks",
                "holding": { "kind": "open", "numbers": { "decisionMinute": 30, "targetPositions": 6 } },
                "entry": [ { "block": "daily-breakout", "numbers": { "lookbackDays": 20 } } ],
                "exit": { "numbers": { "stopLossPercent": 50 } }
              },
              "evidence": { "note": "made up for a test" }
            }
            """, Ct);
        var ledger = Path.Combine(_root, "search-ledger.json");

        foreach (var command in new[] { new[] { "gate", "--ledger", ledger }, ["long-daily", "survivorship"] })
        {
            using var output = new StringWriter();
            using var error = new StringWriter();
            var exit = await BacktestCommandLine.RunAsync(
                [.. command, "--recipe", recipe, "--long-daily", folder, "--cash", "10000000", "--out", Path.Combine(_root, "gate")], output, error, cancellationToken: Ct);
            Assert.NotEqual(0, exit);
            Assert.Contains("탐색용 일봉 폴더입니다", error.ToString(), StringComparison.Ordinal);
        }

        Assert.False(File.Exists(ledger));
    }

    [Fact]
    public async Task TheCommand_WritesTheFolder_AndPrintsCountsOnly()
    {
        using var output = new StringWriter();
        using var error = new StringWriter();

        var exit = await BacktestCommandLine.RunAsync(
            ["long-daily", "join", "--long-daily", market.Long, "--datago-daily", market.Daily, "--datago-factors", market.Factors, "--out", Out], output, error, cancellationToken: Ct);

        Assert.Equal((0, string.Empty), (exit, error.ToString()));
        Assert.True(SearchDailyJoin.IsSearchFolder(Out));
        Assert.Contains("겹친 날", output.ToString(), StringComparison.Ordinal);
        Assert.All(Symbols, s => Assert.DoesNotContain(s, output.ToString(), StringComparison.Ordinal));
    }

    [Fact]
    public void AFactorTheTwoTablesGiveDifferently_StopsTheJoin()
    {
        var rows = Table().Select(r => r.Symbol == InBothTables && r.Date == BothDay ? Factor(InBothTables, BothDay, 0.25m) : r)
            .Append(Dividend(MissedByKrx, OldDividend, 200m)); // a dividend the long folder was built without

        var message = Refused(factors: FactorFile(rows));

        Assert.Contains("같은 기간의 두 계수 표가 다름: 2건", message, StringComparison.Ordinal);
        Assert.Equal([$"factor-differs,{InBothTables},2021-03-08", $"factor-only-now,{MissedByKrx},2021-12-27"], ProblemRows());
    }

    [Fact]
    public void APreviousCloseThatIsNotTheLongFoldersClose_StopsTheJoin()
    {
        var wrong = Factor(SplitAtSeam, SeamNext, 0.2m);
        wrong = wrong with { PreviousClose = wrong.PreviousClose + 100m, BasePrice = (wrong.PreviousClose + 100m) * 0.2m };

        Refused(factors: FactorFile(Table().Select(r => r.Symbol == SplitAtSeam ? wrong : r)));

        Assert.Equal([$"previous-close,{SplitAtSeam},2022-11-23"], ProblemRows());
    }

    [Fact]
    public void AManualRowJustBeforeTheSeam_WithTheSameFactorJustAfterIt_StopsTheJoin()
    {
        var manual = Path.Combine(_root, "manual.csv");
        Directory.CreateDirectory(_root);
        File.WriteAllText(manual, $"{File.ReadAllText(market.Manual)}{SplitAtSeam},2022-11-22,0.2,,\n"); // a day early
        var folder = Path.Combine(_root, "long");
        LongDailyBuild.Build(market.Bundle, market.Daily, market.Factors, folder, null, market.Krx, null, manual);

        Refused(folder);

        Assert.Equal([$"manual-twice,{SplitAtSeam},2022-11-23"], ProblemRows());
    }

    [Fact]
    public void AnOverlappingDayThatDiffers_StopsTheJoin_ButOnAKrxDayItIsOnlyCounted()
    {
        var daily = Copy(market.Daily, Path.Combine(_root, "daily"));
        var store = new DailyBarStore(daily, DailyBarFile.SourceDataGoKr);
        var krxDay = DataGoFrom.AddDays(-7);
        store.Write(krxDay, Bars(krxDay).Where(b => b.Symbol != GapAtSeam).Select(b => b.Symbol == SplitAtSeam ? b with { Close = b.Close - 1m, Low = b.Low - 1m } : b));

        var result = SearchDailyJoin.Join(market.Long, daily, market.Factors, Out);
        Assert.Equal((1, 0, 1, 0), (result.Bars.OtherClose, result.Bars.OtherFields, result.Bars.OnlyLong, result.Bars.OnlyNow));
        Directory.Delete(Out, recursive: true);

        store.Write(BothDay, Bars(BothDay).Select(b => b.Symbol == GapAtSeam ? b with { Volume = 7 } : b));
        Assert.Contains("겹친 날의 공공데이터포털 일봉이 서로 다름: 1건 (bar-other-fields 1)", Refused(daily: daily), StringComparison.Ordinal);
        Assert.Equal([$"bar-other-fields,{GapAtSeam},2021-03-08"], ProblemRows());
    }

    [Fact]
    public void MissingDays_StopTheJoin()
    {
        void Without(DateOnly day, string expected)
        {
            var daily = Copy(market.Daily, Path.Combine(_root, $"daily-{day:yyyyMMdd}"));
            File.Delete(Path.Combine(daily, $"{day:yyyy-MM-dd}.csv"));
            Assert.Contains(expected, Refused(daily: daily), StringComparison.Ordinal);
        }

        Without(SeamNext, "경계 다음 거래일 2022-11-23이 없습니다");
        Without(BothDay, "공공데이터포털 일봉에는 없습니다");
        Without(new DateOnly(2022, 12, 27), "일봉 파일이 없음: 1건"); // the previous day of the 12-28 dividend

        var hole = Copy(market.Daily, Path.Combine(_root, "daily-hole"));
        foreach (var day in Days.Where(d => d >= new DateOnly(2022, 12, 5) && d <= new DateOnly(2022, 12, 16)))
        {
            File.Delete(Path.Combine(hole, $"{day:yyyy-MM-dd}.csv"));
        }

        Assert.Contains("2022-12-02과 2022-12-19 사이", Refused(daily: hole), StringComparison.Ordinal);
    }

    [Fact]
    public void ATableWithoutDividends_OrStartingAfterTheSeam_OrEndingLongBeforeTheBars_StopsTheJoin()
    {
        Assert.Contains("배당이 없는 v1", Refused(factors: FactorFile(Table().Where(r => !r.HasCashDividend), 1)), StringComparison.Ordinal);
        Assert.Contains("경계 뒤에 시작한 표", Refused(factors: FactorFile(Table().Where(r => r.Date > SeamLast))), StringComparison.Ordinal);
        Assert.Contains("마지막 행은 2022-11-28", Refused(factors: FactorFile(Table().Where(r => r.Date <= MergeDay))), StringComparison.Ordinal);
    }

    [Fact]
    public void ALongFolderWithoutKrx_OrChangedAfterItWasBuilt_StopsTheJoin()
    {
        var noKrx = Path.Combine(_root, "long-no-krx");
        LongDailyBuild.Build(market.Bundle, market.Daily, market.Factors, noKrx);
        Assert.Contains("2010-01-04에 시작하지 않습니다", Refused(noKrx), StringComparison.Ordinal);

        var changed = Copy(market.Long, Path.Combine(_root, "long-changed"));
        var day = new DateOnly(2012, 3, 5);
        new DailyBarStore(Path.Combine(changed, "daily"), "krx-daily").Write(day, Bars(day).Skip(1));
        Assert.Contains("자료의 판과 다릅니다", Refused(changed), StringComparison.Ordinal);
    }

    [Fact]
    public void TheOutputMayNotBeInsideAnInput_NorAFolderWithFiles()
    {
        Assert.Throws<InvalidDataException>(() => SearchDailyJoin.Join(market.Long, market.Daily, market.Factors, Path.Combine(market.Long, "search")));
        Assert.False(Directory.Exists(Path.Combine(market.Long, "search")));

        Directory.CreateDirectory(Out);
        File.WriteAllText(Path.Combine(Out, "mine.txt"), "x");
        Assert.Throws<InvalidDataException>(() => SearchDailyJoin.Join(market.Long, market.Daily, market.Factors, Out));
        Assert.True(File.Exists(Path.Combine(Out, "mine.txt")));
    }

    // ---- the search's delisting rule from the folder (D4) ----

    [Fact]
    public void TheDelistingRule_TakesTheLastBarsOfTheWholeFolder_AndTheListedSymbolsOfItsMeta()
    {
        var rule = SearchDelistings.FromSearchFolder(market.Joined.Folder);

        // No KIND list: the only symbol not listed today is delisted without a record. The one halted for two weeks trades again.
        Assert.Equal(End, rule.DataTo);
        Assert.Equal(new SearchDelisting(Delisted, new DateOnly(2015, 6, 29), null), Assert.Single(rule.Delisted));

        // With a list the record's date is there too.
        var folder = Copy(market.Joined.Folder, Out);
        File.WriteAllBytes(Path.Combine(folder, DelistingList.FileName), new DelistingList([new DelistingEvent(Delisted, new DateOnly(2015, 7, 1))]).ToBytes());
        Assert.Equal(new DateOnly(2015, 7, 1), Assert.Single(SearchDelistings.FromSearchFolder(folder).Delisted).DelistedOn);
    }

    [Fact]
    public void AFolderMissingItsLastDay_IsRefused_NotReadAsAnEarlierEnd()
    {
        var folder = Copy(market.Joined.Folder, Out);
        File.Delete(new DailyBarStore(Path.Combine(folder, "daily"), DailyBarFile.SourceDataGoKr).GetPath(End));
        Assert.Throws<InvalidDataException>(() => SearchDelistings.FromSearchFolder(folder));
    }
}
