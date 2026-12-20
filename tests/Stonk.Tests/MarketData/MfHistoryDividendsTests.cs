using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using Stonk.Backtest.Cli;
using Stonk.Backtest.Cli.MfHistory;
using Stonk.Core.MarketData;
using Stonk.Tests.TestDoubles;

namespace Stonk.Tests.MarketData;

/// <summary>
/// H6 OpenDART cash-dividend fetch, XML/HTML parser, KRX ex-dividend calendar, revision merging, ledger build,
/// Magic Formula Top-30 coverage report, and merge into v2 <c>factors.csv</c> (docs/holding-period.md 5.6, H6).
/// Every network call uses a fake HTTP handler and every price/dividend number is made up.
/// </summary>
public sealed class MfHistoryDividendsTests : IDisposable
{
    private const string FakeDartKey = "0123456789abcdef0123456789abcdef01234567";
    private const string StockA = "100310"; // 선배당: disclosed 2024-02-07, record 2024-02-29 -> ex 2024-02-28
    private const string StockB = "100320"; // rights + cash dividend same day (ex 2024-02-28)
    private const string StockC = "100330"; // 깜깜이 배당: record 2023-12-31 -> ex 2023-12-27, disclosed 2024-02-15

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"stonk-mf-div-{Guid.NewGuid():N}");
    private string MfDir => Path.Combine(_root, "mf-history");
    private string ConfigFile => Path.Combine(_root, "config.json");

    public MfHistoryDividendsTests()
    {
        Directory.CreateDirectory(MfDir);
        File.WriteAllText(ConfigFile, JsonSerializer.Serialize(new
        {
            mfHistory = MfDir,
            mfHistoryDartUrl = "https://dart.example.test/api/"
        }));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    // ---- Title matching & XML/HTML parser ----

    [Theory]
    [InlineData("현금ㆍ현물배당결정", true, false)]
    [InlineData("현금·현물배당결정", true, false)]
    [InlineData("[기재정정]현금ㆍ현물배당결정", true, true)]
    [InlineData("[기재정정] 현금·현물배당 결정", true, true)]
    [InlineData("현금배당결정", true, false)]
    [InlineData("현금ㆍ현물배당결정(자회사의 주요경영사항)", false, false)]
    [InlineData("주주명부폐쇄(기준일)결정", false, false)]
    [InlineData("무상증자결정", false, false)]
    public void TitleFilter_MatchesOwnCashDividendDecisionsOnly(string title, bool expectedMatch, bool expectedCorrection)
    {
        Assert.Equal(expectedMatch, DartDividendParser.IsCashDividendReport(title));
        Assert.Equal(expectedCorrection, DartDividendParser.IsCorrectionReport(title));
    }

    [Fact]
    public void Parser_ReadsStandardXmlAndRevisionHeader_PickingRevisedMainTable()
    {
        // Simulates a [기재정정] OpenDART XML with a 정정전/정정후 summary table followed by the full revised table.
        var xml = """
            <?xml version="1.0" encoding="utf-8"?>
            <DOCUMENT>
              <TABLE>
                <TR><TH>정정항목</TH><TH>정정전</TH><TH>정정후</TH></TR>
                <TR><TD>7. 배당금지급 예정일자</TD><TD>-</TD><TD>2024-04-19</TD></TR>
                <TR><TD>3. 1주당 배당금(원) 보통주식</TD><TD>1,000</TD><TD>1,530</TD></TR>
              </TABLE>
              <TABLE>
                <TR><TE>1. 배당구분</TE><TU>결산배당</TU></TR>
                <TR><TE>2. 배당종류</TE><TU>현금배당</TU></TR>
                <TR><TE>3. 1주당 배당금(원)</TE><TE>보통주식</TE><TU>1,530</TU></TR>
                <TR><TE>종류주식</TE><TU>1,580</TU></TR>
                <TR><TE>6. 배당기준일</TE><TU>2024년 02월 29일</TU></TR>
                <TR><TE>7. 배당금지급 예정일자</TE><TU>2024-04-19</TU></TR>
                <TR><TE>- 차등배당 여부</TE><TU>미해당</TU></TR>
              </TABLE>
            </DOCUMENT>
            """;

        var parsed = DartDividendParser.ParseZip(MakeZip("doc.xml", xml), out var error);

        Assert.Null(error);
        Assert.NotNull(parsed);
        Assert.Equal(DartDividendParser.KindAnnual, parsed.DividendKind);
        Assert.True(parsed.IsCashDividend);
        Assert.False(parsed.IsInKindOnly);
        Assert.Equal(1_530m, parsed.CommonCashDividend);
        Assert.Equal(1_580m, parsed.PreferredCashDividend);
        Assert.Equal(new DateOnly(2024, 2, 29), parsed.RecordDate);
        Assert.Equal(new DateOnly(2024, 4, 19), parsed.PayDate);
        Assert.False(parsed.Differential);
        Assert.False(parsed.IsWithdrawn);
    }

    [Fact]
    public void Parser_HandlesMissingPayDate_DifferentialNotes_AndInKindOnly()
    {
        var diffXml = """
            <table>
              <tr><td>1. 배당구분</td><td>분기배당</td></tr>
              <tr><td>2. 배당종류</td><td>현금배당</td></tr>
              <tr><td>3. 1주당 배당금(원)</td><td>보통주식</td><td>-</td></tr>
              <tr><td>6. 배당기준일</td><td>2024.03.31</td></tr>
              <tr><td>7. 배당금지급 예정일자</td><td>-</td></tr>
              <tr><td>- 차등배당 여부</td><td>해당</td></tr>
              <tr><td>11. 기타 투자판단에 참고할 사항</td><td>일반주주 500원, 최대주주 0원 차등배당</td></tr>
            </table>
            """;
        var diff = DartDividendParser.ParseZip(MakeZip("diff.xml", diffXml), out var err);
        Assert.Null(err);
        Assert.NotNull(diff);
        Assert.Equal(DartDividendParser.KindQuarterly, diff.DividendKind);
        Assert.True(diff.Differential);
        Assert.Equal(500m, diff.CommonCashDividend);
        Assert.Null(diff.PayDate);
        Assert.Equal(new DateOnly(2024, 3, 31), diff.RecordDate);

        var inKindXml = """
            <table>
              <tr><td>1. 배당구분</td><td>결산배당</td></tr>
              <tr><td>2. 배당종류</td><td>현물배당</td></tr>
              <tr><td>6. 배당기준일</td><td>2024-12-31</td></tr>
            </table>
            """;
        var inKind = DartDividendParser.ParseZip(MakeZip("kind.xml", inKindXml), out err);
        Assert.Null(err);
        Assert.NotNull(inKind);
        Assert.True(inKind.IsInKindOnly);
        Assert.False(inKind.IsCashDividend);
    }

    // ---- KRX ex-dividend calendar (all 5 real 2023-2025 KRX cases) ----

    [Fact]
    public void DividendCalendar_MatchesAllFiveKrxCasesFromInvestigation()
    {
        var tradingDays = new TradingCalendar(
            [
                new(2023, 12, 26), new(2023, 12, 27), new(2023, 12, 28),
                new(2024, 1, 2),
                new(2024, 2, 27), new(2024, 2, 28), new(2024, 2, 29),
                new(2024, 3, 27), new(2024, 3, 28), new(2024, 3, 29),
                new(2024, 4, 1),
                new(2024, 12, 26), new(2024, 12, 27), new(2024, 12, 30),
                new(2025, 1, 2),
                new(2025, 12, 26), new(2025, 12, 29), new(2025, 12, 30),
                new(2026, 1, 2)
            ],
            [
                new(2023, 12, 29), // Fri year-end holiday
                new(2024, 12, 31), // Tue year-end holiday
                new(2025, 12, 31) // Wed year-end holiday
            ]);

        Assert.Equal(new DateOnly(2023, 12, 27), DividendCalendar.ExDateFor(new DateOnly(2023, 12, 31), tradingDays, out var e1));
        Assert.False(e1);
        Assert.Equal(new DateOnly(2024, 2, 28), DividendCalendar.ExDateFor(new DateOnly(2024, 2, 29), tradingDays, out var e2));
        Assert.False(e2);
        Assert.Equal(new DateOnly(2024, 3, 28), DividendCalendar.ExDateFor(new DateOnly(2024, 3, 31), tradingDays, out var e3));
        Assert.False(e3);
        Assert.Equal(new DateOnly(2024, 12, 27), DividendCalendar.ExDateFor(new DateOnly(2024, 12, 31), tradingDays, out var e4));
        Assert.False(e4);
        Assert.Equal(new DateOnly(2025, 12, 29), DividendCalendar.ExDateFor(new DateOnly(2025, 12, 31), tradingDays, out var e5));
        Assert.False(e5);
    }

    // ---- End-to-end fake-HTTP fetch -> offline dividends build -> adjustments merge -> adjustments-compare ----

    [Fact]
    public async Task EndToEnd_FetchDividends_BuildLedger_MergeIntoV2Factors_AndCompare()
    {
        // 1. Seed fake data.go.kr stock-price days (2023-12-26..2023-12-28 and 2024-02-27..2024-02-29).
        SeedDataGoDays();
        SeedFeeds();

        // 2. Serve fake OpenDART list.json + document.xml responses for Q1 2024 (2024-01-01 ~ 2024-03-31).
        var docAOriginal = MakeDividendZip("결산배당", "현금배당", "1,000", "1,050", "2024-02-29", "-");
        var docARevisedPay = MakeDividendZip("결산배당", "현금배당", "1,000", "1,050", "2024-02-29", "2024-04-19");
        var docB = MakeDividendZip("결산배당", "현금배당", "500", "-", "2024-02-29", "2024-04-12");
        var docCLate = MakeDividendZip("결산배당", "현금배당", "800", "-", "2023-12-31", "-");

        var handler = new StubHttpMessageHandler((req, _) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            var query = ParseQuery(req.RequestUri.Query);
            Assert.Equal(FakeDartKey, query["crtfc_key"]);

            if (path.EndsWith("/list.json", StringComparison.Ordinal))
            {
                if (query["corp_cls"] == "K")
                {
                    return Task.FromResult(JsonResponse("""{"status":"013","message":"조회된 데이타가 없습니다."}"""));
                }

                // KOSPI (Y) returns 2 pages: page 1 has original A, subsidiary (must skip), B, C; page 2 has [기재정정] A + missing-014 doc.
                if (query["page_no"] == "1")
                {
                    return Task.FromResult(JsonResponse(JsonSerializer.Serialize(new
                    {
                        status = "000",
                        message = "정상",
                        page_no = 1,
                        total_page = 2,
                        list = new object[]
                        {
                            new { corp_code = "00100310", corp_name = "가상A", stock_code = StockA, corp_cls = "Y", report_nm = "현금ㆍ현물배당결정", rcept_no = "20240207800001", rcept_dt = "20240207" },
                            new { corp_code = "00100310", corp_name = "가상A", stock_code = StockA, corp_cls = "Y", report_nm = "현금ㆍ현물배당결정(자회사의 주요경영사항)", rcept_no = "20240208800009", rcept_dt = "20240208" },
                            new { corp_code = "00100320", corp_name = "가상B", stock_code = StockB, corp_cls = "Y", report_nm = "현금·현물배당결정", rcept_no = "20240210800002", rcept_dt = "20240210" },
                            new { corp_code = "00100330", corp_name = "가상C", stock_code = StockC, corp_cls = "Y", report_nm = "현금ㆍ현물배당결정", rcept_no = "20240215800003", rcept_dt = "20240215" }
                        }
                    })));
                }

                return Task.FromResult(JsonResponse(JsonSerializer.Serialize(new
                {
                    status = "000",
                    message = "정상",
                    page_no = 2,
                    total_page = 2,
                    list = new object[]
                    {
                        new { corp_code = "00100310", corp_name = "가상A", stock_code = StockA, corp_cls = "Y", report_nm = "[기재정정]현금ㆍ현물배당결정", rcept_no = "20240322800004", rcept_dt = "20240322" },
                        new { corp_code = "00100399", corp_name = "가상누락", stock_code = "100399", corp_cls = "Y", report_nm = "현금ㆍ현물배당결정", rcept_no = "20240220800005", rcept_dt = "20240220" }
                    }
                })));
            }

            if (path.EndsWith("/document.xml", StringComparison.Ordinal))
            {
                return query["rcept_no"] switch
                {
                    "20240207800001" => Task.FromResult(BinaryResponse(docAOriginal)),
                    "20240322800004" => Task.FromResult(BinaryResponse(docARevisedPay)),
                    "20240210800002" => Task.FromResult(BinaryResponse(docB)),
                    "20240215800003" => Task.FromResult(BinaryResponse(docCLate)),
                    "20240220800005" => Task.FromResult(XmlResponse("<result><status>014</status><message>파일이 존재하지 않습니다.</message></result>")),
                    _ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound))
                };
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        var now = FakeTimeProvider.FromKst(2024, 6, 1, 10, 0); // Q1 2024 is a completed past quarter
        var (fetchCode, fetchOut, fetchErr) = await RunCli(handler, now,
            "mf-history", "fetch", "--dart-dividends", "--from", "2024-01-01", "--to", "2024-03-31");
        Assert.True(fetchCode == 0, fetchOut + fetchErr);
        Assert.DoesNotContain(FakeDartKey, fetchOut + fetchErr, StringComparison.Ordinal);
        Assert.Contains("현금배당 공시 5건", fetchOut, StringComparison.Ordinal);
        Assert.Contains("파일 없음(014) 1건", fetchOut, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(MfDir, DartDividends.MissingDocsPath)));

        // Re-running on the completed quarter makes 0 HTTP calls (list pages, ZIPs, and 014 are all cached!).
        var callsBefore = handler.CallCount;
        var (fetchCode2, _, _) = await RunCli(handler, now,
            "mf-history", "fetch", "--dart-dividends", "--from", "2024-01-01", "--to", "2024-03-31");
        Assert.Equal(0, fetchCode2);
        Assert.Equal(callsBefore, handler.CallCount);

        // 3. Offline `mf-history dividends`: builds derived/adjustments/dividends.csv + reports/dividends.md.
        var (divCode, divOut, divErr) = await RunCli(null, now, "mf-history", "dividends");
        Assert.True(divCode == 0, divOut + divErr);

        var ledger = DividendLedgerFile.Read(Path.Combine(MfDir, DividendBuild.LedgerPath));
        // StockA common + preferred (merged revision!), StockB common, StockC common = 4 rows.
        Assert.Equal(4, ledger.Count);

        var aCommon = ledger.Single(r => r.Symbol == StockA && r.ShareClass == "common");
        Assert.Equal(new DateOnly(2024, 2, 28), aCommon.ExDate);
        Assert.Equal(new DateOnly(2024, 2, 29), aCommon.RecordDate);
        Assert.Equal(new DateOnly(2024, 4, 19), aCommon.PayDate);       // filled by [기재정정]!
        Assert.Equal(new DateOnly(2024, 2, 7), aCommon.DisclosedDate);  // original disclosure date preserved!
        Assert.Equal(new DateOnly(2024, 3, 22), aCommon.RevisedDate);
        Assert.Equal(1_000m, aCommon.CashDividend);
        Assert.Empty(aCommon.Flags); // pay date filled, not revised amount, disclosed before ex-date!

        var cCommon = ledger.Single(r => r.Symbol == StockC && r.ShareClass == "common");
        Assert.Equal(new DateOnly(2023, 12, 27), cCommon.ExDate);
        Assert.Equal(new DateOnly(2024, 2, 15), cCommon.DisclosedDate);
        Assert.Null(cCommon.PayDate);
        Assert.Contains(PriceAdjustmentFlags.DisclosedAfterExDate, cCommon.Flags);
        Assert.Contains(PriceAdjustmentFlags.PayDateMissing, cCommon.Flags);

        var divReport = File.ReadAllText(Path.Combine(MfDir, DividendBuild.ReportPath));
        Assert.Contains("마법공식 상위 종목 배당락 빈도", divReport, StringComparison.Ordinal);
        Assert.Contains("총 배당락 종목·일: **2건**", divReport, StringComparison.Ordinal);

        // 4. `mf-history adjustments`: merges dividends.csv into v2 factors.csv!
        var (adjCode, adjOut, adjErr) = await RunCli(null, now, "mf-history", "adjustments");
        Assert.True(adjCode == 0, adjOut + adjErr);

        var factorsPath = Path.Combine(MfDir, AdjustmentBuild.TablePath);
        var verify = PriceAdjustmentFile.VerifyFile(factorsPath);
        Assert.NotNull(verify.Rows);
        Assert.Equal(3, verify.Rows.Count); // StockA (cash-dividend), StockB (rights + cash-dividend), StockC (cash-dividend)

        var rowA = verify.Rows.Single(r => r.Symbol == StockA);
        Assert.Equal(PriceAdjustmentKind.CashDividend, rowA.Kind);
        Assert.Equal(1m, rowA.Factor);
        Assert.Equal(1_000m, rowA.CashDividend);
        Assert.Equal(0.95m, rowA.DividendFactor); // 1 - 1000 / 20000

        var rowB = verify.Rows.Single(r => r.Symbol == StockB);
        Assert.Equal(PriceAdjustmentKind.Rights, rowB.Kind); // simultaneous rights + cash dividend!
        Assert.Equal(0.5m, rowB.Factor);
        Assert.Equal(500m, rowB.CashDividend);
        Assert.Equal(0.975m, rowB.DividendFactor); // 1 - 500 / 20000

        var rowC = verify.Rows.Single(r => r.Symbol == StockC);
        Assert.Equal(PriceAdjustmentKind.CashDividend, rowC.Kind);
        Assert.Equal(1m, rowC.Factor);
        Assert.Equal(800m, rowC.CashDividend);
        Assert.True(rowC.IsDisclosedAfterExDate);

        // 5. `mf-history adjustments-compare` ignores cash-dividend-only (factor == 1) rows when checking base-price changes!
        var dataDir = Path.Combine(_root, "minute-data");
        var bpDir = Path.Combine(dataDir, "2024-02-28");
        Directory.CreateDirectory(bpDir);
        File.WriteAllText(Path.Combine(bpDir, "base-prices.csv"), BasePriceEstimateFile.Format(
            new DateOnly(2024, 2, 28),
            BasePriceEstimateFile.SourceTossPriceLimits,
            [
                new BasePriceEstimate(StockA, BasePriceEstimateStatus.Ok, 26_000m, 14_000m, 20_000m, 20_000m, 20_000m, 1, 20_000m, 1m,
                    new DateTimeOffset(2024, 2, 28, 8, 30, 0, TimeSpan.FromHours(9)), []),
                new BasePriceEstimate(StockB, BasePriceEstimateStatus.Ok, 13_000m, 7_000m, 10_000m, 10_000m, 10_000m, 1, 20_000m, 0.5m,
                    new DateTimeOffset(2024, 2, 28, 8, 30, 0, TimeSpan.FromHours(9)), [BasePriceEstimateFlags.Changed])
            ]));

        var compare = new AdjustmentsCompare(new MfHistoryStore(MfDir, new SecretRedactor([])), new StringWriter());
        Assert.Equal(0, compare.Run(dataDir, null, null));
        Assert.Equal(1, compare.LastResult!.FactorPairs); // ONLY StockB (factor 0.5), NOT StockA (cash-dividend factor 1)!
        Assert.Equal(1, compare.LastResult.FactorExactMatches);
        Assert.Equal(0, compare.LastResult.TotalMismatches);
    }

    [Fact]
    public async Task DividendsBuild_FlagsRevisedAmount_AndDropsWithdrawnDividend()
    {
        SeedDataGoDays();
        var store = new MfHistoryStore(MfDir, new SecretRedactor([]));

        var listJson = JsonSerializer.Serialize(new
        {
            status = "000",
            message = "정상",
            page_no = 1,
            total_page = 1,
            list = new object[]
            {
                new { corp_code = "00100310", corp_name = "가상A", stock_code = StockA, corp_cls = "Y", report_nm = "현금ㆍ현물배당결정", rcept_no = "20240207800011", rcept_dt = "20240207" },
                new { corp_code = "00100310", corp_name = "가상A", stock_code = StockA, corp_cls = "Y", report_nm = "[기재정정]현금ㆍ현물배당결정", rcept_no = "20240220800012", rcept_dt = "20240220" },
                new { corp_code = "00100320", corp_name = "가상B", stock_code = StockB, corp_cls = "Y", report_nm = "현금ㆍ현물배당결정", rcept_no = "20240208800013", rcept_dt = "20240208" },
                new { corp_code = "00100320", corp_name = "가상B", stock_code = StockB, corp_cls = "Y", report_nm = "[기재정정]현금ㆍ현물배당결정", rcept_no = "20240218800014", rcept_dt = "20240218" }
            }
        });
        store.WriteGzipAtomic(Path.Combine(DartDividends.ListFolder, "2024-Q1-Y-p1.json.gz"), Encoding.UTF8.GetBytes(listJson));
        store.WriteAtomic(DartDividends.DocPath("20240207800011"), MakeDividendZip("결산배당", "현금배당", "1,000", "-", "2024-02-29", "-"));
        store.WriteAtomic(DartDividends.DocPath("20240220800012"), MakeDividendZip("결산배당", "현금배당", "1,200", "-", "2024-02-29", "2024-04-19"));
        store.WriteAtomic(DartDividends.DocPath("20240208800013"), MakeDividendZip("결산배당", "현금배당", "500", "-", "2024-02-29", "2024-04-12"));
        var withdrawnXml = """
            <DOCUMENT><TABLE>
              <TR><TD>1. 배당구분</TD><TD>결산배당</TD></TR>
              <TR><TD>2. 배당종류</TD><TD>현금배당</TD></TR>
              <TR><TD>3. 1주당 배당금(원)</TD><TD>보통주식</TD><TD>0</TD></TR>
              <TR><TD>6. 배당기준일</TD><TD>2024-02-29</TD></TR>
              <TR><TD>11. 기타 투자판단에 참고할 사항</TD><TD>배당결정 철회</TD></TR>
            </TABLE></DOCUMENT>
            """;
        store.WriteAtomic(DartDividends.DocPath("20240218800014"), MakeZip("w.xml", withdrawnXml));

        var (code, output, error) = await RunCli(null, FakeTimeProvider.FromKst(2024, 6, 1, 10, 0), "mf-history", "dividends");
        Assert.True(code == 0, output + error);

        var rows = DividendLedgerFile.Read(Path.Combine(MfDir, DividendBuild.LedgerPath));
        var only = Assert.Single(rows); // StockB withdrawn and dropped!
        Assert.Equal(StockA, only.Symbol);
        Assert.Equal(1_200m, only.CashDividend);
        Assert.Equal(new DateOnly(2024, 2, 7), only.DisclosedDate);
        Assert.Equal(new DateOnly(2024, 2, 20), only.RevisedDate);
        Assert.Contains(PriceAdjustmentFlags.RevisedAmount, only.Flags);
    }

    [Theory]
    [InlineData("euc-kr")]
    [InlineData("EUC-KR")]
    [InlineData("ks_c_5601-1987")]
    public void Parser_ReadsEucKrDeclaredDocument_AsCp949(string declared)
    {
        // DART's dividend documents declare euc-kr; .NET reads it only through the code-page provider (stonk#89).
        // "똠" is cp949 but not EUC-KR, so the bytes are read as cp949, the superset DART writes in.
        var xml = DividendXml(declared, "결산배당", "현금배당", "1,000", "-", "2024-02-29", "2024-04-19", note: "똠방각하");

        var parsed = DartDividendParser.ParseZip(MakeZip("doc.xml", Cp949.GetBytes(xml)), out var error);

        Assert.Null(error);
        Assert.NotNull(parsed);
        Assert.Equal(DartDividendParser.KindAnnual, parsed.DividendKind);
        Assert.True(parsed.IsCashDividend);
        Assert.Equal(1_000m, parsed.CommonCashDividend);
        Assert.Equal(new DateOnly(2024, 2, 29), parsed.RecordDate);
        Assert.Equal(new DateOnly(2024, 4, 19), parsed.PayDate);
    }

    [Fact]
    public void Parser_ReadsCp949BytesUnderAUtf8Declaration()
    {
        var xml = DividendXml("utf-8", "결산배당", "현금배당", "700", "-", "2024-02-29", "-");

        var parsed = DartDividendParser.ParseZip(MakeZip("doc.xml", Cp949.GetBytes(xml)), out var error);

        Assert.Null(error);
        Assert.NotNull(parsed);
        Assert.Equal(700m, parsed.CommonCashDividend);
        Assert.Equal(new DateOnly(2024, 2, 29), parsed.RecordDate);
    }

    [Fact]
    public void Parser_ReportsAnUnknownDeclaredEncoding()
    {
        // Not UTF-8 (cp949 bytes), so the declaration decides, and it names nothing .NET knows.
        var xml = DividendXml("x-no-such-encoding", "결산배당", "현금배당", "700", "-", "2024-02-29", "-");

        var parsed = DartDividendParser.ParseZip(MakeZip("doc.xml", Cp949.GetBytes(xml)), out var error);

        Assert.Null(parsed);
        Assert.Contains("x-no-such-encoding", error);
    }

    [Fact]
    public async Task DividendsBuild_ReadsEucKrDocuments_IntoTheLedger()
    {
        SeedDataGoDays();
        var store = new MfHistoryStore(MfDir, new SecretRedactor([]));
        var listJson = JsonSerializer.Serialize(new
        {
            status = "000",
            message = "정상",
            page_no = 1,
            total_page = 1,
            list = new object[]
            {
                new { corp_code = "00100310", corp_name = "가상A", stock_code = StockA, corp_cls = "Y", report_nm = "현금ㆍ현물배당결정", rcept_no = "20240207800021", rcept_dt = "20240207" }
            }
        });
        store.WriteGzipAtomic(Path.Combine(DartDividends.ListFolder, "2024-Q1-Y-p1.json.gz"), Encoding.UTF8.GetBytes(listJson));
        var xml = DividendXml("euc-kr", "결산배당", "현금배당", "1,000", "-", "2024-02-29", "2024-04-19");
        store.WriteAtomic(DartDividends.DocPath("20240207800021"), MakeZip("dividend.xml", Cp949.GetBytes(xml)));

        var (code, output, error) = await RunCli(null, FakeTimeProvider.FromKst(2024, 6, 1, 10, 0), "mf-history", "dividends");
        Assert.True(code == 0, output + error);

        var rows = DividendLedgerFile.Read(Path.Combine(MfDir, DividendBuild.LedgerPath));
        var only = Assert.Single(rows);
        Assert.Equal(StockA, only.Symbol);
        Assert.Equal(1_000m, only.CashDividend);
        Assert.Equal(new DateOnly(2024, 2, 7), only.DisclosedDate);
    }

    // ---- stonk#89 after v0.34.0: the newer documents, the calendar gap, the report counts ----

    [Theory]
    [InlineData("euc-kr")]
    [InlineData("ks_c_5601-1987")]
    public void Parser_ReadsUtf8BytesUnderAnEucKrDeclaration(string declared)
    {
        // The documents from 2022-08 failed with "배당 결정 항목 표를 찾지 못했습니다": read as cp949 because of the
        // declaration, UTF-8 Korean labels became noise. Valid UTF-8 with non-ASCII bytes is UTF-8 whatever is declared.
        var xml = DividendXml(declared, "결산배당", "현금배당", "1,200", "-", "2023-12-31", "-");

        var parsed = DartDividendParser.ParseZip(MakeZip("doc.xml", Encoding.UTF8.GetBytes(xml)), out var error, out var encoding);

        Assert.Null(error);
        Assert.NotNull(parsed);
        Assert.Equal(1_200m, parsed.CommonCashDividend);
        Assert.Equal(new DateOnly(2023, 12, 31), parsed.RecordDate);
        Assert.Equal($"{declared} → utf-8", encoding);
    }

    [Fact]
    public void Parser_ReadsTheHtmlFormLayout_WithRowSpansAndAMetaCharset()
    {
        // The layout of the KRX form as DART shows it: an HTML page with a euc-kr meta charset, one table, the share
        // classes in rowspan rows. Fake numbers. Written once as UTF-8 and once as cp949: both must read the same.
        var html = """
            <html><head><meta content="text/html; charset=euc-kr" http-equiv="Content-Type"></head>
            <body><div class="xforms"><div class="xforms_title"><div><span>현금ㆍ현물배당 결정</span></div></div>
            <table border="1" id="XFormD1_Form0_Table0"><tbody>
            <tr><td colspan="2"><span>1. 배당구분</span></td><td colspan="2"><span class="xforms_input">분기배당</span></td></tr>
            <tr><td colspan="2"><span>2. 배당종류</span></td><td colspan="2"><span class="xforms_input">현금배당</span></td></tr>
            <tr><td colspan="2"><span>- 현물자산의 상세내역</span></td><td colspan="2"><span class="xforms_input">-</span></td></tr>
            <tr><td rowspan="2"><span>3. 1주당 배당금(원)</span></td><td><span>보통주식</span></td><td colspan="2"><span class="xforms_input">361</span></td></tr>
            <tr><td><span>종류주식</span></td><td colspan="2"><span class="xforms_input">362</span></td></tr>
            <tr><td colspan="2"><span>- 차등배당 여부</span></td><td colspan="2"><span class="xforms_input">미해당</span></td></tr>
            <tr><td rowspan="2"><span>4. 시가배당율(%)</span></td><td><span>보통주식</span></td><td colspan="2"><span class="xforms_input">0.5</span></td></tr>
            <tr><td><span>종류주식</span></td><td colspan="2"><span class="xforms_input">0.6</span></td></tr>
            <tr><td colspan="2"><span>5. 배당금총액(원)</span></td><td colspan="2"><span class="xforms_input">1,234,567</span></td></tr>
            <tr><td colspan="2"><span>6. 배당기준일</span></td><td colspan="2"><span class="xforms_input">2024-03-31</span></td></tr>
            <tr><td colspan="2"><span>7. 배당금지급 예정일자</span></td><td colspan="2"><span class="xforms_input">2024-05-17</span></td></tr>
            <tr><td colspan="2"><span>8. 주주총회 개최여부</span></td><td colspan="2"><span class="xforms_input">미개최</span></td></tr>
            <tr><td colspan="2"><span>10. 이사회결의일(결정일)</span></td><td colspan="2"><span class="xforms_input">2024-04-25</span></td></tr>
            <tr><td colspan="4"><span>11. 기타 투자판단과 관련한 중요사항</span></td></tr>
            <tr><td colspan="4"><span class="xforms_input">- 가짜 회사의 가짜 공시입니다.</span></td></tr>
            </tbody></table></div></body></html>
            """;

        foreach (var bytes in new[] { Encoding.UTF8.GetBytes(html), Cp949.GetBytes(html) })
        {
            var parsed = DartDividendParser.ParseZip(MakeZip("doc.html", bytes), out var error);

            Assert.Null(error);
            Assert.NotNull(parsed);
            Assert.Equal(DartDividendParser.KindQuarterly, parsed.DividendKind);
            Assert.Equal(361m, parsed.CommonCashDividend);
            Assert.Equal(362m, parsed.PreferredCashDividend);
            Assert.Equal(new DateOnly(2024, 3, 31), parsed.RecordDate);
            Assert.Equal(new DateOnly(2024, 5, 17), parsed.PayDate);
            Assert.False(parsed.Differential);
        }
    }

    [Fact]
    public void Parser_FindsTheTable_WhenLabelsAreSpacedOrBroken()
    {
        var xml = """
            <DOCUMENT><TABLE>
              <TR><TD>1. 배당 구분</TD><TD>결산배당</TD></TR>
              <TR><TD>3. 1 주당<BR/>배당금(원)</TD><TD>보통주식</TD><TD>250</TD></TR>
              <TR><TD>6. 배당<BR/>기준일</TD><TD>2023. 12. 31</TD></TR>
            </TABLE></DOCUMENT>
            """;

        var parsed = DartDividendParser.ParseZip(MakeZip("doc.xml", xml), out var error);

        Assert.Null(error);
        Assert.NotNull(parsed);
        Assert.Equal(250m, parsed.CommonCashDividend);
        Assert.Equal(new DateOnly(2023, 12, 31), parsed.RecordDate);
    }

    [Fact]
    public void Parser_ReadsItemsSplitOverNestedTables()
    {
        // Each item in its own table inside a layout table: no single innermost table has the record date and the
        // amount together, so the whole document's rows are read as one table.
        var xml = """
            <DOCUMENT><TABLE><TR><TD>
              <TABLE><TR><TD>1. 배당구분</TD><TD>중간배당</TD></TR></TABLE>
              <TABLE><TR><TD>3. 1주당 배당금(원)</TD><TD>보통주식</TD><TD>100</TD></TR></TABLE>
              <TABLE><TR><TD>6. 배당기준일</TD><TD>2023-06-30</TD></TR></TABLE>
            </TD></TR></TABLE></DOCUMENT>
            """;

        var parsed = DartDividendParser.ParseZip(MakeZip("doc.xml", xml), out var error);

        Assert.Null(error);
        Assert.NotNull(parsed);
        Assert.Equal(DartDividendParser.KindInterim, parsed.DividendKind);
        Assert.Equal(100m, parsed.CommonCashDividend);
        Assert.Equal(new DateOnly(2023, 6, 30), parsed.RecordDate);
    }

    [Fact]
    public void DividendCalendar_DoesNotReachAcrossAGapInTheFetchedDays()
    {
        // A few fetched days in 2020-10, then nothing until 2022-11: the bug put every record date in between on
        // 2020-10-06 (stonk#89). Days the calendar does not know are guessed and flagged instead.
        var calendar = new TradingCalendar(
            [new(2020, 10, 5), new(2020, 10, 6), new(2020, 10, 7), new(2022, 11, 23), new(2022, 11, 24)],
            []);

        Assert.Equal(new DateOnly(2021, 12, 29), DividendCalendar.ExDateFor(new DateOnly(2021, 12, 31), calendar, out var e1));
        Assert.True(e1); // 2021-12-31 Fri is the year-end holiday: L = 12-30, ex = 12-29
        Assert.Equal(new DateOnly(2021, 6, 29), DividendCalendar.ExDateFor(new DateOnly(2021, 6, 30), calendar, out var e2));
        Assert.True(e2);
        Assert.Equal(new DateOnly(2022, 3, 30), DividendCalendar.ExDateFor(new DateOnly(2022, 3, 31), calendar, out var e3));
        Assert.True(e3);
        // Before the first fetched day: guessed, no longer dropped.
        Assert.Equal(new DateOnly(2019, 12, 27), DividendCalendar.ExDateFor(new DateOnly(2019, 12, 31), calendar, out var e4));
        Assert.True(e4); // 12-31 holiday, 12-30 Mon open = L, ex = 12-27 Fri
        // Inside the fetched days: exact.
        Assert.Equal(new DateOnly(2020, 10, 6), DividendCalendar.ExDateFor(new DateOnly(2020, 10, 7), calendar, out var e5));
        Assert.False(e5);
    }

    [Fact]
    public void DividendCalendar_UsesFetchedHolidays()
    {
        // A record date on a fetched closed weekday (a made-up holiday run 9-29..10-02): L is the day before the run.
        var calendar = new TradingCalendar(
            [new(2020, 9, 24), new(2020, 9, 25), new(2020, 9, 28), new(2020, 10, 5)],
            [new(2020, 9, 29), new(2020, 9, 30), new(2020, 10, 1), new(2020, 10, 2)]);

        Assert.Equal(new DateOnly(2020, 9, 25), DividendCalendar.ExDateFor(new DateOnly(2020, 9, 30), calendar, out var estimated));
        Assert.False(estimated);
    }

    [Fact]
    public async Task DividendsBuild_ReportCountsErrorsYearsAndDates()
    {
        // Calendar: three fetched 2020-10 days and the 2023-12/2024-02 days, nothing between (the operator's shape).
        SeedDataGoDays();
        var store = new MfHistoryStore(MfDir, new SecretRedactor([]));
        foreach (var day in new[] { new DateOnly(2020, 10, 5), new DateOnly(2020, 10, 6), new DateOnly(2020, 10, 7) })
        {
            store.WriteGzipAtomic(DataGoApi.StockPrice.RawPath(day), Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
            {
                response = new
                {
                    header = new { resultCode = "00", resultMsg = "NORMAL SERVICE." },
                    body = new { totalCount = 1, items = new { item = new object[] { new { srtnCd = StockA, mrktCtg = "KOSPI", clpr = "100", vs = "0", fltRt = "0", mkp = "100", trqu = "1", lstgStCnt = "1000", isinCd = "KR7" + StockA + "000" } } } }
                }
            })));
        }

        var listJson = JsonSerializer.Serialize(new
        {
            status = "000",
            message = "정상",
            page_no = 1,
            total_page = 1,
            list = new object[]
            {
                new { corp_code = "00100310", corp_name = "가상A", stock_code = StockA, corp_cls = "Y", report_nm = "현금ㆍ현물배당결정", rcept_no = "20210205800031", rcept_dt = "20210205" },
                new { corp_code = "00100310", corp_name = "가상A", stock_code = StockA, corp_cls = "Y", report_nm = "현금ㆍ현물배당결정", rcept_no = "20230207800032", rcept_dt = "20230207" },
                new { corp_code = "00100320", corp_name = "가상B", stock_code = StockB, corp_cls = "Y", report_nm = "현금ㆍ현물배당결정", rcept_no = "20230208800033", rcept_dt = "20230208" },
                new { corp_code = "00100330", corp_name = "가상C", stock_code = StockC, corp_cls = "Y", report_nm = "현금ㆍ현물배당결정", rcept_no = "20230209800034", rcept_dt = "20230209" },
                new { corp_code = "00100330", corp_name = "가상C", stock_code = StockC, corp_cls = "Y", report_nm = "현금ㆍ현물배당결정", rcept_no = "20240209800035", rcept_dt = "20240209" }
            }
        });
        store.WriteGzipAtomic(Path.Combine(DartDividends.ListFolder, "2021-Q1-Y-p1.json.gz"), Encoding.UTF8.GetBytes(listJson));
        // 2021: cp949 euc-kr document, record 2020-12-31 (between the fetched days and 2023: guessed).
        store.WriteAtomic(DartDividends.DocPath("20210205800031"),
            MakeZip("d.xml", Cp949.GetBytes(DividendXml("euc-kr", "결산배당", "현금배당", "300", "-", "2020-12-31", "-"))));
        // 2023: UTF-8 bytes under a euc-kr declaration (the newer documents), record 2022-12-31 (guessed).
        store.WriteAtomic(DartDividends.DocPath("20230207800032"),
            MakeZip("d.xml", Encoding.UTF8.GetBytes(DividendXml("euc-kr", "결산배당", "현금배당", "400", "-", "2022-12-31", "-"))));
        // 2023: two documents with no dividend table, one with no record date. 2024 (800035): no ZIP.
        store.WriteAtomic(DartDividends.DocPath("20230208800033"), MakeZip("d.xml", "<DOCUMENT><TABLE><TR><TD>가짜</TD></TR></TABLE></DOCUMENT>"));
        store.WriteAtomic(DartDividends.DocPath("20230209800034"),
            MakeZip("d.xml", "<DOCUMENT><TABLE><TR><TD>1. 배당구분</TD><TD>결산배당</TD></TR><TR><TD>3. 1주당 배당금(원)</TD><TD>보통주식</TD><TD>5</TD></TR><TR><TD>6. 배당기준일</TD><TD>-</TD></TR></TABLE></DOCUMENT>"));

        var (code, output, error) = await RunCli(null, FakeTimeProvider.FromKst(2024, 6, 1, 10, 0), "mf-history", "dividends");
        Assert.True(code == 0, output + error);

        var rows = DividendLedgerFile.Read(Path.Combine(MfDir, DividendBuild.LedgerPath));
        Assert.Equal(2, rows.Count);
        var r2020 = rows.Single(r => r.RecordDate == new DateOnly(2020, 12, 31));
        Assert.Equal(new DateOnly(2020, 12, 29), r2020.ExDate); // not 2020-10-06
        Assert.Contains(PriceAdjustmentFlags.ExDateEstimated, r2020.Flags);
        var r2022 = rows.Single(r => r.RecordDate == new DateOnly(2022, 12, 31));
        Assert.Equal(new DateOnly(2022, 12, 28), r2022.ExDate); // 12-31 Sat, 12-30 Fri = year-end closing, L = 12-29, ex = 12-28
        Assert.Equal(new DateOnly(2023, 2, 7), r2022.DisclosedDate);

        var report = File.ReadAllText(Path.Combine(MfDir, DividendBuild.ReportPath));
        Assert.Contains("| 배당 결정 항목 표를 찾지 못했습니다. | 1 | 2023: 1 |", report, StringComparison.Ordinal);
        Assert.Contains("| 배당기준일을 찾지 못했습니다. | 1 | 2023: 1 |", report, StringComparison.Ordinal);
        Assert.Contains("| 2021 | 1 | 1 | 0 | 0 |", report, StringComparison.Ordinal);
        Assert.Contains("| 2023 | 3 | 1 | 0 | 2 |", report, StringComparison.Ordinal);
        Assert.Contains("| 2024 | 1 | 0 | 1 | 0 |", report, StringComparison.Ordinal);
        Assert.Contains("| 20230208800033 | 2023 | " + StockB + " | 2023-02-08 | 배당 결정 항목 표를 찾지 못했습니다. |", report, StringComparison.Ordinal);
        Assert.Contains("배당락일 추정(`ex-date-estimated`): 2행 / 2행", report, StringComparison.Ordinal);
        Assert.Contains("| `euc-kr → utf-8` | 1 | 0 |", report, StringComparison.Ordinal);
        Assert.Contains("| `euc-kr → cp949` | 1 | 0 |", report, StringComparison.Ordinal);
        Assert.Contains("파싱 오류 1건: 배당 결정 항목 표를 찾지 못했습니다.", output, StringComparison.Ordinal);
    }

    private static Encoding Cp949 => DartOldParser.Cp949;

    private void SeedDataGoDays()
    {
        var store = new MfHistoryStore(MfDir, new SecretRedactor([]));
        void WriteDay(DateOnly d, params object[] items)
        {
            var json = JsonSerializer.Serialize(new
            {
                response = new
                {
                    header = new { resultCode = "00", resultMsg = "NORMAL SERVICE." },
                    body = new { totalCount = items.Length, items = new { item = items } }
                }
            });
            store.WriteGzipAtomic(DataGoApi.StockPrice.RawPath(d), Encoding.UTF8.GetBytes(json));
        }

        static object Row(string code, decimal close, decimal basePrice, long shares = 1_000_000) => new
        {
            srtnCd = code,
            mrktCtg = "KOSPI",
            clpr = close.ToString("0"),
            vs = (close - basePrice).ToString("0"),
            fltRt = basePrice == 0 ? "0" : Math.Round((close - basePrice) / basePrice * 100m, 2).ToString("0.##"),
            mkp = basePrice.ToString("0"),
            trqu = "10000",
            lstgStCnt = shares.ToString("0"),
            isinCd = "KR7" + code + "000"
        };

        WriteDay(new DateOnly(2023, 12, 26), Row(StockC, 10_000m, 10_000m));
        WriteDay(new DateOnly(2023, 12, 27), Row(StockC, 9_200m, 10_000m));
        WriteDay(new DateOnly(2023, 12, 28), Row(StockC, 9_200m, 9_200m));
        WriteDay(new DateOnly(2024, 2, 27), Row(StockA, 20_000m, 20_000m), Row(StockB, 20_000m, 20_000m));
        // On 2024-02-28: StockA has cash dividend only (base = prev close = 20,000); StockB has rights (base = 10,000, factor 0.5) + cash dividend!
        WriteDay(new DateOnly(2024, 2, 28), Row(StockA, 19_000m, 20_000m), Row(StockB, 9_750m, 10_000m));
        WriteDay(new DateOnly(2024, 2, 29), Row(StockA, 19_100m, 19_000m), Row(StockB, 9_800m, 9_750m));
    }

    private void SeedFeeds()
    {
        var feedsDir = Path.Combine(MfDir, MfHistoryStore.Feeds);
        Directory.CreateDirectory(feedsDir);
        // Feed on 2024-02-27 is traded on 2024-02-28 and holds StockA (#1) and StockB (#2).
        var feedJson = JsonSerializer.Serialize(new
        {
            schemaVersion = "1.0",
            generatedAt = "2024-02-27T23:59:00+09:00",
            items = new object[]
            {
                new { rank = 1, symbol = StockA, name = "가상A" },
                new { rank = 2, symbol = StockB, name = "가상B" }
            }
        });
        File.WriteAllText(Path.Combine(feedsDir, "2024-02-27.json"), feedJson);
        File.WriteAllText(Path.Combine(feedsDir, "2024-02-28.json"), feedJson);
    }

    private async Task<(int Code, string Output, string Error)> RunCli(
        HttpMessageHandler? handler,
        TimeProvider time,
        params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var env = new ResearchEnvironment
        {
            DefaultConfigPath = ConfigFile,
            GetEnvironmentVariable = name => name == ApiKeys.DartVariable ? FakeDartKey : null,
            Time = time,
            Delay = (_, _) => Task.CompletedTask,
            MfHistoryHttpHandler = handler,
            UpdateCheckDisabledByEnvironment = true
        };
        var code = await ResearchCommandLine.RunAsync(args, output, error, env);
        return (code, output.ToString(), error.ToString());
    }

    private static byte[] MakeDividendZip(string kind, string type, string common, string preferred, string recordDate, string payDate) =>
        MakeZip("dividend.xml", DividendXml("utf-8", kind, type, common, preferred, recordDate, payDate));

    private static string DividendXml(string encoding, string kind, string type, string common, string preferred, string recordDate, string payDate, string note = "") => $"""
        <?xml version="1.0" encoding="{encoding}"?>
        <DOCUMENT>
          <TABLE>
            <TR><TD>1. 배당구분</TD><TD>{kind}</TD></TR>
            <TR><TD>2. 배당종류</TD><TD>{type}</TD></TR>
            <TR><TD>3. 1주당 배당금(원)</TD><TD>보통주식</TD><TD>{common}</TD></TR>
            <TR><TD>종류주식</TD><TD>{preferred}</TD></TR>
            <TR><TD>6. 배당기준일</TD><TD>{recordDate}</TD></TR>
            <TR><TD>7. 배당금지급 예정일자</TD><TD>{payDate}</TD></TR>
            <TR><TD>- 차등배당 여부</TD><TD>미해당</TD></TR>
          </TABLE>
          <P>{note}</P>
        </DOCUMENT>
        """;

    private static byte[] MakeZip(string entryName, string content) => MakeZip(entryName, new UTF8Encoding(false).GetBytes(content));

    private static byte[] MakeZip(string entryName, byte[] content)
    {
        using var ms = new MemoryStream();
        using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            var entry = archive.CreateEntry(entryName);
            using var stream = entry.Open();
            stream.Write(content);
        }

        return ms.ToArray();
    }

    private static Dictionary<string, string> ParseQuery(string query)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var part in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = part.IndexOf('=');
            if (eq > 0)
            {
                map[Uri.UnescapeDataString(part[..eq])] = Uri.UnescapeDataString(part[(eq + 1)..]);
            }
        }

        return map;
    }

    private static HttpResponseMessage JsonResponse(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage XmlResponse(string xml) =>
        new(HttpStatusCode.OK) { Content = new StringContent(xml, Encoding.UTF8, "application/xml") };

    private static HttpResponseMessage BinaryResponse(byte[] bytes) =>
        new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
}
