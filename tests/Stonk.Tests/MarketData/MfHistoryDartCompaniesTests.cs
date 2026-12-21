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
/// <c>stonk-research mf-history fetch --dart-companies</c>, step 3 (docs/magic-formula-history.md, 9), against a fake
/// OpenDART and a fake Naver: the company list, tying share codes to DART companies (delisted ones by 법인등록번호),
/// company overviews, periodic-report lists, today's share, the provider's refusals, and the four counts the step
/// must report (corrections, fiscal years not ending in December, listings not tied, industry codes that disagree
/// with Naver). The data.go.kr days are put in place as raw files first. All values are made up.
/// </summary>
public sealed class MfHistoryDartCompaniesTests : IDisposable
{
    // Made up, shaped like a DART key (40 characters). Not anyone's key.
    private const string FakeDartKey = "fakedartkey0000000000000000000000test003";
    private const string FakeDataGoKey = "FAKE+datago/key00000000000000000TEST03==";

    private static readonly DateOnly[] Days =
        [new(2025, 1, 6), new(2025, 1, 7), new(2025, 1, 8), new(2025, 1, 9), new(2025, 1, 10)];

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"stonk-mf-dart-{Guid.NewGuid():N}");
    private readonly FakeTimeProvider _time = FakeTimeProvider.FromKst(2025, 1, 20, 14, 0);
    private readonly List<TimeSpan> _delays = [];
    private readonly FakeDart _dart = new();
    private readonly StubHttpMessageHandler _handler;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public MfHistoryDartCompaniesTests()
    {
        Directory.CreateDirectory(KeyDirectory);
        foreach (var (file, key) in new[] { (ApiKeys.DartFileName, FakeDartKey), (ApiKeys.DataGoFileName, FakeDataGoKey) })
        {
            var path = Path.Combine(KeyDirectory, file);
            File.WriteAllText(path, key);
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
        }

        WriteConfig();
        _handler = new StubHttpMessageHandler((request, _) => Task.FromResult(Answer(request)));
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

    private HttpResponseMessage Answer(HttpRequestMessage request) => request.RequestUri!.Host switch
    {
        "opendart.fss.or.kr" => _dart.Answer(request),
        "m.stock.naver.com" => FakeNaver.Answer(request),
        _ => throw new InvalidOperationException("data.go.kr must not be called: its days are already on disk")
    };

    private async Task<(int ExitCode, string Output, string Error)> Run(params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var code = await ResearchCommandLine.RunAsync(["mf-history", .. args], output, error, Environment(), Ct);
        return (code, output.ToString(), error.ToString());
    }

    /// <summary>Puts the five data.go.kr days on disk, then lets <c>fetch --datago</c> summarize them (it calls nothing).</summary>
    private async Task PlaceMarketDays()
    {
        foreach (var day in Days)
        {
            WriteGzip(Path.Combine(Folder, "raw", "datago", "stock-price", "2025", Ymd(day) + ".json.gz"), FakeDataGo.Prices(day));
            WriteGzip(Path.Combine(Folder, "raw", "datago", "listed-info", "2025", Ymd(day) + ".json.gz"), FakeDataGo.Listed(day));
        }

        var (code, output, error) = await Run("fetch", "--datago", "--from", "2025-01-06", "--to", "2025-01-10");
        Assert.True(code == 0, output + error);
        Assert.Contains("U (기간 안 어느 거래일에라도 보통주 시가총액 5,000억 원 이상인 회사): 8개", output, StringComparison.Ordinal);
        Assert.Equal(0, _handler.CallCount);
    }

    private List<string> DartAsked() =>
        _handler.Requests.Where(r => r.RequestUri.Host == "opendart.fss.or.kr")
            .Select(r => r.RequestUri.AbsolutePath.Split('/')[^1] + (Query(r.RequestUri, "corp_code") is { } c ? " " + c : string.Empty)
                + (Query(r.RequestUri, "bgn_de") is { } from ? " " + from : string.Empty))
            .ToList();

    private static string? Query(Uri uri, string name) =>
        uri.Query.TrimStart('?').Split('&').Select(p => p.Split('=', 2)).Where(p => p[0] == name)
            .Select(p => Uri.UnescapeDataString(p[1])).SingleOrDefault();

    private string Report() => File.ReadAllText(Path.Combine(Folder, "reports", "dart-companies.md"));

    [Fact]
    public async Task TiesEveryListing_FetchesOverviewsAndReportLists_AndReportsTheFourCounts()
    {
        await PlaceMarketDays();

        var (code, output, error) = await Run("fetch", "--dart-companies");

        Assert.True(code == 0, output + error);
        // corpCode once; overviews: 7 to tie (with the same-name decoy) + the stock-code mismatch; lists: 6 tied companies,
        // each in two windows (2015–2020, 2021 on).
        Assert.True(DartAsked().Count == 21, string.Join(",", DartAsked()) + "\n" + output + Report());
        Assert.Equal("corpCode.xml", DartAsked()[0]);
        Assert.Contains("company.json 00000029", DartAsked()); // the decoy of the same name is looked at, not tied
        foreach (var request in _handler.Requests.Where(r => r.RequestUri.Host == "opendart.fss.or.kr"))
        {
            Assert.Equal("https", request.RequestUri.Scheme);
            Assert.StartsWith("/api/", request.RequestUri.AbsolutePath, StringComparison.Ordinal);
            Assert.Equal(FakeDartKey, Query(request.RequestUri, "crtfc_key"));
        }

        var lists = _handler.Requests.Where(r => r.RequestUri.AbsolutePath.EndsWith("list.json", StringComparison.Ordinal)).Select(r => r.RequestUri).ToList();
        Assert.Equal(12, lists.Count);
        Assert.Equal(["20150101-20201231", "20210101-20250120"], lists.Take(2).Select(u => Query(u, "bgn_de") + "-" + Query(u, "end_de")));
        var list = lists[1];
        Assert.Equal("N", Query(list, "last_reprt_at"));
        Assert.Equal("A", Query(list, "pblntf_ty"));
        Assert.Equal("100", Query(list, "page_count"));

        Assert.Contains("잇기: 상장 8건 가운데 이음 6 (종목코드 5, 법인등록번호 1, 이름 0), 잇지 못함 2, 아직 0", output, StringComparison.Ordinal);
        Assert.Contains("그사이 시세가 없어진 상장(상장폐지 등) 2건 가운데 이음 1, 잇지 못함 1", output, StringComparison.Ordinal);
        Assert.Contains("정기보고서 10건 가운데 정정 2건 (정정이 있는 회사 2개), 이름에 (YYYY.MM)이 없는 것 1건", output, StringComparison.Ordinal);
        Assert.Contains("결산월이 12월이 아닌 회사 1개 (기업개황을 받은 6개 가운데), 사업보고서의 달이 결산월과 다른 회사 1개", output, StringComparison.Ordinal);
        Assert.Contains("업종코드와 네이버 업종: 견준 회사 5개 가운데 금융 여부가 어긋나는 회사 2개, 업종코드가 짧아 모호한 회사 1개", output, StringComparison.Ordinal);
        Assert.Contains("DART: U의 회사 쪽을 다 받았습니다.", output, StringComparison.Ordinal);

        var report = Report();
        Assert.Contains("출처: 금융감독원 전자공시시스템 OpenDART", report, StringComparison.Ordinal);
        Assert.Contains("| **잇지 못함** (그 회사는 그날 \"재무 없음\"으로 빠짐: 생존 편향이 남는 몫) | **2** |", report, StringComparison.Ordinal);
        Assert.Contains("| 000070 | 사상물산 | 예 | 2025-01-06 ~ 2025-01-07 | 없음 | DART 고유번호 목록에 그 종목코드도 그 이름도 없음 |", report, StringComparison.Ordinal);
        Assert.Contains("| 000080 | 아상전기 | 예 | 2025-01-06 ~ 2025-01-10 | 있음 | 법인등록번호가 맞는 DART 회사가 없음 |", report, StringComparison.Ordinal);
        Assert.Contains("| 종목코드가 DART 목록에 있으나 법인등록번호가 다른 회사의 것 | 1 |", report, StringComparison.Ordinal);
        Assert.Contains("| **정정** | **2** |", report, StringComparison.Ordinal);
        Assert.Contains("| — [기재정정] | 1 |", report, StringComparison.Ordinal);
        Assert.Contains("| — [첨부정정] | 1 |", report, StringComparison.Ordinal);
        Assert.Contains("| **결산월이 12월이 아닌 회사** | **1** |", report, StringComparison.Ordinal);
        Assert.Contains("| 000030 | 다상바이오 | 00000030 | 03 |", report, StringComparison.Ordinal);
        Assert.Contains("| 000040 | 라상지주 | 12 | 6 |", report, StringComparison.Ordinal); // business report (2023.06): changed year-end
        Assert.Contains("| 2015-01-01부터 정기보고서가 하나도 없는 회사 | 1 |", report, StringComparison.Ordinal); // 00000050 answered 013
        Assert.Contains("| 64121 | 금융 | 1 | 은행 (1) |", report, StringComparison.Ordinal);
        Assert.Contains("| 64992 | 지주회사 | 1 | 기타금융 (1) |", report, StringComparison.Ordinal);
        Assert.Contains("| 649 | 모호 | 1 | 기타금융 (1) |", report, StringComparison.Ordinal);
        Assert.Contains("| **어긋남**: 네이버만 금융 | **1** |", report, StringComparison.Ordinal);
        Assert.Contains("| **어긋남**: 업종코드만 금융 | **1** |", report, StringComparison.Ordinal);
        Assert.Contains("| 000040 | 라상지주 | 기타금융 | 64992 | 지주회사 | 뺌 | 남김 |", report, StringComparison.Ordinal);
        Assert.Contains("| 000060 | 바상데이터 | IT서비스 | 66199 | 금융 | 남김 | 뺌 |", report, StringComparison.Ordinal);

        using var map = JsonDocument.Parse(await File.ReadAllBytesAsync(Path.Combine(Folder, "state", "symbol-map.json"), Ct));
        var entries = map.RootElement.GetProperty("entries").EnumerateArray().ToDictionary(e => e.GetProperty("code").GetString()!);
        Assert.Equal(8, entries.Count);
        Assert.Equal("00000030", entries["000030"].GetProperty("corpCode").GetString());
        Assert.Equal("crno", entries["000030"].GetProperty("linkedBy").GetString());
        Assert.True(entries["000030"].GetProperty("gone").GetBoolean());
        Assert.Equal("stock_code", entries["000010"].GetProperty("linkedBy").GetString());
        Assert.False(entries["000070"].TryGetProperty("corpCode", out _));
        Assert.True(entries["000080"].GetProperty("crnoMismatch").GetBoolean());
        Assert.StartsWith("raw/dart/corpCode/20250120.zip", map.RootElement.GetProperty("corpCodeFile").GetString(), StringComparison.Ordinal);

        Assert.True(File.Exists(Path.Combine(Folder, "raw", "dart", "company", "00000010.json.gz")));
        Assert.True(File.Exists(Path.Combine(Folder, "raw", "dart", "list", "00000050.json.gz"))); // 013 is kept too
        Assert.True(File.Exists(Path.Combine(Folder, "raw", "dart", "list-2015", "00000050.json.gz")));
        Assert.True(File.Exists(Path.Combine(Folder, "raw", "dart", "list-2015", "00000010.json.gz")));
        Assert.True(File.Exists(Path.Combine(Folder, "raw", "naver", "industries-20250120.json")));

        // Again: everything is there; nothing is asked of DART or Naver, and the counts are the same.
        var calls = _handler.CallCount;
        (code, var again, _) = await Run("fetch", "--dart-companies");
        Assert.Equal(0, code);
        Assert.Equal(calls, _handler.CallCount);
        Assert.Contains("잇기: 상장 8건 가운데 이음 6 (종목코드 5, 법인등록번호 1, 이름 0), 잇지 못함 2, 아직 0", again, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OneDartCallAtATime_AQuarterSecondApart()
    {
        await PlaceMarketDays();

        var (code, _, _) = await Run("fetch", "--dart-companies", "--no-naver");

        Assert.Equal(0, code);
        Assert.DoesNotContain(_handler.Requests, r => r.RequestUri.Host == "m.stock.naver.com");
        Assert.Equal(20, _delays.Count); // before every call but the first
        Assert.All(_delays, d => Assert.Equal(DartClient.Spacing, d));
        Assert.Contains("견주지 않았습니다", Report(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task TodaysShare_StopsTheRun_AndTheNextDayResumes_AskingNothingTwice()
    {
        await PlaceMarketDays();
        WriteConfig(""", "mfHistoryDartDailyCalls": 12""");

        var (code, output, _) = await Run("fetch", "--dart-companies");
        Assert.Equal(0, code);
        Assert.Equal(12, DartAsked().Count);
        Assert.Contains("DART: 오늘 몫 12건을 다 썼습니다", output, StringComparison.Ordinal);
        Assert.Contains("아래 수는 받은 데까지만 센 것입니다", Report(), StringComparison.Ordinal);
        Assert.DoesNotContain(_handler.Requests, r => r.RequestUri.Host == "m.stock.naver.com"); // not until DART is done

        _time.Advance(TimeSpan.FromDays(1));
        (code, output, _) = await Run("fetch", "--dart-companies");
        Assert.Equal(0, code);
        Assert.Equal(21, DartAsked().Count); // the company list is a day old: not fetched again
        Assert.Equal(DartAsked().Count, DartAsked().Distinct().Count());
        Assert.Contains("DART: U의 회사 쪽을 다 받았습니다.", output, StringComparison.Ordinal);
        Assert.Contains("잇지 못함 2, 아직 0", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheCompanyList_IsFetchedAgain_WhenAWeekOld()
    {
        await PlaceMarketDays();
        Assert.Equal(0, (await Run("fetch", "--dart-companies", "--no-naver")).ExitCode);

        _time.Advance(TimeSpan.FromDays(7));
        Assert.Equal(0, (await Run("fetch", "--dart-companies", "--no-naver")).ExitCode);

        Assert.Equal(2, DartAsked().Count(a => a == "corpCode.xml"));
        Assert.True(File.Exists(Path.Combine(Folder, "raw", "dart", "corpCode", "20250127.zip")));
    }

    [Theory]
    [InlineData("010")]
    [InlineData("011")]
    [InlineData("901")]
    public async Task ARefusedKey_StopsAtOnce(string status)
    {
        await PlaceMarketDays();
        _dart.Refuse = status;

        var (code, output, error) = await Run("fetch", "--dart-companies");

        Assert.Equal(1, code);
        Assert.Single(DartAsked());
        Assert.Contains("DART가 키를 받지 않았습니다", output, StringComparison.Ordinal);
        Assert.DoesNotContain(FakeDartKey, output + error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheDailyLimit020_EndsTheDay_AndIsNotKnockedAgain()
    {
        await PlaceMarketDays();
        _dart.Refuse = "020";

        var (code, output, _) = await Run("fetch", "--dart-companies");
        Assert.Equal(0, code);
        Assert.Contains("DART가 오늘의 호출 한도로 거절했습니다", output, StringComparison.Ordinal);

        _dart.Refuse = null;
        (code, _, _) = await Run("fetch", "--dart-companies");
        Assert.Equal(0, code);
        Assert.Single(DartAsked());
    }

    [Fact]
    public async Task Maintenance800_IsTriedAgain()
    {
        await PlaceMarketDays();
        _dart.FailNext = 2;

        var (code, output, error) = await Run("fetch", "--dart-companies", "--no-naver");

        Assert.True(code == 0, output + error);
        Assert.Equal(23, DartAsked().Count);
        Assert.Equal([TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4)], _delays.Where(d => d > DartClient.Spacing));
    }

    [Fact]
    public async Task WithoutTheMarketDays_ItSaysToFetchThemFirst_AndCallsNothing()
    {
        var (code, _, error) = await Run("fetch", "--dart-companies");

        Assert.Equal(2, code);
        Assert.Contains("먼저 'stonk-research mf-history fetch --datago'", error, StringComparison.Ordinal);
        Assert.Equal(0, _handler.CallCount);
    }

    [Fact]
    public async Task TheFlags_AreOneAtATime()
    {
        Assert.Equal(2, (await Run("fetch", "--datago", "--dart-companies")).ExitCode);
        Assert.Equal(2, (await Run("fetch", "--dart-companies", "--from", "2025-01-06")).ExitCode);
        Assert.Equal(2, (await Run("fetch", "--datago", "--no-naver")).ExitCode);
        Assert.Equal(0, _handler.CallCount);
    }

    [Fact]
    public async Task WithoutADartKey_NothingIsCalled()
    {
        await PlaceMarketDays();
        File.Delete(Path.Combine(KeyDirectory, ApiKeys.DartFileName));

        var (code, output, _) = await Run("fetch", "--dart-companies");

        Assert.Equal(1, code);
        Assert.Contains("STONK_DART_API_KEY", output, StringComparison.Ordinal);
        Assert.Equal(0, _handler.CallCount);
    }

    [Fact]
    public async Task TheKey_NeverAppears_InAnyOutputOrFile_EvenWhenDartEchoesIt()
    {
        await PlaceMarketDays();
        _dart.EchoKeyInMessage = true;
        _dart.Refuse = "100";

        var runs = new List<(int, string, string)> { await Run("fetch", "--dart-companies") };
        _dart.Refuse = null;
        _dart.EchoKeyInMessage = false;
        runs.Add(await Run("fetch", "--dart-companies"));

        Assert.Equal(1, runs[0].Item1);
        Assert.Contains("모르는 답", runs[0].Item2, StringComparison.Ordinal);
        foreach (var (_, output, error) in runs)
        {
            Assert.DoesNotContain(FakeDartKey, output + error, StringComparison.Ordinal);
        }

        foreach (var file in Directory.EnumerateFiles(Folder, "*", SearchOption.AllDirectories))
        {
            var text = file.EndsWith(".gz", StringComparison.Ordinal) ? Gunzip(file)
                : file.EndsWith(".zip", StringComparison.Ordinal) ? string.Empty
                : await File.ReadAllTextAsync(file, Ct);
            Assert.DoesNotContain(FakeDartKey, text, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("64121", IndustryClass.Financial)]
    [InlineData("65110", IndustryClass.Financial)]
    [InlineData("66199", IndustryClass.Financial)]
    [InlineData("64992", IndustryClass.Holding)]
    [InlineData("649", IndustryClass.Ambiguous)]
    [InlineData("6499", IndustryClass.Ambiguous)]
    [InlineData("64", IndustryClass.Ambiguous)]
    [InlineData("641", IndustryClass.Financial)]
    [InlineData("264", IndustryClass.NonFinancial)]
    [InlineData("70113", IndustryClass.NonFinancial)]
    [InlineData("", IndustryClass.Unknown)]
    [InlineData(null, IndustryClass.Unknown)]
    public void TheFinancialCodeTable(string? code, IndustryClass expected) =>
        Assert.Equal(expected, IndustryCodes.Classify(code));

    [Fact]
    public void AFinancialHolding_IsLeftOutByName_LikeTheScreener()
    {
        Assert.True(IndustryCodes.ExcludedAsFinancial("64992", "가상금융지주"));
        Assert.False(IndustryCodes.ExcludedAsFinancial("64992", "가상홀딩스"));
    }

    [Fact]
    public void ReportNames_TheirCorrectionTags_AndPeriods()
    {
        var corrected = new DartCompanies.Filing("1", "[기재정정][첨부추가]분기보고서 (2024.09)", new DateOnly(2024, 12, 2));
        Assert.True(corrected.Correction);
        Assert.Equal(["기재정정", "첨부추가"], corrected.Tags);
        Assert.Equal("분기보고서", corrected.Kind);
        Assert.Equal((2024, 9), corrected.Period);

        var plain = new DartCompanies.Filing("2", "사업보고서 (2024.03)", new DateOnly(2024, 6, 20));
        Assert.False(plain.Correction);
        Assert.Equal((2024, 3), plain.Period);
        Assert.Null(new DartCompanies.Filing("3", "반기보고서", new DateOnly(2024, 8, 14)).Period);
    }

    private static string Ymd(DateOnly day) => day.ToString("yyyyMMdd", CultureInfo.InvariantCulture);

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

    /// <summary>Eight made-up shares of 600 billion won; 000030 and 000070 are gone after 2025-01-07.</summary>
    private static class FakeDataGo
    {
        public static readonly (string Code, string Name, string Crno)[] Shares =
        [
            ("000010", "가상전자", "1101110000010"),
            ("000020", "나상은행", "1101110000020"),
            ("000030", "다상바이오", "1101110000030"),
            ("000040", "라상지주", "1101110000040"),
            ("000050", "마상캐피탈", "1101110000050"),
            ("000060", "바상데이터", "1101110000060"),
            ("000070", "사상물산", "1101110000070"),
            ("000080", "아상전기", "1101110000080")
        ];

        private static IEnumerable<(string Code, string Name, string Crno)> On(DateOnly day) =>
            Shares.Where(s => day <= new DateOnly(2025, 1, 7) || s.Code is not ("000030" or "000070"));

        public static string Prices(DateOnly day) => Envelope(On(day).Select(s => (object)new
        {
            basDt = Ymd(day),
            srtnCd = s.Code,
            isinCd = "KR7" + s.Code + "000",
            itmsNm = s.Name,
            mrktCtg = "KOSPI",
            clpr = "10000",
            mrktTotAmt = "600000000000"
        }).ToList());

        public static string Listed(DateOnly day) => Envelope(On(day).Select(s => (object)new
        {
            basDt = Ymd(day),
            srtnCd = "A" + s.Code,
            isinCd = "KR7" + s.Code + "000",
            mrktCtg = "KOSPI",
            itmsNm = s.Name,
            crno = s.Crno,
            corpNm = s.Name + "(주)"
        }).ToList());

        private static string Envelope(List<object> rows) =>
            """{"response":{"header":{"resultCode":"00","resultMsg":"NORMAL SERVICE."},"body":{"numOfRows":10000,"pageNo":1,"totalCount":"""
            + rows.Count.ToString(CultureInfo.InvariantCulture) + ",\"items\":" + JsonSerializer.Serialize(new { item = rows }) + "}}}";
    }

    /// <summary>A made-up OpenDART: its company list, overviews and periodic-report lists.</summary>
    private sealed class FakeDart
    {
        // corp_code, name, stock_code (blank: not listed), 법인등록번호, industry code, fiscal year-end month
        private static readonly (string Corp, string Name, string Stock, string Jurir, string Industry, string AccMt)[] Companies =
        [
            ("00000010", "가상전자", "000010", "1101110000010", "264", "12"),
            ("00000020", "나상은행", "000020", "1101110000020", "64121", "12"),
            ("00000029", "다상바이오", " ", "9999990000029", "21210", "12"), // same name, another company
            ("00000030", "다상바이오", " ", "1101110000030", "21210", "03"), // delisted: no share code any more
            ("00000040", "라상지주", "000040", "1101110000040", "64992", "12"),
            ("00000050", "마상캐피탈", "000050", "1101110000050", "649", "12"),
            ("00000060", "바상데이터", "000060", "1101110000060", "66199", "12"),
            ("00000080", "아상전기", "000080", "8888880000080", "28111", "12"), // share code now under another 법인등록번호
            ("00000099", "비상장회사", " ", "1101119999999", "70113", "12")
        ];

        private static readonly Dictionary<string, (string Name, string Filed)[]> Reports = new()
        {
            ["00000010"] = [("사업보고서 (2018.12)", "20190401"), ("사업보고서 (2023.12)", "20240315"), ("분기보고서 (2024.09)", "20241114"), ("[기재정정]분기보고서 (2024.09)", "20241202")],
            ["00000020"] = [("사업보고서 (2023.12)", "20240318")],
            ["00000030"] = [("사업보고서 (2024.03)", "20240620"), ("[첨부정정]사업보고서 (2024.03)", "20240701")],
            ["00000040"] = [("사업보고서 (2023.06)", "20230928")],
            ["00000060"] = [("반기보고서 (2024.06)", "20240814"), ("분기보고서", "20241114")]
        };

        public string? Refuse { get; set; }

        public bool EchoKeyInMessage { get; set; }

        public int FailNext { get; set; }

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

            var corp = Query(uri, "corp_code");
            switch (uri.AbsolutePath)
            {
                case "/api/corpCode.xml":
                    return OpenDartShape.CorpCodeZip(CorpCodeZip());
                case "/api/company.json":
                    var c = Companies.Single(x => x.Corp == corp);
                    return Json(JsonSerializer.Serialize(new
                    {
                        status = "000",
                        message = "정상",
                        corp_code = c.Corp,
                        corp_name = c.Name,
                        stock_code = c.Stock.Trim(),
                        corp_cls = c.Stock.Trim().Length > 0 ? "Y" : "E",
                        jurir_no = c.Jurir,
                        induty_code = c.Industry,
                        acc_mt = c.AccMt
                    }));
                case "/api/list.json":
                    var from = Query(uri, "bgn_de")!;
                    var to = Query(uri, "end_de")!;
                    var reports = Reports.GetValueOrDefault(corp!, [])
                        .Where(r => string.CompareOrdinal(r.Filed, from) >= 0 && string.CompareOrdinal(r.Filed, to) <= 0)
                        .ToArray();
                    if (reports.Length == 0)
                    {
                        return Json("""{"status":"013","message":"조회된 데이타가 없습니다."}""");
                    }

                    return Json(JsonSerializer.Serialize(new
                    {
                        status = "000",
                        message = "정상",
                        page_no = 1,
                        page_count = 100,
                        total_count = reports.Length,
                        total_page = 1,
                        list = reports.Select((r, i) => new
                        {
                            corp_code = corp,
                            report_nm = r.Name,
                            rcept_no = r.Filed + i.ToString("000000", CultureInfo.InvariantCulture),
                            rcept_dt = r.Filed
                        })
                    }));
                default:
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
            }
        }

        private static byte[] CorpCodeZip()
        {
            var xml = new StringBuilder("""<?xml version="1.0" encoding="UTF-8"?>""").Append("<result>");
            foreach (var c in Companies)
            {
                xml.Append(CultureInfo.InvariantCulture,
                    $"<list><corp_code>{c.Corp}</corp_code><corp_name>{c.Name}</corp_name><corp_eng_name>X</corp_eng_name><stock_code>{c.Stock}</stock_code><modify_date>20240101</modify_date></list>");
            }

            xml.Append("</result>");
            using var zip = new MemoryStream();
            using (var archive = new ZipArchive(zip, ZipArchiveMode.Create, leaveOpen: true))
            {
                using var entry = archive.CreateEntry("CORPCODE.xml").Open();
                entry.Write(Encoding.UTF8.GetBytes(xml.ToString()));
            }

            return zip.ToArray();
        }
    }

    /// <summary>A made-up Naver industry list, shaped like what the screener reads.</summary>
    private static class FakeNaver
    {
        private static readonly (int No, string Name, string[] Codes)[] Groups =
        [
            (1, "반도체", ["000010"]),
            (2, "은행", ["000020"]),
            (3, "기타금융", ["000040", "000050"]),
            (4, "IT서비스", ["000060"]),
            (5, "기계", ["000080"])
        ];

        public static HttpResponseMessage Answer(HttpRequestMessage request)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/stocks/industry")
            {
                return Json(JsonSerializer.Serialize(new { groups = Groups.Select(g => new { no = g.No, name = g.Name, totalCount = g.Codes.Length }) }));
            }

            var no = int.Parse(path.Split('/')[^1], CultureInfo.InvariantCulture);
            var group = Groups.Single(g => g.No == no);
            return Json(JsonSerializer.Serialize(new { totalCount = group.Codes.Length, stocks = group.Codes.Select(c => new { itemCode = c }) }));
        }
    }
}
