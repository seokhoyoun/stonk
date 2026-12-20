using System.Text;
using System.Text.Json;
using Stonk.Backtest.Cli;
using Stonk.Backtest.Cli.MfHistory;
using Stonk.Core.MarketData;
using Stonk.Tests.TestDoubles;
using WorkerBarRequestCommand = Stonk.Worker.MarketData.BarRequestCommand;

namespace Stonk.Tests.MarketData;

/// <summary>
/// Step 9 of docs/magic-formula-history.md, 9: <c>stonk-research mf-history bars-request</c>, <c>bar-request verify</c>
/// and the shared <see cref="BarRequestFile"/> check (docs/bar-request-format.md). Made-up feeds, prices, codes and
/// keys; nothing here touches a network.
/// </summary>
public sealed class MfHistoryBarsRequestTests : IDisposable
{
    // Made up, shaped like the real ones. Not anyone's key.
    private const string FakeDartKey = "ffffffffffffffffffffffffffff0000test0009";
    private const string FakeDataGoKey = "FAKE+datago/key00000000000000000TEST09==";

    // Prices given made-up values no date or code can contain, to look for in the list.
    private const string Close = "77777";
    private const string MarketCap = "987654321000";
    private const string Volume = "4242";

    private const string A = "100010";
    private const string B = "100020";
    private const string C = "100030";
    private const string D = "100040";

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"stonk-mf-bars-{Guid.NewGuid():N}");
    private readonly FakeTimeProvider _time = FakeTimeProvider.FromKst(2025, 11, 24, 9, 0);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private static DateOnly Day(int month, int day) => new(2025, month, day);

    private string Folder => Path.Combine(_root, "mf-history");

    private string Data => Path.Combine(_root, "data");

    private string ConfigPath => Path.Combine(_root, "config", "config.json");

    private string Archives => Path.Combine(_root, "archives");

    private string RequestFile => Path.Combine(Folder, BarsRequest.RequestPath);

    private MfHistoryStore Store() => new(Folder, new SecretRedactor([]));

    private ResearchEnvironment Environment() => new()
    {
        DefaultConfigPath = ConfigPath,
        Time = _time,
        CurrentVersion = "1.0.0",
        UpdateCheckDisabledByEnvironment = true,
        GetEnvironmentVariable = name => name switch
        {
            "STONK_DART_API_KEY" => FakeDartKey,
            "STONK_DATAGO_API_KEY" => FakeDataGoKey,
            _ => null
        },
        Delay = (_, _) => Task.CompletedTask
    };

    private async Task<(int ExitCode, string Output, string Error)> Run(params string[] args)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(ConfigPath)!);
        File.WriteAllText(ConfigPath, JsonSerializer.Serialize(new { mfHistory = Folder, data = Data, archives = Archives }));
        var output = new StringWriter();
        var error = new StringWriter();
        var code = await ResearchCommandLine.RunAsync(args, output, error, Environment(), Ct);
        return (code, output.ToString(), error.ToString());
    }

    /// <summary>
    /// 2025-11-17 to 11-21, 11-19 closed. Feeds: 11-17 (A, B, C) and 11-20 (B, C, D), each made at 23:59, so
    /// --feed-history watches A, B, C on 11-18 and 11-20, B, C, D on 11-21 and nothing on 11-17: nine pairs.
    /// Bars already in the price folder: B on 11-18, C on 11-21. A had no trading volume on 11-20.
    /// </summary>
    private void PlaceFolder()
    {
        PlaceDays([Day(11, 17), Day(11, 18), Day(11, 19), Day(11, 20), Day(11, 21)]);
        WriteFeed(Day(11, 17), A, B, C);
        WriteFeed(Day(11, 20), B, C, D);

        WriteBars(Day(11, 18), B);
        WriteBars(Day(11, 21), C);
    }

    /// <summary>The data.go.kr days (11-19 closed, A without volume on 11-20) and the summary; no feed, no bars.</summary>
    private void PlaceDays(DateOnly[] days)
    {
        var store = Store();
        var summaries = new SortedDictionary<string, MarketDay>(StringComparer.Ordinal);
        foreach (var day in days)
        {
            var key = day.ToString("yyyy-MM-dd");
            if (day == Day(11, 19))
            {
                summaries[key] = MarketDay.ClosedDay(0);
                continue;
            }

            var rows = new[] { A, B, C, D }.Select(code => new
            {
                basDt = day.ToString("yyyyMMdd"),
                srtnCd = code,
                isinCd = $"KR7{code}003",
                itmsNm = "가상회사" + code,
                mrktCtg = "KOSPI",
                clpr = Close,
                trqu = code == A && day == Day(11, 20) ? "0" : Volume,
                mrktTotAmt = MarketCap
            }).ToList();
            store.WriteGzipAtomic(DataGoApi.StockPrice.RawPath(day), JsonSerializer.SerializeToUtf8Bytes(new
            {
                response = new
                {
                    header = new { resultCode = "00", resultMsg = "NORMAL SERVICE." },
                    body = new { numOfRows = 10000, pageNo = 1, totalCount = rows.Count, items = new { item = rows } }
                }
            }));
            summaries[key] = new MarketDay { KospiRows = rows.Count };
        }

        store.WriteAtomic(MarketFetch.SummaryPath, JsonSerializer.SerializeToUtf8Bytes(summaries, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
    }

    private void WriteFeed(DateOnly day, params string[] symbols)
    {
        var items = string.Join(",\n", symbols.Select((symbol, index) => $$"""
            {
              "rank": {{index + 1}},
              "symbol": "{{symbol}}",
              "name": "가상회사{{symbol}}",
              "market": "KOSPI",
              "combinedScore": {{(index + 1) * 10}},
              "rocRank": {{index + 1}},
              "eyRank": {{index + 1}},
              "rocPercent": 25.0,
              "eyPercent": 12.5,
              "adjustedEbitKrw": 1000000000000,
              "investedTangibleCapitalKrw": 4000000000000,
              "enterpriseValueKrw": 8000000000000,
              "marketCapKrw": {{MarketCap}}
            }
            """));
        var path = Path.Combine(Folder, "feeds", day.ToString("yyyy-MM-dd") + ".json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, $$"""
            {
              "schemaVersion": "1.0",
              "producer": "stonk-pit",
              "methodology": "selffund-4196-classic-magic-formula",
              "asOfDate": "{{day:yyyy-MM-dd}}",
              "generatedAt": "{{day:yyyy-MM-dd}}T23:59:00+09:00",
              "items": [
            {{items}}
              ]
            }
            """);
    }

    private void WriteBars(DateOnly day, string symbol)
    {
        var store = new MinuteBarStore(Data);
        store.Write(day, symbol, "toss-candles",
        [
            new Stonk.Core.Models.MinuteBar(symbol, day, new TimeOnly(9, 0), 100m, 101m, 99m, 100m, 10)
        ]);
    }

    [Fact]
    public async Task BarsRequest_ListsTheWatchedPairsWithoutBars_CountsThem_AndPassesTheServersCheck()
    {
        PlaceFolder();

        var (code, output, error) = await Run("mf-history", "bars-request");

        Assert.True(code == 0, output + error);
        Assert.Contains("거래일 3일", output, StringComparison.Ordinal);
        Assert.Contains("종목·날 9개", output, StringComparison.Ordinal);
        Assert.Contains("분봉이 있음 2, 그날 거래량 0(거래정지 등) 1, 빠짐 6", output, StringComparison.Ordinal);
        Assert.Contains("목록: 종목 4개, 쌍 6개", output, StringComparison.Ordinal);
        Assert.Contains("ok id=20251124-090000 symbols=4 pairs=6", output, StringComparison.Ordinal);

        var read = BarRequestFile.Read(RequestFile, Day(11, 24));
        Assert.Null(read.Problem);
        var items = read.Request!.Items.ToDictionary(i => i.Symbol, i => i.Dates.ToArray());
        Assert.Equal([A, B, C, D], items.Keys.Order(StringComparer.Ordinal));
        Assert.Equal([Day(11, 18)], items[A]);               // 11-20: no volume, 11-21: not in the feed
        Assert.Equal([Day(11, 20), Day(11, 21)], items[B]);  // 11-18: bars already there
        Assert.Equal([Day(11, 18), Day(11, 20)], items[C]);  // 11-21: bars already there
        Assert.Equal([Day(11, 21)], items[D]);
        Assert.Equal(new DateTimeOffset(2025, 11, 24, 9, 0, 0, TimeSpan.FromHours(9)), read.Request.CreatedAt);

        // The same bytes kept under state/, and the same check through the command line.
        Assert.Equal(File.ReadAllBytes(RequestFile), File.ReadAllBytes(Path.Combine(Folder, BarsRequest.HistoryPath("20251124-090000"))));
        var verify = await Run("bar-request", "verify", RequestFile);
        Assert.Equal(0, verify.ExitCode);
        Assert.Equal("ok id=20251124-090000 symbols=4 pairs=6", verify.Output.Trim());
    }

    [Fact]
    public async Task BarsRequest_OnACsatDay_ListsAFileCutAt1530_AndLeavesAWholeDayOut()
    {
        // 2025-11-13 is a CSAT day (KrxSessionDays: 10:00~16:30), 11-12 an ordinary one. The feed of 11-11 watches A, B, C.
        PlaceDays([Day(11, 12), Day(11, 13)]);
        WriteFeed(Day(11, 11), A, B, C);
        var store = new MinuteBarStore(Data);
        static Stonk.Core.Models.MinuteBar[] Until(string symbol, DateOnly day, int hour, int minute) =>
        [
            new(symbol, day, new TimeOnly(10, 0), 100m, 101m, 99m, 100m, 10),
            new(symbol, day, new TimeOnly(hour, minute), 100m, 101m, 99m, 100m, 10)
        ];
        store.Write(Day(11, 13), A, "toss-candles", Until(A, Day(11, 13), 15, 30)); // the old server's cut
        store.Write(Day(11, 13), B, "toss-candles", Until(B, Day(11, 13), 16, 30)); // the whole day
        store.Write(Day(11, 12), A, "toss-candles", Until(A, Day(11, 12), 11, 0));  // an ordinary day: any file counts

        var (code, output, error) = await Run("mf-history", "bars-request");

        Assert.True(code == 0, output + error);
        Assert.Contains("분봉이 있음 2, 그날 거래량 0(거래정지 등) 0, 빠짐 4", output, StringComparison.Ordinal);
        Assert.Contains("빠짐 가운데 1개는 파일이 있지만 16:30 마감인 수능 날에 15:30에서 끊긴 것", output, StringComparison.Ordinal);
        var items = BarRequestFile.Read(RequestFile, Day(11, 24)).Request!.Items.ToDictionary(i => i.Symbol, i => i.Dates.ToArray());
        Assert.Equal([Day(11, 13)], items[A]);
        Assert.Equal([Day(11, 12)], items[B]);
        Assert.Equal([Day(11, 12), Day(11, 13)], items[C]);
    }

    [Fact]
    public async Task BarsRequest_TheListHoldsCodesAndDatesOnly_NoKeysNoPricesNoRanks()
    {
        PlaceFolder();
        Assert.Equal(0, (await Run("mf-history", "bars-request")).ExitCode);

        var bytes = File.ReadAllBytes(RequestFile);
        var text = Encoding.UTF8.GetString(bytes);
        foreach (var forbidden in new[] { FakeDartKey, FakeDataGoKey, Close, MarketCap, Volume, "1000000000000", "8000000000000", "가상회사", "rank", "KOSPI" })
        {
            Assert.DoesNotContain(forbidden, text, StringComparison.Ordinal);
        }

        using var json = JsonDocument.Parse(bytes);
        Assert.Equal(["format", "version", "requestId", "createdAt", "items"], json.RootElement.EnumerateObject().Select(p => p.Name));
        foreach (var item in json.RootElement.GetProperty("items").EnumerateArray())
        {
            Assert.Equal(["symbol", "dates"], item.EnumerateObject().Select(p => p.Name));
            Assert.Matches("^[0-9]{6}$", item.GetProperty("symbol").GetString());
            Assert.All(item.GetProperty("dates").EnumerateArray(), d => Assert.Matches("^[0-9]{4}-[0-9]{2}-[0-9]{2}$", d.GetString()));
        }
    }

    [Fact]
    public async Task BarsRequest_TopNAndRange_NarrowTheList_AndRunningTwiceWritesTheSameBytes()
    {
        PlaceFolder();
        Assert.Equal(0, (await Run("mf-history", "bars-request", "--top-n", "1", "--from", "2025-11-20")).ExitCode);
        var first = File.ReadAllBytes(RequestFile);
        Assert.Equal(0, (await Run("mf-history", "bars-request", "--top-n", "1", "--from", "2025-11-20")).ExitCode);
        Assert.Equal(first, File.ReadAllBytes(RequestFile));

        // 11-20: A (no volume); 11-21: B.
        var request = BarRequestFile.Read(RequestFile, Day(11, 24)).Request!;
        Assert.Equal(B, Assert.Single(request.Items).Symbol);
        Assert.Equal([Day(11, 21)], request.Items[0].Dates);
    }

    [Fact]
    public async Task BarsRequest_WithoutFeedsOrPriceFolder_IsAUsageError_AndWritesNothing()
    {
        Assert.Equal(2, (await Run("mf-history", "bars-request")).ExitCode);
        PlaceFolder();
        Directory.Delete(Data, recursive: true);
        var (code, _, error) = await Run("mf-history", "bars-request");
        Assert.Equal(2, code);
        Assert.Contains("시세 폴더", error, StringComparison.Ordinal);
        Assert.Equal(2, (await Run("mf-history", "bars-request", "--top-n", "0")).ExitCode);
        Assert.False(File.Exists(RequestFile));
    }

    // ---- step 12: the server's status file, bars-coverage ----

    /// <summary>
    /// The server's answers for the six missing pairs of <see cref="PlaceFolder"/> but one (D on 11-21 is in no list),
    /// and C on 11-21 marked as added by an extra archive in that day's import.json.
    /// </summary>
    private void PlaceStatus()
    {
        var path = ExtraStatus.PathIn(Archives);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, $$"""
            {
              "format": "stonk-extra-status",
              "version": 1,
              "updatedAt": "2025-11-23T20:00:00Z",
              "requestId": "20251122-090000",
              "totals": { "fetched": 1 },
              "pairs": [
                { "symbol": "{{A}}", "date": "2025-11-18", "status": "unknown-symbol" },
                { "symbol": "{{B}}", "date": "2025-11-20", "status": "no-bars" },
                { "symbol": "{{B}}", "date": "2025-11-21", "status": "fetched" },
                { "symbol": "{{C}}", "date": "2025-11-18", "status": "failed", "attempts": 5 },
                { "symbol": "{{C}}", "date": "2025-11-20", "status": "on-server" },
                { "symbol": "{{C}}", "date": "2025-11-21", "status": "fetched" }
              ]
            }
            """);
        File.WriteAllText(Path.Combine(Data, "2025-11-21", "import.json"), $$"""
            { "extras": [ { "archive": "stonk-extra-2025-11-21-01.tar.gz", "sha256": "00", "symbols": ["{{C}}"] } ] }
            """);
    }

    [Fact]
    public async Task BarsRequest_LeavesOutThePairsTheServerSaysTheBrokerDoesNotHave()
    {
        PlaceFolder();
        PlaceStatus();

        var (code, output, error) = await Run("mf-history", "bars-request");

        Assert.True(code == 0, output + error);
        Assert.Contains("토스에 없다고 한 것(봉 없음, 없는 종목) 2개는 뺐습니다 (상태 파일의 목록 20251122-090000)", output, StringComparison.Ordinal);
        Assert.Contains("목록: 종목 3개, 쌍 4개", output, StringComparison.Ordinal);
        var items = BarRequestFile.Read(RequestFile, Day(11, 24)).Request!.Items.ToDictionary(i => i.Symbol, i => i.Dates.ToArray());
        Assert.False(items.ContainsKey(A));                 // unknown-symbol
        Assert.Equal([Day(11, 21)], items[B]);              // 11-20: no-bars
        Assert.Equal([Day(11, 18), Day(11, 20)], items[C]); // failed and on-server stay
        Assert.Equal([Day(11, 21)], items[D]);

        // A status file that is not one is reported and not used: nothing is left out.
        File.WriteAllText(ExtraStatus.PathIn(Archives), """{ "format": "something-else", "version": 1, "pairs": [] }""");
        var bad = await Run("mf-history", "bars-request");
        Assert.Equal(0, bad.ExitCode);
        Assert.Contains("쓰지 않습니다", bad.Output, StringComparison.Ordinal);
        Assert.Contains("목록: 종목 4개, 쌍 6개", bad.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task BarsCoverage_SortsEveryWatchedPair_AndWritesTheReport()
    {
        PlaceFolder();

        // Before the server has answered anything: every missing pair is still to come.
        var before = await Run("mf-history", "bars-coverage");
        Assert.True(before.ExitCode == 0, before.Output + before.Error);
        Assert.Contains("서버의 상태 파일이 없습니다", before.Output, StringComparison.Ordinal);
        Assert.Contains("남은 것 6개", before.Output, StringComparison.Ordinal);

        PlaceStatus();
        var (code, output, error) = await Run("mf-history", "bars-coverage");
        Assert.True(code == 0, output + error);
        Assert.Contains("종목·날 9개", output, StringComparison.Ordinal);
        Assert.Contains("남은 것 4개", output, StringComparison.Ordinal);

        var report = File.ReadAllText(Path.Combine(Folder, BarsCoverage.ReportPath));
        foreach (var (kind, count) in new[]
                 {
                     (BarsCoverage.Kind.InDaily, 1), (BarsCoverage.Kind.Extra, 1), (BarsCoverage.Kind.Halted, 1),
                     (BarsCoverage.Kind.NoBars, 1), (BarsCoverage.Kind.UnknownSymbol, 1), (BarsCoverage.Kind.FetchedNotAdded, 1),
                     (BarsCoverage.Kind.OnServer, 1), (BarsCoverage.Kind.Failed, 1), (BarsCoverage.Kind.Pending, 1)
                 })
        {
            Assert.Contains($"| {BarsCoverage.Label(kind)} | {count} | 11.1% |", report, StringComparison.Ordinal);
        }

        Assert.Contains("| 합 | 9 | 100.0% |", report, StringComparison.Ordinal);
        Assert.Contains("목록 20251122-090000, 서버가 쓴 때 2025-11-23T20:00:00Z", report, StringComparison.Ordinal);
        Assert.Contains($"- {A}: 1일 (2025-11-18)", report, StringComparison.Ordinal);
        foreach (var forbidden in new[] { FakeDartKey, FakeDataGoKey, Close, MarketCap })
        {
            Assert.DoesNotContain(forbidden, report, StringComparison.Ordinal);
        }
    }

    // ---- the shared check ----

    private static readonly DateOnly Today = new(2026, 12, 20);

    private static string Json(string items = """[{ "symbol": "005930", "dates": ["2023-03-02", "2023-03-03"] }]""", string extra = "") => $$"""
        {
          "format": "stonk-bar-request",
          "version": 1,
          "requestId": "20261220-090000",
          "createdAt": "2026-12-20T09:00:00+09:00",{{extra}}
          "items": {{items}}
        }
        """;

    private static string? Problem(string json) => BarRequestFile.Parse(Encoding.UTF8.GetBytes(json), Today).Problem;

    [Fact]
    public void Check_AcceptsAWellFormedList_AndAnEmptyOne()
    {
        var read = BarRequestFile.Parse(Encoding.UTF8.GetBytes(Json()), Today);
        Assert.Null(read.Problem);
        Assert.Equal("ok id=20261220-090000 symbols=1 pairs=2", BarRequestFile.Describe(read));
        Assert.Null(Problem(Json(items: "[]")));
    }

    [Theory]
    [InlineData("""[{ "symbol": "005930", "dates": ["2023-03-02"], "close": 70000 }]""", "unknown field(s) close")]
    [InlineData("""[{ "symbol": "5930", "dates": ["2023-03-02"] }]""", "6-character")]
    [InlineData("""[{ "symbol": "005930", "dates": ["2023-03-02"] }, { "symbol": "005930", "dates": ["2023-03-03"] }]""", "twice")]
    [InlineData("""[{ "symbol": "005930", "dates": ["2023-03-02", "2023-03-02"] }]""", "twice")]
    [InlineData("""[{ "symbol": "005930", "dates": ["2022-11-22"] }]""", "before 2022-11-23")]
    [InlineData("""[{ "symbol": "005930", "dates": ["2026-12-20"] }]""", "not before today")]
    [InlineData("""[{ "symbol": "005930", "dates": ["2023-3-2"] }]""", "YYYY-MM-DD")]
    [InlineData("""[{ "symbol": "005930", "dates": [] }]""", "non-empty")]
    [InlineData("""[{ "symbol": "005930", "symbol": "000660", "dates": ["2023-03-02"] }]""", "twice")]
    public void Check_RefusesBadItems(string items, string expected) =>
        Assert.Contains(expected, Problem(Json(items: items)), StringComparison.Ordinal);

    [Fact]
    public void Check_RefusesUnknownFieldsFormatsAndVersions_TooManyPairs_AndTooManyBytes()
    {
        Assert.Contains("unknown field(s) key", Problem(Json(extra: "\n  \"key\": \"x\",")), StringComparison.Ordinal);
        Assert.Contains("format must be", Problem(Json().Replace("stonk-bar-request", "stonk-recipe", StringComparison.Ordinal)), StringComparison.Ordinal);
        Assert.Contains("version 2 is not known", Problem(Json().Replace("\"version\": 1", "\"version\": 2", StringComparison.Ordinal)), StringComparison.Ordinal);
        Assert.Contains("not valid JSON", Problem("{ not json"), StringComparison.Ordinal);

        // 50,001 pairs: 1,001 symbols of 50 days, minus 49.
        var days = Enumerable.Range(0, 50).Select(i => BarRequestFile.FirstDay.AddDays(i)).ToArray();
        var many = new Stonk.Core.MarketData.BarRequest("many", DateTimeOffset.UnixEpoch,
            Enumerable.Range(0, 1001).Select(i => new BarRequestItem($"{100000 + i}", i == 0 ? days[..1] : days)).ToList());
        Assert.Equal(50_001, many.PairCount);
        var bytes = BarRequestFile.Serialize(many);
        Assert.True(bytes.Length < BarRequestFile.MaxBytes);
        Assert.Contains("more than 50000", BarRequestFile.Parse(bytes, Today).Problem, StringComparison.Ordinal);

        var big = new byte[BarRequestFile.MaxBytes + 1];
        Assert.Contains("larger than", BarRequestFile.Parse(big, Today).Problem, StringComparison.Ordinal);
    }

    [Fact]
    public void Serialize_ThenParse_GivesTheSameList()
    {
        var request = new Stonk.Core.MarketData.BarRequest("20261220-090000", new DateTimeOffset(2026, 12, 20, 9, 0, 0, TimeSpan.FromHours(9)),
        [
            new BarRequestItem("000660", [new DateOnly(2023, 3, 3), new DateOnly(2023, 3, 2)]),
            new BarRequestItem("00088K", [new DateOnly(2024, 1, 2)])
        ]);
        var read = BarRequestFile.Parse(BarRequestFile.Serialize(request), Today);
        Assert.Null(read.Problem);
        Assert.Equal(request.RequestId, read.Request!.RequestId);
        Assert.Equal(request.CreatedAt, read.Request.CreatedAt);
        Assert.Equal(["000660", "00088K"], read.Request.Items.Select(i => i.Symbol));
        Assert.Equal([new DateOnly(2023, 3, 2), new DateOnly(2023, 3, 3)], read.Request.Items[0].Dates);
    }

    [Fact]
    public void VerifyCommand_MissingFileAndUsage()
    {
        var output = new StringWriter();
        Assert.Equal(1, BarRequestVerifyCommand.Run(["verify", Path.Combine(_root, "none.json")], output, new StringWriter(), _time));
        Assert.StartsWith("refused: no bar request file", output.ToString(), StringComparison.Ordinal);
        Assert.Equal(2, BarRequestVerifyCommand.Run(["verify"], new StringWriter(), new StringWriter(), _time));
    }

    /// <summary>
    /// Step 10: the server's worker (<c>Stonk.Worker bar-request verify</c>, run by deploy/linux/stonk-bar-request-fetch)
    /// prints the same line and exits with the same code as the research tool, for good and bad lists alike.
    /// </summary>
    [Fact]
    public void WorkerVerify_SaysWhatTheResearchToolSays()
    {
        Directory.CreateDirectory(_root);
        var files = new[]
        {
            Json(),
            Json(items: "[]"),
            Json(items: """[{ "symbol": "005930", "dates": ["2022-11-22"] }]"""),
            Json(items: """[{ "symbol": "005930", "dates": ["2025-11-24"] }]"""), // _time's Korean today
            Json(extra: "\n  \"key\": \"x\","),
            "{ not json",
            new string(' ', BarRequestFile.MaxBytes + 1),
        }.Select((text, i) =>
        {
            var path = Path.Combine(_root, $"request-{i}.json");
            File.WriteAllText(path, text);
            return path;
        }).Append(Path.Combine(_root, "missing.json")).ToArray();

        foreach (var path in files)
        {
            var workerOut = new StringWriter();
            var workerCode = WorkerBarRequestCommand.Run(["verify", path], workerOut, new StringWriter(), _time);
            var ourOut = new StringWriter();
            var ourCode = BarRequestVerifyCommand.Run(["verify", path], ourOut, new StringWriter(), _time);
            Assert.Equal(ourCode, workerCode);
            Assert.Equal(ourOut.ToString(), workerOut.ToString());
        }

        var first = new StringWriter();
        Assert.Equal(WorkerBarRequestCommand.ExitOk, WorkerBarRequestCommand.Run(["verify", files[0]], first, new StringWriter(), _time));
        Assert.StartsWith("ok id=20261220-090000 symbols=1 pairs=2", first.ToString(), StringComparison.Ordinal);
        var refused = new StringWriter();
        Assert.Equal(WorkerBarRequestCommand.ExitNotUsable, WorkerBarRequestCommand.Run(["verify", files[2]], refused, new StringWriter(), _time));
        Assert.StartsWith("refused: ", refused.ToString(), StringComparison.Ordinal);
        Assert.Equal(WorkerBarRequestCommand.ExitUsage, WorkerBarRequestCommand.Run(["verify"], new StringWriter(), new StringWriter(), _time));
        Assert.Equal(WorkerBarRequestCommand.ExitUsage, WorkerBarRequestCommand.Run(["check", files[0]], new StringWriter(), new StringWriter(), _time));
    }
}
