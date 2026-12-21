using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using Stonk.Backtest.Cli;
using Stonk.Backtest.Cli.MfHistory;
using Stonk.Tests.TestDoubles;

namespace Stonk.Tests.MarketData;

/// <summary>
/// <c>stonk-research mf-history fetch --dart-fs</c>, step 4 (docs/magic-formula-history.md, 9), against a fake OpenDART:
/// the periods taken from step 3's files (symbol map, company overviews, report lists), consolidated then separate,
/// a fiscal year not ending in December, <c>013</c> kept in <c>state/none.json</c>, today's share and resuming, the
/// provider's refusals, and the (company, period) pairs not got in the report. Step 3's files are put in place first.
/// All values are made up.
/// </summary>
public sealed class MfHistoryDartFsTests : IDisposable
{
    // Made up, shaped like a DART key (40 characters). Not anyone's key.
    private const string FakeDartKey = "fakedartkey0000000000000000000000test004";

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"stonk-mf-dartfs-{Guid.NewGuid():N}");
    private readonly FakeTimeProvider _time = FakeTimeProvider.FromKst(2025, 1, 20, 14, 0);
    private readonly List<TimeSpan> _delays = [];
    private readonly FakeDart _dart = new();
    private readonly StubHttpMessageHandler _handler;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public MfHistoryDartFsTests()
    {
        Directory.CreateDirectory(KeyDirectory);
        var path = Path.Combine(KeyDirectory, ApiKeys.DartFileName);
        File.WriteAllText(path, FakeDartKey);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        WriteConfig();
        _handler = new StubHttpMessageHandler((request, _) => Task.FromResult(
            request.RequestUri!.Host == "opendart.fss.or.kr"
                ? _dart.Answer(request)
                : throw new InvalidOperationException("only DART is called")));
    }

    public void Dispose()
    {
        _handler.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    private string KeyDirectory => Path.Combine(_root, "config");

    private string Folder => Path.Combine(_root, "mf-history");

    private void WriteConfig(string extra = "") =>
        File.WriteAllText(
            Path.Combine(KeyDirectory, "config.json"),
            $$"""{"mfHistory": {{JsonSerializer.Serialize(Folder)}}{{extra}}}""");

    private ResearchEnvironment Environment() => new()
    {
        DefaultConfigPath = Path.Combine(KeyDirectory, "config.json"),
        Time = _time,
        CurrentVersion = "1.0.0",
        UpdateCheckDisabledByEnvironment = true,
        GetEnvironmentVariable = _ => null,
        MfHistoryHttpHandler = _handler,
        Delay = (wait, _) =>
        {
            _delays.Add(wait);
            _time.Advance(wait);
            return Task.CompletedTask;
        }
    };

    private async Task<(int ExitCode, string Output, string Error)> Run(params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var code = await ResearchCommandLine.RunAsync(["mf-history", .. args], output, error, Environment(), Ct);
        return (code, output.ToString(), error.ToString());
    }

    private List<string> Asked() =>
        _handler.Requests.Select(r => string.Join(' ',
            Query(r.RequestUri, "corp_code"), Query(r.RequestUri, "bsns_year"), Query(r.RequestUri, "reprt_code"), Query(r.RequestUri, "fs_div"))).ToList();

    private static string? Query(Uri uri, string name) =>
        uri.Query.TrimStart('?').Split('&').Select(p => p.Split('=', 2)).Where(p => p[0] == name)
            .Select(p => Uri.UnescapeDataString(p[1])).SingleOrDefault();

    private string Report() => File.ReadAllText(Path.Combine(Folder, "reports", "dart-fs.md"));

    // ---- step 3's files ----

    // corp_code, share code, name, fiscal year-end month, reports (name, filed)
    private static readonly (string Corp, string Code, string Name, string AccMt, (string Name, string Filed)[] Reports)[] Companies =
    [
        ("00000010", "000010", "가상전자", "12",
        [
            ("사업보고서 (2014.12)", "20150331"), // fiscal year 2014: not fetched (fetch --dart-old's)
            ("사업보고서 (2021.12)", "20220315"),
            ("분기보고서 (2022.03)", "20220516"),
            ("반기보고서 (2022.06)", "20220816"),
            ("분기보고서 (2022.09)", "20221114"),
            ("[기재정정]분기보고서 (2022.09)", "20221201")
        ]),
        ("00000020", "000020", "나상산업", "12", [("사업보고서 (2021.12)", "20220318"), ("분기보고서 (2022.03)", "20220516")]),
        ("00000030", "000030", "다상바이오", "03",
        [
            ("사업보고서 (2022.03)", "20220620"),
            ("분기보고서 (2022.06)", "20220816"),
            ("반기보고서 (2022.09)", "20221114"),
            ("분기보고서 (2022.12)", "20230214")
        ]),
        ("00000040", "000040", "라상물산", "12", [("사업보고서 (2021.12)", "20220330"), ("분기보고서", "20220516")])
    ];

    private static string RceptNo(string corp, string filed, int index) => filed + corp[^2..] + index.ToString("0000", CultureInfo.InvariantCulture);

    private void PlaceCompanySide(string? filedOverride40 = null)
    {
        var entries = Companies.Select(c => (object)new
        {
            code = c.Code,
            crno = "11011100" + c.Code[1..],
            firstDay = "2025-01-06",
            lastDay = "2025-01-10",
            name = c.Name,
            corpCode = c.Corp,
            linkedBy = "stock_code"
        }).Append(new { code = "000050", crno = "1101110000050", firstDay = "2025-01-06", lastDay = "2025-01-10", name = "마상", corpCode = "00000050", linkedBy = "stock_code" })
            .Append(new { code = "000070", crno = "1101110000070", firstDay = "2025-01-06", lastDay = "2025-01-07", name = "사상", problem = "없음" });
        WriteFile(Path.Combine(Folder, "state", "symbol-map.json"), JsonSerializer.Serialize(new { version = 1, entries }));

        foreach (var c in Companies)
        {
            WriteGzip(Path.Combine(Folder, "raw", "dart", "company", c.Corp + ".json.gz"),
                JsonSerializer.Serialize(new { status = "000", corp_code = c.Corp, acc_mt = c.AccMt }));
            var reports = c.Reports.Select((r, i) => (r.Name, Filed: c.Corp == "00000040" && filedOverride40 is not null ? filedOverride40 : r.Filed, i)).ToList();
            // The two windows of step 3's list: filed 2015–2020, and from 2021 (013 when a window has none).
            foreach (var (folder, early) in new[] { ("list-2015", true), ("list", false) })
            {
                var rows = reports.Where(r => string.CompareOrdinal(r.Filed, "20210101") < 0 == early).ToList();
                WriteGzip(Path.Combine(Folder, "raw", "dart", folder, c.Corp + ".json.gz"), rows.Count == 0
                    ? """{"status":"013","message":"조회된 데이타가 없습니다."}"""
                    : JsonSerializer.Serialize(new
                    {
                        status = "000",
                        total_page = 1,
                        list = rows.Select(r => new { corp_code = c.Corp, report_nm = r.Name, rcept_no = RceptNo(c.Corp, r.Filed, r.i), rcept_dt = r.Filed })
                    }));
            }
        }

        // 00000050 is tied, but its report list is not there (step 3 stopped before it).
        WriteGzip(Path.Combine(Folder, "raw", "dart", "company", "00000050.json.gz"), """{"status":"000","acc_mt":"12"}""");
    }

    [Fact]
    public async Task FetchesEveryPeriod_ConsolidatedThenSeparate_AndReportsWhatWasNotGot()
    {
        PlaceCompanySide();

        var (code, output, error) = await Run("fetch", "--dart-fs");

        Assert.True(code == 0, output + error);
        Assert.Equal(
            [
                // 가상전자: consolidated, one call a period; fiscal year 2014 not asked (fetch --dart-old's)
                "00000010 2021 11011 CFS", "00000010 2022 11013 CFS", "00000010 2022 11012 CFS", "00000010 2022 11014 CFS",
                // 나상산업: no consolidated statements (013), so separate
                "00000020 2021 11011 CFS", "00000020 2021 11011 OFS", "00000020 2022 11013 CFS", "00000020 2022 11013 OFS",
                // 다상바이오 (March year-end): the year the fiscal year ends in first, then the year before (where this DART has it)
                "00000030 2022 11011 CFS", "00000030 2021 11011 CFS", "00000030 2023 11013 CFS", "00000030 2022 11013 CFS",
                "00000030 2023 11012 CFS", "00000030 2022 11012 CFS", "00000030 2023 11014 CFS", "00000030 2022 11014 CFS",
                // 라상물산: nothing either way; its report with no (YYYY.MM) is not asked
                "00000040 2021 11011 CFS", "00000040 2021 11011 OFS"
            ],
            Asked());
        foreach (var request in _handler.Requests)
        {
            Assert.Equal("https", request.RequestUri.Scheme);
            Assert.Equal("/api/fnlttSinglAcntAll.json", request.RequestUri.AbsolutePath);
            Assert.Equal(FakeDartKey, Query(request.RequestUri, "crtfc_key"));
        }

        Assert.Equal(17, _delays.Count);
        Assert.All(_delays, d => Assert.Equal(DartClient.Spacing, d));

        Assert.Contains("(회사, 기간) 11개 가운데 받음 10 (연결 8, 별도 2), 받지 못함 1 (자료 없음 1, 다른 기간의 답 0, 실패 0, 아직 0)", output, StringComparison.Ordinal);
        Assert.Contains("정정이 있는 기간 1개 가운데 받은 값이 정정본의 것 1개. 이름에 (YYYY.MM)이 없어 기간을 정하지 못한 보고서 1건, 공시검색이 없는 회사 1개", output, StringComparison.Ordinal);
        Assert.Contains("남은 것: 없음", output, StringComparison.Ordinal);
        Assert.Contains("DART: U의 재무제표를 다 받았습니다", output, StringComparison.Ordinal);

        var report = Report();
        Assert.Contains("출처: 금융감독원 전자공시시스템 OpenDART", report, StringComparison.Ordinal);
        Assert.Contains("| **받지 못함** | **1** |", report, StringComparison.Ordinal);
        Assert.Contains("| 000040 | 라상물산 | 00000040 | 2021.12 사업 | 자료 없음 |", report, StringComparison.Ordinal);
        Assert.Contains("| 000040 | 라상물산 | 분기보고서 | 2022-05-16 |", report, StringComparison.Ordinal);
        Assert.Contains("| 공시검색이 다 없는 회사 (`fetch --dart-companies`를 다시) | 1 |", report, StringComparison.Ordinal);
        Assert.Contains("| — 받은 값이 정정본의 것 (재무 숫자가 정정으로 바뀌었을 수 있음, 2의 P3) | 1 |", report, StringComparison.Ordinal);
        Assert.Contains("- 원본 `raw/dart/fs/`: 파일 10개", report, StringComparison.Ordinal);

        Assert.True(File.Exists(Path.Combine(Folder, "raw", "dart", "fs", "00000010", "2022-11014-CFS.json.gz")));
        Assert.True(File.Exists(Path.Combine(Folder, "raw", "dart", "fs", "00000020", "2021-11011-OFS.json.gz")));
        Assert.True(File.Exists(Path.Combine(Folder, "raw", "dart", "fs", "00000030", "2021-11011-CFS.json.gz")));
        Assert.False(File.Exists(Path.Combine(Folder, "raw", "dart", "fs", "00000020", "2021-11011-CFS.json.gz"))); // 013: in none.json
        using (var none = JsonDocument.Parse(await File.ReadAllBytesAsync(Path.Combine(Folder, "state", "none.json"), Ct)))
        {
            var entries = none.RootElement.GetProperty("entries");
            Assert.Equal("2025-01-20", entries.GetProperty("fs/00000020/2021-11011-CFS").GetString());
            Assert.Equal("2025-01-20", entries.GetProperty("fs/00000040/2021-11011-OFS").GetString());
            Assert.Equal(8, entries.EnumerateObject().Count());
        }

        // Again, and a week later: everything is there or stands answered "no data"; nothing is asked.
        var calls = _handler.CallCount;
        (code, var again, _) = await Run("fetch", "--dart-fs");
        Assert.Equal(0, code);
        _time.Advance(TimeSpan.FromDays(8));
        (code, again, _) = await Run("fetch", "--dart-fs");
        Assert.Equal(0, code);
        Assert.Equal(calls, _handler.CallCount);
        Assert.Contains("(회사, 기간) 11개 가운데 받음 10 (연결 8, 별도 2), 받지 못함 1", again, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TodaysShare_StopsTheRun_AndTheNextDayResumes_AskingNothingTwice()
    {
        PlaceCompanySide();
        WriteConfig(""", "mfHistoryDartDailyCalls": 7""");

        var (code, output, _) = await Run("fetch", "--dart-fs");
        Assert.Equal(0, code);
        Assert.Equal(7, Asked().Count);
        Assert.Contains("DART: 오늘 몫 7건을 다 썼습니다", output, StringComparison.Ordinal);
        Assert.Contains("아직 ", output, StringComparison.Ordinal);
        Assert.Contains("남은 (회사, 기간) 6개: 약 8건, 하루 몫 7건이면 약 2일", output, StringComparison.Ordinal);
        Assert.Contains("아래 수는 받은 데까지만 센 것입니다", Report(), StringComparison.Ordinal);

        _time.Advance(TimeSpan.FromDays(1));
        (code, output, _) = await Run("fetch", "--dart-fs");
        Assert.Equal(0, code);
        Assert.Equal(14, Asked().Count);

        _time.Advance(TimeSpan.FromDays(1));
        (code, output, _) = await Run("fetch", "--dart-fs");
        Assert.Equal(0, code);
        Assert.Equal(18, Asked().Count);
        Assert.Equal(Asked().Count, Asked().Distinct().Count());
        Assert.Contains("받음 10 (연결 8, 별도 2), 받지 못함 1", output, StringComparison.Ordinal);
        Assert.Contains("DART: U의 재무제표를 다 받았습니다", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NoData_RightAfterTheReport_IsAskedAgainAWeekLater_ThenStands()
    {
        // 라상물산's reports were filed the day before: DART may not have them yet.
        PlaceCompanySide(filedOverride40: "20250119");
        Assert.Equal(0, (await Run("fetch", "--dart-fs")).ExitCode);
        int AskedOf40() => Asked().Count(a => a.StartsWith("00000040", StringComparison.Ordinal));
        Assert.Equal(2, AskedOf40());

        _time.Advance(TimeSpan.FromDays(3));
        Assert.Equal(0, (await Run("fetch", "--dart-fs")).ExitCode);
        Assert.Equal(2, AskedOf40()); // within the week: not asked

        _time.Advance(TimeSpan.FromDays(5));
        Assert.Equal(0, (await Run("fetch", "--dart-fs")).ExitCode);
        Assert.Equal(4, AskedOf40()); // a week on: asked again, and now it was asked well after the report

        _time.Advance(TimeSpan.FromDays(30));
        Assert.Equal(0, (await Run("fetch", "--dart-fs")).ExitCode);
        Assert.Equal(4, AskedOf40());
    }

    [Fact]
    public async Task AnAnswerForAnotherReport_IsNotTakenForThePeriod()
    {
        PlaceCompanySide();
        _dart.WrongReceiptFor = "00000010";

        var (code, output, _) = await Run("fetch", "--dart-fs");

        Assert.Equal(0, code);
        Assert.Contains("받음 6 (연결 4, 별도 2), 받지 못함 5 (자료 없음 1, 다른 기간의 답 4", output, StringComparison.Ordinal);
        Assert.DoesNotContain("00000010 2021 11011 OFS", Asked()); // it has consolidated statements: separate is not asked
        Assert.Contains("| 000010 | 가상전자 | 00000010 | 2022.09 3분기 | 다른 기간의 답 |", Report(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("010")]
    [InlineData("011")]
    [InlineData("901")]
    public async Task ARefusedKey_StopsAtOnce(string status)
    {
        PlaceCompanySide();
        _dart.Refuse = status;

        var (code, output, error) = await Run("fetch", "--dart-fs");

        Assert.Equal(1, code);
        Assert.Single(Asked());
        Assert.Contains("DART가 키를 받지 않았습니다", output, StringComparison.Ordinal);
        Assert.DoesNotContain(FakeDartKey, output + error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheDailyLimit020_EndsTheDay_AndIsNotKnockedAgain()
    {
        PlaceCompanySide();
        _dart.Refuse = "020";

        var (code, output, _) = await Run("fetch", "--dart-fs");
        Assert.Equal(0, code);
        Assert.Contains("DART가 오늘의 호출 한도로 거절했습니다", output, StringComparison.Ordinal);

        _dart.Refuse = null;
        (code, _, _) = await Run("fetch", "--dart-fs");
        Assert.Equal(0, code);
        Assert.Single(Asked());

        _time.Advance(TimeSpan.FromDays(1));
        (code, _, _) = await Run("fetch", "--dart-fs");
        Assert.Equal(0, code);
        Assert.Equal(19, Asked().Count);
    }

    [Fact]
    public async Task Maintenance800_IsTriedAgain()
    {
        PlaceCompanySide();
        _dart.FailNext = 2;

        var (code, output, error) = await Run("fetch", "--dart-fs");

        Assert.True(code == 0, output + error);
        Assert.Equal(20, Asked().Count);
        Assert.Equal([TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4)], _delays.Where(d => d > DartClient.Spacing));
    }

    [Fact]
    public async Task WithoutTheCompanySide_ItSaysToFetchItFirst_AndCallsNothing()
    {
        var (code, _, error) = await Run("fetch", "--dart-fs");

        Assert.Equal(2, code);
        Assert.Contains("먼저 'stonk-research mf-history fetch --dart-companies'", error, StringComparison.Ordinal);
        Assert.Equal(0, _handler.CallCount);
    }

    [Fact]
    public async Task TheFlags_AreOneAtATime()
    {
        Assert.Equal(2, (await Run("fetch", "--dart-fs", "--dart-companies")).ExitCode);
        Assert.Equal(2, (await Run("fetch", "--dart-fs", "--datago")).ExitCode);
        Assert.Equal(2, (await Run("fetch", "--dart-fs", "--to", "2025-01-06")).ExitCode);
        Assert.Equal(2, (await Run("fetch", "--dart-fs", "--no-naver")).ExitCode);
        Assert.Equal(0, _handler.CallCount);
    }

    [Fact]
    public async Task TheKey_NeverAppears_InAnyOutputOrFile_EvenWhenDartEchoesIt()
    {
        PlaceCompanySide();
        _dart.EchoKeyInMessage = true;
        _dart.Refuse = "100";

        var runs = new List<(int, string, string)> { await Run("fetch", "--dart-fs") };
        _dart.Refuse = null;
        _dart.EchoKeyInMessage = false;
        runs.Add(await Run("fetch", "--dart-fs"));

        Assert.Equal(1, runs[0].Item1);
        Assert.Contains("모르는 답", runs[0].Item2, StringComparison.Ordinal);
        foreach (var (_, output, error) in runs)
        {
            Assert.DoesNotContain(FakeDartKey, output + error, StringComparison.Ordinal);
        }

        foreach (var file in Directory.EnumerateFiles(Folder, "*", SearchOption.AllDirectories))
        {
            var text = file.EndsWith(".gz", StringComparison.Ordinal) ? Gunzip(file) : await File.ReadAllTextAsync(file, Ct);
            Assert.DoesNotContain(FakeDartKey, text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task AListKeptFrom2021Only_IsNotAllThere_AndTheCompanyWaitsForStep3()
    {
        // A folder from before the 2015–2020 window: step 3's lists from 2021 are there, the earlier window is not.
        PlaceCompanySide();
        File.Delete(Path.Combine(Folder, "raw", "dart", "list-2015", "00000020.json.gz"));

        var (code, output, error) = await Run("fetch", "--dart-fs");

        Assert.True(code == 0, output + error);
        Assert.DoesNotContain(Asked(), a => a.StartsWith("00000020 ", StringComparison.Ordinal));
        Assert.Contains("공시검색이 없는 회사 2개", output, StringComparison.Ordinal);
        Assert.Contains("| 공시검색이 다 없는 회사 (`fetch --dart-companies`를 다시) | 2 |", Report(), StringComparison.Ordinal);
    }

    [Fact]
    public void Periods_TheirReportCodes_AndFiscalYears()
    {
        var march = DartFinancialStatements.PeriodsOf("1", 3,
        [
            new DartCompanies.Filing("a", "사업보고서 (2021.03)", new DateOnly(2021, 6, 20)),
            new DartCompanies.Filing("b", "분기보고서 (2021.06)", new DateOnly(2021, 8, 14)),
            new DartCompanies.Filing("c", "반기보고서 (2021.09)", new DateOnly(2021, 11, 14)),
            new DartCompanies.Filing("d", "분기보고서 (2021.12)", new DateOnly(2022, 2, 14)),
            new DartCompanies.Filing("e", "[기재정정]분기보고서 (2021.12)", new DateOnly(2022, 3, 2)),
            new DartCompanies.Filing("f", "사업보고서 (2014.03)", new DateOnly(2014, 6, 20)), // fiscal 2014: fetch --dart-old's
            new DartCompanies.Filing("g", "주요사항보고서", new DateOnly(2021, 5, 1))
        ], new DateOnly(2025, 1, 20));

        Assert.Equal(
            ["2021.03 11011 FY2021", "2021.06 11013 FY2022", "2021.09 11012 FY2022", "2021.12 11014 FY2022"],
            march.Select(p => string.Create(CultureInfo.InvariantCulture, $"{p.EndYear}.{p.EndMonth:00} {p.ReprtCode} FY{p.FiscalYearEnd}")));
        Assert.All(march, p => Assert.Equal(2, p.Years.Count));
        var q3 = march[^1];
        Assert.Equal(["d", "e"], q3.ReceiptNumbers.Order(StringComparer.Ordinal));
        Assert.Equal(["e"], q3.Corrections);
        Assert.Equal(new DateOnly(2022, 3, 2), q3.NewestFiled);

        var december = DartFinancialStatements.PeriodsOf("2", 12,
            [new DartCompanies.Filing("h", "분기보고서 (2022.03)", new DateOnly(2022, 5, 16)), new DartCompanies.Filing("i", "분기보고서 (2022.09)", new DateOnly(2022, 11, 14))],
            new DateOnly(2025, 1, 20));
        Assert.Equal(["11013", "11014"], december.Select(p => p.ReprtCode));
        Assert.All(december, p => Assert.Equal([2022], p.Years));

        // The first fiscal year is 2015 (the first the API has): 2014's annual report is fetch --dart-old's.
        var first = DartFinancialStatements.PeriodsOf("3", 12,
        [
            new DartCompanies.Filing("j", "사업보고서 (2014.12)", new DateOnly(2015, 3, 31)),
            new DartCompanies.Filing("k", "분기보고서 (2015.03)", new DateOnly(2015, 5, 15)),
            new DartCompanies.Filing("l", "사업보고서 (2018.12)", new DateOnly(2019, 4, 1))
        ], new DateOnly(2025, 1, 20));
        Assert.Equal(2015, DartFinancialStatements.FirstFiscalYear);
        Assert.Equal(["2015.03 11013 FY2015", "2018.12 11011 FY2018"],
            first.Select(p => string.Create(CultureInfo.InvariantCulture, $"{p.EndYear}.{p.EndMonth:00} {p.ReprtCode} FY{p.FiscalYearEnd}")));
    }

    [Fact]
    public void TheDesignsEstimate_FitsInTwoDaysOfTheDefaultShare()
    {
        // U = 700 companies × 23 periods (2021 to 2025: 20, 2026: 3), at the default 18,000 calls a day.
        var (calls, days) = DartFinancialStatements.Estimate(700 * 23, DailyBudget.DefaultDartCalls);
        Assert.Equal(20_125, calls);
        Assert.Equal(2, days);
        Assert.Equal((0, 0), DartFinancialStatements.Estimate(0, DailyBudget.DefaultDartCalls));
    }

    private static void WriteFile(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private static void WriteGzip(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var file = File.Create(path);
        using var gzip = new GZipStream(file, CompressionLevel.Fastest);
        gzip.Write(Encoding.UTF8.GetBytes(text));
    }

    private static string Gunzip(string path)
    {
        using var file = File.OpenRead(path);
        using var gzip = new GZipStream(file, CompressionMode.Decompress);
        using var reader = new StreamReader(gzip, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private static HttpResponseMessage Json(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    /// <summary>
    /// A made-up OpenDART holding full statements for: 가상전자 consolidated (its 2022.09 answer is the correction's),
    /// 나상산업 separate only, 다상바이오 consolidated under the year its fiscal year starts in, 라상물산 nothing.
    /// </summary>
    private sealed class FakeDart
    {
        public string? Refuse { get; set; }

        public bool EchoKeyInMessage { get; set; }

        public int FailNext { get; set; }

        /// <summary>This company's answers carry a receipt number of no report of it.</summary>
        public string? WrongReceiptFor { get; set; }

        private static readonly Dictionary<(string Corp, string Year, string Reprt, string Fs), string> Statements = new()
        {
            [("00000010", "2021", "11011", "CFS")] = RceptNo("00000010", "20220315", 1),
            [("00000010", "2022", "11013", "CFS")] = RceptNo("00000010", "20220516", 2),
            [("00000010", "2022", "11012", "CFS")] = RceptNo("00000010", "20220816", 3),
            [("00000010", "2022", "11014", "CFS")] = RceptNo("00000010", "20221201", 5), // the correction's
            [("00000020", "2021", "11011", "OFS")] = RceptNo("00000020", "20220318", 0),
            [("00000020", "2022", "11013", "OFS")] = RceptNo("00000020", "20220516", 1),
            [("00000030", "2021", "11011", "CFS")] = RceptNo("00000030", "20220620", 0),
            [("00000030", "2022", "11013", "CFS")] = RceptNo("00000030", "20220816", 1),
            [("00000030", "2022", "11012", "CFS")] = RceptNo("00000030", "20221114", 2),
            [("00000030", "2022", "11014", "CFS")] = RceptNo("00000030", "20230214", 3)
        };

        public HttpResponseMessage Answer(HttpRequestMessage request)
        {
            if (OpenDartShape.RefuseWithoutUserAgent(request) is { } refused)
            {
                return refused;
            }

            var uri = request.RequestUri!;
            if (Refuse is { } status)
            {
                var message = EchoKeyInMessage ? $"부적절한 값 ({uri.Query})" : "거절";
                return Json(JsonSerializer.Serialize(new { status, message }));
            }

            if (FailNext > 0)
            {
                FailNext--;
                return Json("""{"status":"800","message":"시스템 점검으로 인한 서비스가 중지 중입니다."}""");
            }

            if (uri.AbsolutePath != "/api/fnlttSinglAcntAll.json")
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            var corp = Query(uri, "corp_code")!;
            var year = Query(uri, "bsns_year")!;
            var reprt = Query(uri, "reprt_code")!;
            if (!Statements.TryGetValue((corp, year, reprt, Query(uri, "fs_div")!), out var rcept))
            {
                return Json("""{"status":"013","message":"조회된 데이타가 없습니다."}""");
            }

            if (corp == WrongReceiptFor)
            {
                rcept = "19990101000000";
            }

            return Json(JsonSerializer.Serialize(new
            {
                status = "000",
                message = "정상",
                list = new[]
                {
                    new { rcept_no = rcept, reprt_code = reprt, bsns_year = year, corp_code = corp, sj_div = "BS", account_id = "ifrs-full_CurrentAssets", account_nm = "유동자산", thstrm_amount = "1000000" },
                    new { rcept_no = rcept, reprt_code = reprt, bsns_year = year, corp_code = corp, sj_div = "IS", account_id = "dart_OperatingIncomeLoss", account_nm = "영업이익", thstrm_amount = "250000" }
                }
            }));
        }
    }
}
