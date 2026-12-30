using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using Stonk.Backtest.Cli;
using Stonk.Backtest.Cli.MfHistory;
using Stonk.Screener;
using Stonk.Screener.Formula;
using Stonk.Tests.TestDoubles;

namespace Stonk.Tests.MarketData;

/// <summary>
/// P2 pre-correction original XBRL (<c>mf-history fetch --dart-orig</c>) and FY2015 annual-only TTM:
/// quarterly/half-year/third-quarter XBRL parsing (3-month + cumulative durations, ISO currency units),
/// targeted fetching of only earlier filings strictly before a correction's filing date, multi-version
/// <c>filings</c> emission with point-in-time 4Q pairing, intermediate unreadable attachment-only filings,
/// P3 fallback when original XBRL is absent (<c>014</c>), and byte-for-byte <see cref="FeedLookAheadProbe"/>
/// isolation. Every company name, code, receipt number and amount is made up.
/// </summary>
public sealed class MfHistoryDartOrigTests : IDisposable
{
    private const string FakeDartKey = "fakedartkey0000000000000000000000test154";
    private const string Corp = "00000020";
    private const string Code = "000020";

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"stonk-mf-dartorig-{Guid.NewGuid():N}");
    private readonly FakeTimeProvider _time = FakeTimeProvider.FromKst(2025, 1, 20, 14, 0);
    private readonly FakeDart _dart = new();
    private readonly StubHttpMessageHandler _handler;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public MfHistoryDartOrigTests()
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
        File.WriteAllText(Path.Combine(KeyDirectory, "config.json"), $$"""{"mfHistory": {{JsonSerializer.Serialize(Folder)}}{{extra}}}""");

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
            _time.Advance(wait);
            return Task.CompletedTask;
        }
    };

    private async Task<(int ExitCode, string Output)> Run(params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var code = await ResearchCommandLine.RunAsync(["mf-history", .. args], output, error, Environment(), Ct);
        return (code, output.ToString() + error);
    }

    // ---- made-up XBRL & DART files ----

    private static byte[] Zip(params (string Name, byte[] Bytes)[] files)
    {
        using var memory = new MemoryStream();
        using (var archive = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, bytes) in files)
            {
                var entry = archive.CreateEntry(name);
                using var stream = entry.Open();
                stream.Write(bytes);
            }
        }

        return memory.ToArray();
    }

    private static byte[] InterimOrAnnualXbrlZip(
        DateOnly periodEnd,
        string reprtCode,
        long operatingIncome,
        long? cumulativeOperatingIncome = null,
        long currentAssets = 2_000_000_000_000,
        long currentLiabilities = 800_000_000_000,
        long ppe = 1_500_000_000_000,
        string currency = "KRW")
    {
        var inv = CultureInfo.InvariantCulture;
        var endStr = periodEnd.ToString("yyyy-MM-dd", inv);
        var qStart = new DateOnly(periodEnd.Year, periodEnd.Month, 1).AddMonths(-2).ToString("yyyy-MM-dd", inv);
        var yStart = new DateOnly(periodEnd.Year, 1, 1).ToString("yyyy-MM-dd", inv);
        var curStart = reprtCode == "11011" ? yStart : qStart;
        var cumContext = cumulativeOperatingIncome is not null && reprtCode is "11012" or "11014"
            ? $"""<xbrli:context id="Cum"><xbrli:entity><xbrli:identifier scheme="http://dart.fss.or.kr">{Corp}</xbrli:identifier></xbrli:entity><xbrli:period><xbrli:startDate>{yStart}</xbrli:startDate><xbrli:endDate>{endStr}</xbrli:endDate></xbrli:period></xbrli:context>"""
            : string.Empty;
        var cumFact = cumulativeOperatingIncome is { } cum && reprtCode is "11012" or "11014"
            ? $"""<dart:OperatingIncomeLoss contextRef="Cum" unitRef="U1" decimals="0">{cum.ToString(inv)}</dart:OperatingIncomeLoss>"""
            : string.Empty;

        var xsd = """
            <?xml version="1.0" encoding="utf-8"?>
            <xsd:schema xmlns:xsd="http://www.w3.org/2001/XMLSchema" xmlns:link="http://www.xbrl.org/2003/linkbase">
              <xsd:annotation><xsd:appinfo>
                <link:roleType roleURI="http://dart.fss.or.kr/role/ifrs/dart_role-D210000" id="D210000"><link:definition>[D210000] 재무상태표 - 연결</link:definition></link:roleType>
                <link:roleType roleURI="http://dart.fss.or.kr/role/ifrs/dart_role-D310000" id="D310000"><link:definition>[D310000] 손익계산서 - 연결</link:definition></link:roleType>
              </xsd:appinfo></xsd:annotation>
            </xsd:schema>
            """;
        var pre = """
            <?xml version="1.0" encoding="utf-8"?>
            <link:linkbase xmlns:link="http://www.xbrl.org/2003/linkbase" xmlns:xlink="http://www.w3.org/1999/xlink">
              <link:presentationLink xlink:type="extended" xlink:role="http://dart.fss.or.kr/role/ifrs/dart_role-D210000">
                <link:loc xlink:type="locator" xlink:href="e.xsd#ifrs-full_StatementOfFinancialPositionAbstract" xlink:label="R"/>
                <link:loc xlink:type="locator" xlink:href="e.xsd#ifrs-full_CurrentAssets" xlink:label="CA"/>
                <link:loc xlink:type="locator" xlink:href="e.xsd#ifrs-full_NoncurrentAssets" xlink:label="NCA"/>
                <link:loc xlink:type="locator" xlink:href="e.xsd#ifrs-full_PropertyPlantAndEquipment" xlink:label="PPE"/>
                <link:loc xlink:type="locator" xlink:href="e.xsd#ifrs-full_CurrentLiabilities" xlink:label="CL"/>
                <link:presentationArc xlink:type="arc" xlink:arcrole="http://www.xbrl.org/2003/arcrole/parent-child" xlink:from="R" xlink:to="CA" order="1"/>
                <link:presentationArc xlink:type="arc" xlink:arcrole="http://www.xbrl.org/2003/arcrole/parent-child" xlink:from="R" xlink:to="NCA" order="2"/>
                <link:presentationArc xlink:type="arc" xlink:arcrole="http://www.xbrl.org/2003/arcrole/parent-child" xlink:from="NCA" xlink:to="PPE" order="1"/>
                <link:presentationArc xlink:type="arc" xlink:arcrole="http://www.xbrl.org/2003/arcrole/parent-child" xlink:from="R" xlink:to="CL" order="3"/>
              </link:presentationLink>
              <link:presentationLink xlink:type="extended" xlink:role="http://dart.fss.or.kr/role/ifrs/dart_role-D310000">
                <link:loc xlink:type="locator" xlink:href="e.xsd#ifrs-full_IncomeStatementAbstract" xlink:label="IR"/>
                <link:loc xlink:type="locator" xlink:href="e.xsd#dart_OperatingIncomeLoss" xlink:label="OI"/>
                <link:presentationArc xlink:type="arc" xlink:arcrole="http://www.xbrl.org/2003/arcrole/parent-child" xlink:from="IR" xlink:to="OI" order="1"/>
              </link:presentationLink>
            </link:linkbase>
            """;
        var lab = """
            <?xml version="1.0" encoding="utf-8"?>
            <link:linkbase xmlns:link="http://www.xbrl.org/2003/linkbase" xmlns:xlink="http://www.w3.org/1999/xlink">
              <link:labelLink xlink:type="extended" xlink:role="http://www.xbrl.org/2003/role/link">
                <link:loc xlink:type="locator" xlink:href="e.xsd#ifrs-full_CurrentAssets" xlink:label="CA"/>
                <link:label xlink:type="resource" xlink:label="CA_ko" xlink:role="http://www.xbrl.org/2003/role/label" xml:lang="ko">유동자산</link:label>
                <link:labelArc xlink:type="arc" xlink:arcrole="http://www.xbrl.org/2003/arcrole/concept-label" xlink:from="CA" xlink:to="CA_ko"/>
                <link:loc xlink:type="locator" xlink:href="e.xsd#ifrs-full_NoncurrentAssets" xlink:label="NCA"/>
                <link:label xlink:type="resource" xlink:label="NCA_ko" xlink:role="http://www.xbrl.org/2003/role/label" xml:lang="ko">비유동자산</link:label>
                <link:labelArc xlink:type="arc" xlink:arcrole="http://www.xbrl.org/2003/arcrole/concept-label" xlink:from="NCA" xlink:to="NCA_ko"/>
                <link:loc xlink:type="locator" xlink:href="e.xsd#ifrs-full_PropertyPlantAndEquipment" xlink:label="PPE"/>
                <link:label xlink:type="resource" xlink:label="PPE_ko" xlink:role="http://www.xbrl.org/2003/role/label" xml:lang="ko">유형자산</link:label>
                <link:labelArc xlink:type="arc" xlink:arcrole="http://www.xbrl.org/2003/arcrole/concept-label" xlink:from="PPE" xlink:to="PPE_ko"/>
                <link:loc xlink:type="locator" xlink:href="e.xsd#ifrs-full_CurrentLiabilities" xlink:label="CL"/>
                <link:label xlink:type="resource" xlink:label="CL_ko" xlink:role="http://www.xbrl.org/2003/role/label" xml:lang="ko">유동부채</link:label>
                <link:labelArc xlink:type="arc" xlink:arcrole="http://www.xbrl.org/2003/arcrole/concept-label" xlink:from="CL" xlink:to="CL_ko"/>
                <link:loc xlink:type="locator" xlink:href="e.xsd#dart_OperatingIncomeLoss" xlink:label="OI"/>
                <link:label xlink:type="resource" xlink:label="OI_ko" xlink:role="http://www.xbrl.org/2003/role/label" xml:lang="ko">영업이익</link:label>
                <link:labelArc xlink:type="arc" xlink:arcrole="http://www.xbrl.org/2003/arcrole/concept-label" xlink:from="OI" xlink:to="OI_ko"/>
              </link:labelLink>
            </link:linkbase>
            """;
        var xbrl = $$"""
            <?xml version="1.0" encoding="utf-8"?>
            <xbrli:xbrl xmlns:xbrli="http://www.xbrl.org/2003/instance" xmlns:iso4217="http://www.xbrl.org/2003/iso4217"
                xmlns:ifrs-full="http://xbrl.ifrs.org/taxonomy/2018-03-16/ifrs-full" xmlns:dart="http://dart.fss.or.kr/taxonomy/2018-03-16/dart">
              <xbrli:unit id="U1"><xbrli:measure>iso4217:{{currency}}</xbrli:measure></xbrli:unit>
              <xbrli:context id="Inst"><xbrli:entity><xbrli:identifier scheme="http://dart.fss.or.kr">{{Corp}}</xbrli:identifier></xbrli:entity><xbrli:period><xbrli:instant>{{endStr}}</xbrli:instant></xbrli:period></xbrli:context>
              <xbrli:context id="Cur"><xbrli:entity><xbrli:identifier scheme="http://dart.fss.or.kr">{{Corp}}</xbrli:identifier></xbrli:entity><xbrli:period><xbrli:startDate>{{curStart}}</xbrli:startDate><xbrli:endDate>{{endStr}}</xbrli:endDate></xbrli:period></xbrli:context>
              {{cumContext}}
              <ifrs-full:CurrentAssets contextRef="Inst" unitRef="U1" decimals="0">{{currentAssets.ToString(inv)}}</ifrs-full:CurrentAssets>
              <ifrs-full:NoncurrentAssets contextRef="Inst" unitRef="U1" decimals="0">{{ppe.ToString(inv)}}</ifrs-full:NoncurrentAssets>
              <ifrs-full:PropertyPlantAndEquipment contextRef="Inst" unitRef="U1" decimals="0">{{ppe.ToString(inv)}}</ifrs-full:PropertyPlantAndEquipment>
              <ifrs-full:CurrentLiabilities contextRef="Inst" unitRef="U1" decimals="0">{{currentLiabilities.ToString(inv)}}</ifrs-full:CurrentLiabilities>
              <dart:OperatingIncomeLoss contextRef="Cur" unitRef="U1" decimals="0">{{operatingIncome.ToString(inv)}}</dart:OperatingIncomeLoss>
              {{cumFact}}
            </xbrli:xbrl>
            """;
        return Zip(
            ("doc.xbrl", Encoding.UTF8.GetBytes(xbrl.Trim())),
            ("e.xsd", Encoding.UTF8.GetBytes(xsd.Trim())),
            ("e_pre.xml", Encoding.UTF8.GetBytes(pre.Trim())),
            ("e_lab-ko.xml", Encoding.UTF8.GetBytes(lab.Trim())));
    }

    private static byte[] Gzip(string text)
    {
        using var memory = new MemoryStream();
        using (var gz = new GZipStream(memory, CompressionLevel.Fastest, leaveOpen: true))
        {
            gz.Write(Encoding.UTF8.GetBytes(text));
        }

        return memory.ToArray();
    }

    private void Write(string relative, byte[] bytes)
    {
        var full = Path.Combine(Folder, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllBytes(full, bytes);
    }

    private void WriteFsAnswer(string corp, int year, string reprt, string rceptNo, long operatingIncome, long? cumulative = null, string fsDiv = "CFS")
    {
        var inv = CultureInfo.InvariantCulture;
        var rows = new List<object>
        {
            new { rcept_no = rceptNo, reprt_code = reprt, bsns_year = year.ToString(inv), corp_code = corp, sj_div = "BS", account_id = "ifrs-full_CurrentAssets", account_nm = "유동자산", thstrm_amount = "2000000000000", ord = "1", currency = "KRW" },
            new { rcept_no = rceptNo, reprt_code = reprt, bsns_year = year.ToString(inv), corp_code = corp, sj_div = "BS", account_id = "ifrs-full_NoncurrentAssets", account_nm = "비유동자산", thstrm_amount = "1500000000000", ord = "2", currency = "KRW" },
            new { rcept_no = rceptNo, reprt_code = reprt, bsns_year = year.ToString(inv), corp_code = corp, sj_div = "BS", account_id = "ifrs-full_PropertyPlantAndEquipment", account_nm = "유형자산", thstrm_amount = "1500000000000", ord = "3", currency = "KRW" },
            new { rcept_no = rceptNo, reprt_code = reprt, bsns_year = year.ToString(inv), corp_code = corp, sj_div = "BS", account_id = "ifrs-full_CurrentLiabilities", account_nm = "유동부채", thstrm_amount = "800000000000", ord = "4", currency = "KRW" },
            new { rcept_no = rceptNo, reprt_code = reprt, bsns_year = year.ToString(inv), corp_code = corp, sj_div = "IS", account_id = "dart_OperatingIncomeLoss", account_nm = "영업이익", thstrm_amount = operatingIncome.ToString(inv), thstrm_add_amount = cumulative?.ToString(inv) ?? string.Empty, ord = "1", currency = "KRW" }
        };
        var json = JsonSerializer.Serialize(new { status = "000", message = "정상", list = rows });
        Write(Path.Combine("raw", "dart", "fs", corp, $"{year:0000}-{reprt}-{fsDiv}.json.gz"), Gzip(json));
    }

    private void SeedCompany(IEnumerable<(string RceptNo, string ReportName, string Filed)> list2015, IEnumerable<(string RceptNo, string ReportName, string Filed)>? list2021 = null)
    {
        var symbolMap = JsonSerializer.Serialize(new
        {
            version = 1,
            entries = new[]
            {
                new { code = Code, name = "가상전자", firstDay = "2015-01-02", lastDay = "2024-12-30", corpCode = Corp }
            }
        });
        Write(DartCompanies.SymbolMapPath, Encoding.UTF8.GetBytes(symbolMap));
        Write(Path.Combine("raw", "dart", "company", Corp + ".json.gz"), Gzip("""{"status":"000","induty_code":"26110","acc_mt":"12"}"""));

        static string ListJson(IEnumerable<(string RceptNo, string ReportName, string Filed)> rows)
        {
            var items = rows.Select(r => new { rcept_no = r.RceptNo, report_nm = r.ReportName, rcept_dt = r.Filed }).ToList();
            return JsonSerializer.Serialize(new { status = "000", total_page = 1, list = items });
        }

        Write(Path.Combine("raw", "dart", "list-2015", Corp + ".json.gz"), Gzip(ListJson(list2015)));
        Write(Path.Combine("raw", "dart", "list", Corp + ".json.gz"), Gzip(ListJson(list2021 ?? [])));
    }

    private void WriteMarketDay(DateOnly day)
    {
        var inv = CultureInfo.InvariantCulture;
        var ymd = day.ToString("yyyyMMdd", inv);
        var key = day.ToString("yyyy-MM-dd", inv);
        var stockJson = JsonSerializer.Serialize(new
        {
            response = new
            {
                body = new
                {
                    items = new
                    {
                        item = new[]
                        {
                            new { basDt = ymd, srtnCd = Code, isinCd = "KR7000020000", itmsNm = "가상전자", mrktCtg = "KOSPI", clpr = "50000", fltRt = "0.50", mrktTotAmt = "5000000000000", lstgStCnt = "100000000" }
                        }
                    }
                }
            }
        });
        var listedJson = JsonSerializer.Serialize(new
        {
            response = new
            {
                body = new
                {
                    items = new
                    {
                        item = new[]
                        {
                            new { basDt = ymd, srtnCd = "A" + Code, isinCd = "KR7000020000", itmsNm = "가상전자", mrktCtg = "KOSPI", crno = "1101110000001" }
                        }
                    }
                }
            }
        });
        Write(DataGoApi.StockPrice.RawPath(day), Gzip(stockJson));
        Write(DataGoApi.ListedInfo.RawPath(day), Gzip(listedJson));

        var summariesPath = Path.Combine(Folder, MarketFetch.SummaryPath);
        var summaries = File.Exists(summariesPath)
            ? JsonSerializer.Deserialize<SortedDictionary<string, MarketDay>>(File.ReadAllBytes(summariesPath), new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!
            : new SortedDictionary<string, MarketDay>(StringComparer.Ordinal);
        summaries[key] = new MarketDay { Closed = false, KospiRows = 1, KosdaqRows = 0, BigCommons = [Code], RawBytes = 100 };
        Write(MarketFetch.SummaryPath, JsonSerializer.SerializeToUtf8Bytes(summaries, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
    }

    // ---- tests ----

    [Fact]
    public void ReadXbrl_InterimQuarterlyHalfThirdAndNonKrw()
    {
        // 1Q (11013): 3-month amount is also cumulative.
        var q1 = DartOldParser.ReadXbrl(InterimOrAnnualXbrlZip(new DateOnly(2018, 3, 31), "11013", 100_000_000_000), new DateOnly(2018, 3, 31), "11013");
        Assert.NotNull(q1.Chosen);
        var q1Line = q1.Chosen!.Lines.Single(l => l.AccountId == "dart_OperatingIncomeLoss");
        Assert.Equal(100_000_000_000m, q1Line.Amount);
        Assert.Equal(100_000_000_000m, q1Line.CumulativeAmount);
        Assert.Equal("KRW", q1.Chosen.Currency);

        // H1 (11012): 3-month amount AND 6-month cumulative.
        var h1 = DartOldParser.ReadXbrl(InterimOrAnnualXbrlZip(new DateOnly(2018, 6, 30), "11012", 120_000_000_000, 220_000_000_000), new DateOnly(2018, 6, 30), "11012");
        Assert.NotNull(h1.Chosen);
        var h1Line = h1.Chosen!.Lines.Single(l => l.AccountId == "dart_OperatingIncomeLoss");
        Assert.Equal(120_000_000_000m, h1Line.Amount);
        Assert.Equal(220_000_000_000m, h1Line.CumulativeAmount);

        // 3Q (11014): 3-month amount AND 9-month cumulative round-tripped through ToAnswer + DartLine.Parse.
        var q3 = DartOldParser.ReadXbrl(InterimOrAnnualXbrlZip(new DateOnly(2018, 9, 30), "11014", 130_000_000_000, 350_000_000_000), new DateOnly(2018, 9, 30), "11014");
        Assert.NotNull(q3.Chosen);
        var answerBytes = DartOldParser.ToAnswer(Corp, "20181114000001", 2018, DartOriginalReports.SourceOrigXbrl, q3.Chosen!, null, null, "11014");
        var parsed = DartLine.Parse(answerBytes).Single(l => l.AccountId == "dart_OperatingIncomeLoss");
        Assert.Equal(130_000_000_000m, parsed.Amount);
        Assert.Equal(350_000_000_000m, parsed.CumulativeAmount);
        Assert.Equal("KRW", parsed.Currency);

        // Non-KRW unit (USD) is preserved so filings marks it NotKrw.
        var usd = DartOldParser.ReadXbrl(InterimOrAnnualXbrlZip(new DateOnly(2018, 9, 30), "11014", 50_000_000, 140_000_000, currency: "USD"), new DateOnly(2018, 9, 30), "11014");
        Assert.NotNull(usd.Chosen);
        Assert.Equal("USD", usd.Chosen!.Currency);
        var usdAnswer = DartOldParser.ToAnswer(Corp, "20181114000002", 2018, DartOriginalReports.SourceOrigXbrl, usd.Chosen!, null, null, "11014");
        Assert.All(DartLine.Parse(usdAnswer), l => Assert.Equal("USD", l.Currency));
    }

    [Fact]
    public async Task FetchDartOrig_FetchesOnlyEarlierVersionsOfCorrectedPeriods_ResumesAndRedactsKey()
    {
        SeedCompany(
        [
            // Uncorrected 1Q: must NOT be fetched.
            ("20180515000001", "분기보고서 (2018.03)", "20180515"),
            // Same-day correction H1: must NOT be fetched.
            ("20180814000001", "반기보고서 (2018.06)", "20180814"),
            ("20180814000002", "[기재정정]반기보고서 (2018.06)", "20180814"),
            // Corrected 3Q (filed 2 years later): original MUST be fetched.
            ("20181114000001", "분기보고서 (2018.09)", "20181114"),
            ("20200501000001", "[기재정정]분기보고서 (2018.09)", "20200501"),
            // Corrected Annual with unreadable intermediate attachment-only correction (014): both earlier versions asked.
            ("20190329000001", "사업보고서 (2018.12)", "20190329"),
            ("20190510000001", "[첨부정정]사업보고서 (2018.12)", "20190510"),
            ("20200501000002", "[기재정정]사업보고서 (2018.12)", "20200501")
        ]);
        WriteFsAnswer(Corp, 2018, "11013", "20180515000001", 100_000_000_000, 100_000_000_000);
        WriteFsAnswer(Corp, 2018, "11012", "20180814000002", 110_000_000_000, 210_000_000_000);
        WriteFsAnswer(Corp, 2018, "11014", "20200501000001", 140_000_000_000, 350_000_000_000);
        WriteFsAnswer(Corp, 2018, "11011", "20200501000002", 550_000_000_000);

        _dart.Xbrl[("20181114000001", "11014")] = InterimOrAnnualXbrlZip(new DateOnly(2018, 9, 30), "11014", 120_000_000_000, 330_000_000_000);
        _dart.Xbrl[("20190329000001", "11011")] = InterimOrAnnualXbrlZip(new DateOnly(2018, 12, 31), "11011", 490_000_000_000);
        // 20190510000001 not in _dart.Xbrl → returns 014 (no file).

        var (code, output) = await Run("fetch", "--dart-orig");
        Assert.Equal(BacktestCommandLine.ExitOk, code);
        Assert.Equal(3, _dart.Calls);
        Assert.DoesNotContain(FakeDartKey, output, StringComparison.Ordinal);

        Assert.True(File.Exists(Path.Combine(Folder, DartOriginalReports.AnswerFile(Corp, "20181114000001"))));
        Assert.True(File.Exists(Path.Combine(Folder, DartOriginalReports.AnswerFile(Corp, "20190329000001"))));
        Assert.False(File.Exists(Path.Combine(Folder, DartOriginalReports.AnswerFile(Corp, "20190510000001"))));
        Assert.Contains("orig/20190510000001/11011", File.ReadAllText(Path.Combine(Folder, DartOriginalReports.MissingPath)), StringComparison.Ordinal);

        // Second run: 0 API calls (re-parses cached ZIPs + respects orig-missing.json).
        var callsBefore = _dart.Calls;
        (code, output) = await Run("fetch", "--dart-orig");
        Assert.Equal(BacktestCommandLine.ExitOk, code);
        Assert.Equal(callsBefore, _dart.Calls);

        // Secret key never leaks to any written file.
        foreach (var file in Directory.EnumerateFiles(Folder, "*", SearchOption.AllDirectories))
        {
            var raw = File.ReadAllBytes(file);
            Assert.DoesNotContain(FakeDartKey, Encoding.UTF8.GetString(raw), StringComparison.Ordinal);
        }

        // Rejects --from/--to.
        (code, output) = await Run("fetch", "--dart-orig", "--from", "2018-01-01");
        Assert.Equal(BacktestCommandLine.ExitUsage, code);
        Assert.Contains("--dart-orig 는 --from/--to 를 받지 않습니다", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task P2_EndToEnd_FilingsBuildAndLookAheadProbe_BeforeAndAfterCorrection()
    {
        SeedCompany(
        [
            ("20180515000001", "분기보고서 (2018.03)", "20180515"),
            ("20180814000001", "반기보고서 (2018.06)", "20180814"),
            // 2018.09 3Q: original 120B (cum 330B) on 2018-11-14; corrected 140B (cum 350B) on 2020-05-01.
            ("20181114000001", "분기보고서 (2018.09)", "20181114"),
            ("20200501000001", "[기재정정]분기보고서 (2018.09)", "20200501"),
            // 2018.12 Annual: original 490B on 2019-03-29 (4Q = 490 - 330 = 160B);
            // unreadable [첨부정정] on 2019-05-10 (014); corrected 550B on 2020-05-01 (4Q = 550 - 350 = 200B).
            ("20190329000001", "사업보고서 (2018.12)", "20190329"),
            ("20190510000001", "[첨부정정]사업보고서 (2018.12)", "20190510"),
            ("20200501000002", "[기재정정]사업보고서 (2018.12)", "20200501"),
            // 2019.03 1Q: uncorrected 130B on 2019-05-15.
            ("20190515000001", "분기보고서 (2019.03)", "20190515"),
            // 2019.06~2020.03 uncorrected quarters so 2020-05-04 has a 4-quarter window ending 2019.12 or 2020.03.
            ("20190814000001", "반기보고서 (2019.06)", "20190814"),
            ("20191114000001", "분기보고서 (2019.09)", "20191114"),
            ("20200330000001", "사업보고서 (2019.12)", "20200330")
        ]);
        WriteFsAnswer(Corp, 2018, "11013", "20180515000001", 100_000_000_000, 100_000_000_000);
        WriteFsAnswer(Corp, 2018, "11012", "20180814000001", 110_000_000_000, 210_000_000_000);
        WriteFsAnswer(Corp, 2018, "11014", "20200501000001", 140_000_000_000, 350_000_000_000);
        WriteFsAnswer(Corp, 2018, "11011", "20200501000002", 550_000_000_000);
        WriteFsAnswer(Corp, 2019, "11013", "20190515000001", 130_000_000_000, 130_000_000_000);
        WriteFsAnswer(Corp, 2019, "11012", "20190814000001", 120_000_000_000, 250_000_000_000);
        WriteFsAnswer(Corp, 2019, "11014", "20191114000001", 150_000_000_000, 400_000_000_000);
        WriteFsAnswer(Corp, 2019, "11011", "20200330000001", 600_000_000_000);

        _dart.Xbrl[("20181114000001", "11014")] = InterimOrAnnualXbrlZip(new DateOnly(2018, 9, 30), "11014", 120_000_000_000, 330_000_000_000);
        _dart.Xbrl[("20190329000001", "11011")] = InterimOrAnnualXbrlZip(new DateOnly(2018, 12, 31), "11011", 490_000_000_000);

        var (code, _) = await Run("fetch", "--dart-orig");
        Assert.Equal(BacktestCommandLine.ExitOk, code);
        (code, _) = await Run("filings");
        Assert.Equal(BacktestCommandLine.ExitOk, code);

        // Verify derived/filings/ has both versions of 2018.12 with separate point-in-time 4Q values.
        var store = new MfHistoryStore(Folder, new SecretRedactor([]));
        var filingsJson = JsonSerializer.Deserialize<DartFilings.CompanyFilings>(
            File.ReadAllBytes(store.PathOf(DartFilings.FilingsPath(Corp))),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        var annual2018 = filingsJson.Periods.Where(p => p.End == new DateOnly(2018, 12, 31)).ToList();
        Assert.Equal(2, annual2018.Count);
        Assert.Equal(DartOriginalReports.SourceOrigXbrl, annual2018[0].Source);
        Assert.Equal(new DateOnly(2019, 3, 29), annual2018[0].ValuesFiled);
        Assert.Equal(new DateOnly(2019, 3, 29), annual2018[0].QuarterKnownFrom);
        Assert.Equal(160_000_000_000m, annual2018[0].Quarter!["OperatingIncome"]); // 490B - 330B (original 3Q)
        Assert.Null(annual2018[1].Source);
        Assert.Equal(new DateOnly(2020, 5, 1), annual2018[1].ValuesFiled);
        Assert.Equal(new DateOnly(2020, 5, 1), annual2018[1].QuarterKnownFrom);
        Assert.Equal(200_000_000_000m, annual2018[1].Quarter!["OperatingIncome"]); // 550B - 350B (corrected 3Q)

        // Day 1: 2019-06-03 (after original 2018.12 + unreadable [첨부정정] 2019-05-10 + 2019.03 1Q, BEFORE 2020-05-01 correction).
        var dayBefore = new DateOnly(2019, 6, 3);
        WriteMarketDay(dayBefore);
        var build = new HistoryBuild(store, filingLagDays: 1, TextWriter.Null);
        var resBefore = build.BuildDay(dayBefore, null);
        Assert.Single(resBefore.Ranking);
        // Original TTM = 2018.06 (110B) + orig 2018.09 (120B) + orig 2018.12 4Q (160B) + 2019.03 (130B) = 520B.
        Assert.Equal(520_000_000_000m, resBefore.Ranking[0].Company.OperatingIncome.MedianKrw);
        Assert.Equal(new DateOnly(2019, 3, 31), resBefore.Companies.Single().LatestEnd);

        // Look-ahead probe on 2019-06-03 MUST be byte-for-byte identical.
        var scratchDir = Path.Combine(_root, "probe-before");
        var probeBefore = FeedLookAheadProbe.Run(store, new MfHistoryStore(scratchDir, new SecretRedactor([])), dayBefore, filingLagDays: 1);
        Assert.True(probeBefore.Same, probeBefore.Difference);

        // Day 2: 2020-05-04 (after 2020-05-01 correction). Check 2019-04-15 vs a synthetic period still referencing 2018.12:
        // On 2020-05-04, latest is 2019.12 (TTM = 130+120+150+200 = 600B) and probe also passes byte-for-byte.
        var dayAfter = new DateOnly(2020, 5, 4);
        WriteMarketDay(dayAfter);
        var resAfter = build.BuildDay(dayAfter, null);
        Assert.Single(resAfter.Ranking);
        Assert.Equal(600_000_000_000m, resAfter.Ranking[0].Company.OperatingIncome.MedianKrw);
        var probeAfter = FeedLookAheadProbe.Run(store, new MfHistoryStore(Path.Combine(_root, "probe-after"), new SecretRedactor([])), dayAfter, filingLagDays: 1);
        Assert.True(probeAfter.Same, probeAfter.Difference);
    }

    [Fact]
    public async Task P2_OriginalMissing014_FallsBackCleanlyToP3()
    {
        SeedCompany(
        [
            ("20180515000001", "분기보고서 (2018.03)", "20180515"),
            ("20180814000001", "반기보고서 (2018.06)", "20180814"),
            ("20181114000001", "분기보고서 (2018.09)", "20181114"),
            ("20190329000001", "사업보고서 (2018.12)", "20190329"),
            ("20200501000002", "[기재정정]사업보고서 (2018.12)", "20200501"),
            ("20190515000001", "분기보고서 (2019.03)", "20190515")
        ]);
        WriteFsAnswer(Corp, 2018, "11013", "20180515000001", 100_000_000_000, 100_000_000_000);
        WriteFsAnswer(Corp, 2018, "11012", "20180814000001", 110_000_000_000, 210_000_000_000);
        WriteFsAnswer(Corp, 2018, "11014", "20181114000001", 120_000_000_000, 330_000_000_000);
        WriteFsAnswer(Corp, 2018, "11011", "20200501000002", 550_000_000_000);
        WriteFsAnswer(Corp, 2019, "11013", "20190515000001", 130_000_000_000, 130_000_000_000);
        // No XBRL in _dart.Xbrl → 20190329000001 returns 014.

        var (code, _) = await Run("fetch", "--dart-orig");
        Assert.Equal(BacktestCommandLine.ExitOk, code);
        (code, _) = await Run("filings");
        Assert.Equal(BacktestCommandLine.ExitOk, code);

        var day = new DateOnly(2019, 6, 3);
        WriteMarketDay(day);
        var store = new MfHistoryStore(Folder, new SecretRedactor([]));
        var build = new HistoryBuild(store, filingLagDays: 1, TextWriter.Null);
        var result = build.BuildDay(day, null);
        // P3 steps back to 2018.09 (which only has 3 quarters 2018.03/06/09, missing 2017.12) → MissingQuarters, NEVER uses 2020 corrected 550B.
        Assert.Empty(result.Ranking);
        Assert.Equal(ExclusionReason.MissingQuarters, result.Companies.Single().Excluded);

        var probe = FeedLookAheadProbe.Run(store, new MfHistoryStore(Path.Combine(_root, "probe-p3"), new SecretRedactor([])), day, filingLagDays: 1);
        Assert.True(probe.Same, probe.Difference);
    }

    [Fact]
    public async Task Fy2015_AnnualOnlyTtm_WorksThrough2016Q3_AndPassesLookAheadProbe()
    {
        // Real OpenDART shape: FY2015 has ONLY annual (11011), no 2015 Q1–Q3; quarterly starts at 2016 Q1.
        SeedCompany(
        [
            ("20160330000001", "사업보고서 (2015.12)", "20160330"),
            ("20160516000001", "분기보고서 (2016.03)", "20160516"),
            ("20160816000001", "반기보고서 (2016.06)", "20160816"),
            ("20161114000001", "분기보고서 (2016.09)", "20161114")
        ]);
        WriteFsAnswer(Corp, 2015, "11011", "20160330000001", 400_000_000_000);
        WriteFsAnswer(Corp, 2016, "11013", "20160516000001", 105_000_000_000, 105_000_000_000);
        WriteFsAnswer(Corp, 2016, "11012", "20160816000001", 115_000_000_000, 220_000_000_000);
        WriteFsAnswer(Corp, 2016, "11014", "20161114000001", 125_000_000_000, 345_000_000_000);

        var (code, _) = await Run("filings");
        Assert.Equal(BacktestCommandLine.ExitOk, code);

        var store = new MfHistoryStore(Folder, new SecretRedactor([]));
        var build = new HistoryBuild(store, filingLagDays: 1, TextWriter.Null);
        foreach (var (day, expectedLatest) in new[]
        {
            (new DateOnly(2016, 4, 15), new DateOnly(2015, 12, 31)),
            (new DateOnly(2016, 7, 1), new DateOnly(2016, 3, 31)),
            (new DateOnly(2016, 12, 1), new DateOnly(2016, 9, 30))
        })
        {
            WriteMarketDay(day);
            var res = build.BuildDay(day, null);
            Assert.Single(res.Ranking);
            Assert.Equal(400_000_000_000m, res.Ranking[0].Company.OperatingIncome.MedianKrw);
            Assert.Equal(expectedLatest, res.Companies.Single().LatestEnd);

            var probe = FeedLookAheadProbe.Run(store, new MfHistoryStore(Path.Combine(_root, $"probe-{day:yyyyMMdd}"), new SecretRedactor([])), day, filingLagDays: 1);
            Assert.True(probe.Same, probe.Difference);
        }
    }

    [Fact]
    public void ReadXbrl_RecoversUnextendedStandardFactsFromInstance_WhenOmittedFromExtensionPresentationLinkbase()
    {
        // Mirrors real OpenDART fnlttXbrl.xml ZIPs: entity_pre.xml only holds company extensions (Revenue, CostOfSales,
        // CurrentAssets, CurrentLiabilities) and omits unextended base-taxonomy leaves (dart:OperatingIncomeLoss,
        // CashAndCashEquivalents, PropertyPlantAndEquipment, LongtermBorrowings, NoncontrollingInterests).
        var pre = """
            <?xml version="1.0" encoding="utf-8"?>
            <link:linkbase xmlns:link="http://www.xbrl.org/2003/linkbase" xmlns:xlink="http://www.w3.org/1999/xlink">
              <link:presentationLink xlink:type="extended" xlink:role="http://dart.fss.or.kr/role/ifrs/dart_2018-11-30_role-D210000">
                <link:loc xlink:type="locator" xlink:href="x.xsd#ifrs-full_AssetsAbstract" xlink:label="root"/>
                <link:loc xlink:type="locator" xlink:href="x.xsd#ifrs-full_CurrentAssets" xlink:label="ca"/>
                <link:loc xlink:type="locator" xlink:href="x.xsd#ifrs-full_CurrentLiabilities" xlink:label="cl"/>
                <link:presentationArc xlink:type="arc" xlink:from="root" xlink:to="ca" order="1"/>
                <link:presentationArc xlink:type="arc" xlink:from="root" xlink:to="cl" order="2"/>
              </link:presentationLink>
              <link:presentationLink xlink:type="extended" xlink:role="http://dart.fss.or.kr/role/ifrs/dart_2018-11-30_role-D310000">
                <link:loc xlink:type="locator" xlink:href="x.xsd#ifrs-full_IncomeStatementAbstract" xlink:label="iroot"/>
                <link:loc xlink:type="locator" xlink:href="x.xsd#ifrs-full_Revenue" xlink:label="rev"/>
                <link:loc xlink:type="locator" xlink:href="x.xsd#ifrs-full_CostOfSales" xlink:label="cos"/>
                <link:presentationArc xlink:type="arc" xlink:from="iroot" xlink:to="rev" order="1"/>
                <link:presentationArc xlink:type="arc" xlink:from="iroot" xlink:to="cos" order="2"/>
              </link:presentationLink>
            </link:linkbase>
            """;

        var instance = """
            <?xml version="1.0" encoding="utf-8"?>
            <xbrli:xbrl xmlns:xbrli="http://www.xbrl.org/2003/instance"
                        xmlns:iso4217="http://www.xbrl.org/2003/iso4217"
                        xmlns:ifrs-full="http://xbrl.ifrs.org/taxonomy/2018-03-16/ifrs-full"
                        xmlns:dart-core="http://dart.fss.or.kr/xbrl/dgt/2018-11-30/dart-core">
              <xbrli:unit id="KRW"><xbrli:measure>iso4217:KRW</xbrli:measure></xbrli:unit>
              <xbrli:context id="C_INST">
                <xbrli:entity><xbrli:identifier scheme="http://dart.fss.or.kr">00000020</xbrli:identifier></xbrli:entity>
                <xbrli:period><xbrli:instant>2018-09-30</xbrli:instant></xbrli:period>
              </xbrli:context>
              <xbrli:context id="C_3M">
                <xbrli:entity><xbrli:identifier scheme="http://dart.fss.or.kr">00000020</xbrli:identifier></xbrli:entity>
                <xbrli:period><xbrli:startDate>2018-07-01</xbrli:startDate><xbrli:endDate>2018-09-30</xbrli:endDate></xbrli:period>
              </xbrli:context>
              <xbrli:context id="C_9M">
                <xbrli:entity><xbrli:identifier scheme="http://dart.fss.or.kr">00000020</xbrli:identifier></xbrli:entity>
                <xbrli:period><xbrli:startDate>2018-01-01</xbrli:startDate><xbrli:endDate>2018-09-30</xbrli:endDate></xbrli:period>
              </xbrli:context>
              <ifrs-full:CurrentAssets contextRef="C_INST" unitRef="KRW">2000000000000</ifrs-full:CurrentAssets>
              <ifrs-full:CurrentLiabilities contextRef="C_INST" unitRef="KRW">800000000000</ifrs-full:CurrentLiabilities>
              <ifrs-full:CashAndCashEquivalents contextRef="C_INST" unitRef="KRW">300000000000</ifrs-full:CashAndCashEquivalents>
              <ifrs-full:PropertyPlantAndEquipment contextRef="C_INST" unitRef="KRW">1500000000000</ifrs-full:PropertyPlantAndEquipment>
              <ifrs-full:LongtermBorrowings contextRef="C_INST" unitRef="KRW">400000000000</ifrs-full:LongtermBorrowings>
              <ifrs-full:NoncontrollingInterests contextRef="C_INST" unitRef="KRW">50000000000</ifrs-full:NoncontrollingInterests>
              <ifrs-full:Revenue contextRef="C_3M" unitRef="KRW">900000000000</ifrs-full:Revenue>
              <ifrs-full:CostOfSales contextRef="C_3M" unitRef="KRW">600000000000</ifrs-full:CostOfSales>
              <dart-core:OperatingIncomeLoss contextRef="C_3M" unitRef="KRW">120000000000</dart-core:OperatingIncomeLoss>
              <dart-core:OperatingIncomeLoss contextRef="C_9M" unitRef="KRW">350000000000</dart-core:OperatingIncomeLoss>
            </xbrli:xbrl>
            """;

        var zip = Zip(("entity_pre.xml", Encoding.UTF8.GetBytes(pre)), ("entity.xbrl", Encoding.UTF8.GetBytes(instance)));
        var reading = DartOldParser.ReadXbrl(zip, new DateOnly(2018, 9, 30), "11014");

        Assert.NotNull(reading.Chosen);
        Assert.Equal("CFS", reading.Chosen!.FsDiv);

        var answer = DartOldParser.ToAnswer(Corp, "20181114000001", 2018, DartOriginalReports.SourceOrigXbrl, reading.Chosen, null, null, "11014");
        var tableReading = AccountTable.BuiltIn().Read(DartLine.Parse(answer), deriveOperatingIncome: false);

        Assert.False(tableReading.IncomeOutOfOrder);
        Assert.True(tableReading.BalanceSheetSplit);
        Assert.Equal(120_000_000_000m, tableReading.Amounts["OperatingIncome"]);
        Assert.Equal(350_000_000_000m, tableReading.Cumulative["OperatingIncome"]);
        Assert.Equal(2_000_000_000_000m, tableReading.Amounts["CurrentAssets"]);
        Assert.Equal(800_000_000_000m, tableReading.Amounts["CurrentLiabilities"]);
        Assert.Equal(300_000_000_000m, tableReading.Amounts["CashAndEquivalents"]);
        Assert.Equal(1_500_000_000_000m, tableReading.Amounts["PropertyPlantAndEquipment"]);
        Assert.Equal(400_000_000_000m, tableReading.Amounts["LongTermBorrowings"]);
        Assert.Equal(50_000_000_000m, tableReading.Amounts["NonControllingInterest"]);
    }

    [Fact]
    public async Task IncompleteOrigXbrl_MissingOperatingIncome_FallsBackToP3WithoutPoisoningPeriod()
    {
        SeedCompany(
        [
            ("20180515000001", "분기보고서 (2018.03)", "20180515"),
            ("20180814000001", "반기보고서 (2018.06)", "20180814"),
            ("20181114000001", "분기보고서 (2018.09)", "20181114"),
            ("20190329000001", "사업보고서 (2018.12)", "20190329"),
            ("20190515000001", "분기보고서 (2019.03)", "20190515"),
            ("20200601000001", "[기재정정]분기보고서 (2019.03)", "20200601")
        ]);
        WriteFsAnswer(Corp, 2018, "11013", "20180515000001", 100_000_000_000, 100_000_000_000);
        WriteFsAnswer(Corp, 2018, "11012", "20180814000001", 110_000_000_000, 210_000_000_000);
        WriteFsAnswer(Corp, 2018, "11014", "20181114000001", 120_000_000_000, 330_000_000_000);
        WriteFsAnswer(Corp, 2018, "11011", "20190329000001", 460_000_000_000);
        WriteFsAnswer(Corp, 2019, "11013", "20200601000001", 140_000_000_000, 140_000_000_000);

        // Plant a broken orig-xbrl for 2019.03 that has BS + Revenue but NO OperatingIncome.
        var store = new MfHistoryStore(Folder, new SecretRedactor([]));
        var brokenStatements = new DartOldParser.Statements("CFS",
        [
            new("BS", "ifrs-full_CurrentAssets", "유동자산", 2_000_000_000_000m),
            new("BS", "ifrs-full_CurrentLiabilities", "유동부채", 800_000_000_000m),
            new("IS", "ifrs-full_Revenue", "매출액", 900_000_000_000m)
        ]);
        store.WriteGzipAtomic(
            DartOriginalReports.AnswerFile(Corp, "20190515000001"),
            DartOldParser.ToAnswer(Corp, "20190515000001", 2019, DartOriginalReports.SourceOrigXbrl, brokenStatements, null, null, "11013"));

        var (code, _) = await Run("filings");
        Assert.Equal(BacktestCommandLine.ExitOk, code);

        // On 2019-06-03 (after 2019.03 original filing, before 2020.06 correction): because broken orig-xbrl was
        // skipped back to P3, PickLatest steps back cleanly to 2018.12 (complete 4 quarters = 460B) instead of
        // picking 2019.03 without OperatingIncome and failing with MissingQuarters!
        var day = new DateOnly(2019, 6, 3);
        WriteMarketDay(day);
        var result = new HistoryBuild(store, filingLagDays: 1, TextWriter.Null).BuildDay(day, null);
        Assert.Single(result.Ranking);
        Assert.Equal(460_000_000_000m, result.Ranking[0].Company.OperatingIncome.MedianKrw);
        Assert.Equal(new DateOnly(2018, 12, 31), result.Companies.Single().LatestEnd);

        var probe = FeedLookAheadProbe.Run(store, new MfHistoryStore(Path.Combine(_root, "probe-broken-orig"), new SecretRedactor([])), day, filingLagDays: 1);
        Assert.True(probe.Same, probe.Difference);
    }

    [Fact]
    public async Task FeedLookAheadProbe_PassesWithMissingQuarterAndFutureQuarterKnownFrom()
    {
        // Case A: FY2015 annual report without OperatingIncome (Quarter == null && QuarterKnownFrom == null).
        // Case B: FY2016 annual report known on 2017-04-15 whose 3Q correction wasn't filed until 2017-06-01
        //         (QuarterKnownFrom in the future relative to 2017-04-15 — must NOT leak the future date in report).
        SeedCompany(
        [
            ("20160330000001", "사업보고서 (2015.12)", "20160330"),
            ("20161114000001", "분기보고서 (2016.09)", "20161114"),
            ("20170601000001", "[기재정정]분기보고서 (2016.09)", "20170601"),
            ("20170330000001", "사업보고서 (2016.12)", "20170330")
        ]);
        // 2015.12 without OperatingIncome (only BS + Revenue)
        var store = new MfHistoryStore(Folder, new SecretRedactor([]));
        var noOpBody = """
            {
              "status": "000", "message": "정상",
              "list": [
                { "rcept_no": "20160330000001", "reprt_code": "11011", "bsns_year": "2015", "corp_code": "00000020", "sj_div": "BS", "account_id": "ifrs-full_CurrentAssets", "account_nm": "유동자산", "thstrm_amount": "2000000000000", "ord": "1", "currency": "KRW" },
                { "rcept_no": "20160330000001", "reprt_code": "11011", "bsns_year": "2015", "corp_code": "00000020", "sj_div": "BS", "account_id": "ifrs-full_CurrentLiabilities", "account_nm": "유동부채", "thstrm_amount": "800000000000", "ord": "2", "currency": "KRW" },
                { "rcept_no": "20160330000001", "reprt_code": "11011", "bsns_year": "2015", "corp_code": "00000020", "sj_div": "IS", "account_id": "ifrs-full_Revenue", "account_nm": "매출액", "thstrm_amount": "900000000000", "ord": "1", "currency": "KRW" }
              ]
            }
            """;
        Write(Path.Combine("raw", "dart", "fs", Corp, "2015-11011-CFS.json.gz"), Gzip(noOpBody));
        WriteFsAnswer(Corp, 2016, "11014", "20170601000001", 120_000_000_000, 330_000_000_000);
        WriteFsAnswer(Corp, 2016, "11011", "20170330000001", 460_000_000_000);

        var (code, _) = await Run("filings");
        Assert.Equal(BacktestCommandLine.ExitOk, code);

        // Probe on 2016-07-01 (Case A: Quarter == null && QuarterKnownFrom == null).
        var day2016 = new DateOnly(2016, 7, 1);
        WriteMarketDay(day2016);
        var probe2016 = FeedLookAheadProbe.Run(store, new MfHistoryStore(Path.Combine(_root, "probe-20160701"), new SecretRedactor([])), day2016, filingLagDays: 1);
        Assert.True(probe2016.Same, probe2016.Difference);

        // Probe on 2017-04-15 (Case B: 2016.12 annual known, 3Q corrected in future 2017-06-01 -> report must not leak 2017-06-01).
        var day2017 = new DateOnly(2017, 4, 15);
        WriteMarketDay(day2017);
        var probe2017 = FeedLookAheadProbe.Run(store, new MfHistoryStore(Path.Combine(_root, "probe-20170415"), new SecretRedactor([])), day2017, filingLagDays: 1);
        Assert.True(probe2017.Same, probe2017.Difference);
        Assert.DoesNotContain("2017-06-01", probe2017.Full.Report ?? string.Empty, StringComparison.Ordinal);
    }

    private sealed class FakeDart
    {
        public Dictionary<(string RceptNo, string ReprtCode), byte[]> Xbrl { get; } = [];
        public int Calls { get; private set; }

        public HttpResponseMessage Answer(HttpRequestMessage request)
        {
            Calls++;
            var query = ParseQuery(request.RequestUri!.Query);
            Assert.Equal(FakeDartKey, query.GetValueOrDefault("crtfc_key"));
            if (!request.RequestUri.AbsolutePath.EndsWith("/fnlttXbrl.xml", StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"unexpected endpoint: {request.RequestUri.AbsolutePath}");
            }

            var key = (query.GetValueOrDefault("rcept_no") ?? string.Empty, query.GetValueOrDefault("reprt_code") ?? string.Empty);
            if (Xbrl.TryGetValue(key, out var zip))
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(zip) };
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""<?xml version="1.0" encoding="UTF-8"?><result><status>014</status><message>파일이 존재하지 않습니다.</message></result>""", Encoding.UTF8, "application/xml")
            };
        }

        private static Dictionary<string, string> ParseQuery(string query)
        {
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var part in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var eq = part.IndexOf('=', StringComparison.Ordinal);
                if (eq > 0)
                {
                    result[Uri.UnescapeDataString(part[..eq])] = Uri.UnescapeDataString(part[(eq + 1)..]);
                }
            }

            return result;
        }
    }
}
