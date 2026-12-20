using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Stonk.Backtest;
using Stonk.Backtest.Cli;
using Stonk.Backtest.Cli.MfHistory;
using Stonk.Core.MarketData;
using Stonk.Tests.TestDoubles;

namespace Stonk.Tests.MarketData;

/// <summary>
/// Step 6 of docs/magic-formula-history.md, 9: <c>stonk-research mf-history build</c> over a made-up folder (prices
/// of two weeks, 120 companies' derived filings, the symbol map and industry codes), the feeds read back by
/// <c>--feed-history</c>'s own loader, the filing-date rule and P3 seen in the feeds, the exclusions, the bad day, and
/// the look-ahead probe: every day's feed is the same to the byte when everything after the day is taken away or
/// scrambled. All companies, codes and numbers are made up.
/// </summary>
public sealed class MfHistoryBuildTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"stonk-mf-build-{Guid.NewGuid():N}");
    private readonly FakeTimeProvider _time = FakeTimeProvider.FromKst(2025, 11, 24, 9, 0);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private static DateOnly D(int y, int m, int d) => new(y, m, d);

    private string Folder => Path.Combine(_root, "mf-history");

    private string ConfigPath => Path.Combine(_root, "config", "config.json");

    private MfHistoryStore Store() => new(Folder, new SecretRedactor([]));

    private ResearchEnvironment Environment() => new()
    {
        DefaultConfigPath = ConfigPath,
        Time = _time,
        CurrentVersion = "1.0.0",
        UpdateCheckDisabledByEnvironment = true,
        GetEnvironmentVariable = _ => null,
        Delay = (_, _) => Task.CompletedTask
    };

    private async Task<(int ExitCode, string Output, string Error)> Run(params string[] args)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(ConfigPath)!);
        File.WriteAllText(ConfigPath, $$"""{"mfHistory": {{JsonSerializer.Serialize(Folder)}}}""");
        var output = new StringWriter();
        var error = new StringWriter();
        var code = await ResearchCommandLine.RunAsync(["mf-history", .. args], output, error, Environment(), Ct);
        return (code, output.ToString(), error.ToString());
    }

    // ---- the made-up folder ----

    private static readonly DateOnly From = D(2025, 11, 10); // Monday
    private static readonly DateOnly To = D(2025, 11, 21);   // Friday, two weeks
    private static readonly DateOnly Closed = D(2025, 11, 19);

    /// <summary>The Wednesday the 2025.09 quarterly reports of the even companies are filed (the odd ones: the Friday after).</summary>
    private static readonly DateOnly Wednesday = D(2025, 11, 12);

    private static readonly DateOnly Friday = D(2025, 11, 14);

    private const int Companies = 120;
    private const decimal Billion = 1_000_000_000m;

    internal static string Code(int i) => $"{10000 + i:D5}0";

    private static string Corp(int i) => $"{i + 1:D8}";

    /// <summary>Company 0 also has a preferred share; 1 is a bank by its industry code, 2 a holding company (kept),
    /// 3 a financial holding by its name, 4 a SPAC, 5 mixes consolidated and separate, 6 has its 2025.09 values from
    /// a correction filed on 2025-11-20 (P3), 7 its 2025.06 values from a correction filed on 2025-11-20 (P3: it
    /// stands a quarter behind until then), 8 equity-method income in revenue larger than its operating income
    /// (left out, adjusted EBIT &lt;= 0), 9 reports in dollars from 2025.06 (left out, not the old won periods).</summary>
    private static string Name(int i) => i switch
    {
        2 => "가상홀딩스",
        3 => "가상금융지주",
        4 => "가상스팩1호",
        _ => $"가상회사{i}"
    };

    private static string Industry(int i) => i switch
    {
        1 => "64121",
        2 => "64992",
        _ => "26110"
    };

    private static long Cap(int i, DateOnly day) => (long)((600 + i * 10) * Billion) + (day.Day * 1_000_000_000L);

    private static long PreferredCap => 50_000_000_000;

    /// <summary>The three-month operating income of company i in the quarter ending (y, m); the 2025.09 one moves the ranking.</summary>
    private static decimal QuarterIncome(int i, int y, int m) =>
        (y, m) == (2025, 9)
            ? (i % 3 == 0 ? 30 : 2) * Billion + i * 10_000_000m
            : (5 + (i * 7 % 13)) * Billion;

    private static decimal Ttm(int i, params (int Y, int M)[] quarters) => quarters.Sum(q => QuarterIncome(i, q.Y, q.M));

    private static readonly (int Y, int M)[] Before = [(2024, 12), (2025, 3), (2025, 6), (2024, 9)];
    private static readonly (int Y, int M)[] After = [(2024, 12), (2025, 3), (2025, 6), (2025, 9)];

    private void PlaceFolder(int companies = Companies) => PlaceFolder(Store(), companies);

    /// <summary>The made-up folder of these tests, also for <see cref="MfHistoryCompareTests"/>: 2025-11-10 to 2025-11-21.</summary>
    internal static void PlaceFolder(MfHistoryStore store, int companies = Companies)
    {

        // Prices and listed items, and the day summaries the fetch writes.
        var summaries = new SortedDictionary<string, MarketDay>(StringComparer.Ordinal);
        for (var day = From; day <= To; day = day.AddDays(1))
        {
            if (day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
            {
                continue;
            }

            var key = day.ToString("yyyy-MM-dd");
            if (day == Closed)
            {
                var empty = Encoding.UTF8.GetBytes("""{"response":{"header":{"resultCode":"00"},"body":{"numOfRows":10000,"pageNo":1,"totalCount":0,"items":""}}}""");
                store.WriteGzipAtomic(DataGoApi.StockPrice.RawPath(day), empty);
                summaries[key] = MarketDay.ClosedDay(empty.Length);
                continue;
            }

            var prices = new List<object>();
            var listed = new List<object>();
            for (var i = 0; i < companies; i++)
            {
                prices.Add(PriceRow(day, Code(i), Name(i), Cap(i, day)));
                listed.Add(new { basDt = day.ToString("yyyyMMdd"), srtnCd = "A" + Code(i), isinCd = $"KR7{Code(i)}003", mrktCtg = "KOSPI", itmsNm = Name(i), crno = $"110111{i:D7}", corpNm = Name(i) });
            }

            prices.Add(PriceRow(day, Code(0)[..5] + "5", "가상회사0우", PreferredCap));
            prices.Add(PriceRow(day, "999990", "작은회사", 10_000_000_000)); // below the line

            var priceBody = Answer(prices);
            var listedBody = Answer(listed);
            store.WriteGzipAtomic(DataGoApi.StockPrice.RawPath(day), priceBody);
            store.WriteGzipAtomic(DataGoApi.ListedInfo.RawPath(day), listedBody);
            summaries[key] = MarketDay.Read(priceBody, listedBody);
        }

        store.WriteAtomic(MarketFetch.SummaryPath, JsonSerializer.SerializeToUtf8Bytes(summaries, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));

        // The symbol map, the industry codes and the derived filings.
        store.WriteAtomic(DartCompanies.SymbolMapPath, JsonSerializer.SerializeToUtf8Bytes(new
        {
            version = 1,
            entries = Enumerable.Range(0, companies).Select(i => new
            {
                code = Code(i),
                firstDay = "2022-11-23",
                lastDay = To.ToString("yyyy-MM-dd"),
                name = Name(i),
                corpCode = Corp(i),
                linkedBy = "stock_code"
            })
        }));

        for (var i = 0; i < companies; i++)
        {
            store.WriteGzipAtomic(Path.Combine(MfHistoryStore.Raw, "dart", "company", Corp(i) + ".json.gz"),
                Encoding.UTF8.GetBytes($$"""{"status":"000","induty_code":"{{Industry(i)}}","acc_mt":"12"}"""));
            var file = new DartFilings.CompanyFilings(DartFilings.FileVersion, "dart-accounts-1", Corp(i), Code(i), Name(i), 12, Periods(i));
            store.WriteAtomic(DartFilings.FilingsPath(Corp(i)), JsonSerializer.SerializeToUtf8Bytes(file, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
        }
    }

    private static object PriceRow(DateOnly day, string code, string name, long cap) => new
    {
        basDt = day.ToString("yyyyMMdd"),
        srtnCd = code,
        isinCd = $"KR7{code}003",
        itmsNm = name,
        mrktCtg = "KOSPI",
        clpr = (cap / 100_000_000).ToString(),
        fltRt = "0.50",
        lstgStCnt = "100000000",
        mrktTotAmt = cap.ToString()
    };

    private static byte[] Answer(List<object> items) => JsonSerializer.SerializeToUtf8Bytes(new
    {
        response = new
        {
            header = new { resultCode = "00", resultMsg = "NORMAL SERVICE." },
            body = new { numOfRows = 10000, pageNo = 1, totalCount = items.Count, items = new { item = items } }
        }
    });

    private static List<DartFilings.FilingPeriod> Periods(int i)
    {
        var result = new List<DartFilings.FilingPeriod>();

        DartFilings.FilingPeriod P(int y, int m, string reprt, DateOnly filed, string fs = "CFS", List<DartFilings.Report>? reports = null)
        {
            var end = new DateOnly(y, m, DateTime.DaysInMonth(y, m));
            var balance = new SortedDictionary<string, decimal>(StringComparer.Ordinal)
            {
                ["CurrentAssets"] = 100 * Billion,
                ["CurrentLiabilities"] = 50 * Billion,
                ["PropertyPlantAndEquipment"] = (200 + i) * Billion
            };
            var quarter = new SortedDictionary<string, decimal>(StringComparer.Ordinal) { ["OperatingIncome"] = QuarterIncome(i, y, m) };
            if (i == 2)
            {
                quarter["EquityMethodIncomeInRevenue"] = 1 * Billion; // the holding adjustment
            }

            SortedDictionary<string, List<string>>? lines = null;
            if (i == 8)
            {
                quarter["EquityMethodIncomeInRevenue"] = 100 * Billion;
                lines = new SortedDictionary<string, List<string>>(StringComparer.Ordinal)
                {
                    ["EquityMethodIncomeInRevenue"] = ["(표준계정 없음) 지분법이익"]
                };
            }

            return new DartFilings.FilingPeriod(
                end, reprt, DartFinancialStatements.ReprtName(reprt), $"{y}-12",
                reports ?? [new DartFilings.Report($"{filed:yyyyMMdd}{i:D6}", "보고서", filed, false)],
                DartFilings.Status.Ok,
                FsDiv: fs,
                BsnsYear: y,
                ValuesRceptNo: $"{filed:yyyyMMdd}{i:D6}",
                ValuesFiled: filed,
                ValuesFromCorrection: false,
                IncomeStatement: "IS",
                BalanceSheetSplit: true,
                Balance: balance,
                Income: quarter,
                Cumulative: new SortedDictionary<string, decimal>(StringComparer.Ordinal),
                Quarter: quarter,
                QuarterKnownFrom: filed,
                Blank: [],
                Lines: lines);
        }

        if (i == 7)
        {
            result.Add(P(2024, 6, "11012", D(2024, 8, 14)));
        }

        result.Add(P(2024, 9, "11014", D(2024, 11, 14)));
        result.Add(P(2024, 12, "11011", D(2025, 3, 14)));
        result.Add(P(2025, 3, "11013", D(2025, 5, 15)));
        if (i == 7)
        {
            // P3: the half-year report's values are a correction's, filed on 2025-11-20 (after the 2025.09 report).
            var correction = D(2025, 11, 20);
            result.Add(P(2025, 6, "11012", correction, reports:
            [
                new DartFilings.Report("20250814000007", "반기보고서 (2025.06)", D(2025, 8, 14), false),
                new DartFilings.Report("20251120000007", "[기재정정]반기보고서 (2025.06)", correction, true)
            ]) with { ValuesFromCorrection = true });
        }
        else if (i == 9)
        {
            result.Add(P(2025, 6, "11012", D(2025, 8, 14)) with { Status = DartFilings.Status.NotKrw });
        }
        else
        {
            result.Add(P(2025, 6, "11012", D(2025, 8, 14), fs: i == 5 ? "OFS" : "CFS"));
        }

        var filed = i % 2 == 0 ? Wednesday : Friday;
        if (i == 6)
        {
            // P3: DART gives the values of the correction filed on 2025-11-20; the original was filed on Wednesday.
            var correction = D(2025, 11, 20);
            result.Add(P(2025, 9, "11014", correction, reports:
            [
                new DartFilings.Report("20251112000006", "분기보고서 (2025.09)", Wednesday, false),
                new DartFilings.Report("20251120000006", "[기재정정]분기보고서 (2025.09)", correction, true)
            ]) with { ValuesFromCorrection = true });
        }
        else if (i == 9)
        {
            result.Add(P(2025, 9, "11014", filed) with { Status = DartFilings.Status.NotKrw });
        }
        else
        {
            result.Add(P(2025, 9, "11014", filed));
        }

        // A period from after the range: it must change nothing.
        result.Add(P(2025, 12, "11011", D(2026, 3, 16)));
        return result;
    }

    private JsonElement Feed(DateOnly day) =>
        JsonDocument.Parse(File.ReadAllBytes(Path.Combine(Folder, "feeds", day.ToString("yyyy-MM-dd") + ".json"))).RootElement;

    private static JsonElement? Item(JsonElement feed, string code) =>
        feed.GetProperty("items").EnumerateArray().Cast<JsonElement?>().FirstOrDefault(e => e!.Value.GetProperty("symbol").GetString() == code);

    // ---- the tests ----

    [Fact]
    public async Task Build_WritesAFeedPerTradingDay_ThatFeedHistoryReadsAndUsesTheNextTradingDay()
    {
        PlaceFolder();
        var (code, output, error) = await Run("build", "--from", "2025-11-10", "--to", "2025-11-21");
        Assert.True(code == 0, output + error);

        var feeds = Directory.GetFiles(Path.Combine(Folder, "feeds"), "*.json").Select(Path.GetFileName).Order().ToList();
        Assert.Equal(9, feeds.Count); // ten weekdays, one closed
        Assert.DoesNotContain("2025-11-19.json", feeds);
        Assert.Contains("--feed-history 로 읽은 피드 9개", output);
        Assert.True(File.Exists(Path.Combine(Folder, "reports", "mf-history-2025-11-17.md")));
        Assert.True(File.Exists(Path.Combine(Folder, HistoryBuild.ReportPath)));

        var feed = Feed(D(2025, 11, 17));
        Assert.Equal("1.0", feed.GetProperty("schemaVersion").GetString());
        Assert.Equal("stonk-pit", feed.GetProperty("producer").GetString());
        Assert.Equal("selffund-4196-classic-magic-formula", feed.GetProperty("methodology").GetString());
        Assert.Equal("2025-11-17", feed.GetProperty("asOfDate").GetString());
        Assert.Equal("2025-11-17T23:59:00+09:00", feed.GetProperty("generatedAt").GetString());
        Assert.Equal("stonk-mf-history-20251117-build3-dart-accounts-1", feed.GetProperty("sourceDocId").GetString());

        // --feed-history: the same loader as the worker; on Tuesday the Monday feed, not Tuesday's own.
        var watchlist = await DatedFeedWatchlist.LoadAsync(Path.Combine(Folder, "feeds"), 30, null, MarketTimeZone.Seoul, new TimeOnly(9, 0), Ct);
        Assert.Equal(9, watchlist.FeedCount);
        Assert.Equal("feed 2025-11-17 (stonk-pit)", watchlist.GetWatchlist(D(2025, 11, 18), []).Origin);
        Assert.Equal("feed 2025-11-18 (stonk-pit)", watchlist.GetWatchlist(D(2025, 11, 20), []).Origin); // the closed day wrote none
        Assert.Equal("no-feed", watchlist.GetWatchlist(D(2025, 11, 10), []).Origin);
        Assert.Equal(30, watchlist.GetWatchlist(D(2025, 11, 18), []).Symbols.Count);
    }

    [Fact]
    public async Task AReportFiledOnWednesday_FirstCountsInThursdaysFeed()
    {
        PlaceFolder();
        var (code, output, error) = await Run("build", "--from", "2025-11-10", "--to", "2025-11-21");
        Assert.True(code == 0, output + error);

        const int even = 12; // filed on Wednesday
        const int odd = 13;  // filed on Friday
        decimal Ebit(DateOnly day, int i) => Item(Feed(day), Code(i))!.Value.GetProperty("adjustedEbitKrw").GetDecimal();

        Assert.Equal(Ttm(even, Before), Ebit(Wednesday, even));
        Assert.Equal(Ttm(even, After), Ebit(Wednesday.AddDays(1), even));
        Assert.Equal(Ttm(odd, Before), Ebit(Friday, odd));
        Assert.Equal(Ttm(odd, After), Ebit(D(2025, 11, 17), odd)); // the Monday feed (Friday ≤ Sunday)
    }

    [Fact]
    public async Task P3_ValuesFromALaterCorrection_CountOnlyFromTheCorrection()
    {
        PlaceFolder();
        var (code, output, error) = await Run("build", "--from", "2025-11-10", "--to", "2025-11-21");
        Assert.True(code == 0, output + error);

        decimal Ebit(DateOnly day) => Item(Feed(day), Code(6))!.Value.GetProperty("adjustedEbitKrw").GetDecimal();
        Assert.Equal(Ttm(6, Before), Ebit(D(2025, 11, 13))); // the original is out, its values are not
        Assert.Equal(Ttm(6, Before), Ebit(D(2025, 11, 20))); // the correction's own day
        Assert.Equal(Ttm(6, After), Ebit(D(2025, 11, 21)));
    }

    [Fact]
    public async Task P3_AnOlderPeriodWaitingForItsCorrection_LeavesTheCompanyAQuarterBehind_NotOut()
    {
        PlaceFolder();
        var (code, output, error) = await Run("build", "--from", "2025-11-10", "--to", "2025-11-21");
        Assert.True(code == 0, output + error);

        // Until the half-year correction counts, 2025.03 is the latest (its four quarters all known), even after the
        // 2025.09 report is out: before this fix the four quarters ending 2025.09 had a gap and it dropped out.
        decimal Ebit(DateOnly day) => Item(Feed(day), Code(7))!.Value.GetProperty("adjustedEbitKrw").GetDecimal();
        var behind = Ttm(7, (2024, 6), (2024, 9), (2024, 12), (2025, 3));
        Assert.Equal(behind, Ebit(D(2025, 11, 10)));
        Assert.Equal(behind, Ebit(D(2025, 11, 17))); // 2025.09 was filed on Friday 11-14
        Assert.Equal(behind, Ebit(D(2025, 11, 20)));
        Assert.Equal(Ttm(7, After), Ebit(D(2025, 11, 21)));

        var report = File.ReadAllText(Path.Combine(Folder, "reports", "mf-history-2025-11-17.md"));
        Assert.Contains($"| {Code(7)} | 가상회사7 | 2025.03 | 6 |", report);
        Assert.DoesNotContain($"| {Code(7)} | 가상회사7 | 2025.03 | 6 |", File.ReadAllText(Path.Combine(Folder, "reports", "mf-history-2025-11-21.md")));
    }

    [Fact]
    public async Task ACompanyWhoseNewestStatementsAreNotInWon_IsLeftOut_NotRankedOnItsOldWonPeriods()
    {
        PlaceFolder();
        var (code, output, error) = await Run("build", "--from", "2025-11-17", "--to", "2025-11-17");
        Assert.True(code == 0, output + error);

        Assert.Null(Item(Feed(D(2025, 11, 17)), Code(9)));
        var report = File.ReadAllText(Path.Combine(Folder, "reports", "mf-history-2025-11-17.md"));
        Assert.Contains($"| {Code(9)} | 가상회사9 | 재무 없음 | 2025.09 3분기 재무제표가 원화가 아님 (원화로 바꿀 환율이 없음) | 2025.09 |", report);
    }

    [Fact]
    public async Task TheDayReport_GivesEveryLeftOutCompanyItsReason_AndTheFiguresBehindEbitCapitalAndEv()
    {
        PlaceFolder();
        var (code, output, error) = await Run("build", "--from", "2025-11-17", "--to", "2025-11-17");
        Assert.True(code == 0, output + error);

        Assert.Null(Item(Feed(D(2025, 11, 17)), Code(8)));
        var report = File.ReadAllText(Path.Combine(Folder, "reports", "mf-history-2025-11-17.md"));

        // Every company left out has a row with its reason, the industry and name rules too.
        Assert.Contains($"| {Code(1)} | 가상회사1 | 금융 (네이버 업종, 네이버에 없으면 DART 업종코드; 이름의 금융지주) | 업종코드 64121 (네이버에 없음) |", report);
        Assert.Contains($"| {Code(4)} | 가상스팩1호 | 스팩·리츠·인프라·신탁 (그날의 종목명) |", report);
        var ttm = Ttm(8, After);
        var eok = (decimal x) => (x / 100_000_000m).ToString("#,0", System.Globalization.CultureInfo.InvariantCulture);
        Assert.Contains($"| {Code(8)} | 가상회사8 | 조정 EBIT <= 0 | 영업이익 4분기 {eok(ttm)}억 + 지주사 조정 {eok(-400 * Billion)}억 = {eok(ttm - 400 * Billion)}억 |", report);

        // The holding adjustment, with the DART lines it took; the figures of a ranked company.
        Assert.Contains($"| {Code(8)} | 가상회사8 | 26110 | {eok(ttm)} | {eok(-400 * Billion)} | {eok(ttm - 400 * Billion)} | 조정 EBIT <= 0 | (표준계정 없음) 지분법이익 |", report);
        Assert.Contains("## 회사마다의 숫자 (억 원)", report);
        Assert.Contains($"| {Code(2)} | 가상홀딩스 | 2025.09 |", report);
        Assert.Contains("지주사 조정이 들어간 회사: 1", report); // ranked ones, as the server's scorecard counts them
    }

    [Fact]
    public async Task Exclusions_FinanceByIndustryCode_HoldingKept_NamesAndMixedStatementsOut_PreferredCapInEv()
    {
        PlaceFolder();
        var (code, output, error) = await Run("build", "--from", "2025-11-17", "--to", "2025-11-17");
        Assert.True(code == 0, output + error);

        var feed = Feed(D(2025, 11, 17));
        Assert.Null(Item(feed, Code(1))); // 64121: a bank
        Assert.Null(Item(feed, Code(3))); // 금융지주 in the name
        Assert.Null(Item(feed, Code(4))); // 스팩
        Assert.Null(Item(feed, Code(5))); // consolidated and separate mixed in the four quarters
        Assert.Null(Item(feed, Code(0)[..5] + "5")); // the preferred share is not ranked
        Assert.Null(Item(feed, "999990"));

        var holding = Item(feed, Code(2))!.Value; // 64992: kept, with the holding adjustment
        Assert.Equal("KSIC 64992", holding.GetProperty("sector").GetString());
        Assert.Equal(Ttm(2, After) - 4 * Billion, holding.GetProperty("adjustedEbitKrw").GetDecimal());

        var first = Item(feed, Code(0))!.Value; // no cash, no debt: EV = common cap + preferred cap
        Assert.Equal(Cap(0, D(2025, 11, 17)), first.GetProperty("marketCapKrw").GetInt64());
        Assert.Equal(Cap(0, D(2025, 11, 17)) + PreferredCap, first.GetProperty("enterpriseValueKrw").GetInt64());
        Assert.Equal(6_170m, first.GetProperty("currentPriceKrw").GetDecimal()); // the day's close

        var report = File.ReadAllText(Path.Combine(Folder, "reports", "mf-history-2025-11-17.md"));
        Assert.Contains("연결·별도가 섞임", report);
        Assert.Contains("지주사 조정이 들어간 회사: 1", report);
    }

    [Fact]
    public async Task Exclusions_FinanceByNaversIndustryLikeTheServer_DartCodeOnlyForCompaniesNaverDoesNotList()
    {
        PlaceFolder();
        // Naver's list as fetch --dart-companies keeps it: the bank (DART 64121) is IT서비스 to Naver, the holding
        // (DART 64992) is 기타금융; the others are not in it and keep the DART code rule.
        var naver = Path.Combine(Folder, "raw", "naver");
        Directory.CreateDirectory(naver);
        File.WriteAllText(Path.Combine(naver, "industries-20251001.json"), $$"""{"{{Code(1)}}": "IT서비스", "{{Code(2)}}": "기타금융"}""");
        File.WriteAllText(Path.Combine(naver, "industries-20251201.json"), $$"""{"{{Code(1)}}": "IT서비스", "{{Code(2)}}": "기타금융", "{{Code(0)}}": "반도체와반도체장비"}""");

        var (code, output, error) = await Run("build", "--from", "2025-11-17", "--to", "2025-11-17");
        Assert.True(code == 0, output + error);

        var feed = Feed(D(2025, 11, 17));
        Assert.NotNull(Item(feed, Code(1))); // Naver: not financial, as the server keeps it
        Assert.Null(Item(feed, Code(2)));    // Naver: 기타금융, as the server leaves it out
        Assert.Null(Item(feed, Code(3)));    // not in Naver's list: 금융지주 in the name still
        Assert.NotNull(Item(feed, Code(0)));

        var report = File.ReadAllText(Path.Combine(Folder, "reports", "mf-history-2025-11-17.md"));
        Assert.Contains("- 금융 업종: 네이버 업종 `raw/naver/industries-20251201.json` (서버와 같은 규칙)", report);
        Assert.Contains($"| {Code(2)} | 가상홀딩스 | 금융 (네이버 업종, 네이버에 없으면 DART 업종코드; 이름의 금융지주) | 네이버 업종 기타금융 |", report);
    }

    [Theory]
    [InlineData("IT서비스", "64121", "가상회사", null)]
    [InlineData("기타금융", "26110", "가상회사", "네이버 업종 기타금융")]
    [InlineData("반도체와반도체장비", "64992", "가상스퀘어", null)]
    [InlineData("반도체와반도체장비", "64992", "가상금융지주", "이름의 금융지주")]
    [InlineData(null, "661", "가상결제", "업종코드 661 (네이버에 없음)")]
    [InlineData(null, "64992", "가상홀딩스", null)]
    [InlineData(null, null, "가상금융지주", "이름의 금융지주")]
    public void FinancialDetail_NaverFirstLikeTheServer_ThenTheDartCode(string? naver, string? dart, string name, string? expected) =>
        Assert.Equal(expected, HistoryBuild.FinancialDetail(naver, dart, name));

    [Fact]
    public async Task ABadDay_WritesNoFeed_AndRemovesAnOldOne()
    {
        PlaceFolder(companies: 80); // fewer than 100 to screen
        var stale = Path.Combine(Folder, "feeds", "2025-11-17.json");
        Directory.CreateDirectory(Path.GetDirectoryName(stale)!);
        File.WriteAllText(stale, "{}");

        var (code, output, _) = await Run("build", "--from", "2025-11-17", "--to", "2025-11-17");
        Assert.Equal(BacktestCommandLine.ExitFailed, code);
        Assert.Contains("나쁜 날", output);
        Assert.False(File.Exists(stale));
        Assert.Contains("계산 대상 77개", File.ReadAllText(Path.Combine(Folder, "reports", "mf-history-2025-11-17.md")));
    }

    [Fact]
    public async Task TheLookAheadProbe_FindsEveryDaysFeedTheSameToTheByte_WithTheFutureCutOrScrambled()
    {
        PlaceFolder();
        var (code, output, error) = await Run("build", "--from", "2025-11-10", "--to", "2025-11-21");
        Assert.True(code == 0, output + error);

        for (var day = From; day <= To; day = day.AddDays(1))
        {
            if (day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday || day == Closed)
            {
                continue;
            }

            var scratch = Path.Combine(_root, "probe-" + day.ToString("yyyyMMdd"));
            var result = FeedLookAheadProbe.Run(Store(), new MfHistoryStore(scratch, new SecretRedactor([])), day, PointInTime.DefaultFilingLagDays);
            Assert.True(result.Same, $"{day:yyyy-MM-dd}: {result.Difference}");
            Assert.Equal(HistoryBuild.DayStatus.Written, result.Full.Status);

            // The probe's copy really was cut: the scrambled days after D are there, the filings after D − 1 are not usable.
            Assert.True(File.Exists(Path.Combine(scratch, DataGoApi.StockPrice.RawPath(day.AddDays(1)))));
            Assert.Equal(result.Full.Feed, File.ReadAllBytes(Path.Combine(Folder, "feeds", day.ToString("yyyy-MM-dd") + ".json")));
        }
    }

    [Fact]
    public void TheLookAheadProbe_CatchesABuildThatLooksADayAhead()
    {
        PlaceFolder();

        // Built with lag 0 (a report counts on its own filing day), cut by the real rule: Wednesday's reports differ.
        var result = FeedLookAheadProbe.Run(Store(), new MfHistoryStore(Path.Combine(_root, "probe"), new SecretRedactor([])), Wednesday, filingLagDays: 0, cutLagDays: 1);
        Assert.False(result.Same);
        Assert.Contains("다름", result.Difference);
    }

    [Fact]
    public async Task TheProbeCommand_SaysSame_AndWritesNoFeed()
    {
        PlaceFolder();
        var (code, output, error) = await Run("build", "--probe", "2025-11-13");
        Assert.True(code == 0, output + error);
        Assert.Contains("같음", output);
        Assert.False(Directory.Exists(Path.Combine(Folder, "feeds")));
    }

    [Theory]
    [InlineData("build", "--probe", "2025-11-13", "--from", "2025-11-10")]
    [InlineData("build", "--filing-lag-days", "x")]
    [InlineData("build", "--from", "2025-11-21", "--to", "2025-11-10")]
    public async Task BadOptions_AreUsageErrors(params string[] args)
    {
        PlaceFolder(companies: 1);
        var (code, _, error) = await Run(args);
        Assert.Equal(BacktestCommandLine.ExitUsage, code);
        Assert.Contains("사용법 오류", error);
    }
}
