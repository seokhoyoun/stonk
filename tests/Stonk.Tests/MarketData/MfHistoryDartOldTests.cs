using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using Stonk.Backtest.Cli;
using Stonk.Backtest.Cli.MfHistory;
using Stonk.Screener;
using Stonk.Tests.TestDoubles;

namespace Stonk.Tests.MarketData;

/// <summary>
/// The annual reports of fiscal years 2009–2014 (docs/magic-formula-history.md "2015년 앞의 사업보고서"): the
/// readers over hand-made XBRL and document fragments (cp949 bytes under a utf-8 declaration, the statements told
/// consolidated or separate by their section, letter-spaced titles, 대차대조표, a period split over two columns, the
/// summary section left alone, the shares table), <c>fetch --dart-old</c> against a made-up OpenDART (versions,
/// 014, today's share), <c>filings</c> over what it kept (each version from its own filing date), and build's annual
/// TTM rule (only up to fiscal 2014). No real filing is in the repository; every name and number is made up.
/// </summary>
public sealed class MfHistoryDartOldTests : IDisposable
{
    // Made up, shaped like a DART key (40 characters). Not anyone's key.
    private const string FakeDartKey = "fakedartkey0000000000000000000000test121";

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"stonk-mf-dartold-{Guid.NewGuid():N}");
    private readonly FakeTimeProvider _time = FakeTimeProvider.FromKst(2025, 1, 20, 14, 0);
    private readonly FakeDart _dart = new();
    private readonly StubHttpMessageHandler _handler;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public MfHistoryDartOldTests()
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

    // ---- made-up files ----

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

    /// <summary>cp949 bytes under a utf-8 declaration, as DART's 2010–2015 documents are (stonk#121).</summary>
    private static byte[] Cp949(string text) => DartOldParser.Cp949.GetBytes(text);

    private static string Row(params string[] cells) => "<TR>" + string.Concat(cells.Select(c => c.StartsWith('<') ? c : $"<TD>{c}</TD>")) + "</TR>";

    private static string Table(params string[] rows) => "<TABLE BORDER=\"1\"><TBODY>" + string.Concat(rows) + "</TBODY></TABLE>";

    private const string SharesSection = """
        <SECTION-2><TITLE ATOC="Y">4. 주식의 총수 등</TITLE>
        <TABLE-GROUP ACLASS="TOT_STK"><TABLE><TBODY><TR><TD>(기준일 :</TD><TD>2012년 12월 31일</TD><TD>)</TD><TD>(단위 : 주)</TD></TR></TBODY></TABLE>
        <TABLE><TBODY>
        <TR><TD ROWSPAN="2" COLSPAN="2">구 분</TD><TD COLSPAN="3">주식의 종류</TD><TD ROWSPAN="2">비고</TD></TR>
        <TR><TD>보통주</TD><TD>우선주</TD><TD>합계</TD></TR>
        <TR><TD COLSPAN="2">Ⅰ. 발행할 주식의 총수</TD><TD>5,000,000</TD><TD>1,000,000</TD><TD>6,000,000</TD><TD>-</TD></TR>
        <TR><TD COLSPAN="2">Ⅱ. 현재까지 발행한 주식의 총수</TD><TD>1,200,000</TD><TD>100,000</TD><TD>1,300,000</TD><TD>-</TD></TR>
        <TR><TD COLSPAN="2">Ⅲ. 현재까지 감소한 주식의 총수</TD><TD>200,000</TD><TD>-</TD><TD>200,000</TD><TD>-</TD></TR>
        <TR><TD COLSPAN="2">Ⅳ. 발행주식의 총수 (Ⅱ-Ⅲ)</TD><TD>1,000,000</TD><TD>100,000</TD><TD>1,100,000</TD><TD>-</TD></TR>
        </TBODY></TABLE></TABLE-GROUP></SECTION-2>
        """;

    /// <summary>
    /// A made-up 2012 annual report: the summary (wrong numbers, must be left alone), the consolidated statements
    /// (2014's layout: a title block table, 백만원), the separate ones in "(개별)재무제표" (2010's: 대차대조표, letter
    /// spaced, a period over two columns, the income title in a paragraph, 천원). <paramref name="operatingIncome"/>
    /// is the consolidated operating income in 백만원.
    /// </summary>
    private static string Document(bool consolidated, string operatingIncome = "250")
    {
        var body = new StringBuilder();
        body.Append("""<?xml version="1.0" encoding="utf-8"?><DOCUMENT><BODY><SECTION-1><TITLE ATOC="Y">I. 회사의 개요</TITLE>""");
        body.Append(SharesSection);
        body.Append("""</SECTION-1><SECTION-1><TITLE ATOC="Y">III. 재무에 관한 사항</TITLE><SECTION-2><TITLE ATOC="Y">1. 요약 재무정보</TITLE><P>가 . 요약연결재무정보</P>""");
        body.Append(Table(Row("재무상태표"), Row("(단위 : 백만원)")));
        body.Append(Table(Row("구 분", "제 12기", "제 11기"), Row("[유동자산]", "999,999", "888,888"), Row("[유동부채]", "777,777", "666,666"), Row("영업이익", "555,555", "444,444"), Row("자산총계", "1", "2")));
        body.Append("</SECTION-2>");
        if (consolidated)
        {
            body.Append("""<SECTION-2><TITLE ATOC="Y">2. 연결재무제표</TITLE><TABLE-GROUP ACLASS="{XBRL}BS">""");
            body.Append(Table(Row("<TD><P>연 결 재 무 상 태 표</P></TD>"), Row("제 12 기 2012.12.31 현재"), Row("제 11 기 2011.12.31 현재"), Row("(단위 : 백만원)")));
            body.Append(Table(
                Row("<TH>　</TH>", "<TH><P>제 12 기</P></TH>", "<TH><P>제 11 기</P></TH>"),
                Row("자산", "　", "　"),
                Row("<TD><P>　유동자산</P></TD>", "1,000", "900"),
                Row("　　현금및현금성자산", "300", "250"),
                Row("　비유동자산", "2,000", "1,800"),
                Row("　　유형자산", "1,500", "1,400"),
                Row("자산총계", "3,000", "2,700"),
                Row("부채", "　", "　"),
                Row("　유동부채", "700", "600"),
                Row("　　단기차입금", "100", "90"),
                Row("　비유동부채", "400", "350"),
                Row("　　사채", "150", "150"),
                Row("부채총계", "1,100", "950")));
            body.Append("</TABLE-GROUP>");
            body.Append(Table(Row("연결 손익계산서"), Row("제 12 기 2012.01.01 부터 2012.12.31 까지"), Row("(단위 : 백만원)")));
            body.Append(Table(
                Row("", "제 12 기", "제 11 기"),
                Row("수익(매출액)", "5,000", "4,500"),
                Row("매출원가", "4,000", "3,700"),
                Row("매출총이익", "1,000", "800"),
                Row("판매비와관리비", "750", "600"),
                Row("영업이익(손실)", operatingIncome, "200"),
                Row("당기순이익", "(30)", "150")));
            body.Append("""</SECTION-2><SECTION-2><TITLE ATOC="Y">3. 연결재무제표 주석</TITLE>""");
            body.Append(Table(Row("재무상태표"), Row("(단위 : 백만원)")));
            body.Append(Table(Row("구 분", "당기", "전기"), Row("유동자산", "1", "1"), Row("유동부채", "1", "1"), Row("영업이익", "1", "1"), Row("기타", "1", "1")));
            body.Append("</SECTION-2>");
        }

        body.Append("""<SECTION-2><P>2. (개별)재무제표</P>""");
        body.Append(Table(Row("대 차 대 조 표"), Row("제 12(당) 기 2012년 12월 31일 현재"), Row("(단위 : 천원)")));
        body.Append(Table(
            "<TR><TD>과 목</TD><TD COLSPAN=\"2\">제 12(당) 기</TD><TD COLSPAN=\"2\">제 11(전) 기</TD></TR>",
            Row("자 산", "", "", "", ""),
            Row("Ⅰ. 유 동 자 산", "", "800,000", "", "700,000"),
            Row("1. 현금및현금성자산", "100,000", "", "90,000", ""),
            Row("Ⅱ. 비 유 동 자 산", "", "1,200,000", "", "1,100,000"),
            Row("1. 유형자산", "900,000", "", "850,000", ""),
            Row("자 산 총 계", "", "2,000,000", "", "1,800,000"),
            Row("Ⅰ. 유 동 부 채", "", "500,000", "", "450,000"),
            Row("1. 단기차입금", "60,000", "", "50,000", "")));
        body.Append("<P>손 익 계 산 서</P><P>(단위 : 천원)</P>");
        body.Append(Table(
            Row("과 목", "제 12(당) 기", "제 11(전) 기"),
            Row("Ⅰ. 매 출 액", "3,000,000", "2,800,000"),
            Row("Ⅱ. 매 출 원 가", "2,500,000", "2,300,000"),
            Row("Ⅲ. 매 출 총 이 익", "500,000", "500,000"),
            Row("Ⅳ. 판매비와관리비", "380,000", "350,000"),
            Row("Ⅴ. 영 업 이 익", "120,000", "150,000"),
            Row("Ⅵ. 당기순이익", "△10,000", "90,000")));
        body.Append("</SECTION-2></SECTION-1></BODY></DOCUMENT>");
        return body.ToString();
    }

    private static byte[] DocumentZip(bool consolidated, string operatingIncome = "250", string rceptNo = "20130329000001") =>
        Zip(("/" + rceptNo + ".xml", Cp949(Document(consolidated, operatingIncome))), ("/" + rceptNo + "_00760.xml", Cp949("<DOCUMENT><BODY><P>감사보고서</P></BODY></DOCUMENT>")));

    private const string Xsd = """
        <?xml version="1.0" encoding="utf-8"?>
        <xsd:schema xmlns:xsd="http://www.w3.org/2001/XMLSchema" xmlns:link="http://www.xbrl.org/2003/linkbase">
          <xsd:annotation><xsd:appinfo>
            <link:roleType roleURI="http://dart.fss.or.kr/role/ifrs/dart_2012-12-31_role-D210000" id="D210000"><link:definition>[D210000] 재무상태표, 유동/비유동법 - 연결</link:definition></link:roleType>
            <link:roleType roleURI="http://dart.fss.or.kr/role/ifrs/dart_2012-12-31_role-D210005" id="D210005"><link:definition>[D210005] 재무상태표, 유동/비유동법 - 별도</link:definition></link:roleType>
            <link:roleType roleURI="http://dart.fss.or.kr/role/ifrs/dart_2012-12-31_role-D310000" id="D310000"><link:definition>[D310000] 손익계산서, 기능별 분류 - 연결</link:definition></link:roleType>
            <link:roleType roleURI="http://dart.fss.or.kr/role/ifrs/dart_2012-12-31_role-D310005" id="D310005"><link:definition>[D310005] 손익계산서, 기능별 분류 - 별도</link:definition></link:roleType>
          </xsd:appinfo></xsd:annotation>
        </xsd:schema>
        """;

    private static string PresentationLink(string code, params (string Parent, string Child, int Order)[] arcs)
    {
        var concepts = arcs.SelectMany(a => new[] { a.Parent, a.Child }).Distinct().ToList();
        var locs = string.Concat(concepts.Select(c => $"""<link:loc xlink:type="locator" xlink:href="entity00000010_2012-12-31.xsd#{c}" xlink:label="{c}"/>"""));
        var links = string.Concat(arcs.Select(a => $"""<link:presentationArc xlink:type="arc" xlink:arcrole="http://www.xbrl.org/2003/arcrole/parent-child" xlink:from="{a.Parent}" xlink:to="{a.Child}" order="{a.Order}"/>"""));
        return $"""<link:presentationLink xlink:type="extended" xlink:role="http://dart.fss.or.kr/role/ifrs/dart_2012-12-31_role-{code}">{locs}{links}</link:presentationLink>""";
    }

    private static string Presentation()
    {
        (string, string, int)[] bs =
        [
            ("ifrs_StatementOfFinancialPositionAbstract", "ifrs_CurrentAssets", 2),
            ("ifrs_StatementOfFinancialPositionAbstract", "ifrs_CurrentLiabilities", 3),
            ("ifrs_CurrentLiabilities", "entity00000010_SpecialBorrowings", 1)
        ];
        (string, string, int)[] income = [("ifrs_IncomeStatementAbstract", "ifrs_Revenue", 1), ("ifrs_IncomeStatementAbstract", "dart_OperatingIncomeLoss", 2)];
        return """<?xml version="1.0" encoding="utf-8"?><link:linkbase xmlns:link="http://www.xbrl.org/2003/linkbase" xmlns:xlink="http://www.w3.org/1999/xlink">"""
            + PresentationLink("D210000", bs) + PresentationLink("D210005", bs) + PresentationLink("D310000", income) + PresentationLink("D310005", income)
            + "</link:linkbase>";
    }

    private const string Labels = """
        <?xml version="1.0" encoding="utf-8"?>
        <link:linkbase xmlns:link="http://www.xbrl.org/2003/linkbase" xmlns:xlink="http://www.w3.org/1999/xlink">
          <link:labelLink xlink:type="extended" xlink:role="http://www.xbrl.org/2003/role/link">
            <link:loc xlink:type="locator" xlink:href="entity00000010_2012-12-31.xsd#ifrs_CurrentAssets" xlink:label="CA"/>
            <link:label xlink:type="resource" xlink:label="CA_ko" xlink:role="http://www.xbrl.org/2003/role/label" xml:lang="ko">유동자산</link:label>
            <link:label xlink:type="resource" xlink:label="CA_ko" xlink:role="http://www.xbrl.org/2003/role/totalLabel" xml:lang="ko">유동자산 합계</link:label>
            <link:labelArc xlink:type="arc" xlink:arcrole="http://www.xbrl.org/2003/arcrole/concept-label" xlink:from="CA" xlink:to="CA_ko"/>
            <link:loc xlink:type="locator" xlink:href="entity00000010_2012-12-31.xsd#entity00000010_SpecialBorrowings" xlink:label="SB"/>
            <link:label xlink:type="resource" xlink:label="SB_ko" xlink:role="http://www.xbrl.org/2003/role/label" xml:lang="ko">특수차입금</link:label>
            <link:labelArc xlink:type="arc" xlink:arcrole="http://www.xbrl.org/2003/arcrole/concept-label" xlink:from="SB" xlink:to="SB_ko"/>
            <link:loc xlink:type="locator" xlink:href="entity00000010_2012-12-31.xsd#dart_OperatingIncomeLoss" xlink:label="OI"/>
            <link:label xlink:type="resource" xlink:label="OI_ko" xlink:role="http://www.xbrl.org/2003/role/label" xml:lang="ko">영업이익(손실)</link:label>
            <link:labelArc xlink:type="arc" xlink:arcrole="http://www.xbrl.org/2003/arcrole/concept-label" xlink:from="OI" xlink:to="OI_ko"/>
          </link:labelLink>
        </link:linkbase>
        """;

    private static string Instance(bool withConsolidated) =>
        $$"""
        <?xml version="1.0" encoding="utf-8"?>
        <xbrli:xbrl xmlns:xbrli="http://www.xbrl.org/2003/instance" xmlns:xbrldi="http://xbrl.org/2006/xbrldi"
            xmlns:ifrs="http://xbrl.ifrs.org/taxonomy/2012-03-29/ifrs" xmlns:dart="http://dart.fss.or.kr/taxonomy/2012-12-31/dart"
            xmlns:entity00000010="http://dart.fss.or.kr/entity/00000010" xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance">
          <xbrli:context id="CFY2012eFY"><xbrli:entity><xbrli:identifier scheme="http://dart.fss.or.kr">00000010</xbrli:identifier></xbrli:entity><xbrli:period><xbrli:instant>2012-12-31</xbrli:instant></xbrli:period></xbrli:context>
          <xbrli:context id="CFY2012dFY"><xbrli:entity><xbrli:identifier scheme="http://dart.fss.or.kr">00000010</xbrli:identifier></xbrli:entity><xbrli:period><xbrli:startDate>2012-01-01</xbrli:startDate><xbrli:endDate>2012-12-31</xbrli:endDate></xbrli:period></xbrli:context>
          <xbrli:context id="PFY2011eFY"><xbrli:entity><xbrli:identifier scheme="http://dart.fss.or.kr">00000010</xbrli:identifier></xbrli:entity><xbrli:period><xbrli:instant>2011-12-31</xbrli:instant></xbrli:period></xbrli:context>
          <xbrli:context id="CFY2012eFY_S"><xbrli:entity><xbrli:identifier scheme="http://dart.fss.or.kr">00000010</xbrli:identifier><xbrli:segment><xbrldi:explicitMember dimension="ifrs:ConsolidatedAndSeparateFinancialStatementsAxis">ifrs:SeparateMember</xbrldi:explicitMember></xbrli:segment></xbrli:entity><xbrli:period><xbrli:instant>2012-12-31</xbrli:instant></xbrli:period></xbrli:context>
          <xbrli:context id="CFY2012dFY_S"><xbrli:entity><xbrli:identifier scheme="http://dart.fss.or.kr">00000010</xbrli:identifier><xbrli:segment><xbrldi:explicitMember dimension="ifrs:ConsolidatedAndSeparateFinancialStatementsAxis">ifrs:SeparateMember</xbrldi:explicitMember></xbrli:segment></xbrli:entity><xbrli:period><xbrli:startDate>2012-01-01</xbrli:startDate><xbrli:endDate>2012-12-31</xbrli:endDate></xbrli:period></xbrli:context>
          <xbrli:context id="CFY2012dQ4"><xbrli:entity><xbrli:identifier scheme="http://dart.fss.or.kr">00000010</xbrli:identifier></xbrli:entity><xbrli:period><xbrli:startDate>2012-10-01</xbrli:startDate><xbrli:endDate>2012-12-31</xbrli:endDate></xbrli:period></xbrli:context>
          {{(withConsolidated ? """
          <ifrs:CurrentAssets contextRef="PFY2011eFY" unitRef="KRW" decimals="-6">900000000</ifrs:CurrentAssets>
          <ifrs:CurrentAssets contextRef="CFY2012eFY" unitRef="KRW" decimals="-6">1000000000</ifrs:CurrentAssets>
          <ifrs:CurrentLiabilities contextRef="CFY2012eFY" unitRef="KRW" decimals="-6">700000000</ifrs:CurrentLiabilities>
          <entity00000010:SpecialBorrowings contextRef="CFY2012eFY" unitRef="KRW" decimals="-6">40000000</entity00000010:SpecialBorrowings>
          <dart:OperatingIncomeLoss contextRef="CFY2012dQ4" unitRef="KRW" decimals="-6">99000000</dart:OperatingIncomeLoss>
          <dart:OperatingIncomeLoss contextRef="CFY2012dFY" unitRef="KRW" decimals="-6">250000000</dart:OperatingIncomeLoss>
          <ifrs:Revenue contextRef="CFY2012dFY" unitRef="KRW" decimals="-6" xsi:nil="true"/>
          """ : string.Empty)}}
          <ifrs:CurrentAssets contextRef="CFY2012eFY_S" unitRef="KRW" decimals="-3">800000000</ifrs:CurrentAssets>
          <ifrs:CurrentLiabilities contextRef="CFY2012eFY_S" unitRef="KRW" decimals="-3">500000000</ifrs:CurrentLiabilities>
          <dart:OperatingIncomeLoss contextRef="CFY2012dFY_S" unitRef="KRW" decimals="-3">120000000</dart:OperatingIncomeLoss>
        </xbrli:xbrl>
        """;

    private static byte[] XbrlZip(bool withConsolidated = true) => Zip(
        ("entity00000010_2012-12-31.xbrl", Encoding.UTF8.GetBytes(Instance(withConsolidated).Trim())),
        ("entity00000010_2012-12-31.xsd", Encoding.UTF8.GetBytes(Xsd.Trim())),
        ("entity00000010_2012-12-31_pre.xml", Encoding.UTF8.GetBytes(Presentation())),
        ("entity00000010_2012-12-31_lab-ko.xml", Encoding.UTF8.GetBytes(Labels.Trim())));

    private static decimal? Amount(DartOldParser.Statements s, string statement, string name) =>
        s.Lines.FirstOrDefault(l => l.Statement == statement && AccountTable.Normalize(l.Name) == AccountTable.Normalize(name))?.Amount;

    // ---- the readers ----

    [Fact]
    public void DecodeText_ReadsCp949UnderAUtf8Declaration_AndUtf8AsUtf8()
    {
        const string text = """<?xml version="1.0" encoding="utf-8"?><P>연결 재무상태표</P>""";
        Assert.Equal(text, DartOldParser.DecodeText(Cp949(text)));
        Assert.Equal(text, DartOldParser.DecodeText(Encoding.UTF8.GetBytes(text)));
    }

    [Fact]
    public void Document_ConsolidatedBySection_InMillions_SummaryAndNotesLeftAlone_AndTheCommonShares()
    {
        var reading = DartOldParser.ReadDocument(DocumentZip(consolidated: true));

        Assert.Null(reading.Problem);
        var s = reading.Chosen!;
        Assert.Equal("CFS", s.FsDiv);
        Assert.Equal(1_000_000_000m, Amount(s, "BS", "유동자산"));
        Assert.Equal(300_000_000m, Amount(s, "BS", "현금및현금성자산"));
        Assert.Equal(1_500_000_000m, Amount(s, "BS", "유형자산"));
        Assert.Equal(700_000_000m, Amount(s, "BS", "유동부채"));
        Assert.Equal(150_000_000m, Amount(s, "BS", "사채"));
        Assert.Equal(250_000_000m, Amount(s, "IS", "영업이익(손실)"));
        Assert.Equal(-30_000_000m, Amount(s, "IS", "당기순이익"));
        Assert.Null(Amount(s, "BS", "자산")); // a head with no amount stays, as a line
        Assert.DoesNotContain(s.Lines, l => l.Amount is 999_999_000_000m or 1_000_000m); // the summary's and the notes' tables
        Assert.Equal(1_000_000L, reading.CommonShares); // Ⅳ 발행주식의 총수, 보통주
    }

    [Fact]
    public void Document_WithNoConsolidatedSection_IsSeparate_ReadFrom2010Layout()
    {
        var reading = DartOldParser.ReadDocument(DocumentZip(consolidated: false));

        var s = reading.Chosen!;
        Assert.Equal("OFS", s.FsDiv);
        Assert.Equal(800_000_000m, Amount(s, "BS", "Ⅰ. 유 동 자 산")); // the total's column of a period over two columns, 천원
        Assert.Equal(100_000_000m, Amount(s, "BS", "1. 현금및현금성자산")); // the item's column
        Assert.Equal(900_000_000m, Amount(s, "BS", "유형자산"));
        Assert.Equal(500_000_000m, Amount(s, "BS", "유동부채"));
        Assert.Equal(120_000_000m, Amount(s, "IS", "영업이익")); // the title in a paragraph, the unit in the next
        Assert.Equal(-10_000_000m, Amount(s, "IS", "당기순이익"));

        // The account table reads the answer as it reads a 2015-on one.
        var body = DartOldParser.ToAnswer("00000010", "20110415000002", 2010, DartOldParser.SourceDocument, s, reading.CommonShares);
        var table = AccountTable.BuiltIn().Read(DartLine.Parse(body));
        Assert.Equal(800_000_000m, table.Amounts["CurrentAssets"]);
        Assert.Equal(500_000_000m, table.Amounts["CurrentLiabilities"]);
        Assert.Equal(120_000_000m, table.Amounts["OperatingIncome"]);
        Assert.Equal(60_000_000m, table.Amounts["ShortTermBorrowings"]);
        Assert.Equal(900_000_000m, table.Amounts["PropertyPlantAndEquipment"]);
        Assert.True(table.BalanceSheetSplit);
    }

    /// <summary>
    /// A made-up 2010 report in the layout of DART's 2010 template (stonk#123): "XI. 재무제표 등" with the separate
    /// statements only, each title alone ("재무상태표(대차대조표)", "손익계산서") before a heading block of three
    /// periods and the unit, three 제 N 기 columns. With <paramref name="consolidatedAttachment"/>, the attached
    /// 연결감사보고서 in the audit report's layout: letter-spaced TITLEs, a heading block of two periods and a row of
    /// the company and the unit, a period over two columns. No shares table.
    /// </summary>
    private static byte[] Document2010Zip(bool consolidatedAttachment)
    {
        var body = new StringBuilder();
        body.Append("""<?xml version="1.0" encoding="utf-8"?><DOCUMENT><BODY><SECTION-1><TITLE ATOC="Y">XI. 재무제표 등</TITLE>""");
        body.Append("""<TABLE-GROUP><TITLE ATOC="Y">재무상태표(대차대조표)</TITLE>""");
        body.Append(Table(Row("제24기 2010년 12월 31일 현재"), Row("제23기 2009년 12월 31일 현재"), Row("제22기 2008년 12월 31일 현재"), Row("(단위 : 원)")));
        body.Append(Table(
            Row("<TH>과 목</TH>", "<TH>제24기</TH>", "<TH>제23기</TH>", "<TH>제22기</TH>"),
            Row("자산", "", "", ""),
            Row("유동자산", "12,500,000", "19,200,000", "24,400,000"),
            Row("　당좌자산", "10,600,000", "18,200,000", "23,200,000"),
            Row("비유동자산", "49,100,000", "41,800,000", "12,500,000"),
            Row("자산총계", "61,600,000", "61,000,000", "36,900,000"),
            Row("유동부채", "8,000,000", "7,000,000", "6,000,000"),
            Row("부채총계", "9,000,000", "8,000,000", "7,000,000")));
        body.Append("""</TABLE-GROUP><TABLE-GROUP><TITLE ATOC="Y">손익계산서</TITLE>""");
        body.Append(Table(Row("제24기 2010년 01월 01일 부터 2010년 12월 31일 까지"), Row("제23기 2009년 01월 01일 부터 2009년 12월 31일 까지"), Row("제22기 2008년 01월 01일 부터 2008년 12월 31일 까지"), Row("(단위 : 원)")));
        body.Append(Table(
            Row("<TH>과 목</TH>", "<TH>제24기</TH>", "<TH>제23기</TH>", "<TH>제22기</TH>"),
            Row("매출액", "30,000,000", "28,000,000", "27,000,000"),
            Row("매출원가", "25,000,000", "23,000,000", "22,000,000"),
            Row("영업이익(손실)", "(1,500,000)", "2,000,000", "3,000,000"),
            Row("당기순이익(손실)", "(2,000,000)", "1,000,000", "2,500,000")));
        body.Append("""</TABLE-GROUP><TABLE-GROUP><TITLE ATOC="Y">이익잉여금처분계산서/결손금처리계산서</TITLE>""");
        body.Append(Table(Row("제24기"), Row("제23기"), Row("(단위 : 원)")));
        body.Append(Table(Row("과 목", "제24기", "제23기"), Row("미처분이익잉여금", "5", "6"), Row("차기이월", "5", "6")));
        body.Append("</TABLE-GROUP></SECTION-1></BODY></DOCUMENT>");

        var audit = new StringBuilder();
        audit.Append("""<?xml version="1.0" encoding="utf-8"?><DOCUMENT><BODY><TITLE>감   사   보   고   서</TITLE><TITLE>외부감사인의 감사보고서</TITLE><P>본 감사인은 첨부된 연결재무제표를 감사하였습니다.</P>""");
        audit.Append("""<TITLE ATOC="Y">연 결 재 무 제 표</TITLE><TABLE-GROUP><TITLE ATOC="Y">연 결 재 무 상 태 표</TITLE>""");
        audit.Append(Table(Row("<TD COLSPAN=\"2\">제 34 기 2010년 12월 31일 현재</TD>"), Row("<TD COLSPAN=\"2\">제 33 기 2009년 12월 31일 현재</TD>"), Row("가상전기주식회사 및 종속회사", "(단위 : 원)")));
        audit.Append(Table(
            "<TR><TH>과 목</TH><TH COLSPAN=\"2\">제 34(당) 기</TH><TH COLSPAN=\"2\">제 33(전) 기</TH></TR>",
            Row("자 산", "", "", "", ""),
            Row("Ⅰ. 유 동 자 산", "", "107,000,000", "　", "100,000,000"),
            Row("1. 현금및현금성자산(주석2)", "7,000,000", "", "4,900,000", "　"),
            Row("Ⅰ. 유 동 부 채", "", "60,000,000", "", "55,000,000")));
        audit.Append("""</TABLE-GROUP><TABLE-GROUP><TITLE ATOC="Y">연 결 손 익 계 산 서</TITLE>""");
        audit.Append(Table(Row("<TD COLSPAN=\"2\">제 34 기 2010년 1월 1일부터 2010년 12월 31일까지</TD>"), Row("<TD COLSPAN=\"2\">제 33 기 2009년 1월 1일부터 2009년 12월 31일까지</TD>"), Row("가상전기주식회사 및 종속회사", "(단위 : 원)")));
        audit.Append(Table(
            "<TR><TH>과 목</TH><TH COLSPAN=\"2\">제 34(당) 기</TH><TH COLSPAN=\"2\">제 33(전) 기</TH></TR>",
            Row("Ⅰ. 매 출 액", "", "300,000,000", "", "280,000,000"),
            Row("Ⅴ. 영 업 이 익", "", "21,000,000", "", "19,000,000")));
        audit.Append("""</TABLE-GROUP><TITLE ATOC="Y">연결재무제표에 대한 주석</TITLE>""");
        audit.Append(Table(Row("연결재무상태표"), Row("(단위 : 원)")));
        audit.Append(Table(Row("구 분", "당기", "전기"), Row("유동자산", "1", "1"), Row("유동부채", "1", "1"), Row("영업이익", "1", "1")));
        audit.Append("</BODY></DOCUMENT>");

        return consolidatedAttachment
            ? Zip(("/20110331000001.xml", Cp949(body.ToString())), ("/20110331000001_00761.xml", Cp949(audit.ToString())))
            : Zip(("/20110331000001.xml", Cp949(body.ToString())));
    }

    [Fact]
    public void Document_2010Template_TheOldNameInParentheses_AndTheHeadingBlockBetweenTitleAndTable()
    {
        var reading = DartOldParser.ReadDocument(Document2010Zip(consolidatedAttachment: false));

        Assert.Null(reading.Problem);
        var s = reading.Chosen!;
        Assert.Equal("OFS", s.FsDiv);
        Assert.Equal(12_500_000m, Amount(s, "BS", "유동자산")); // 제24기, the latest of three
        Assert.Equal(8_000_000m, Amount(s, "BS", "유동부채"));
        Assert.Equal(-1_500_000m, Amount(s, "IS", "영업이익(손실)"));
        Assert.DoesNotContain(s.Lines, l => l.Name == "미처분이익잉여금"); // 이익잉여금처분계산서 is no statement read
        Assert.Null(reading.CommonShares);
        Assert.Equal(DartOldParser.SharesNoHeading, reading.SharesProblem);
    }

    [Fact]
    public void Document_2010_TheConsolidatedStatementsOfTheAttachedAuditReport_StandBeforeTheBodysSeparateOnes()
    {
        var reading = DartOldParser.ReadDocument(Document2010Zip(consolidatedAttachment: true));

        var s = reading.Chosen!;
        Assert.Equal("CFS", s.FsDiv);
        Assert.Equal(107_000_000m, Amount(s, "BS", "Ⅰ. 유 동 자 산")); // the total's column of 제 34(당) 기
        Assert.Equal(7_000_000m, Amount(s, "BS", "현금및현금성자산(주석2)"));
        Assert.Equal(60_000_000m, Amount(s, "BS", "유동부채"));
        Assert.Equal(21_000_000m, Amount(s, "IS", "영업이익"));
        Assert.DoesNotContain(s.Lines, l => l.Amount == 1m); // the notes' table
    }

    [Theory]
    [InlineData("재무상태표(대차대조표)", "BS", "")]
    [InlineData("연결재무상태표(연결대차대조표)", "BS", "연결")]
    [InlineData("손 익 계 산 서", "IS", "")]
    [InlineData("연 결 포 괄 손 익 계 산 서", "CIS", "연결")]
    [InlineData("이익잉여금처분계산서/결손금처리계산서", null, null)]
    [InlineData("재무상태표(대차대조표) 주석", null, null)]
    public void StatementTitle(string text, string? statement, string? prefix) =>
        Assert.Equal(statement is null ? null : (statement, prefix!), DartOldParser.TitleOf(text));

    [Fact]
    public void CommonShares_UnderA보통주식Head_AndWhyNotWhenMissing()
    {
        var withHead = SharesSection.Replace("<TD>보통주</TD>", "<TD>보통주식</TD>", StringComparison.Ordinal);
        var zip = Zip(("/x.xml", Cp949($"<DOCUMENT><BODY>{withHead}</BODY></DOCUMENT>")));
        var reading = DartOldParser.ReadDocument(zip);
        Assert.Equal(1_000_000L, reading.CommonShares);
        Assert.Null(reading.SharesProblem);

        var noColumn = SharesSection.Replace("<TD>보통주</TD>", "<TD>기명식</TD>", StringComparison.Ordinal);
        reading = DartOldParser.ReadDocument(Zip(("/x.xml", Cp949($"<DOCUMENT><BODY>{noColumn}</BODY></DOCUMENT>"))));
        Assert.Null(reading.CommonShares);
        Assert.Equal(DartOldParser.SharesNoColumn, reading.SharesProblem);
    }

    /// <summary>A made-up "주식의 총수" section: the heading, then the given tables and paragraphs.</summary>
    private static DartOldParser.Reading SharesOf(string section) =>
        DartOldParser.ReadDocument(Zip(("/x.xml", Cp949($"<DOCUMENT><BODY><SECTION-2><TITLE ATOC=\"Y\">4. 주식의 총수 등</TITLE>{section}</SECTION-2></BODY></DOCUMENT>"))));

    private const string Unit = "<TABLE><TBODY><TR><TD>(기준일 :</TD><TD>2012년 12월 31일</TD><TD>)</TD><TD>(단위 : 주)</TD></TR></TBODY></TABLE>";

    private static string KindsTable(string common, string issuedLabel = "Ⅳ. 발행주식의 총수 (Ⅱ-Ⅲ)", string issued = "1,000,000") => Table(
        Row("구 분", common, "우선주", "합계", "비고"),
        Row("Ⅰ. 발행할 주식의 총수", "5,000,000", "1,000,000", "6,000,000", "-"),
        Row(issuedLabel, issued, "100,000", "1,100,000", "-"));

    [Theory]
    [InlineData("기명식 보통주")]
    [InlineData("기명식보통주식")]
    [InlineData("보통주 (주)")]
    [InlineData("의결권 있는 보통주")]
    public void CommonShares_OtherCommonHeads(string head) =>
        Assert.Equal(1_000_000L, SharesOf(Unit + KindsTable(head)).CommonShares);

    [Theory]
    [InlineData("Ⅳ. 발행주식총수", "1,000,000")]
    [InlineData("IV. 발행주식의 총수(II-III)", "1,000,000주")]
    [InlineData("Ⅳ. 발행주식의 총수", "1,000,000 (주1)")]
    [InlineData("Ⅳ. 발행주식의 총수", "1,000,000*")]
    public void CommonShares_OtherIssuedLabelsAndCounts(string label, string count) =>
        Assert.Equal(1_000_000L, SharesOf(Unit + KindsTable("보통주", label, count)).CommonShares);

    [Fact]
    public void CommonShares_OutstandingPlusTreasury_WhenNeitherⅣNorⅡIsThere()
    {
        var table = Table(
            Row("구 분", "보통주", "우선주", "합계"),
            Row("Ⅴ. 자기주식수", "50,000", "-", "50,000"),
            Row("Ⅵ. 유통주식수 (Ⅳ-Ⅴ)", "950,000", "100,000", "1,050,000"));
        Assert.Equal(1_000_000L, SharesOf(table).CommonShares);

        // 유통주식수 alone is not the shares issued (treasury shares unknown).
        Assert.Null(SharesOf(Table(Row("구 분", "보통주", "우선주"), Row("Ⅵ. 유통주식수", "950,000", "100,000"))).CommonShares);
    }

    [Fact]
    public void CommonShares_TheKindsAsRows_ReadTurnedOver()
    {
        var table = Table(
            Row("주식의 종류", "발행할 주식의 총수", "현재까지 발행한 주식의 총수", "현재까지 감소한 주식의 총수", "발행주식의 총수", "자기주식수", "유통주식수"),
            Row("보통주", "5,000,000", "1,200,000", "200,000", "1,000,000", "50,000", "950,000"),
            Row("우선주", "1,000,000", "100,000", "-", "100,000", "-", "100,000"),
            Row("합계", "6,000,000", "1,300,000", "200,000", "1,100,000", "50,000", "1,050,000"));
        var reading = SharesOf(Unit + table);
        Assert.Equal(1_000_000L, reading.CommonShares);
        Assert.Null(reading.SharesProblem);
    }

    [Fact]
    public void CommonShares_TableSplitOverAPage_TheSecondPartTakesTheFirstsColumn()
    {
        var first = Table(
            Row("구 분", "보통주", "우선주", "합계", "비고"),
            Row("Ⅰ. 발행할 주식의 총수", "5,000,000", "1,000,000", "6,000,000", "-"),
            Row("Ⅱ. 현재까지 발행한 주식의 총수", "-", "-", "-", "-"));
        var second = Table(
            Row("Ⅳ. 발행주식의 총수 (Ⅱ-Ⅲ)", "1,000,000", "100,000", "1,100,000", "-"),
            Row("Ⅴ. 자기주식수", "50,000", "-", "50,000", "-"));
        Assert.Equal(1_000_000L, SharesOf(Unit + first + second).CommonShares);
    }

    [Fact]
    public void CommonShares_OnlyATotal_CountsWhenNoOtherKindIsNamed()
    {
        var total = Table(
            Row("구 분", "주식수", "비고"),
            Row("Ⅰ. 발행할 주식의 총수", "5,000,000", "-"),
            Row("Ⅱ. 현재까지 발행한 주식의 총수", "1,200,000", "-"),
            Row("Ⅲ. 현재까지 감소한 주식의 총수", "200,000", "이익소각"),
            Row("Ⅳ. 발행주식의 총수 (Ⅱ-Ⅲ)", "1,000,000", "-"));
        Assert.Equal(1_000_000L, SharesOf(Unit + total).CommonShares);

        var oneColumn = Table(Row("구 분", "", "비고"), Row("Ⅳ. 발행주식의 총수", "1,000,000", "-"));
        Assert.Equal(1_000_000L, SharesOf(oneColumn).CommonShares);

        // A paragraph naming preferred shares: the total is not the common shares.
        var reading = SharesOf("<P>당사가 발행한 주식은 보통주 900,000주와 우선주 100,000주입니다.</P>" + Unit + total);
        Assert.Null(reading.CommonShares);
        Assert.Equal(DartOldParser.SharesNoColumn, reading.SharesProblem);

        // A preferred column and a total but no common column: not counted either.
        reading = SharesOf(Table(Row("구 분", "우선주", "합계"), Row("Ⅳ. 발행주식의 총수", "100,000", "1,100,000")));
        Assert.Null(reading.CommonShares);
        Assert.Equal(DartOldParser.SharesNoColumn, reading.SharesProblem);
        Assert.Contains("머리: 구분,우선주,합계", reading.SharesHint, StringComparison.Ordinal);
        Assert.DoesNotContain("100", reading.SharesHint, StringComparison.Ordinal);
    }

    [Fact]
    public void Document_ABalanceSheetSplitOverAPage_ReadsItsLiabilitiesFromTheNextTable()
    {
        var body = new StringBuilder();
        body.Append("""<DOCUMENT><BODY><SECTION-2><TITLE ATOC="Y">4. 재무제표</TITLE>""");
        body.Append(Table(Row("재무상태표"), Row("제 12 기 2012.12.31 현재"), Row("(단위 : 원)")));
        body.Append(Table(
            "<TR><TD>과 목</TD><TD COLSPAN=\"2\">제 12 기</TD><TD COLSPAN=\"2\">제 11 기</TD></TR>",
            Row("Ⅰ. 유동자산", "", "800", "", "700"),
            Row("1. 현금", "300", "", "250", ""),
            Row("Ⅱ. 비유동자산", "", "1,200", "", "1,100"),
            Row("자산총계", "", "2,000", "", "1,800")));
        body.Append("<P>- 1 -</P>");
        body.Append(Table(
            Row("Ⅰ. 유동부채", "", "500", "", "450"),
            Row("1. 단기차입금", "90", "", "80", ""),
            Row("Ⅱ. 비유동부채", "", "300", "", "250"),
            Row("부채총계", "", "800", "", "700"),
            Row("자본총계", "", "1,200", "", "1,100")));
        body.Append(Table(Row("손익계산서"), Row("(단위 : 원)")));
        body.Append(Table(Row("과 목", "제 12 기", "제 11 기"), Row("매출액", "3,000", "2,800"), Row("영업이익", "120", "150")));
        body.Append("</SECTION-2></BODY></DOCUMENT>");

        var reading = DartOldParser.ReadDocument(Zip(("/x.xml", Cp949(body.ToString()))));

        var s = reading.Chosen!;
        Assert.Equal(800m, Amount(s, "BS", "유동자산"));
        Assert.Equal(500m, Amount(s, "BS", "유동부채")); // the first part's two columns of 제 12 기
        Assert.Equal(90m, Amount(s, "BS", "단기차입금"));
        Assert.Equal(120m, Amount(s, "IS", "영업이익"));
        Assert.Null(Amount(s, "IS", "유동부채"));
    }

    [Fact]
    public void Document_WithNoStatementTables_SaysWhy()
    {
        var zip = Zip(("/x.xml", Cp949("""<DOCUMENT><BODY><TITLE>I. 회사의 개요</TITLE><P>내용</P></BODY></DOCUMENT>""")));
        var reading = DartOldParser.ReadDocument(zip);
        Assert.Null(reading.Chosen);
        Assert.Equal("재무상태표·손익계산서를 찾지 못함", reading.Problem);
        Assert.Equal("ZIP을 풀 수 없음", DartOldParser.ReadDocument([1, 2, 3]).Problem);
    }

    [Theory]
    [InlineData("1,234", 1234)]
    [InlineData("(1,234)", -1234)]
    [InlineData("△1,234", -1234)]
    [InlineData("Δ 50", -50)]
    [InlineData("-7", -7)]
    [InlineData("-", null)]
    [InlineData("", null)]
    [InlineData("1.0%", null)]
    [InlineData("2012.12.31", null)]
    public void ParseAmount(string text, int? expected) =>
        Assert.Equal(expected is { } e ? e : null, DartOldParser.ParseAmount(text));

    [Fact]
    public void Xbrl_TheYearsFacts_InPresentationOrder_ConsolidatedFirst_StandardIdsAsTheApiGivesThem()
    {
        var reading = DartOldParser.ReadXbrl(XbrlZip(), new DateOnly(2012, 12, 31));

        var s = reading.Chosen!;
        Assert.Equal("CFS", s.FsDiv);
        Assert.Equal(
            [
                ("BS", "ifrs-full_StatementOfFinancialPositionAbstract", null),
                ("BS", "ifrs-full_CurrentAssets", 1_000_000_000m), // this year's end, not 2011's
                ("BS", "ifrs-full_CurrentLiabilities", 700_000_000m),
                ("BS", DartLine.NoStandardId, 40_000_000m), // the company's own concept: matched by name
                ("IS", "ifrs-full_IncomeStatementAbstract", null),
                ("IS", "ifrs-full_Revenue", null), // nil
                ("IS", "dart_OperatingIncomeLoss", 250_000_000m) // the year, not the fourth quarter
            ],
            s.Lines.Select(l => (l.Statement, l.AccountId, l.Amount)).ToList());
        Assert.Equal("유동자산", s.Lines[1].Name); // the standard label, not the total label
        Assert.Equal("특수차입금", s.Lines[3].Name);
        Assert.Null(reading.CommonShares);
    }

    [Fact]
    public void Xbrl_WithOnlySeparateFacts_IsSeparate()
    {
        var reading = DartOldParser.ReadXbrl(XbrlZip(withConsolidated: false), new DateOnly(2012, 12, 31));
        Assert.Equal("OFS", reading.Chosen!.FsDiv);
        Assert.Equal(800_000_000m, reading.Chosen.Lines.Single(l => l.AccountId == "ifrs-full_CurrentAssets").Amount);
        Assert.Equal(120_000_000m, reading.Chosen.Lines.Single(l => l.AccountId == "dart_OperatingIncomeLoss").Amount);
    }

    [Theory]
    [InlineData("http://dart.fss.or.kr/role/ifrs/dart_2012-12-31_role-D210000", "", "BS", "CFS")]
    [InlineData("http://dart.fss.or.kr/role/ifrs/dart_2012-12-31_role-D210005", "", "BS", "OFS")]
    [InlineData("x", "[D310000] 손익계산서, 기능별 분류 - 연결", "IS", "CFS")]
    [InlineData("x", "[D410005] 포괄손익계산서 - 별도", "CIS", "OFS")]
    [InlineData("x", "[D520000] 현금흐름표", null, "CFS")]
    [InlineData("x", "재무상태표 - 개별", "BS", "OFS")]
    public void Classify(string role, string definition, string? statement, string? fs) =>
        Assert.Equal((statement, fs), DartOldParser.Classify(role, definition));

    // ---- fetch --dart-old and filings ----

    private const string Corp = "00000010";

    // The reports: 2012's original and a correction, 2010's only an attachments-added one (the original is not in
    // the list, as for two companies in stonk#121), a quarterly report and a 2016 annual one (not this command's).
    private static readonly (string RceptNo, string Name, string Filed)[] Reports =
    [
        ("20110415000003", "[첨부추가]사업보고서 (2010.12)", "20110415"),
        ("20121114000004", "분기보고서 (2012.09)", "20121114"),
        ("20130329000001", "사업보고서 (2012.12)", "20130329"),
        ("20130520000002", "[기재정정]사업보고서 (2012.12)", "20130520"),
        ("20170331000005", "사업보고서 (2016.12)", "20170331")
    ];

    private void PlaceCompanies()
    {
        var entries = new object[]
        {
            new { code = "000010", crno = "1101110000010", firstDay = "2025-01-06", lastDay = "2025-01-10", name = "가상전자", corpCode = Corp, linkedBy = "stock_code" },
            new { code = "000020", crno = "1101110000020", firstDay = "2025-01-06", lastDay = "2025-01-10", name = "나상산업", corpCode = "00000020", linkedBy = "stock_code" }
        };
        Write(Path.Combine(Folder, "state", "symbol-map.json"), Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { version = 1, entries })));
    }

    private static void Write(string path, byte[] bytes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
    }

    private List<string> Asked() => _handler.Requests
        .Select(r => r.RequestUri.AbsolutePath.Replace("/api/", string.Empty, StringComparison.Ordinal) + " " + (Query(r.RequestUri, "rcept_no") ?? Query(r.RequestUri, "corp_code")))
        .ToList();

    private static string? Query(Uri uri, string name) =>
        uri.Query.TrimStart('?').Split('&').Select(p => p.Split('=', 2)).Where(p => p[0] == name)
            .Select(p => Uri.UnescapeDataString(p[1])).SingleOrDefault();

    [Fact]
    public async Task FetchesEveryVersion_XbrlThenDocument_KeepsAnswers_AndFilingsUsesEachFromItsOwnDate()
    {
        PlaceCompanies();

        var (code, output) = await Run("fetch", "--dart-old");

        Assert.True(code == 0, output);
        Assert.Equal(
            [
                "list.json 00000010",
                "fnlttXbrl.xml 20110415000003", "document.xml 20110415000003",
                "fnlttXbrl.xml 20130329000001", "document.xml 20130329000001",
                "fnlttXbrl.xml 20130520000002", "document.xml 20130520000002",
                "list.json 00000020"
            ],
            Asked());
        var list = _handler.Requests[0].RequestUri;
        Assert.Equal("A001", Query(list, "pblntf_detail_ty"));
        Assert.Equal("N", Query(list, "last_reprt_at"));
        Assert.Equal("20100101", Query(list, "bgn_de"));
        Assert.Equal("20151231", Query(list, "end_de"));
        Assert.All(_handler.Requests, r => Assert.Equal(FakeDartKey, Query(r.RequestUri, "crtfc_key")));
        Assert.DoesNotContain(FakeDartKey, output, StringComparison.Ordinal);

        Assert.Contains("(회사, 사업연도) 2개 가운데 재무를 읽음 2, 판(원래·정정) 3개: XBRL 1, 원문 표 2, 못 읽음 0, 파일 없음 0, 아직 0", output, StringComparison.Ordinal);
        Assert.Contains("남은 것: 없음", output, StringComparison.Ordinal);
        var report = File.ReadAllText(Path.Combine(Folder, "reports", "dart-old.md"));
        Assert.Contains("| — 목록의 첫 판이 정정·첨부추가본 (원래 보고서가 목록에 없음: 그 접수일부터만 씀) | 1 |", report, StringComparison.Ordinal);
        Assert.Contains("| XBRL 파일 없음 (`014`) | 2 |", report, StringComparison.Ordinal);
        Assert.Contains("| 연결로 읽음 / 별도로 읽음 | 2 / 1 |", report, StringComparison.Ordinal);
        Assert.Contains("| 2012 | 1 | 1 | 1 | 1 | 0 | 0 | 0 |", report, StringComparison.Ordinal);

        Assert.True(File.Exists(Path.Combine(Folder, "raw", "dart", "old", Corp, "20130329000001-xbrl.zip")));
        Assert.True(File.Exists(Path.Combine(Folder, "raw", "dart", "old", Corp, "20130329000001-document.zip")));
        using (var missing = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(Folder, "state", "old-missing.json"))))
        {
            Assert.Equal("014", missing.RootElement.GetProperty("entries").GetProperty("xbrl/20130520000002").GetString());
        }

        // Again: nothing is asked.
        var calls = _handler.CallCount;
        (code, _) = await Run("fetch", "--dart-old");
        Assert.Equal(0, code);
        Assert.Equal(calls, _handler.CallCount);

        // filings: 2010 from its attachments-added report, separate; 2012 the original from 2013-03-29, the
        // correction from 2013-05-20, each its own entry with its own operating income.
        (code, output) = await Run("filings");
        Assert.True(code == 0, output);
        using var json = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(Folder, "derived", "filings", Corp + ".json")));
        var periods = json.RootElement.GetProperty("periods").EnumerateArray().ToList();
        Assert.Equal(3, periods.Count);
        Assert.Equal(["2010-12-31", "2012-12-31", "2012-12-31"], periods.Select(p => p.GetProperty("end").GetString()).ToList());
        Assert.Equal(["2011-04-15", "2013-03-29", "2013-05-20"], periods.Select(p => p.GetProperty("valuesFiled").GetString()).ToList());
        Assert.Equal(["OFS", "CFS", "CFS"], periods.Select(p => p.GetProperty("fsDiv").GetString()).ToList());
        Assert.Equal(["document", "xbrl", "document"], periods.Select(p => p.GetProperty("source").GetString()).ToList());
        Assert.Equal([120_000_000m, 250_000_000m, 260_000_000m], periods.Select(p => p.GetProperty("income").GetProperty("OperatingIncome").GetDecimal()).ToList());
        Assert.Equal(1_000_000, periods[1].GetProperty("commonShares").GetInt64());
        Assert.Equal(["20130329000001"], periods[1].GetProperty("reports").EnumerateArray().Select(r => r.GetProperty("rceptNo").GetString()).ToList());
        Assert.Equal(["20130520000002"], periods[2].GetProperty("reports").EnumerateArray().Select(r => r.GetProperty("rceptNo").GetString()).ToList());
        Assert.True(periods[2].GetProperty("valuesFromCorrection").GetBoolean());
        Assert.All(periods, p => Assert.Equal("ok", p.GetProperty("status").GetString()));
        Assert.All(periods, p => Assert.Equal(DartFilings.AnnualOnlyYear, p.GetProperty("quarterProblem").GetString()));
        Assert.All(periods, p => Assert.False(p.TryGetProperty("operatingIncomeBy", out _))); // every one has its own line
    }

    [Fact]
    public async Task Report_CountsEveryUnreadableVersionByReasonAndYear_TheFullListOnlyInTheTsv()
    {
        PlaceCompanies();

        // Files already fetched (as the operators have them): a list of four reports, three documents; DART answers
        // 014 for every XBRL. Read again from disk, nothing fetched but the XBRL answers.
        (string RceptNo, string Name, string Filed)[] reports =
        [
            ("20110331000001", "사업보고서 (2010.12)", "20110331"),
            ("20110415000002", "[기재정정]사업보고서 (2010.12)", "20110415"),
            ("20120330000003", "사업보고서 (2011.12)", "20120330"),
            ("20130329000004", "사업보고서 (2012.12)", "20130329")
        ];
        var list = JsonSerializer.SerializeToUtf8Bytes(new
        {
            status = "000",
            message = "정상",
            page_no = 1,
            total_page = 1,
            list = reports.Select(r => new { corp_code = Corp, report_nm = r.Name, rcept_no = r.RceptNo, rcept_dt = r.Filed })
        });
        using (var gz = new MemoryStream())
        {
            using (var z = new GZipStream(gz, CompressionLevel.Fastest, leaveOpen: true))
            {
                z.Write(list);
            }

            Write(Path.Combine(Folder, "raw", "dart", "list-old", Corp + ".json.gz"), gz.ToArray());
        }

        var empty = Zip(("/x.xml", Cp949("""<DOCUMENT><BODY><TITLE>I. 회사의 개요</TITLE></BODY></DOCUMENT>""")));
        var old = Path.Combine(Folder, "raw", "dart", "old", Corp);
        Write(Path.Combine(old, "20110331000001-document.zip"), Document2010Zip(consolidatedAttachment: true));
        Write(Path.Combine(old, "20110415000002-document.zip"), empty);
        Write(Path.Combine(old, "20120330000003-document.zip"), empty);
        Write(Path.Combine(old, "20130329000004-document.zip"), [1, 2, 3]);

        var (code, output) = await Run("fetch", "--dart-old");

        Assert.True(code == 0, output);
        Assert.DoesNotContain(_handler.Requests, r => r.RequestUri!.AbsolutePath.Contains("document", StringComparison.Ordinal));
        Assert.Contains("판(원래·정정) 4개: XBRL 0, 원문 표 1, 못 읽음 3", output, StringComparison.Ordinal);
        var report = File.ReadAllText(Path.Combine(Folder, "reports", "dart-old.md"));
        Assert.Contains("## 못 읽은 판의 까닭별 수 (전체)", report, StringComparison.Ordinal);
        Assert.Contains("| 까닭 | 전체 | 2009 | 2010 | 2011 | 2012 | 2013 | 2014 |", report, StringComparison.Ordinal);
        Assert.Contains("| 원문: 재무상태표·손익계산서를 찾지 못함 | 2 | 0 | 1 | 1 | 0 | 0 | 0 |", report, StringComparison.Ordinal);
        Assert.Contains("| 원문: ZIP을 풀 수 없음 | 1 | 0 | 0 | 0 | 1 | 0 | 0 |", report, StringComparison.Ordinal);
        Assert.Contains("| 원래 보고서: 원문에 \"주식의 총수\" 글이 없음 | 1 | 0 | 1 | 0 | 0 | 0 | 0 |", report, StringComparison.Ordinal);
        Assert.Contains("| 2010 | 1 | 1 | 0 | 1 | 1 | 0 | 0 |", report, StringComparison.Ordinal);

        var tsv = File.ReadAllLines(Path.Combine(Folder, "reports", "dart-old-unreadable.tsv"));
        Assert.Equal("corp_code\tyear\trcept_no\treport\tfiled\treason", tsv[0]);
        Assert.Equal(4, tsv.Length);
        Assert.Contains($"{Corp}\t2010.12\t20110415000002\t[기재정정]사업보고서 (2010.12)\t2011-04-15\t원문: 재무상태표·손익계산서를 찾지 못함", tsv);

        using var answer = JsonDocument.Parse(DecompressGzip(File.ReadAllBytes(Path.Combine(Folder, "derived", "dart-old", Corp, "20110331000001.json.gz"))));
        Assert.Equal("CFS", answer.RootElement.GetProperty("fs_div").GetString());
        Assert.Equal("document", answer.RootElement.GetProperty("source").GetString());
    }

    private void WriteList(params (string RceptNo, string Name, string Filed)[] reports)
    {
        var list = JsonSerializer.SerializeToUtf8Bytes(new
        {
            status = "000",
            message = "정상",
            page_no = 1,
            total_page = 1,
            list = reports.Select(r => new { corp_code = Corp, report_nm = r.Name, rcept_no = r.RceptNo, rcept_dt = r.Filed })
        });
        using var gz = new MemoryStream();
        using (var z = new GZipStream(gz, CompressionLevel.Fastest, leaveOpen: true))
        {
            z.Write(list);
        }

        Write(Path.Combine(Folder, "raw", "dart", "list-old", Corp + ".json.gz"), gz.ToArray());
    }

    private JsonElement Answer(string rceptNo)
    {
        using var json = JsonDocument.Parse(DecompressGzip(File.ReadAllBytes(Path.Combine(Folder, "derived", "dart-old", Corp, rceptNo + ".json.gz"))));
        return json.RootElement.Clone();
    }

    [Fact]
    public async Task ACorrectionWithoutTheSharesTable_TakesTheCountOfTheEarlierVersion_NeverOfALaterOne()
    {
        PlaceCompanies();
        WriteList(
            ("20120330000013", "사업보고서 (2011.12)", "20120330"),
            ("20120601000014", "[기재정정]사업보고서 (2011.12)", "20120601"),
            ("20130329000011", "사업보고서 (2012.12)", "20130329"),
            ("20130520000012", "[기재정정]사업보고서 (2012.12)", "20130520"));
        var withShares = Document(consolidated: false);
        var withoutShares = withShares.Replace(SharesSection, string.Empty, StringComparison.Ordinal);
        var old = Path.Combine(Folder, "raw", "dart", "old", Corp);
        Write(Path.Combine(old, "20120330000013-document.zip"), Zip(("/a.xml", Cp949(withoutShares))));
        Write(Path.Combine(old, "20120601000014-document.zip"), Zip(("/b.xml", Cp949(withShares))));
        Write(Path.Combine(old, "20130329000011-document.zip"), Zip(("/c.xml", Cp949(withShares))));
        Write(Path.Combine(old, "20130520000012-document.zip"), Zip(("/d.xml", Cp949(withoutShares))));

        var (code, output) = await Run("fetch", "--dart-old");

        Assert.True(code == 0, output);
        Assert.Contains("주식 수를 못 찾은 판 1개 (같은 사업연도의 앞 판에서 가져온 판 1개 뺌)", output, StringComparison.Ordinal);
        var correction = Answer("20130520000012");
        Assert.Equal("1000000", correction.GetProperty("common_shares").GetString());
        Assert.Equal("20130329000011", correction.GetProperty("common_shares_from").GetString());
        Assert.False(Answer("20130329000011").TryGetProperty("common_shares_from", out _));
        var original2011 = Answer("20120330000013"); // the later correction's count was not known yet
        Assert.Equal(JsonValueKind.Null, original2011.GetProperty("common_shares").ValueKind);
        Assert.False(original2011.TryGetProperty("common_shares_from", out _));

        var report = File.ReadAllText(Path.Combine(Folder, "reports", "dart-old.md"));
        Assert.Contains("| 재무를 읽었지만 보통주 발행주식 수가 없음 (제 원문에도, 같은 사업연도의 앞 판에도 없음) | 1 |", report, StringComparison.Ordinal);
        Assert.Contains("| 제 원문에 보통주 수가 없어 같은 사업연도의 앞 판에서 가져옴 (값은 그 판의 것, 주식 수만) | 1 |", report, StringComparison.Ordinal);
        Assert.Contains("| 원래 보고서: 원문에 \"주식의 총수\" 글이 없음 | 1 | 0 | 0 | 1 | 0 | 0 | 0 |", report, StringComparison.Ordinal);
        Assert.Contains("| 정정·첨부추가본: 원문에 \"주식의 총수\" 글이 없음 | 1 | 0 | 0 | 0 | 1 | 0 | 0 |", report, StringComparison.Ordinal);
        Assert.DoesNotContain(Corp, report, StringComparison.Ordinal);

        var tsv = File.ReadAllLines(Path.Combine(Folder, "reports", "dart-old-no-shares.tsv"));
        Assert.Equal("corp_code\tyear\trcept_no\treport\tfiled\treason\tshares_from\ttables", tsv[0]);
        Assert.Equal(3, tsv.Length);
        Assert.Contains($"{Corp}\t2012.12\t20130520000012\t[기재정정]사업보고서 (2012.12)\t2013-05-20\t원문에 \"주식의 총수\" 글이 없음\t20130329000011\t-", tsv);

        (code, output) = await Run("filings");
        Assert.True(code == 0, output);
        using var json = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(Folder, "derived", "filings", Corp + ".json")));
        var periods = json.RootElement.GetProperty("periods").EnumerateArray().ToList();
        Assert.Equal(["20120330000013", "20120601000014", "20130329000011", "20130520000012"], periods.Select(p => p.GetProperty("valuesRceptNo").GetString()).ToList());
        Assert.Equal(1_000_000, periods[3].GetProperty("commonShares").GetInt64());
        Assert.Equal("20130329000011", periods[3].GetProperty("commonSharesFrom").GetString());
        Assert.False(periods[2].TryGetProperty("commonSharesFrom", out _));

        var filings = File.ReadAllText(Path.Combine(Folder, "reports", "filings.md"));
        Assert.Contains("## 필수 줄을 못 찾은 칸과 유동자산·유동부채가 없는 기간 (사업연도·읽은 방식마다)", filings, StringComparison.Ordinal);
        Assert.Contains("| 2011 | 원문 표 | 2 | 0 | 0 | 0 | 0 | 0 | 0 |", filings, StringComparison.Ordinal);
        Assert.Contains("| 2012 | 원문 표 | 2 | 0 | 0 | 0 | 0 | 0 | 0 |", filings, StringComparison.Ordinal);
    }

    private static byte[] DecompressGzip(byte[] bytes)
    {
        using var input = new GZipStream(new MemoryStream(bytes), CompressionMode.Decompress);
        using var output = new MemoryStream();
        input.CopyTo(output);
        return output.ToArray();
    }

    [Fact]
    public async Task Fiscal2009_IsFetchedAndRead_OnlyWhatIsNew_Fiscal2008IsCountedNotFetched_AndTheDaysThatNeedItAreCounted()
    {
        PlaceCompanies();

        // The kept list (2010-01-01 ~ 2015-12-31) has 2009's original and correction, a late 2008 correction and
        // 2010's original; 2010 was fetched before (its document kept, its XBRL known missing).
        WriteList(
            ("20100331000022", "사업보고서 (2009.12)", "20100331"),
            ("20100420000021", "[기재정정]사업보고서 (2008.12)", "20100420"),
            ("20100510000023", "[기재정정]사업보고서 (2009.12)", "20100510"),
            ("20110331000024", "사업보고서 (2010.12)", "20110331"));
        Write(Path.Combine(Folder, "raw", "dart", "old", Corp, "20110331000024-document.zip"), DocumentZip(consolidated: false, rceptNo: "20110331000024"));
        Write(Path.Combine(Folder, "state", "old-missing.json"), Encoding.UTF8.GetBytes("""{"version": 1, "entries": {"xbrl/20110331000024": "014"}}"""));

        var (code, output) = await Run("fetch", "--dart-old");

        Assert.True(code == 0, output);
        Assert.Equal(
            [
                "fnlttXbrl.xml 20100331000022", "document.xml 20100331000022",
                "fnlttXbrl.xml 20100510000023", "document.xml 20100510000023",
                "list.json 00000020"
            ],
            Asked());
        Assert.Contains("회계연도 2009~2014", output, StringComparison.Ordinal);
        Assert.Contains("목록에 있지만 받지 않는 2009 앞 사업연도 사업보고서 1건", output, StringComparison.Ordinal);
        var report = File.ReadAllText(Path.Combine(Folder, "reports", "dart-old.md"));
        Assert.Contains("| 2009 | 1 | 1 | 0 | 2 | 0 | 0 | 0 |", report, StringComparison.Ordinal);
        Assert.Contains("| 2010 | 1 | 1 | 0 | 1 | 0 | 0 | 0 |", report, StringComparison.Ordinal);
        Assert.Contains("받지 않는 2009 앞 사업연도 사업보고서(원래·정정): 1건 (2008: 1)", report, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(Folder, "derived", "dart-old", Corp, "20100331000022.json.gz")));
        Assert.False(File.Exists(Path.Combine(Folder, "derived", "dart-old", Corp, "20100420000021.json.gz")));

        (code, output) = await Run("filings");
        Assert.True(code == 0, output);
        using var json = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(Folder, "derived", "filings", Corp + ".json")));
        var periods = json.RootElement.GetProperty("periods").EnumerateArray().ToList();
        Assert.Equal(["2009-12-31", "2009-12-31", "2010-12-31"], periods.Select(p => p.GetProperty("end").GetString()).ToList());
        Assert.Equal(["2010-03-31", "2010-05-10", "2011-03-31"], periods.Select(p => p.GetProperty("valuesFiled").GetString()).ToList());
        Assert.Equal(2009, periods[0].GetProperty("bsnsYear").GetInt32());

        // 2010-01-04 ~ 2010-03-31: 20 + 20 + 23 weekdays before the 2009 report is in the feed of 2010-04-01.
        var filings = File.ReadAllText(Path.Combine(Folder, "reports", "filings.md"));
        Assert.Contains("| 2009 | 원문 표 | 2 |", filings, StringComparison.Ordinal);
        Assert.Contains("## 2010년 초: 앞 사업연도(2008)가 없어 재무 없음인 날", filings, StringComparison.Ordinal);
        Assert.Contains("| 2009 사업연도 사업보고서가 있는 회사 | 1 |", filings, StringComparison.Ordinal);
        Assert.Contains("| — 그 가운데 읽은 판이 없음 (그 회사는 2010 사업연도까지 재무 없음) | 0 |", filings, StringComparison.Ordinal);
        Assert.Contains("| 2008 사업연도가 필요한 평일 (회사 × 날) | 63 |", filings, StringComparison.Ordinal);
        Assert.Contains("| 그런 날의 마지막 날 (회사 가운데 가장 늦은) | 2010-03-31 |", filings, StringComparison.Ordinal);
    }

    /// <summary>A kept answer as fetch --dart-old writes it, from made-up statement lines (no XBRL to read).</summary>
    private void WriteAnswer(string rceptNo, int year, string source, params DartOldParser.Line[] lines)
    {
        var body = DartOldParser.ToAnswer(Corp, rceptNo, year, source, new DartOldParser.Statements("CFS", lines), 1_000_000);
        using var gz = new MemoryStream();
        using (var z = new GZipStream(gz, CompressionLevel.Fastest, leaveOpen: true))
        {
            z.Write(body);
        }

        Write(Path.Combine(Folder, "derived", "dart-old", Corp, rceptNo + ".json.gz"), gz.ToArray());
    }

    private static DartOldParser.Line[] Fiscal2011Xbrl(bool withSellingAndAdministrative = true) =>
    [
        new("BS", "ifrs-full_CurrentAssets", "유동자산", 1_000_000_000m),
        new("BS", "ifrs-full_CurrentLiabilities", "유동부채", 700_000_000m),
        new("IS", "ifrs-full_Revenue", "매출액", 5_000_000_000m),
        new("IS", "ifrs-full_CostOfSales", "CostOfSales", 4_000_000_000m),
        .. withSellingAndAdministrative
            ? new DartOldParser.Line[]
            {
                new("IS", "dart_TotalSellingGeneralAdministrativeExpenses", "TotalSellingGeneralAdministrativeExpenses", 750_000_000m),
                new("IS", "dart_TotalSellingGeneralAdministrativeExpenses", "TotalSellingGeneralAdministrativeExpenses", 750_000_000m)
            }
            : [],
        new("IS", "ifrs-full_OtherIncome", "기타영업수익", 30_000_000m),
        new("IS", "ifrs-full_OtherExpenseByFunction", "기타영업비용", 10_000_000m),
        new("IS", "ifrs-full_FinanceIncome", "FinanceIncome", 5_000_000m),
        new("IS", "ifrs-full_ProfitLossBeforeTax", "법인세비용차감전순이익", 275_000_000m),
        new("CIS", "ifrs-full_ProfitLoss", "ProfitLoss", 200_000_000m)
    ];

    [Fact]
    public async Task Fiscal2011WithoutAnOperatingIncomeLine_IsWorkedOutByTheDefinition_CountedAndComparedWithTheDocument()
    {
        // stonk#120: before the 2012 amendment K-IFRS asked for no operating-income line; the fiscal 2011 XBRL has
        // revenue, cost of sales, SG&A (twice in the presentation), 기타영업수익·비용 and finance lines, no 영업이익.
        PlaceCompanies();
        WriteList(
            ("20120330000031", "사업보고서 (2011.12)", "20120330"),
            ("20120601000032", "[기재정정]사업보고서 (2011.12)", "20120601"),
            ("20130329000033", "사업보고서 (2012.12)", "20130329"));
        WriteAnswer("20120330000031", 2011, DartOldParser.SourceXbrl, Fiscal2011Xbrl());
        WriteAnswer("20120601000032", 2011, DartOldParser.SourceXbrl, Fiscal2011Xbrl());
        WriteAnswer("20130329000033", 2012, DartOldParser.SourceXbrl, Fiscal2011Xbrl(withSellingAndAdministrative: false));

        // The documents' own 영업이익 lines (백만원): the original's is the definition's, the correction's has
        // 기타영업수익·비용 inside (the company's pre-amendment line).
        var old = Path.Combine(Folder, "raw", "dart", "old", Corp);
        Write(Path.Combine(old, "20120330000031-document.zip"), DocumentZip(consolidated: true, operatingIncome: "250", rceptNo: "20120330000031"));
        Write(Path.Combine(old, "20120601000032-document.zip"), DocumentZip(consolidated: true, operatingIncome: "270", rceptNo: "20120601000032"));

        var (code, output) = await Run("filings");

        Assert.True(code == 0, output);
        Assert.Contains("정의(매출액 − 매출원가 − 판매비와관리비)로 계산한 2009~2014 사업보고서 2, 계산도 못 한 것 1", output, StringComparison.Ordinal);
        using var json = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(Folder, "derived", "filings", Corp + ".json")));
        var periods = json.RootElement.GetProperty("periods").EnumerateArray().ToList();
        Assert.Equal(3, periods.Count);

        // 5,000 − 4,000 − 750 (counted once), not 270 with 기타영업수익·비용, whatever the document says.
        foreach (var p in periods.Take(2))
        {
            Assert.Equal(250_000_000m, p.GetProperty("income").GetProperty("OperatingIncome").GetDecimal());
            Assert.Equal(AccountTable.FromRevenue, p.GetProperty("operatingIncomeBy").GetString());
            Assert.Equal("IS", p.GetProperty("incomeStatement").GetString()); // the CIS starts from the profit for the year
            Assert.Equal(DartFilings.AnnualOnlyYear, p.GetProperty("quarterProblem").GetString());
            Assert.DoesNotContain("OperatingIncome", p.GetProperty("blank").EnumerateArray().Select(b => b.GetString()));
        }

        // No SG&A line: left blank as before, and the reason says why instead of "no third quarter".
        Assert.False(periods[2].GetProperty("income").TryGetProperty("OperatingIncome", out _));
        Assert.False(periods[2].TryGetProperty("operatingIncomeBy", out _));
        Assert.Equal($"{DartFilings.AnnualWithoutOperatingIncome}, 정의로도 계산 못 함: {AccountTable.NoSellingAndAdministrative}", periods[2].GetProperty("quarterProblem").GetString());

        var filings = File.ReadAllText(Path.Combine(Folder, "reports", "filings.md"));
        Assert.Contains("| 2011 | XBRL | 2 | 0 | 0 | 0 | 0 | 0 | 0 |", filings, StringComparison.Ordinal);
        Assert.Contains("| 2012 | XBRL | 1 | 1 | 1 | 0 | 0 | 0 | 0 |", filings, StringComparison.Ordinal);
        Assert.Contains("## 영업이익을 정의로 계산한 기간 (2009~2014 사업보고서)", filings, StringComparison.Ordinal);
        Assert.Contains("| 2011 | XBRL | 2 | 0 | 2 | 0 | 0 |", filings, StringComparison.Ordinal);
        Assert.Contains("| 2012 | XBRL | 1 | 0 | 0 | 0 | 1 |", filings, StringComparison.Ordinal);
        Assert.Contains($"- {AccountTable.NoSellingAndAdministrative}: 1 (2012 1)", filings, StringComparison.Ordinal);
        Assert.Contains($"| {DartFilings.DocumentCheck.Same} | 1 |", filings, StringComparison.Ordinal);
        Assert.Contains($"| {DartFilings.DocumentCheck.Different} | 1 |", filings, StringComparison.Ordinal);
        Assert.Contains("| 합계 (XBRL에서 계산한 기간) | 2 |", filings, StringComparison.Ordinal);
        Assert.Contains($"  - {DartFilings.AnnualOnlyYear}: 2", filings, StringComparison.Ordinal);
    }

    [Fact]
    public void Weekdays_CountFromTheFirstDayUpToNotIncludingTheLast()
    {
        Assert.Equal(0, DartFilings.Weekdays(new DateOnly(2010, 1, 4), new DateOnly(2010, 1, 4)));
        Assert.Equal(5, DartFilings.Weekdays(new DateOnly(2010, 1, 4), new DateOnly(2010, 1, 11)));
        Assert.Equal(0, DartFilings.Weekdays(new DateOnly(2010, 1, 9), new DateOnly(2010, 1, 11)));
    }

    [Fact]
    public async Task TodaysShare_StopsTheRun_AndTheNextDayResumes_AskingNothingTwice()
    {
        PlaceCompanies();
        WriteConfig(""", "mfHistoryDartDailyCalls": 4""");

        var (code, output) = await Run("fetch", "--dart-old");
        Assert.Equal(0, code);
        Assert.Equal(4, _handler.CallCount);
        Assert.Contains("DART: 오늘 몫 4건을 다 썼습니다", output, StringComparison.Ordinal);
        Assert.Contains("아직 ", output, StringComparison.Ordinal);

        _time.Advance(TimeSpan.FromDays(1));
        (code, output) = await Run("fetch", "--dart-old");
        Assert.Equal(0, code);
        Assert.Equal(8, _handler.CallCount);
        Assert.Contains("남은 것: 없음", output, StringComparison.Ordinal);
        Assert.Equal(Asked().Count, Asked().Distinct().Count());
    }

    [Fact]
    public async Task NeedsTheCompanySide_AndTakesNoDates()
    {
        var (code, output) = await Run("fetch", "--dart-old");
        Assert.NotEqual(0, code);
        Assert.Contains("fetch --dart-companies", output, StringComparison.Ordinal);

        (code, output) = await Run("fetch", "--dart-old", "--from", "2010-01-01");
        Assert.NotEqual(0, code);
        Assert.Contains("--dart-old 는 --from/--to 를 받지 않습니다", output, StringComparison.Ordinal);
        Assert.Equal(0, _handler.CallCount);
    }

    private static HttpResponseMessage Json(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage ZipAnswer(byte[] zip) =>
        new(HttpStatusCode.OK) { Content = new ByteArrayContent(zip) };

    /// <summary>A made-up OpenDART: 가상전자's reports above, 나상산업 none; XBRL only for 2012's original.</summary>
    private sealed class FakeDart
    {
        public HttpResponseMessage Answer(HttpRequestMessage request)
        {
            if (OpenDartShape.RefuseWithoutUserAgent(request) is { } refused)
            {
                return refused;
            }

            var uri = request.RequestUri!;
            const string noFile = """{"status":"014","message":"파일이 존재하지 않습니다."}""";
            switch (uri.AbsolutePath)
            {
                case "/api/list.json" when Query(uri, "corp_code") == Corp:
                    return Json(JsonSerializer.Serialize(new
                    {
                        status = "000",
                        message = "정상",
                        page_no = 1,
                        total_page = 1,
                        list = Reports.Select(r => new { corp_code = Corp, report_nm = r.Name, rcept_no = r.RceptNo, rcept_dt = r.Filed })
                    }));
                case "/api/list.json":
                    return Json("""{"status":"013","message":"조회된 데이타가 없습니다."}""");
                case "/api/fnlttXbrl.xml":
                    return Query(uri, "rcept_no") == "20130329000001" && Query(uri, "reprt_code") == "11011" ? ZipAnswer(XbrlZip()) : Json(noFile);
                case "/api/document.xml":
                    return Query(uri, "rcept_no") switch
                    {
                        "20110415000003" => ZipAnswer(DocumentZip(consolidated: false, rceptNo: "20110415000003")),
                        "20130329000001" => ZipAnswer(DocumentZip(consolidated: true)),
                        "20130520000002" => ZipAnswer(DocumentZip(consolidated: true, operatingIncome: "260", rceptNo: "20130520000002")),
                        "20100331000022" or "20100510000023" => ZipAnswer(DocumentZip(consolidated: false, rceptNo: Query(uri, "rcept_no")!)),
                        _ => Json(noFile)
                    };
                default:
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
            }
        }
    }

    // ---- build: the annual amount as TTM, only up to fiscal 2014 ----

    private static DartFilings.FilingPeriod Period(int year, int month, string reprt, decimal? operating, string filed, string fs = "CFS") =>
        new(
            new DateOnly(year, month, DateTime.DaysInMonth(year, month)),
            reprt,
            DartFinancialStatements.ReprtName(reprt),
            $"{year}-12",
            [],
            DartFilings.Status.Ok,
            FsDiv: fs,
            ValuesFiled: DateOnly.ParseExact(filed, "yyyy-MM-dd", CultureInfo.InvariantCulture),
            Income: operating is { } o ? new SortedDictionary<string, decimal>(StringComparer.Ordinal) { ["OperatingIncome"] = o } : null,
            Quarter: reprt == "11011" ? null : (operating is { } q ? new SortedDictionary<string, decimal>(StringComparer.Ordinal) { ["OperatingIncome"] = q } : null));

    private static List<QuarterValue> Series(params (int Year, int Month)[] quarters) => quarters.Select(q => new QuarterValue(new QuarterEnd(q.Year, q.Month), 10m)).ToList();

    [Fact]
    public void AnnualTtm_ForAnAnnualOnlyYear_AndForThe2016QuartersBeforeThe2016AnnualReport()
    {
        var annual2013 = Period(2013, 12, "11011", 300, "2014-03-31");
        var annual2014 = Period(2014, 12, "11011", 400, "2015-03-31");
        var annual2015 = Period(2015, 12, "11011", 500, "2016-03-30");
        var q1_2015 = Period(2015, 3, "11013", 110, "2015-05-15");
        var q3_2015 = Period(2015, 9, "11014", 130, "2015-11-14");
        var q1_2016 = Period(2016, 3, "11013", 120, "2016-05-16");
        var q3_2016 = Period(2016, 9, "11014", 140, "2016-11-14");

        // The latest is the 2014 or 2015 annual report itself: no quarters at all.
        Assert.Same(annual2014, HistoryBuild.AnnualTtmFor([annual2013, annual2014], annual2014, new QuarterEnd(2014, 12), [], 12));
        Assert.Same(annual2015, HistoryBuild.AnnualTtmFor([annual2014, annual2015], annual2015, new QuarterEnd(2015, 12), [], 12));

        // 2015 Q1 and Q3: the 2014 quarters are missing; the 2014 annual report stands.
        Assert.Same(annual2014, HistoryBuild.AnnualTtmFor([annual2014, q1_2015], q1_2015, new QuarterEnd(2015, 3), Series((2015, 3)), 12));
        Assert.Same(annual2014, HistoryBuild.AnnualTtmFor([annual2014, q1_2015, q3_2015], q3_2015, new QuarterEnd(2015, 9), Series((2015, 3), (2015, 6), (2015, 9)), 12));

        // 2016 Q1 and Q3: OpenDART has no FY2015 Q1–Q3, so the 2015 annual report stands.
        Assert.Same(annual2015, HistoryBuild.AnnualTtmFor([annual2014, annual2015, q1_2016], q1_2016, new QuarterEnd(2016, 3), Series((2016, 3)), 12));
        Assert.Same(annual2015, HistoryBuild.AnnualTtmFor([annual2015, q1_2016, q3_2016], q3_2016, new QuarterEnd(2016, 9), Series((2016, 3), (2016, 6), (2016, 9)), 12));

        // Not of the latest's kind, or ending before the four quarters: none.
        Assert.Null(HistoryBuild.AnnualTtmFor([Period(2014, 12, "11011", 400, "2015-03-31", "OFS"), q1_2015], q1_2015, new QuarterEnd(2015, 3), Series((2015, 3)), 12));
        Assert.Null(HistoryBuild.AnnualTtmFor([annual2013, q3_2015], q3_2015, new QuarterEnd(2015, 9), Series((2015, 3), (2015, 6), (2015, 9)), 12));
        Assert.Null(HistoryBuild.AnnualTtmFor([annual2014, q3_2016], q3_2016, new QuarterEnd(2016, 9), Series((2016, 3), (2016, 6), (2016, 9)), 12));
    }

    [Fact]
    public void AnnualTtm_NeverFromFiscal2016On_SoBuildFrom2017IsAsBefore()
    {
        var annual2015 = Period(2015, 12, "11011", 500, "2016-03-30");
        var annual2016 = Period(2016, 12, "11011", 600, "2017-03-30");

        // A 2016 quarter missing (fiscal 2016): no annual TTM, the company is left out as before.
        var q1_2017 = Period(2017, 3, "11013", 150, "2017-05-15");
        Assert.Null(HistoryBuild.AnnualTtmFor([annual2015, annual2016, q1_2017], q1_2017, new QuarterEnd(2017, 3), Series((2017, 3)), 12));
        Assert.Null(HistoryBuild.AnnualTtmFor([annual2016], annual2016, new QuarterEnd(2016, 12), Series((2016, 3), (2016, 6), (2016, 9)), 12));

        // Four quarters there: nothing to fill.
        Assert.Null(HistoryBuild.AnnualTtmFor([annual2015], annual2015, new QuarterEnd(2015, 12), Series((2015, 3), (2015, 6), (2015, 9), (2015, 12)), 12));

        // A March year-end: the fiscal year ending 2015.03 is fiscal 2015.
        Assert.Equal(2015, HistoryBuild.FiscalYearOf(new QuarterEnd(2014, 6), 3));
        Assert.Equal(2014, HistoryBuild.FiscalYearOf(new QuarterEnd(2014, 3), 3));
        Assert.Equal(2014, HistoryBuild.FiscalYearOf(new QuarterEnd(2014, 12), 12));
    }
}
