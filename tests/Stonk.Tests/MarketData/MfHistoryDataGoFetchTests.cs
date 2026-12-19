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
/// <c>stonk-research mf-history fetch --datago</c>, step 2 (docs/magic-formula-history.md, 9), against a fake
/// data.go.kr server: the two services per day, closed days, resuming, today's share, the provider's errors,
/// U and the raw size in the report, and the key kept out of every output and file. All values are made up.
/// </summary>
public sealed class MfHistoryDataGoFetchTests : IDisposable
{
    // Made up, shaped like a decoded data.go.kr key (+, / and =, so it changes when URL-encoded). Not anyone's key.
    private const string FakeKey = "FAKE+datago/key00000000000000000TEST02==";

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"stonk-mf-datago-{Guid.NewGuid():N}");
    private readonly FakeTimeProvider _time = FakeTimeProvider.FromKst(2025, 1, 20, 14, 0);
    private readonly List<TimeSpan> _delays = [];
    private readonly FakeDataGo _server = new();
    private readonly StubHttpMessageHandler _handler;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public MfHistoryDataGoFetchTests()
    {
        Directory.CreateDirectory(KeyDirectory);
        File.WriteAllText(Path.Combine(KeyDirectory, ApiKeys.DataGoFileName), FakeKey);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(Path.Combine(KeyDirectory, ApiKeys.DataGoFileName), UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        WriteConfig();
        _handler = new StubHttpMessageHandler((request, _) => Task.FromResult(_server.Answer(request)));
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

    private async Task<(int ExitCode, string Output, string Error)> Fetch(params string[] extra)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        string[] args = ["mf-history", "fetch", "--datago", "--from", "2025-01-02", "--to", "2025-01-10", .. extra];
        var code = await ResearchCommandLine.RunAsync(args, output, error, Environment(), Ct);
        return (code, output.ToString(), error.ToString());
    }

    private string Raw(string api, string day) => Path.Combine(Folder, "raw", "datago", api, day[..4], day + ".json.gz");

    private List<(string Operation, string Day)> Asked() =>
        _handler.Requests.Select(r => (r.RequestUri.AbsolutePath.Split('/')[^1], Query(r.RequestUri, "basDt"))).ToList();

    private static string Query(Uri uri, string name) =>
        uri.Query.TrimStart('?').Split('&').Select(p => p.Split('=', 2)).Where(p => p[0] == name).Select(p => Uri.UnescapeDataString(p[1])).Single();

    [Fact]
    public async Task FetchesEveryWeekday_SkipsTheListedItemsOfAClosedDay_AndReportsUAndTheRawSize()
    {
        var (code, output, error) = await Fetch();

        Assert.True(code == 0, output + error);
        // 7 weekdays (2025-01-02 … 01-10); 2025-01-06 is closed in the fake: prices only.
        Assert.Equal(13, _handler.CallCount);
        Assert.DoesNotContain(("getItemInfo_V3", "20250106"), Asked());
        Assert.Contains(("getStockPriceInfo_V3", "20250106"), Asked());
        foreach (var request in _handler.Requests)
        {
            Assert.Equal("https", request.RequestUri.Scheme);
            Assert.Equal("apis.data.go.kr", request.RequestUri.Host);
            Assert.Equal(FakeKey, Query(request.RequestUri, "serviceKey")); // decoded key, sent URL-encoded
            Assert.Equal("10000", Query(request.RequestUri, "numOfRows"));
            Assert.Equal("json", Query(request.RequestUri, "resultType"));
        }

        Assert.Contains(_handler.Requests, r => r.RequestUri.AbsolutePath == "/1160100/GetStockSecuritiesInfoService_V3/getStockPriceInfo_V3");
        Assert.Contains(_handler.Requests, r => r.RequestUri.AbsolutePath == "/1160100/GetKrxListedInfoService_V3/getItemInfo_V3");

        Assert.True(File.Exists(Raw("stock-price", "20250106")));
        Assert.False(File.Exists(Raw("listed-info", "20250106")));
        Assert.Equal(_server.PriceBody(new DateOnly(2025, 1, 2)), Gunzip(Raw("stock-price", "20250102"))); // as received

        Assert.Contains("받은 날: 7 / 7일 (거래일 6, 휴장일 1). 남은 날 0일.", output, StringComparison.Ordinal);
        // U: 000010 (always 600 billion), 000020 (one day over), 000030 (KOSDAQ, gone after 01-03).
        // Not U: 000015 (preferred: not in the listed items), 900100 (foreign ISIN), 100000 (KONEX), 000040 (small).
        Assert.Contains("U (기간 안 어느 거래일에라도 보통주 시가총액 5,000억 원 이상인 회사): 3개, 그 가운데 마지막 거래일에 시세가 없는 회사 1개", output, StringComparison.Ordinal);
        Assert.Contains("원본 크기 (raw/datago): 파일 13개", output, StringComparison.Ordinal);
        Assert.Contains("data.go.kr: 범위의 모든 날을 받았습니다.", output, StringComparison.Ordinal);
        Assert.Contains("오늘(2025-01-20) 13 / 8,000건 씀", output, StringComparison.Ordinal);

        var report = await File.ReadAllTextAsync(Path.Combine(Folder, "reports", "datago-fetch.md"), Ct);
        Assert.Contains("출처: 금융위원회", report, StringComparison.Ordinal);
        Assert.Contains("| **U** | **3** |", report, StringComparison.Ordinal);
        Assert.Contains("| 5,000억 원 이상이었던 외국 회사 (ISIN이 `KR`가 아님, U에 넣지 않음, 네이버 목록과 견주어 정함) | 1 |", report, StringComparison.Ordinal);
        Assert.Contains("| `raw/datago/` 파일 수 | 13 |", report, StringComparison.Ordinal);

        // Again: everything is there, nothing is asked.
        (code, output, _) = await Fetch();
        Assert.Equal(0, code);
        Assert.Equal(13, _handler.CallCount);
        Assert.Contains("U (기간 안 어느 거래일에라도 보통주 시가총액 5,000억 원 이상인 회사): 3개", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OneCallAtATime_HalfASecondApart()
    {
        await Fetch();

        Assert.Equal(12, _delays.Count); // before every call but the first
        Assert.All(_delays, d => Assert.Equal(DataGoClient.Spacing, d));
    }

    [Fact]
    public async Task TodaysShare_StopsTheRun_AndTheNextDayResumesWhereItStopped_AskingNothingTwice()
    {
        WriteConfig(""", "mfHistoryDataGoDailyCalls": 5""");

        var (code, output, _) = await Fetch();
        Assert.Equal(0, code);
        Assert.Equal(5, _handler.CallCount);
        Assert.Contains("오늘 몫 5건을 다 썼습니다", output, StringComparison.Ordinal);

        (code, _, _) = await Fetch(); // same day: nothing left
        Assert.Equal(0, code);
        Assert.Equal(5, _handler.CallCount);

        _time.Advance(TimeSpan.FromDays(1));
        (code, output, _) = await Fetch();
        Assert.Equal(0, code);
        Assert.Equal(10, _handler.CallCount);
        _time.Advance(TimeSpan.FromDays(1));
        (code, output, _) = await Fetch();
        Assert.Equal(0, code);
        Assert.Equal(13, _handler.CallCount);
        Assert.Contains("범위의 모든 날을 받았습니다", output, StringComparison.Ordinal);
        Assert.Equal(Asked().Count, Asked().Distinct().Count());
    }

    [Fact]
    public async Task ServerErrors_AreTriedAgainAfter2And4Seconds_EachAttemptCounted()
    {
        _server.FailNext(HttpStatusCode.InternalServerError, 2);

        var (code, output, error) = await Fetch();

        Assert.True(code == 0, output + error);
        Assert.Equal(15, _handler.CallCount);
        Assert.Equal([TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4)], _delays.Where(d => d > DataGoClient.Spacing));
        Assert.Contains("15 / 8,000건 씀", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ADayThatFailsFourTimes_IsLeftForTheNextRun_AndTheRunGoesOn()
    {
        _server.FailNext(HttpStatusCode.BadGateway, 4);

        var (code, output, _) = await Fetch();

        Assert.Equal(1, code);
        Assert.Contains("2025-01-02: 받지 못함 (HTTP 502", output, StringComparison.Ordinal);
        Assert.Contains("남은 날 1일", output, StringComparison.Ordinal);
        Assert.False(File.Exists(Raw("stock-price", "20250102")));
        Assert.True(File.Exists(Raw("stock-price", "20250103")));

        (code, _, _) = await Fetch();
        Assert.Equal(0, code);
        Assert.True(File.Exists(Raw("listed-info", "20250102")));
    }

    [Fact]
    public async Task TwentyFailuresInARow_EndTheDay()
    {
        _server.FailNext(HttpStatusCode.ServiceUnavailable, 1000);

        var (code, output, _) = await Fetch();

        Assert.Equal(1, code);
        Assert.Equal(DataGoClient.GiveUpAfter, _handler.CallCount);
        Assert.Contains("20번 잇달아 실패해 오늘은 그만둡니다", output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("http401")]
    [InlineData("xml30")]
    [InlineData("json20")]
    public async Task ARefusedKey_StopsAtOnce_AndSaysToCheckTheKey(string how)
    {
        _server.Refuse = how;

        var (code, output, error) = await Fetch();

        Assert.Equal(1, code);
        Assert.Equal(1, _handler.CallCount);
        Assert.Contains("키를 받지 않았습니다", output, StringComparison.Ordinal);
        Assert.DoesNotContain(FakeKey, output + error, StringComparison.Ordinal);
        Assert.False(Directory.Exists(Path.Combine(Folder, "raw")));
    }

    [Theory]
    [InlineData("json22")]
    [InlineData("http429quota")]
    public async Task TheDailyQuota_EndsTheDay_AndIsNotKnockedAgain(string how)
    {
        _server.Refuse = how;

        var (code, output, _) = await Fetch();
        Assert.Equal(0, code);
        Assert.Contains("오늘의 호출 한도로 거절했습니다", output, StringComparison.Ordinal);

        _server.Refuse = null;
        (code, _, _) = await Fetch();
        Assert.Equal(0, code);
        Assert.Equal(1, _handler.CallCount);

        var budget = DailyBudget.Load(new MfHistoryStore(Folder, new SecretRedactor([])), _time, 1, 1);
        Assert.True(budget.StoppedByProvider(MfApi.DataGo));
    }

    [Fact]
    public async Task TooManyAtOnce_429WithoutQuota_IsTriedAgain()
    {
        _server.FailNext(HttpStatusCode.TooManyRequests, 1);

        var (code, _, _) = await Fetch();

        Assert.Equal(0, code);
        Assert.Equal(14, _handler.CallCount);
    }

    [Fact]
    public async Task ADayThatDoesNotFitInOnePage_StopsTheRun()
    {
        _server.TotalCountExtra = 1;

        var (code, output, _) = await Fetch();

        Assert.Equal(1, code);
        Assert.Contains("한 쪽(10,000행)에 다 들지 않음", output, StringComparison.Ordinal);
        Assert.False(File.Exists(Raw("stock-price", "20250102")));
    }

    [Fact]
    public async Task AnEmptyRecentDay_IsNotWrittenAsClosed_AndIsAskedAgain()
    {
        _server.EmptyDays.Add(new DateOnly(2025, 1, 17));
        var output = new StringWriter();
        string[] args = ["mf-history", "fetch", "--datago", "--from", "2025-01-15", "--to", "2025-01-17"];

        Assert.Equal(0, await ResearchCommandLine.RunAsync(args, output, new StringWriter(), Environment(), Ct));
        Assert.Contains("아직 나오지 않은 최근 날 1일", output.ToString(), StringComparison.Ordinal);
        Assert.False(File.Exists(Raw("stock-price", "20250117")));
        var calls = _handler.CallCount;

        _server.EmptyDays.Clear();
        Assert.Equal(0, await ResearchCommandLine.RunAsync(args, new StringWriter(), new StringWriter(), Environment(), Ct));
        Assert.Equal(calls + 2, _handler.CallCount);
        Assert.True(File.Exists(Raw("listed-info", "20250117")));
    }

    [Fact]
    public async Task TheRange_EndsAtTheLastDayOut_AndNeedsTheFlag()
    {
        var output = new StringWriter();
        var error = new StringWriter();
        Assert.Equal(2, await ResearchCommandLine.RunAsync(
            ["mf-history", "fetch", "--datago", "--to", "2025-01-20"], output, error, Environment(), Ct));
        Assert.Contains("--to 는 2025-01-19 까지", error.ToString(), StringComparison.Ordinal); // 14:00: yesterday is out

        _time.SetKst(2025, 1, 20, 12, 59);
        Assert.Equal(2, await ResearchCommandLine.RunAsync(
            ["mf-history", "fetch", "--datago", "--to", "2025-01-19"], output, error, Environment(), Ct));

        Assert.Equal(2, await ResearchCommandLine.RunAsync(["mf-history", "fetch"], output, error, Environment(), Ct));
        Assert.Equal(2, await ResearchCommandLine.RunAsync(["mf-history", "fetch", "--dart-fs", "--from", "2025-01-06"], output, error, Environment(), Ct));
        Assert.Equal(0, _handler.CallCount);
    }

    [Fact]
    public async Task WithoutAKey_NothingIsCalled()
    {
        File.Delete(Path.Combine(KeyDirectory, ApiKeys.DataGoFileName));

        var (code, output, _) = await Fetch();

        Assert.Equal(1, code);
        Assert.Contains("STONK_DATAGO_API_KEY", output, StringComparison.Ordinal);
        Assert.Equal(0, _handler.CallCount);
    }

    /// <summary>
    /// Section 6's test for this step: the fake server echoes the request address (which holds the key) in its
    /// error bodies and in a connection error; the key, plain or URL-encoded, must reach no output and no file.
    /// </summary>
    [Fact]
    public async Task TheKey_NeverAppears_InAnyOutputOrFile_EvenWhenTheServerEchoesTheAddress()
    {
        var encoded = Uri.EscapeDataString(FakeKey);
        var runs = new List<(int, string, string)> { await Fetch() };

        _server.EchoAddress = HttpStatusCode.NotFound;
        Directory.Delete(Path.Combine(Folder, "raw", "datago", "listed-info"), recursive: true);
        runs.Add(await Fetch());
        _server.EchoAddress = HttpStatusCode.BadGateway;
        runs.Add(await Fetch());
        _server.EchoAddress = null;
        _server.ThrowWithAddress = true;
        runs.Add(await Fetch());
        _server.ThrowWithAddress = false;
        runs.Add(await Fetch());

        Assert.Contains(runs, r => r.Item2.Contains("모르는 답", StringComparison.Ordinal));
        foreach (var (_, output, error) in runs)
        {
            Assert.DoesNotContain(FakeKey, output + error, StringComparison.Ordinal);
            Assert.DoesNotContain(encoded, output + error, StringComparison.Ordinal);
        }

        foreach (var file in Directory.EnumerateFiles(Folder, "*", SearchOption.AllDirectories))
        {
            var bytes = file.EndsWith(".gz", StringComparison.Ordinal) ? Gunzip(file) : await File.ReadAllTextAsync(file, Ct);
            Assert.DoesNotContain(FakeKey, bytes, StringComparison.Ordinal);
            Assert.DoesNotContain(encoded, bytes, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task AnAnswerThatHoldsTheKey_IsNotWritten()
    {
        _server.LeakKeyInBody = FakeKey;

        var (code, output, error) = await Fetch();

        Assert.Equal(1, code);
        Assert.Contains("API 키가 들어 있어 쓰지 않았습니다", error, StringComparison.Ordinal);
        Assert.False(File.Exists(Raw("stock-price", "20250102")));
    }

    private static string Gunzip(string path)
    {
        using var file = File.OpenRead(path);
        using var gzip = new GZipStream(file, CompressionMode.Decompress);
        using var reader = new StreamReader(gzip, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    /// <summary>A made-up data.go.kr: a few made-up companies over January 2025, shaped like the user guide's examples.</summary>
    private sealed class FakeDataGo
    {
        private int _failuresLeft;
        private HttpStatusCode _failWith;

        public HashSet<DateOnly> EmptyDays { get; } = [new DateOnly(2025, 1, 6)];

        public string? Refuse { get; set; }

        public int TotalCountExtra { get; set; }

        public HttpStatusCode? EchoAddress { get; set; }

        public bool ThrowWithAddress { get; set; }

        public string? LeakKeyInBody { get; set; }

        public void FailNext(HttpStatusCode status, int times)
        {
            _failWith = status;
            _failuresLeft = times;
        }

        public HttpResponseMessage Answer(HttpRequestMessage request)
        {
            var uri = request.RequestUri!;
            if (ThrowWithAddress)
            {
                throw new HttpRequestException($"Connection refused ({uri})");
            }

            if (EchoAddress is { } echo)
            {
                return Text(echo, $"<html>no route for {uri.AbsoluteUri} ({uri})</html>");
            }

            switch (Refuse)
            {
                case "http401":
                    return Text(HttpStatusCode.Unauthorized, "Unauthorized");
                case "xml30":
                    return Text(HttpStatusCode.OK,
                        "<OpenAPI_ServiceResponse><cmmMsgHeader><errMsg>SERVICE ERROR</errMsg><returnAuthMsg>SERVICE_KEY_IS_NOT_REGISTERED_ERROR</returnAuthMsg><returnReasonCode>30</returnReasonCode></cmmMsgHeader></OpenAPI_ServiceResponse>");
                case "json20":
                    return Text(HttpStatusCode.OK, """{"response":{"header":{"resultCode":"20","resultMsg":"SERVICE_ACCESS_DENIED_ERROR"}}}""");
                case "json22":
                    return Text(HttpStatusCode.OK, """{"response":{"header":{"resultCode":"22","resultMsg":"LIMITED_NUMBER_OF_SERVICE_REQUESTS_EXCEEDS_ERROR"}}}""");
                case "http429quota":
                    return Text(HttpStatusCode.TooManyRequests, "API token quota exceeded");
            }

            if (_failuresLeft > 0)
            {
                _failuresLeft--;
                return Text(_failWith, "Unexpected error");
            }

            var query = uri.Query.TrimStart('?').Split('&').Select(p => p.Split('=', 2)).ToDictionary(p => p[0], p => p[1]);
            var day = DateOnly.ParseExact(query["basDt"], "yyyyMMdd", CultureInfo.InvariantCulture);
            var body = uri.AbsolutePath.EndsWith("getStockPriceInfo_V3", StringComparison.Ordinal) ? PriceBody(day) : ListedBody(day);
            if (LeakKeyInBody is { } leak)
            {
                body = body.Replace("NORMAL SERVICE.", "NORMAL SERVICE. " + leak, StringComparison.Ordinal);
            }

            return Text(HttpStatusCode.OK, body);
        }

        public string PriceBody(DateOnly day)
        {
            if (EmptyDays.Contains(day))
            {
                return Envelope(day, "\"\"", 0);
            }

            var rows = new List<object>
            {
                Price(day, "000010", "KR7000010000", "가상전자", "KOSPI", 600_000_000_000),
                Price(day, "000015", "KR7000011008", "가상전자우", "KOSPI", 800_000_000_000),
                Price(day, "000020", "KR7000020009", "나상화학", "KOSPI", day == new DateOnly(2025, 1, 8) ? 550_000_000_000 : 400_000_000_000),
                Price(day, "000040", "KR7000040007", "라상식품", "KOSDAQ", 100_000_000_000),
                Price(day, "900100", "HK0000900100", "가상홀딩스", "KOSDAQ", 900_000_000_000),
                Price(day, "100000", "KR7100000005", "코넥스가상", "KONEX", 900_000_000_000)
            };
            if (day < new DateOnly(2025, 1, 7))
            {
                rows.Add(Price(day, "000030", "KR7000030008", "다상바이오", "KOSDAQ", 700_000_000_000));
            }

            return Envelope(day, JsonSerializer.Serialize(new { item = rows }), rows.Count);
        }

        private string ListedBody(DateOnly day)
        {
            // No preferred shares (000015), as the guide says; codes as "A" + six digits, as in its example.
            var rows = new List<object>
            {
                Listed(day, "A000010", "KR7000010000", "가상전자", "KOSPI", "1101110000010"),
                Listed(day, "A000020", "KR7000020009", "나상화학", "KOSPI", "1101110000020"),
                Listed(day, "A000040", "KR7000040007", "라상식품", "KOSDAQ", "1101110000040"),
                Listed(day, "A900100", "HK0000900100", "가상홀딩스", "KOSDAQ", ""),
                Listed(day, "A100000", "KR7100000005", "코넥스가상", "KONEX", "1101110100000")
            };
            if (day < new DateOnly(2025, 1, 7))
            {
                rows.Add(Listed(day, "A000030", "KR7000030008", "다상바이오", "KOSDAQ", "1101110000030"));
            }

            return Envelope(day, JsonSerializer.Serialize(new { item = rows }), rows.Count);
        }

        private string Envelope(DateOnly day, string items, int count) =>
            """{"response":{"header":{"resultCode":"00","resultMsg":"NORMAL SERVICE."},"body":{"numOfRows":10000,"pageNo":1,"totalCount":"""
            + (count + (count > 0 ? TotalCountExtra : 0)).ToString(CultureInfo.InvariantCulture) + ",\"items\":" + items + "}}}";

        private static object Price(DateOnly day, string code, string isin, string name, string market, long cap) => new
        {
            basDt = day.ToString("yyyyMMdd", CultureInfo.InvariantCulture),
            srtnCd = code,
            isinCd = isin,
            itmsNm = name,
            mrktCtg = market,
            clpr = "10000",
            vs = "0",
            fltRt = "0",
            lstgStCnt = (cap / 10_000).ToString(CultureInfo.InvariantCulture),
            mrktTotAmt = cap.ToString(CultureInfo.InvariantCulture)
        };

        private static object Listed(DateOnly day, string code, string isin, string name, string market, string crno) => new
        {
            basDt = day.ToString("yyyyMMdd", CultureInfo.InvariantCulture),
            srtnCd = code,
            isinCd = isin,
            mrktCtg = market,
            itmsNm = name,
            crno,
            corpNm = name + "(주)"
        };

        private static HttpResponseMessage Text(HttpStatusCode status, string body) =>
            new(status) { Content = new StringContent(body, Encoding.UTF8, body.StartsWith('{') ? "application/json" : "text/plain") };
    }
}
