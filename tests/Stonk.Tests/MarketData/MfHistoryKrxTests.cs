using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Stonk.Backtest;
using Stonk.Backtest.Cli;
using Stonk.Backtest.Cli.MfHistory;
using Stonk.Tests.TestDoubles;

namespace Stonk.Tests.MarketData;

/// <summary>
/// <c>stonk-research mf-history fetch --krx</c> (docs/magic-formula-history.md, "KRX 일별매매정보"): the KRX Open API
/// daily trading files the research PC keeps, read with no call into data.go.kr's shape, the report stonk#120 asks
/// for, data.go.kr first where both have a day, and <c>build</c> making the same ranking from them as from data.go.kr.
/// The file layout is the Open API's published one, assumed until the operations team confirms it. All companies,
/// codes and numbers are made up.
/// </summary>
public sealed class MfHistoryKrxTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"stonk-mf-krx-{Guid.NewGuid():N}");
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

    private string KrxFolder => Path.Combine(_root, "krx-daily");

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
        File.WriteAllText(ConfigPath, $$"""{"mfHistory": {{JsonSerializer.Serialize(Folder)}}, "mfHistoryKrxDaily": {{JsonSerializer.Serialize(KrxFolder)}}}""");
        var output = new StringWriter();
        var error = new StringWriter();
        var code = await ResearchCommandLine.RunAsync(["mf-history", .. args], output, error, Environment(), Ct);
        return (code, output.ToString(), error.ToString());
    }

    private void WriteKrx(KrxMarket market, DateOnly day, string json)
    {
        var path = market.FileOf(KrxFolder, day);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, json);
    }

    private static string Rows(params object[] rows) => JsonSerializer.Serialize(new Dictionary<string, object> { ["OutBlock_1"] = rows });

    private static object Row(DateOnly day, string code, string name, string close, string cap, string shares) => new Dictionary<string, string>
    {
        ["BAS_DD"] = day.ToString("yyyyMMdd"),
        ["ISU_CD"] = code,
        ["ISU_NM"] = name,
        ["MKT_NM"] = "KOSPI",
        ["TDD_CLSPRC"] = close,
        ["FLUC_RT"] = "0.50",
        ["MKTCAP"] = cap,
        ["LIST_SHRS"] = shares
    };

    // ---- reading one file ----

    [Fact]
    public void Read_TheOpenApisForm_NumbersWithCommas_ShortCodeOrIsin()
    {
        var file = KrxDailyFile.Read(Encoding.UTF8.GetBytes("""
            {"OutBlock_1": [
              {"BAS_DD": "20191230", "ISU_CD": "100000", "ISU_NM": "가상전자", "TDD_CLSPRC": "55,800", "FLUC_RT": "-0.71", "MKTCAP": "333,114,445,700,000", "LIST_SHRS": "5,969,782,550"},
              {"BAS_DD": "20191230", "ISU_CD": "KR7100010003", "ISU_NM": "가상화학", "TDD_CLSPRC": 1200, "MKTCAP": 12000000000, "LIST_SHRS": 10000000},
              {"BAS_DD": "20191230", "ISU_CD": "A100025", "ISU_NM": "가상화학우", "TDD_CLSPRC": "-", "MKTCAP": "", "LIST_SHRS": "0"},
              {"BAS_DD": "20191230", "ISU_CD": "900100", "ISU_NM": "가상차이나", "TDD_CLSPRC": "1,000", "MKTCAP": "1,000", "LIST_SHRS": "1"},
              {"BAS_DD": "20191230", "ISU_NM": "코드 없음"}
            ]}
            """));

        Assert.Equal("OutBlock_1", file.OuterKey);
        Assert.Equal(4, file.Rows.Count);
        Assert.Equal(1, file.Skipped);
        Assert.Contains("MKTCAP", file.Fields);

        var a = file.Rows[0];
        Assert.Equal(("100000", 55_800L, 333_114_445_700_000L, 5_969_782_550L, -0.71m), (a.Code, a.Close!.Value, a.MarketCap!.Value, a.ListedShares!.Value, a.ChangePercent!.Value));
        Assert.Null(a.Isin);
        Assert.False(a.Foreign);

        var b = file.Rows[1];
        Assert.Equal(("100010", "KR7100010003", 12_000_000_000L), (b.Code, b.Isin, b.MarketCap!.Value));

        var c = file.Rows[2];
        Assert.Equal("100025", c.Code);
        Assert.Null(c.Close);
        Assert.Null(c.MarketCap);
        Assert.Equal(0L, c.ListedShares);

        Assert.True(file.Rows[3].Foreign);
    }

    [Theory]
    [InlineData("""{"OutBlock_1": []}""")]
    [InlineData("""{}""")]
    [InlineData("""[]""")]
    [InlineData("")]
    [InlineData("""{"respCode": "200"}""")]
    public void Read_AClosedDay_HasNoRows_WhicheverShapeItTakes(string json)
    {
        Assert.Empty(KrxDailyFile.Read(Encoding.UTF8.GetBytes(json)).Rows);
    }

    [Fact]
    public void Read_AnotherOuterKeyOrABareArray_IsTakenToo()
    {
        Assert.Single(KrxDailyFile.Read(Encoding.UTF8.GetBytes("""{"block1": [{"ISU_CD": "100000", "MKTCAP": "1"}]}""")).Rows);
        Assert.Single(KrxDailyFile.Read(Encoding.UTF8.GetBytes("""[{"ISU_CD": "100000", "MKTCAP": "1"}]""")).Rows);
    }

    [Fact]
    public void Merge_DataGoFirstFrom2020_AndOnAnyDayItHasRows_KrxFillsTheRest()
    {
        var dataGo = new Dictionary<string, MarketDay>
        {
            ["2019-12-27"] = MarketDay.ClosedDay(10),           // data.go.kr's empty answer before its first day
            ["2019-12-30"] = new() { KospiRows = 5 },            // data.go.kr has rows: it stands
            ["2020-01-02"] = new() { KospiRows = 7 }
        };
        var krx = new Dictionary<string, MarketDay>
        {
            ["2019-12-26"] = new() { KospiRows = 1, Source = MarketDay.SourceKrx },
            ["2019-12-27"] = new() { KospiRows = 2, Source = MarketDay.SourceKrx },
            ["2019-12-30"] = new() { KospiRows = 3, Source = MarketDay.SourceKrx },
            ["2020-01-02"] = new() { KospiRows = 4, Source = MarketDay.SourceKrx }
        };

        var merged = PriceDays.Merge(dataGo, krx);
        Assert.Equal(MarketDay.SourceKrx, merged["2019-12-26"].Source);
        Assert.Equal(MarketDay.SourceKrx, merged["2019-12-27"].Source);
        Assert.Null(merged["2019-12-30"].Source);
        Assert.Null(merged["2020-01-02"].Source);
        Assert.Equal(Path.Combine("derived", "krx", "stock-price", "2019", "20191226.json.gz"),
            PriceDays.PathOf(DataGoApi.StockPrice, D(2019, 12, 26), merged["2019-12-26"]));
        Assert.Equal(DataGoApi.StockPrice.RawPath(D(2019, 12, 30)), PriceDays.PathOf(DataGoApi.StockPrice, D(2019, 12, 30), merged["2019-12-30"]));
    }

    // ---- fetch --krx ----

    /// <summary>
    /// 2019-12-23 to 2019-12-27: the 25th closed; 100000 a big common share with its preferred share; 100010 delisted
    /// after the 24th; 900100 a foreign company; one blank MKTCAP and one zero LIST_SHRS; KOSDAQ's 200000 every day.
    /// data.go.kr also has the 24th (one close differs).
    /// </summary>
    private void PlaceKrx()
    {
        const string Big = "1,000,000,000,000";
        for (var day = D(2019, 12, 23); day <= D(2019, 12, 27); day = day.AddDays(1))
        {
            if (day == D(2019, 12, 25))
            {
                WriteKrx(KrxMarket.Kospi, day, """{"OutBlock_1": []}""");
                WriteKrx(KrxMarket.Kosdaq, day, """{"OutBlock_1": []}""");
                continue;
            }

            var kospi = new List<object>
            {
                Row(day, "100000", "가상전자", "50,000", Big, "20,000,000"),
                Row(day, "100005", "가상전자우", "40,000", "40,000,000,000", "1,000,000"),
                Row(day, "900100", "가상차이나", "1,000", Big, "1,000,000,000")
            };
            if (day <= D(2019, 12, 24))
            {
                kospi.Add(Row(day, "100010", "가상폐지", "5,000", "600,000,000,000", day == D(2019, 12, 23) ? "0" : "120,000,000"));
            }

            WriteKrx(KrxMarket.Kospi, day, Rows([.. kospi]));
            WriteKrx(KrxMarket.Kosdaq, day, Rows(Row(day, "200000", "가상바이오", "10,000", day == D(2019, 12, 26) ? "" : "10,000,000,000", "1,000,000")));
        }

        // data.go.kr has 2019-12-24 too.
        var store = Store();
        var dataGoDay = D(2019, 12, 24);
        var prices = JsonSerializer.SerializeToUtf8Bytes(new
        {
            response = new
            {
                body = new
                {
                    items = new
                    {
                        item = new[]
                        {
                            new { srtnCd = "100000", isinCd = "KR7100000003", itmsNm = "가상전자", mrktCtg = "KOSPI", clpr = "50100", mrktTotAmt = "1000000000000", lstgStCnt = "20000000" },
                            new { srtnCd = "200000", isinCd = "KR7200000002", itmsNm = "가상바이오", mrktCtg = "KOSDAQ", clpr = "10000", mrktTotAmt = "10000000000", lstgStCnt = "1000000" }
                        }
                    }
                }
            }
        });
        store.WriteGzipAtomic(DataGoApi.StockPrice.RawPath(dataGoDay), prices);
        store.WriteAtomic(MarketFetch.SummaryPath, JsonSerializer.SerializeToUtf8Bytes(
            new Dictionary<string, MarketDay> { ["2019-12-24"] = new() { KospiRows = 1, KosdaqRows = 1 } },
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
    }

    [Fact]
    public async Task FetchKrx_WritesEveryDayInDataGosShape_AndTheReportCountsWhatStonk120Asks()
    {
        PlaceKrx();
        var (code, output, error) = await Run("fetch", "--krx", "--from", "2019-12-23", "--to", "2019-12-27");
        Assert.True(code == 0, output + error);

        var store = Store();
        var krxDays = PriceDays.ReadKrxSummaries(store)!;
        Assert.Equal(5, krxDays.Count);
        Assert.True(krxDays["2019-12-25"].Closed);
        Assert.All(krxDays.Values, d => Assert.Equal(MarketDay.SourceKrx, d.Source));
        Assert.Equal(["100000", "100010"], krxDays["2019-12-23"].BigCommons); // the preferred share and the foreign company are not commons
        Assert.Equal(["900100"], krxDays["2019-12-23"].BigForeign);
        Assert.Equal(4, krxDays["2019-12-23"].KospiRows);
        Assert.Equal(1, krxDays["2019-12-23"].KosdaqRows);

        // The converted answer reads as data.go.kr's does.
        var rows = DataGoRows.Read(store.ReadGzip(PriceDays.KrxPath(DataGoApi.StockPrice, D(2019, 12, 23))));
        var samsung = rows.Single(r => r["srtnCd"] == "100000");
        Assert.Equal(("KOSPI", "50000", "1000000000000", "20000000"), (samsung["mrktCtg"], samsung["clpr"], samsung["mrktTotAmt"], samsung["lstgStCnt"]));
        var listed = DataGoRows.Read(store.ReadGzip(PriceDays.KrxPath(DataGoApi.ListedInfo, D(2019, 12, 23))));
        Assert.DoesNotContain(listed, r => r["srtnCd"] == "A100005"); // preferred shares are left out, as data.go.kr does
        Assert.Contains(listed, r => r["srtnCd"] == "A100010");

        // The merged days: data.go.kr's 24th stands; KRX fills the others.
        var merged = PriceDays.ReadSummaries(store)!;
        Assert.Null(merged["2019-12-24"].Source);
        Assert.Equal(MarketDay.SourceKrx, merged["2019-12-23"].Source);

        var report = File.ReadAllText(Path.Combine(Folder, KrxImport.ReportPath));
        Assert.Contains("- 넣은 날: 거래일 4, 휴장일(두 시장 다 빈 결과) 1. 넣지 못한 날 (한 시장이라도 파일이 없거나 못 읽음) 0", report);
        Assert.Contains("| 파일 | 5 | 5 |", report);
        Assert.Contains("| 빈 결과 파일 (휴장일) | 1 | 1 |", report);
        Assert.Contains("| 종목 수 (범위 안 한 번이라도) | 4 | 1 |", report);
        Assert.Contains("| 마지막 날에 없는 종목 (그사이 상장폐지 등) | 1 | 0 |", report);
        Assert.Contains("| `MKTCAP` 빈칸 / 0 | 0 / 0 | 1 / 0 |", report);
        Assert.Contains("| `LIST_SHRS` 빈칸 / 0 | 0 / 1 | 0 / 0 |", report);
        Assert.Contains("| U 가운데 마지막 거래일에 없는 회사 | 1 |", report);
        Assert.Contains("| 바깥 키 | `OutBlock_1` | `OutBlock_1` |", report);
        Assert.Contains("`MKTCAP`", report);
        Assert.Contains("`state/symbol-map.json`이 아직 없습니다", report);

        // The day both have: compared, data.go.kr used.
        Assert.Contains("| 2019-12-24 | 3 | 0 | 2 | 1 | 0 | 0 |", report);
        Assert.Contains("data.go.kr와 겹친 날 1일", output);

        // Nothing of the values: no close, no cap.
        Assert.DoesNotContain("50,000", report);
        Assert.DoesNotContain("1,000,000,000,000", report);
    }

    [Fact]
    public async Task FetchKrx_CountsUTiedAndNotTiedToDart_FromTheSymbolMap()
    {
        PlaceKrx();
        Store().WriteAtomic(DartCompanies.SymbolMapPath, Encoding.UTF8.GetBytes("""
            {"version": 1, "entries": [
              {"code": "100000", "firstDay": "2019-12-23", "lastDay": "2019-12-27", "corpCode": "00000001"},
              {"code": "100010", "firstDay": "2019-12-23", "lastDay": "2019-12-24", "unlinked": "법인등록번호가 맞는 DART 회사가 없음"}
            ]}
            """));
        var (code, output, error) = await Run("fetch", "--krx", "--from", "2019-12-23", "--to", "2019-12-27");
        Assert.True(code == 0, output + error);

        var report = File.ReadAllText(Path.Combine(Folder, KrxImport.ReportPath));
        Assert.Contains("| 이음 | 1 |", report);
        Assert.Contains("| **잇지 못함** | **1** |", report);
        Assert.Contains("| 아직 보지 않음 (`fetch --dart-companies`를 다시 돌릴 것) | 0 |", report);
    }

    [Fact]
    public async Task FetchKrx_AMissingOrUnreadableFile_LeavesTheDayOut_AndFails()
    {
        PlaceKrx();
        File.Delete(KrxMarket.Kosdaq.FileOf(KrxFolder, D(2019, 12, 26)));
        File.WriteAllText(KrxMarket.Kospi.FileOf(KrxFolder, D(2019, 12, 27)), "{not json");
        var (code, output, _) = await Run("fetch", "--krx", "--from", "2019-12-23", "--to", "2019-12-27");
        Assert.Equal(BacktestCommandLine.ExitFailed, code);
        Assert.Contains("넣지 못한 날 2", output);

        var krxDays = PriceDays.ReadKrxSummaries(Store())!;
        Assert.False(krxDays.ContainsKey("2019-12-26"));
        Assert.False(krxDays.ContainsKey("2019-12-27"));
        var report = File.ReadAllText(Path.Combine(Folder, KrxImport.ReportPath));
        Assert.Contains("- 못 읽은 파일 `stk_bydd_trd/20191227.json`", report);
    }

    [Fact]
    public async Task FetchKrx_WithoutAFolder_SaysWhereToSetIt()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(ConfigPath)!);
        File.WriteAllText(ConfigPath, $$"""{"mfHistory": {{JsonSerializer.Serialize(Folder)}}}""");
        var output = new StringWriter();
        var error = new StringWriter();
        var code = await ResearchCommandLine.RunAsync(["mf-history", "fetch", "--krx"], output, error, Environment(), Ct);
        Assert.Equal(BacktestCommandLine.ExitUsage, code);
        Assert.Contains("mfHistoryKrxDaily", error.ToString());
    }

    // ---- build from KRX days ----

    /// <summary>The build tests' data.go.kr days written out as KRX files (KOSPI; the small company on KOSDAQ).</summary>
    private void KrxFromDataGo(DateOnly from, DateOnly to)
    {
        var store = Store();
        for (var day = from; day <= to; day = day.AddDays(1))
        {
            if (day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
            {
                continue;
            }

            var rows = DataGoRows.Read(store.ReadGzip(DataGoApi.StockPrice.RawPath(day)));
            static string Commas(string text) => long.Parse(text).ToString("N0", System.Globalization.CultureInfo.InvariantCulture);
            object ToKrx(Dictionary<string, string> r) => Row(day, r["srtnCd"], r["itmsNm"], Commas(r["clpr"]), Commas(r["mrktTotAmt"]), Commas(r["lstgStCnt"]));
            WriteKrx(KrxMarket.Kospi, day, Rows([.. rows.Where(r => r["srtnCd"] != "999990").Select(ToKrx)]));
            WriteKrx(KrxMarket.Kosdaq, day, Rows([.. rows.Where(r => r["srtnCd"] == "999990").Select(ToKrx)]));
        }
    }

    private static JsonNode WithoutSourceDocId(byte[] feed)
    {
        var node = JsonNode.Parse(feed)!;
        node.AsObject().Remove("sourceDocId");
        return node;
    }

    [Fact]
    public async Task Build_FromKrxDays_RanksAsFromDataGo_MarksTheFeedKrx_AndDropsTheSurvivorsMark()
    {
        MfHistoryBuildTests.PlaceFolder(Store());
        var (code, output, error) = await Run("build", "--from", "2025-11-10", "--to", "2025-11-21");
        Assert.True(code == 0, output + error);
        var feedsFolder = Path.Combine(Folder, "feeds");
        var fromDataGo = Directory.GetFiles(feedsFolder, "*.json").ToDictionary(f => Path.GetFileName(f)!, File.ReadAllBytes);

        // The same days as KRX files only: no data.go.kr at all.
        KrxFromDataGo(D(2025, 11, 10), D(2025, 11, 21));
        Directory.Delete(Path.Combine(Folder, "raw", "datago"), recursive: true);
        File.Delete(Path.Combine(Folder, MarketFetch.SummaryPath));
        Directory.Delete(feedsFolder, recursive: true);
        Directory.CreateDirectory(feedsFolder);

        // Two feeds made from today's listed shares only, as the survivors' path would mark them.
        void Marked(string day)
        {
            var feed = JsonNode.Parse(fromDataGo["2025-11-17.json"])!;
            feed["asOfDate"] = day;
            feed["generatedAt"] = day + "T23:59:00+09:00";
            feed["sourceDocId"] = $"stonk-mf-history-{day.Replace("-", string.Empty)}-build3-dart-accounts-1-survivors";
            File.WriteAllText(Path.Combine(feedsFolder, day + ".json"), feed.ToJsonString());
        }

        Marked("2025-11-17");
        Marked("2019-12-31");

        (code, output, error) = await Run("fetch", "--krx", "--from", "2025-11-10", "--to", "2025-11-21");
        Assert.True(code == 0, output + error);
        // 2019-12-30, 2019-12-31 and 2020-01-01: before data.go.kr's first day, and KRX has no file for them.
        (code, output, error) = await Run("build", "--from", "2019-12-30", "--to", "2025-11-21");
        Assert.True(code == 0, output + error);

        foreach (var (name, bytes) in fromDataGo)
        {
            var krx = File.ReadAllBytes(Path.Combine(feedsFolder, name));
            Assert.True(JsonNode.DeepEquals(WithoutSourceDocId(bytes), WithoutSourceDocId(krx)), name);
            var id = JsonNode.Parse(krx)!["sourceDocId"]!.GetValue<string>();
            Assert.EndsWith("-krx", id);
            Assert.DoesNotContain("-survivors", id);
        }

        Assert.False(File.Exists(Path.Combine(feedsFolder, "2025-11-19.json"))); // the closed day

        var day = File.ReadAllText(Path.Combine(Folder, "reports", "mf-history-2025-11-17.md"));
        Assert.Contains("- 시세: KRX 일별매매정보 (그날의 전 종목, 상장폐지 회사 포함: 생존 편향 표시 없음)", day);

        var summary = File.ReadAllText(Path.Combine(Folder, HistoryBuild.ReportPath));
        Assert.Contains("- 시세 출처: 쓴 피드 가운데 data.go.kr 0, KRX 일별매매정보 9", summary);
        Assert.True(summary.Contains("KRX로 채우지 못한 날 3일 (시세 없음, 피드 없음), 남은 `-survivors` 피드 1개. 이번에 KRX로 다시 만들어 `-survivors` 표시가 떨어진 날 1일"), summary);
    }

    [Fact]
    public async Task Build_ADayBefore2020WithOnlyDataGosEmptyAnswer_HasNoPrices_NotAClosedMarket()
    {
        MfHistoryBuildTests.PlaceFolder(Store());
        var store = Store();
        var empty = Encoding.UTF8.GetBytes("""{"response":{"header":{"resultCode":"00"},"body":{"totalCount":0,"items":""}}}""");
        store.WriteGzipAtomic(DataGoApi.StockPrice.RawPath(D(2019, 12, 31)), empty);
        var summaries = MarketFetch.ReadSummaries(store)!;
        summaries["2019-12-31"] = MarketDay.ClosedDay(empty.Length);
        store.WriteAtomic(MarketFetch.SummaryPath, JsonSerializer.SerializeToUtf8Bytes(summaries, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));

        var built = new HistoryBuild(store, 1, TextWriter.Null).BuildDay(D(2019, 12, 31), null);
        Assert.Equal(HistoryBuild.DayStatus.NoPrices, built.Status);
        Assert.Equal(HistoryBuild.NoKrxReason, built.Reason);
        await Task.CompletedTask;
    }
}
