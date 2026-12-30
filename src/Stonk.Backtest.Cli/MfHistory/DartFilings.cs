using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Stonk.Backtest.Cli.MfHistory;

/// <summary>
/// <c>mf-history filings</c> (docs/magic-formula-history.md, 9 step 5): reads the statements kept by
/// <c>fetch --dart-fs</c> with the account table and writes, per company, <c>derived/filings/&lt;corp_code&gt;.json</c>:
/// for every periodic report period, its end, the reports (original and corrections) with their filing dates, the
/// date its values count from (P3), the formula's balance-sheet accounts and the quarter's three-month operating
/// income (a fourth quarter is the annual amount less the third quarter's nine months). Nothing is called; it can be
/// run again whenever the table changes. <c>reports/filings.md</c> gets, per company, the lines not found and the
/// share of the table left blank, and the lines no account took, to fix the table with.
/// </summary>
public sealed class DartFilings(MfHistoryStore store, AccountTable table, int filingLagDays, TextWriter output)
{
    public const string ReportPath = "reports/filings.md";
    public const int FileVersion = 1;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static string FilingsPath(string corpCode) => Path.Combine(MfHistoryStore.Derived, "filings", corpCode + ".json");

    public static class Status
    {
        public const string Ok = "ok";

        /// <summary>No statements kept for the period (not fetched yet, no data, another period's answer).</summary>
        public const string NoStatements = "no-statements";

        public const string NotKrw = "not-krw";
    }

    public sealed record Report(string RceptNo, string Name, DateOnly Filed, bool Correction);

    /// <summary>One period of one company, as written to <c>derived/filings/</c>. Amounts in KRW.</summary>
    public sealed record FilingPeriod(
        DateOnly End,
        string ReprtCode,
        string Kind,
        string FiscalYearEnd,
        IReadOnlyList<Report> Reports,
        string Status,
        string? FsDiv = null,
        int? BsnsYear = null,
        string? ValuesRceptNo = null,
        DateOnly? ValuesFiled = null,
        bool? ValuesFromCorrection = null,
        string? IncomeStatement = null,
        bool? BalanceSheetSplit = null,
        SortedDictionary<string, decimal>? Balance = null,
        SortedDictionary<string, decimal>? Income = null,
        SortedDictionary<string, decimal>? Cumulative = null,
        SortedDictionary<string, decimal>? Quarter = null,
        DateOnly? QuarterKnownFrom = null,
        string? QuarterProblem = null,
        IReadOnlyList<string>? Blank = null,
        SortedDictionary<string, List<string>>? Lines = null,
        bool? IncomeOutOfOrder = null,
        string? Source = null,
        long? CommonShares = null,
        string? CommonSharesFrom = null,
        string? OperatingIncomeBy = null)
    {
        /// <summary>Why a 2009–2014 annual report with no operating-income line did not have it worked out (<see cref="AccountTable.Reading.OperatingIncomeNotDerived"/>).</summary>
        [JsonIgnore]
        public string? OperatingIncomeNotDerived { get; init; }

        /// <summary>For operating income worked out from XBRL: what the same version's document table says (<see cref="DocumentCheck"/>).</summary>
        [JsonIgnore]
        public string? DocumentCheck { get; init; }

        [JsonIgnore]
        public IReadOnlyList<(string Part, string AccountId, string Name)> Unmatched { get; init; } = [];

        /// <summary>Whether the balance sheet has a current or non-current line at all (유동자산, 유동부채, 비유동…): false for a statement in order of liquidity.</summary>
        [JsonIgnore]
        public bool HasCurrentLines { get; init; }
    }

    /// <summary>How a period's statements were read, for the report: the 2015-on API, P2 pre-correction XBRL, or fiscal 2009–2014's XBRL or document tables.</summary>
    public static string SourceOf(FilingPeriod p) => p.Source switch
    {
        DartOldParser.SourceXbrl => "XBRL",
        DartOldParser.SourceDocument => "원문 표",
        DartOriginalReports.SourceOrigXbrl => "정정 전 XBRL",
        _ => "API"
    };

    private static bool IsOldAnnual(FilingPeriod p) => p.Source is DartOldParser.SourceXbrl or DartOldParser.SourceDocument;

    public sealed record CompanyFilings(
        int Version,
        string AccountTable,
        string CorpCode,
        string Code,
        string Name,
        int AccMt,
        IReadOnlyList<FilingPeriod> Periods);

    public int Run(DateOnly today)
    {
        var inv = CultureInfo.InvariantCulture;
        var companies = DartFinancialStatements.ReadCompanies(store);
        var all = new List<CompanyFilings>();
        var unknownPeriod = 0;
        foreach (var company in companies)
        {
            var periods = company.Filings is null
                ? []
                : DartFinancialStatements.PeriodsOf(company.CorpCode, company.AccMt, company.Filings, today, _ => unknownPeriod++);
            var derived = DeriveOld(company).Concat(Derive(company, periods)).ToList();
            var file = new CompanyFilings(FileVersion, table.Version, company.CorpCode, company.Code, company.Name, company.AccMt, derived);
            store.WriteAtomic(FilingsPath(company.CorpCode), JsonSerializer.SerializeToUtf8Bytes(file, JsonOptions));
            all.Add(file);
        }

        var withValues = all.Sum(c => c.Periods.Count(p => p.Status == Status.Ok));
        var text = Write(all, unknownPeriod, today);
        store.WriteAtomic(ReportPath, Encoding.UTF8.GetBytes(text.Markdown));
        foreach (var line in text.Console)
        {
            output.WriteLine(line);
        }

        output.WriteLine($"회사마다: {store.PathOf(Path.Combine(MfHistoryStore.Derived, "filings"))}");
        output.WriteLine($"보고서: {store.PathOf(ReportPath)}");
        if (withValues == 0)
        {
            output.WriteLine(string.Create(inv,
                $"받아 둔 재무제표가 없습니다. 먼저 'stonk-research mf-history fetch --dart-fs'를 돌리십시오 (회사 {companies.Count:N0}개)."));
            return BacktestCommandLine.ExitFailed;
        }

        return BacktestCommandLine.ExitOk;
    }

    /// <summary>The derived periods of one company, oldest first.</summary>
    internal List<FilingPeriod> Derive(DartFinancialStatements.Company company, IReadOnlyList<DartFinancialStatements.Period> periods)
    {
        var result = new List<FilingPeriod>();
        foreach (var period in periods)
        {
            var reports = company.Filings!
                .Where(f => period.ReceiptNumbers.Contains(f.RceptNo))
                .OrderBy(f => f.Filed)
                .ThenBy(f => f.RceptNo, StringComparer.Ordinal)
                .Select(f => new Report(f.RceptNo, f.ReportName, f.Filed, f.Correction))
                .ToList();
            var end = new DateOnly(period.EndYear, period.EndMonth, DateTime.DaysInMonth(period.EndYear, period.EndMonth));
            var fiscalYearEnd = string.Create(CultureInfo.InvariantCulture, $"{period.FiscalYearEnd:0000}-{(period.FiscalYearEndsInDecember ? 12 : company.AccMt):00}");
            FilingPeriod Basic(IReadOnlyList<Report> versionReports) => new(
                end, period.ReprtCode, DartFinancialStatements.ReprtName(period.ReprtCode), fiscalYearEnd, versionReports, Status.NoStatements);

            if (DartFinancialStatements.FindAnswer(store, period) is not { } answer)
            {
                result.Add(Basic(reports));
                continue;
            }

            var filed = PointInTime.ValuesFiled(company.Filings!.Where(f => period.ReceiptNumbers.Contains(f.RceptNo)), answer.RceptNo);
            var apiIndex = reports.FindIndex(r => r.RceptNo == answer.RceptNo);
            var candidateEarlier = filed is { FromCorrection: true } && apiIndex >= 0
                ? Enumerable.Range(0, apiIndex)
                    .Where(i => reports[i].Filed < filed.Value.Filed && store.Exists(DartOriginalReports.AnswerFile(company.CorpCode, reports[i].RceptNo)))
                    .ToList()
                : [];

            if (candidateEarlier.Count == 0)
            {
                var basic = Basic(reports) with
                {
                    FsDiv = answer.FsDiv,
                    BsnsYear = answer.Year,
                    ValuesRceptNo = answer.RceptNo,
                    ValuesFiled = filed?.Filed,
                    ValuesFromCorrection = filed?.FromCorrection
                };
                result.Add(WithValues(basic, answer.Body, deriveOperatingIncome: false));
                continue;
            }

            // Pre-parse the API version and each earlier orig-xbrl version. If an orig-xbrl version is missing a
            // required line (OperatingIncome or BalanceSheetSplit) that the API version has, treat it as unreadable
            // and fall back to P3 rather than emitting a broken version that would poison the 4-quarter window.
            var apiTemplate = WithValues(Basic(reports) with
            {
                FsDiv = answer.FsDiv,
                BsnsYear = answer.Year,
                ValuesRceptNo = answer.RceptNo,
                ValuesFiled = filed!.Value.Filed,
                ValuesFromCorrection = filed.Value.FromCorrection
            }, answer.Body, deriveOperatingIncome: false);
            var apiHasOp = apiTemplate.Status == Status.Ok && apiTemplate.Income is not null && apiTemplate.Income.ContainsKey("OperatingIncome");
            var apiHasCumOp = period.ReprtCode == "11014" && apiTemplate.Status == Status.Ok && apiTemplate.Cumulative is not null && apiTemplate.Cumulative.ContainsKey("OperatingIncome");
            var apiHasSplit = apiTemplate.Status == Status.Ok && apiTemplate.BalanceSheetSplit == true;

            var usableEarlier = new List<(int Index, FilingPeriod Parsed)>();
            foreach (var idx in candidateEarlier)
            {
                var version = reports[idx];
                var body = store.ReadGzip(DartOriginalReports.AnswerFile(company.CorpCode, version.RceptNo));
                string? fsDiv = null;
                using (var json = JsonDocument.Parse(body))
                {
                    fsDiv = json.RootElement.TryGetProperty("fs_div", out var f) ? f.GetString() : null;
                }

                var parsed = WithValues(Basic([version]) with
                {
                    FsDiv = fsDiv,
                    BsnsYear = answer.Year,
                    ValuesRceptNo = version.RceptNo,
                    ValuesFiled = version.Filed,
                    ValuesFromCorrection = version.Correction,
                    Source = DartOriginalReports.SourceOrigXbrl
                }, body, deriveOperatingIncome: false);

                var usable = parsed.Status == Status.NotKrw
                    || (parsed.Status == Status.Ok
                        && (!apiHasOp || (parsed.Income is not null && parsed.Income.ContainsKey("OperatingIncome")))
                        && (!apiHasCumOp || (parsed.Cumulative is not null && parsed.Cumulative.ContainsKey("OperatingIncome")))
                        && (!apiHasSplit || parsed.BalanceSheetSplit == true));
                if (usable)
                {
                    usableEarlier.Add((idx, parsed));
                }
            }

            if (usableEarlier.Count == 0)
            {
                result.Add(apiTemplate);
                continue;
            }

            // P2: emit each usable earlier version (from fetch --dart-orig) followed by the final API version.
            // Unreadable reports before the first usable version stay attached to it (P3 wait); unreadable
            // intermediate filings (e.g. attachment-only corrections without XBRL) stay with the already-known
            // version before them so they do not pull a later correction prematurely into publicPeriods.
            var versionIndices = usableEarlier.Select(x => x.Index).Append(apiIndex).ToList();
            for (var k = 0; k < versionIndices.Count; k++)
            {
                var idx = versionIndices[k];
                var start = k == 0 ? 0 : idx;
                var stop = k == versionIndices.Count - 1 ? reports.Count : versionIndices[k + 1];
                var slice = reports.Skip(start).Take(stop - start).ToList();
                result.Add(k == versionIndices.Count - 1
                    ? apiTemplate with { Reports = slice }
                    : usableEarlier[k].Parsed with { Reports = slice });
            }
        }

        // The quarter's three months: the report's own amount for 1분기, 반기, 3분기 (DART gives three months);
        // annual less the same fiscal year's third-quarter nine months for the fourth (docs, 2 "TTM").
        // When multiple versions exist (P2), each annual version pairs with the latest 3Q known when it was filed
        // (never peeking at a later 3Q correction); if none was known yet, the earliest readable 3Q is used and
        // FourthQuarter sets QuarterKnownFrom to the later date (P3 wait).
        for (var i = 0; i < result.Count; i++)
        {
            var p = result[i];
            if (p.Status != Status.Ok)
            {
                continue;
            }

            if (p.ReprtCode != "11011")
            {
                result[i] = p with { Quarter = p.Income, QuarterKnownFrom = p.ValuesFiled };
                continue;
            }

            var thirdEnd = new DateOnly(p.End.Year, p.End.Month, 1).AddMonths(-3);
            var thirds = result.Where(q => q.ReprtCode == "11014" && q.End.Year == thirdEnd.Year && q.End.Month == thirdEnd.Month).ToList();
            var third = (p.ValuesFiled is { } af
                    ? thirds.LastOrDefault(q => q.Status == Status.Ok && q.ValuesFiled is { } qf && qf <= af)
                    : null)
                ?? thirds.FirstOrDefault(q => q.Status == Status.Ok)
                ?? thirds.FirstOrDefault();
            result[i] = FourthQuarter(p, third);
        }

        return result;
    }

    /// <summary>
    /// A period with its statements read by the account table (or marked not in won). Operating income is worked out
    /// by the definition only for the 2009–2014 annual reports (<paramref name="deriveOperatingIncome"/>): from 2015 on
    /// a missing line is a name the table does not know, to be fixed in the table.
    /// </summary>
    private FilingPeriod WithValues(FilingPeriod basic, byte[] body, bool deriveOperatingIncome)
    {
        var lines = DartLine.Parse(body);
        if (lines.Any(l => l.Currency.Length > 0 && l.Currency != "KRW"))
        {
            return basic with { Status = Status.NotKrw };
        }

        var reading = table.Read(lines, deriveOperatingIncome);
        var income = table.Accounts.Where(a => a.IsIncome).Select(a => a.Key).ToHashSet(StringComparer.Ordinal);
        return basic with
        {
            Status = Status.Ok,
            IncomeStatement = reading.IncomeStatement,
            IncomeOutOfOrder = reading.IncomeOutOfOrder ? true : null,
            BalanceSheetSplit = reading.BalanceSheetSplit,
            Balance = new SortedDictionary<string, decimal>(reading.Amounts.Where(kv => !income.Contains(kv.Key)).ToDictionary(), StringComparer.Ordinal),
            Income = new SortedDictionary<string, decimal>(reading.Amounts.Where(kv => income.Contains(kv.Key)).ToDictionary(), StringComparer.Ordinal),
            Cumulative = new SortedDictionary<string, decimal>(reading.Cumulative, StringComparer.Ordinal),
            Blank = table.Accounts.Where(a => !reading.Amounts.ContainsKey(a.Key)).Select(a => a.Key).ToList(),
            Lines = new SortedDictionary<string, List<string>>(reading.Lines, StringComparer.Ordinal),
            Unmatched = reading.Unmatched,
            OperatingIncomeBy = reading.OperatingIncomeBy,
            OperatingIncomeNotDerived = reading.OperatingIncomeNotDerived,
            HasCurrentLines = lines.Any(l => l.Statement == "BS" && AccountTable.Normalize(l.AccountName) is var n
                && (n.StartsWith("유동자산", StringComparison.Ordinal) || n.StartsWith("유동부채", StringComparison.Ordinal) || n.StartsWith("비유동", StringComparison.Ordinal)))
        };
    }

    /// <summary>
    /// The annual periods of fiscal years 2009–2014 (<c>fetch --dart-old</c>), oldest first. Each version read
    /// (original, correction, attachments added) is a period entry of its own, its values counting from its own filing
    /// date; a later entry of the same period end stands for it from its date on (build takes the last known entry of
    /// a period end). An entry's reports are the versions since the entry before, so a period is public from its first
    /// version even when that one could not be read (it then waits, P3); versions after the last one read stay with it.
    /// No version read: one entry with no statements.
    /// </summary>
    internal List<FilingPeriod> DeriveOld(DartFinancialStatements.Company company)
    {
        var result = new List<FilingPeriod>();
        if (DartOldReports.ReadList(store, company.CorpCode) is not { } filings)
        {
            return result;
        }

        foreach (var period in DartOldReports.PeriodsOf(company.CorpCode, filings))
        {
            var fiscalYearEnd = period.End.ToString("yyyy-MM", CultureInfo.InvariantCulture);
            FilingPeriod Basic(IEnumerable<DartCompanies.Filing> reports) => new(
                period.End, "11011", DartFinancialStatements.ReprtName("11011"), fiscalYearEnd,
                reports.Select(f => new Report(f.RceptNo, f.ReportName, f.Filed, f.Correction)).ToList(), Status.NoStatements);

            var read = Enumerable.Range(0, period.Versions.Count)
                .Where(i => store.Exists(DartOldReports.AnswerFile(company.CorpCode, period.Versions[i].RceptNo)))
                .ToList();
            if (read.Count == 0)
            {
                result.Add(Basic(period.Versions));
                continue;
            }

            var start = 0;
            foreach (var i in read)
            {
                var version = period.Versions[i];
                var end = i == read[^1] ? period.Versions.Count : i + 1;
                var reports = period.Versions.Skip(start).Take(end - start);
                start = i + 1;
                var body = store.ReadGzip(DartOldReports.AnswerFile(company.CorpCode, version.RceptNo));
                string? source = null, fsDiv = null;
                long? shares = null;
                string? sharesFrom = null;
                using (var json = JsonDocument.Parse(body))
                {
                    var root = json.RootElement;
                    source = root.TryGetProperty("source", out var s) ? s.GetString() : null;
                    fsDiv = root.TryGetProperty("fs_div", out var f) ? f.GetString() : null;
                    shares = root.TryGetProperty("common_shares", out var c) && long.TryParse(c.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : null;
                    sharesFrom = root.TryGetProperty("common_shares_from", out var from) ? from.GetString() : null;
                }

                var basic = Basic(reports) with
                {
                    FsDiv = fsDiv,
                    BsnsYear = period.End.Year,
                    ValuesRceptNo = version.RceptNo,
                    ValuesFiled = version.Filed,
                    ValuesFromCorrection = version.Correction,
                    Source = source,
                    CommonShares = shares,
                    CommonSharesFrom = sharesFrom
                };
                var derived = WithValues(basic, body, deriveOperatingIncome: true);
                if (derived.Status == Status.Ok)
                {
                    derived = AnnualOnly(derived);
                    if (derived.OperatingIncomeBy is not null && derived.Source == DartOldParser.SourceXbrl)
                    {
                        derived = derived with { DocumentCheck = CheckAgainstDocument(company.CorpCode, version.RceptNo, derived) };
                    }
                }

                result.Add(derived);
            }
        }

        return result;
    }

    public const string AnnualOnlyYear = "분기보고서를 받지 않는 사업연도 (build는 1년 영업이익을 TTM으로 씀)";
    public const string AnnualWithoutOperatingIncome = "사업보고서에 영업이익이 없음";

    /// <summary>
    /// A 2009–2014 annual report (no quarterly reports are fetched for those years): no fourth quarter, and why. With
    /// operating income the year stands as the TTM in build; without it the reason says why it was not worked out
    /// (stonk#120: it used to say "no third quarter" for every one of them, hiding the real cause).
    /// </summary>
    public static FilingPeriod AnnualOnly(FilingPeriod annual) => annual with
    {
        QuarterProblem = annual.Income is not null && annual.Income.ContainsKey("OperatingIncome")
            ? AnnualOnlyYear
            : AnnualWithoutOperatingIncome + (annual.OperatingIncomeNotDerived is { } why ? $", 정의로도 계산 못 함: {why}" : string.Empty)
    };

    /// <summary>What the document table says about operating income worked out from XBRL (stonk#120, the report's count).</summary>
    public static class DocumentCheck
    {
        public const string NoFile = "원문 파일 없음";
        public const string Unreadable = "원문 표를 읽지 못함";
        public const string OtherFsDiv = "원문 표는 연결·별도가 다름";
        public const string NoLine = "원문 표에도 영업이익 줄 없음";
        public const string Same = "원문 표의 영업이익 줄과 같음";
        public const string Different = "원문 표의 영업이익 줄과 다름";
    }

    /// <summary>
    /// The same version's document table read for its own operating-income line, to count how often it agrees with
    /// the worked-out amount. The worked-out amount is used either way: the pre-2012 line was the company's own
    /// (often with 기타영업수익·기타영업비용 inside), not the definition the statements from fiscal 2012 on (and the
    /// server's WiseReport) use, and the period's other values are XBRL's. Same: within 0.5 % or 2 million won (the
    /// document's units).
    /// </summary>
    private string CheckAgainstDocument(string corpCode, string rceptNo, FilingPeriod derived)
    {
        var file = DartOldReports.DocumentFile(corpCode, rceptNo);
        if (!store.Exists(file))
        {
            return DocumentCheck.NoFile;
        }

        if (DartOldParser.ReadDocument(File.ReadAllBytes(store.PathOf(file))).Chosen is not { } statements)
        {
            return DocumentCheck.Unreadable;
        }

        if (statements.FsDiv != derived.FsDiv)
        {
            return DocumentCheck.OtherFsDiv;
        }

        var lines = statements.Lines.Select(l => new DartLine(l.Statement, l.AccountId, l.Name, l.Amount, null, rceptNo, "KRW")).ToList();
        if (!table.Read(lines).Amounts.TryGetValue("OperatingIncome", out var line))
        {
            return DocumentCheck.NoLine;
        }

        var worked = derived.Income!["OperatingIncome"];
        return Math.Abs(line - worked) <= Math.Max(2_000_000m, Math.Abs(worked) * 0.005m) ? DocumentCheck.Same : DocumentCheck.Different;
    }

    /// <summary>
    /// The fourth quarter of a fiscal year: the annual report's amounts less the third quarter's nine months, known
    /// from the later of the two reports' value dates. Null amounts and a reason when it cannot be made.
    /// </summary>
    public static FilingPeriod FourthQuarter(FilingPeriod annual, FilingPeriod? third)
    {
        string? problem = third switch
        {
            null => "같은 회계연도의 3분기보고서가 없음",
            { Status: not Status.Ok } => "3분기 재무제표가 없음",
            _ when third.FsDiv != annual.FsDiv => "사업보고서와 3분기의 연결·별도가 다름",
            _ when third.Cumulative is null || !third.Cumulative.ContainsKey("OperatingIncome") => "3분기 영업이익의 누적(thstrm_add_amount)이 없음",
            _ when annual.Income is null || !annual.Income.ContainsKey("OperatingIncome") => "사업보고서에 영업이익이 없음",
            _ => null
        };
        if (problem is not null)
        {
            return annual with { QuarterProblem = problem };
        }

        var quarter = new SortedDictionary<string, decimal>(StringComparer.Ordinal);
        foreach (var key in annual.Income!.Keys.Union(third!.Cumulative!.Keys))
        {
            quarter[key] = annual.Income.GetValueOrDefault(key) - third.Cumulative.GetValueOrDefault(key);
        }

        DateOnly? from = annual.ValuesFiled is { } a && third.ValuesFiled is { } t ? (a > t ? a : t) : null;
        return annual with { Quarter = quarter, QuarterKnownFrom = from };
    }

    // ---- the report ----

    private sealed record ReportText(string Markdown, IReadOnlyList<string> Console);

    private ReportText Write(List<CompanyFilings> all, int unknownPeriod, DateOnly today)
    {
        var inv = CultureInfo.InvariantCulture;
        var periods = all.SelectMany(c => c.Periods).ToList();
        var ok = periods.Where(p => p.Status == Status.Ok).ToList();
        var required = table.Accounts.Where(a => a.Required).Select(a => a.Key).ToList();
        var cells = ok.Count * table.Accounts.Count;
        var blankCells = ok.Sum(p => p.Blank!.Count);
        var blankRequired = ok.Sum(p => p.Blank!.Count(required.Contains));
        var fromCorrection = ok.Count(p => p.ValuesFromCorrection == true);
        var origXbrl = ok.Count(p => p.Source == DartOriginalReports.SourceOrigXbrl);
        var annual = ok.Where(p => p.ReprtCode == "11011").ToList();
        var noQuarter = annual.Where(p => p.QuarterProblem is not null).ToList();
        var annualOnly = noQuarter.Count(p => p.End.Year <= HistoryBuild.LastAnnualOnlyFiscalYear);
        var notSplit = ok.Count(p => p.BalanceSheetSplit == false);
        var cis = ok.Count(p => p.IncomeStatement == "CIS");
        var outOfOrder = ok.Where(p => p.IncomeOutOfOrder == true).ToList();

        static string Pct(int part, int whole) => whole == 0 ? "-" : (100.0 * part / whole).ToString("0.0", CultureInfo.InvariantCulture) + "%";

        var console = new List<string>
        {
            string.Create(inv, $"계정 맞추기: 회사 {all.Count:N0}개, (회사, 기간) {periods.Count:N0}개 가운데 재무제표를 읽은 것 {ok.Count:N0}개 (계정 표 {table.Version}, {table.Source})"),
            string.Create(inv, $"  계정 표 빈칸 비율 {Pct(blankCells, cells)} ({blankCells:N0} / {cells:N0}칸), 필수 줄(영업이익·유동자산·유동부채)을 못 찾은 칸 {blankRequired:N0}"),
            string.Create(inv, $"  값이 정정본의 것인 기간 {fromCorrection:N0}개 (정정 전 XBRL(P2)로 채운 판 {origXbrl:N0}개), 4분기 3개월 영업이익을 못 만든 사업보고서 {noQuarter.Count:N0} / {annual.Count:N0} (그 가운데 {HistoryBuild.LastAnnualOnlyFiscalYear} 사업연도까지 {annualOnly:N0}: 분기보고서를 받지 않는 해라 예상된 것, build는 연간 영업이익을 TTM으로 씀)"),
            string.Create(inv, $"  필수 줄을 못 찾은 회사 {all.Count(c => c.Periods.Any(p => p.Status == Status.Ok && p.Blank!.Any(required.Contains))):N0}개 (회사마다의 수는 보고서에)"),
            string.Create(inv, $"  영업이익 줄이 없어 정의(매출액 − 매출원가 − 판매비와관리비)로 계산한 2009~2014 사업보고서 {ok.Count(p => p.OperatingIncomeBy is not null):N0}, 계산도 못 한 것 {ok.Count(p => IsOldAnnual(p) && p.Blank!.Contains("OperatingIncome")):N0} (보고서의 \"영업이익을 정의로 계산한 기간\")")
        };

        var md = new StringBuilder();
        md.AppendLine("# 계정 맞추기 보고서 (`derived/filings`)");
        md.AppendLine();
        md.AppendLine("> 출처: 금융감독원 전자공시시스템 OpenDART (단일회사 전체 재무제표). 이 파일과 `derived/`는 연구용 PC에만 둡니다 (docs/magic-formula-history.md, 1).");
        md.AppendLine();
        md.AppendLine(inv, $"- 계정 표: `{table.Version}` ({table.Source}), 계정 {table.Accounts.Count}개 가운데 필수 {required.Count}개 ({string.Join(", ", required)})");
        md.AppendLine(inv, $"- 회사 {all.Count:N0}개, (회사, 기간) {periods.Count:N0}개: 재무제표를 읽음 {ok.Count:N0}, 재무제표 없음 {periods.Count(p => p.Status == Status.NoStatements):N0}, 원화가 아님 {periods.Count(p => p.Status == Status.NotKrw):N0}");
        md.AppendLine(inv, $"- 이름에 `(YYYY.MM)`이 없어 기간을 정하지 못한 보고서 {unknownPeriod:N0}건 (읽지 않음)");
        md.AppendLine(inv, $"- **계정 표 빈칸 비율: {Pct(blankCells, cells)}** ({blankCells:N0} / {cells:N0}칸 = 읽은 기간 × 계정). 매각예정·배출부채·지주사 조정처럼 대개 없는 계정도 셈에 들어 있으므로 아래 계정마다의 비율과 함께 봅니다");
        md.AppendLine(inv, $"- 필수 줄을 못 찾은 칸: {blankRequired:N0}. 유동자산이나 유동부채가 없는 기간 {notSplit:N0}개 (지금 스크리너처럼 \"미구분 재무제표\"로 빠짐; 그 가운데 재무상태표에 유동·비유동 줄이 하나도 없는 기간 {ok.Count(p => p.BalanceSheetSplit == false && !p.HasCurrentLines):N0}). 사업연도·읽은 방식마다는 아래 표");
        md.AppendLine(inv, $"- 손익을 포괄손익계산서(CIS)에서 읽은 기간: {cis:N0}");
        md.AppendLine(inv, $"- 손익 줄이 본문 순서가 아닌 기간 (영업이익 줄 뒤에 매출액·매출원가 머리 줄; OpenDART `ord`가 본문 순서가 아님): {outOfOrder.Count:N0}, 회사 {all.Count(c => c.Periods.Any(p => p.Status == Status.Ok && p.IncomeOutOfOrder == true)):N0}. 줄의 자리로 매출액 안인지 알 수 없어 지주사 조정 줄을 읽지 않습니다 (영업이익은 그대로)");
        md.AppendLine(inv, $"- 값이 정정본의 것인 기간: {fromCorrection:N0}; 정정 전 원래 제출본 XBRL(P2, `fetch --dart-orig`)로 채운 판: {origXbrl:N0} (없는 기간은 P3: 정정 접수일부터 씀, 그전에는 앞 분기까지)");
        md.AppendLine(inv, $"- 4분기 3개월 영업이익 (사업보고서 − 3분기 누적): 사업보고서 {annual.Count:N0}개 가운데 못 만듦 {noQuarter.Count:N0}");
        foreach (var g in noQuarter.GroupBy(p => p.QuarterProblem!).OrderByDescending(g => g.Count()))
        {
            md.AppendLine(inv, $"  - {g.Key}: {g.Count():N0}");
        }

        md.AppendLine(inv, $"  - 그 가운데 {HistoryBuild.LastAnnualOnlyFiscalYear} 사업연도까지 (2009~2014는 `fetch --dart-old`, 2015는 OpenDART API가 사업보고서부터만 제공해 분기보고서 없음: 예상된 것이고 `build`는 연간 영업이익을 TTM으로 씀): {annualOnly:N0}; 그 뒤: {noQuarter.Count - annualOnly:N0}");

        md.AppendLine(inv, $"- 오늘({today:yyyy-MM-dd})의 피드에 쓸 수 있는 최근 기간은 접수일 규칙 `--filing-lag-days {filingLagDays}`(접수일 ≤ 그날 − {filingLagDays}일)로 셉니다");
        md.AppendLine();

        md.AppendLine("## 필수 줄을 못 찾은 칸과 유동자산·유동부채가 없는 기간 (사업연도·읽은 방식마다)");
        md.AppendLine();
        md.AppendLine("사업연도는 `bsns_year`(없으면 기간 끝의 해). 읽은 방식: API는 2015년부터의 전체 재무제표, 정정 전 XBRL은 `fetch --dart-orig`(P2), XBRL과 원문 표는 2009~2014 사업보고서(`fetch --dart-old`). \"유동·비유동 줄 없음\"은 재무상태표에 유동자산·유동부채·비유동… 줄이 하나도 없는 기간(유동성 순서로 적는 금융업 꼴이거나 표를 잘못 읽음)이고, 나머지는 줄은 있으나 계정 표가 맞추지 못한 것입니다.");
        md.AppendLine();
        md.AppendLine("| 사업연도 | 읽은 방식 | 읽은 기간 | 필수 줄 못 찾은 칸 | 영업이익 없음 | 유동자산 없음 | 유동부채 없음 | 유동자산·유동부채가 없는 기간 | 그 가운데 유동·비유동 줄 없음 |");
        md.AppendLine("| --- | --- | --- | --- | --- | --- | --- | --- | --- |");
        foreach (var g in ok.GroupBy(p => (Year: p.BsnsYear ?? p.End.Year, Source: SourceOf(p))).OrderBy(g => g.Key.Year).ThenBy(g => g.Key.Source, StringComparer.Ordinal))
        {
            var split = g.Where(p => p.BalanceSheetSplit == false).ToList();
            md.AppendLine(inv,
                $"| {g.Key.Year} | {g.Key.Source} | {g.Count():N0} | {g.Sum(p => p.Blank!.Count(required.Contains)):N0} | {g.Count(p => p.Blank!.Contains("OperatingIncome")):N0} | {g.Count(p => p.Blank!.Contains("CurrentAssets")):N0} | {g.Count(p => p.Blank!.Contains("CurrentLiabilities")):N0} | {split.Count:N0} | {split.Count(p => !p.HasCurrentLines):N0} |");
        }

        md.AppendLine(inv,
            $"| 합계 | | {ok.Count:N0} | {blankRequired:N0} | {ok.Count(p => p.Blank!.Contains("OperatingIncome")):N0} | {ok.Count(p => p.Blank!.Contains("CurrentAssets")):N0} | {ok.Count(p => p.Blank!.Contains("CurrentLiabilities")):N0} | {notSplit:N0} | {ok.Count(p => p.BalanceSheetSplit == false && !p.HasCurrentLines):N0} |");
        md.AppendLine();

        DerivedOperatingIncome(md, ok);
        EarlyDays(md, all);

        md.AppendLine("## 계정마다");
        md.AppendLine();
        md.AppendLine("| 계정 | WiseReport | 어디서 | 빈칸 | 빈칸 비율 |");
        md.AppendLine("| --- | --- | --- | --- | --- |");
        foreach (var a in table.Accounts)
        {
            var blank = ok.Count(p => p.Blank!.Contains(a.Key));
            md.AppendLine(inv, $"| {(a.Required ? "**" + Cell(a.Label) + "**" : Cell(a.Label))} (`{a.Key}`) | {a.Wise} | {a.Where} | {blank:N0} / {ok.Count:N0} | {Pct(blank, ok.Count)} |");
        }

        md.AppendLine();
        md.AppendLine("## 회사마다");
        md.AppendLine();
        md.AppendLine("- 필수 줄 못 찾음: 읽은 기간마다 영업이익·유동자산·유동부채 가운데 못 찾은 줄의 수의 합");
        md.AppendLine("- 맞추지 못한 줄: 유동·비유동 자산·부채 아래의, 어느 계정도 가져가지 않은 줄 (기간에 걸쳐 다른 것만). 표가 놓친 줄일 수 있음");
        md.AppendLine("- 빈칸 비율: 읽은 기간 × 계정 가운데 줄이 없는 칸");
        md.AppendLine();
        md.AppendLine("| 종목코드 | 이름 | 기간 | 읽음 | 필수 줄 못 찾음 | 맞추지 못한 줄 | 빈칸 비율 | 4분기 못 만듦 | 정정본 값 | 오늘 피드의 최근 기간 |");
        md.AppendLine("| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |");
        foreach (var c in all.OrderBy(c => c.Code, StringComparer.Ordinal))
        {
            var cOk = c.Periods.Where(p => p.Status == Status.Ok).ToList();
            var missingRequired = cOk.Sum(p => p.Blank!.Count(required.Contains));
            var unmatched = cOk.SelectMany(p => p.Unmatched).Distinct().Count();
            var blank = cOk.Sum(p => p.Blank!.Count);
            var latest = PointInTime.LatestOn(cOk, p => p.ValuesFiled, p => p.End, today, filingLagDays);
            md.AppendLine(inv,
                $"| {c.Code} | {Cell(c.Name)} | {c.Periods.Count:N0} | {cOk.Count:N0} | {missingRequired:N0} | {unmatched:N0} | {Pct(blank, cOk.Count * table.Accounts.Count)} | {cOk.Count(p => p.QuarterProblem is not null):N0} | {cOk.Count(p => p.ValuesFromCorrection == true):N0} | {(latest is null ? "-" : $"{latest.End:yyyy.MM} {latest.Kind}")} |");
        }

        md.AppendLine();
        var unmatchedAll = all
            .SelectMany(c => c.Periods.Where(p => p.Status == Status.Ok).SelectMany(p => p.Unmatched).Distinct().Select(u => (c.CorpCode, u)))
            .GroupBy(x => (x.u.Part, x.u.AccountId, Name: AccountTable.Normalize(x.u.Name)))
            .Select(g => (g.Key, Companies: g.Select(x => x.CorpCode).Distinct().Count(), Example: g.First().u.Name))
            .OrderByDescending(x => x.Companies)
            .ThenBy(x => x.Key.Part, StringComparer.Ordinal)
            .ThenBy(x => x.Key.Name, StringComparer.Ordinal)
            .ToList();
        md.AppendLine("## 맞추지 못한 줄 (계정 표를 고칠 곳)");
        md.AppendLine();
        md.AppendLine(inv, $"어느 계정도 가져가지 않은 줄 {unmatchedAll.Count:N0}가지, 회사 수가 많은 앞 80개. 식에 드는 줄(현금성 자산, 이자 붙는 부채, 유형자산, 이자 없는 비유동부채 등)이면 `dart-accounts.json`의 그 계정에 `ids`나 `names`로 더하고 `version`을 올립니다. 구역: CA 유동자산, NCA 비유동자산, CL 유동부채, NCL 비유동부채.");
        md.AppendLine();
        md.AppendLine("| 구역 | account_id | 이름 | 회사 수 |");
        md.AppendLine("| --- | --- | --- | --- |");
        foreach (var u in unmatchedAll.Take(80))
        {
            md.AppendLine(inv, $"| {u.Key.Part} | {Cell(u.Key.AccountId)} | {Cell(u.Example)} | {u.Companies:N0} |");
        }

        md.AppendLine();
        var holdingKeys = table.Accounts.Where(a => a.Where is "IS:revenue" or "IS:cost" or "IS:operating").ToList();
        var holdingLines = all
            .SelectMany(c => c.Periods.Where(p => p.Status == Status.Ok)
                .SelectMany(p => holdingKeys.SelectMany(a => (p.Lines?.GetValueOrDefault(a.Key) ?? []).Select(l => (Account: a.Label, Line: l))))
                .Distinct()
                .Select(x => (c.CorpCode, c.Name, x.Account, x.Line)))
            .GroupBy(x => (x.Account, x.Line))
            .Select(g => (g.Key, Companies: g.Select(x => x.CorpCode).Distinct().Count(), Examples: g.Select(x => x.Name).Distinct().Order(StringComparer.Ordinal).Take(5).ToList()))
            .OrderByDescending(x => x.Companies)
            .ThenBy(x => x.Key.Account, StringComparer.Ordinal)
            .ThenBy(x => x.Key.Line, StringComparer.Ordinal)
            .ToList();
        md.AppendLine("## 지주사 조정이 가져간 줄");
        md.AppendLine();
        md.AppendLine(inv, $"매출액(영업수익) 아래, 매출원가(영업비용) 아래에서 지주사 조정 계정이 가져간 줄 {holdingLines.Count:N0}가지, 회사 수가 많은 앞 80개. 지금 스크리너(WiseReport)는 매출액 안의 지분법이익·금융수익과 매출원가 안의 지분법손실만 뺍니다. 지주사가 아닌 회사의 줄이 많으면 표가 넓은 것입니다.");
        md.AppendLine();
        md.AppendLine("| 계정 | 가져간 줄 | 회사 수 | 회사 (앞 5) |");
        md.AppendLine("| --- | --- | --- | --- |");
        foreach (var h in holdingLines.Take(80))
        {
            md.AppendLine(inv, $"| {Cell(h.Key.Account)} | {Cell(h.Key.Line)} | {h.Companies:N0} | {Cell(string.Join(", ", h.Examples))} |");
        }

        md.AppendLine();
        return new ReportText(md.ToString(), console);
    }

    /// <summary>The 2009–2014 annual reports whose operating income was worked out by the definition, why not, and how they compare with the document table (stonk#120).</summary>
    private static void DerivedOperatingIncome(StringBuilder md, List<FilingPeriod> ok)
    {
        var inv = CultureInfo.InvariantCulture;
        var old = ok.Where(IsOldAnnual).ToList();
        md.AppendLine("## 영업이익을 정의로 계산한 기간 (2009~2014 사업보고서)");
        md.AppendLine();
        md.AppendLine("2012년 개정 전 K-IFRS는 영업이익 줄을 요구하지 않아, 2011 사업연도 XBRL 대부분에 그 줄이 없습니다 (stonk#120). 영업이익 줄이 없는 2009~2014 사업보고서는 개정 K-IFRS의 정의로 계산해 채웁니다: **매출액 − 매출원가 − 판매비와관리비**, 매출액이나 매출원가가 없으면 **매출총이익 − 판매비와관리비** (기타영업수익·비용은 넣지 않음: 2012 사업연도부터의 영업이익과 같은 정의). 판매비와관리비가 없거나, 영업수익 − 영업비용 꼴(금융업·지주사)이면 비워 둡니다. 2015년부터의 API 기간은 계산하지 않습니다 (줄이 없으면 계정 표가 못 맞춘 이름). 위 표의 \"영업이익 없음\"은 계산하고도 남은 수입니다.");
        md.AppendLine();
        md.AppendLine("| 사업연도 | 읽은 방식 | 읽은 기간 | 영업이익 줄에서 읽음 | 계산: 매출액 − 매출원가 − 판관비 | 계산: 매출총이익 − 판관비 | 계산 못 함 |");
        md.AppendLine("| --- | --- | --- | --- | --- | --- | --- |");
        foreach (var g in old.GroupBy(p => (Year: p.BsnsYear ?? p.End.Year, Source: SourceOf(p))).OrderBy(g => g.Key.Year).ThenBy(g => g.Key.Source, StringComparer.Ordinal))
        {
            md.AppendLine(inv,
                $"| {g.Key.Year} | {g.Key.Source} | {g.Count():N0} | {g.Count(p => p.OperatingIncomeBy is null && !p.Blank!.Contains("OperatingIncome")):N0} | {g.Count(p => p.OperatingIncomeBy == AccountTable.FromRevenue):N0} | {g.Count(p => p.OperatingIncomeBy == AccountTable.FromGrossProfit):N0} | {g.Count(p => p.Blank!.Contains("OperatingIncome")):N0} |");
        }

        md.AppendLine(inv,
            $"| 합계 | | {old.Count:N0} | {old.Count(p => p.OperatingIncomeBy is null && !p.Blank!.Contains("OperatingIncome")):N0} | {old.Count(p => p.OperatingIncomeBy == AccountTable.FromRevenue):N0} | {old.Count(p => p.OperatingIncomeBy == AccountTable.FromGrossProfit):N0} | {old.Count(p => p.Blank!.Contains("OperatingIncome")):N0} |");
        md.AppendLine();

        var notDerived = old.Where(p => p.Blank!.Contains("OperatingIncome")).GroupBy(p => p.OperatingIncomeNotDerived ?? "(까닭 없음)").OrderByDescending(g => g.Count()).ToList();
        if (notDerived.Count > 0)
        {
            md.AppendLine("계산 못 한 까닭 (사업연도별):");
            md.AppendLine();
            foreach (var g in notDerived)
            {
                md.AppendLine(inv, $"- {g.Key}: {g.Count():N0} ({string.Join(", ", g.GroupBy(p => p.BsnsYear ?? p.End.Year).OrderBy(y => y.Key).Select(y => string.Create(inv, $"{y.Key} {y.Count():N0}")))})");
            }

            md.AppendLine();
        }

        var checkedXbrl = old.Where(p => p.DocumentCheck is not null).ToList();
        md.AppendLine("XBRL에서 계산한 기간을 같은 판의 원문 표와 견줌: 원문 표에 회사가 적은 영업이익 줄이 있어도 **계산값을 씁니다**. 개정 전 영업이익 줄은 회사마다 정한 것이라 기타영업수익·비용이 든 것이 많고, 2012 사업연도부터의 영업이익(과 서버의 WiseReport)은 개정 정의이며, 그 기간의 다른 값은 모두 XBRL의 것이기 때문입니다. \"같음\"은 0.5 % 또는 200만 원 안.");
        md.AppendLine();
        md.AppendLine("| 원문 표 | 기간 |");
        md.AppendLine("| --- | --- |");
        foreach (var kind in new[] { DocumentCheck.Same, DocumentCheck.Different, DocumentCheck.NoLine, DocumentCheck.OtherFsDiv, DocumentCheck.Unreadable, DocumentCheck.NoFile })
        {
            md.AppendLine(inv, $"| {kind} | {checkedXbrl.Count(p => p.DocumentCheck == kind):N0} |");
        }

        md.AppendLine(inv, $"| 합계 (XBRL에서 계산한 기간) | {checkedXbrl.Count:N0} |");
        md.AppendLine();
    }

    /// <summary>The first day of the feeds before 2020: KRX's daily trading files start on 2010-01-04 (<c>fetch --krx</c>).</summary>
    public static readonly DateOnly OldFeedFrom = new(2010, 1, 4);

    /// <summary>
    /// The days at the start of the feeds that would need fiscal 2008 (not fetched): for every company with a fiscal
    /// 2009 annual period, the weekdays from <see cref="OldFeedFrom"/> before its first fiscal 2009 report may be in a
    /// feed. They stay without statements. Companies whose fiscal 2009 was not read are counted apart (they wait for
    /// fiscal 2010).
    /// </summary>
    private void EarlyDays(StringBuilder md, List<CompanyFilings> all)
    {
        var inv = CultureInfo.InvariantCulture;
        var waits = new List<(int Days, DateOnly Last)>();
        var notRead = 0;
        foreach (var c in all)
        {
            var fy2009 = c.Periods.Where(p => IsOldAnnual(p) && p.End.Year == DartOldReports.FirstYear).ToList();
            if (fy2009.Count == 0)
            {
                continue;
            }

            if (!fy2009.Any(p => p.Status == Status.Ok))
            {
                notRead++;
            }

            var publicFrom = PointInTime.FirstFeedDay(fy2009.SelectMany(p => p.Reports).Min(r => r.Filed), filingLagDays);
            var days = Weekdays(OldFeedFrom, publicFrom);
            waits.Add((days, days == 0 ? OldFeedFrom : publicFrom.AddDays(-1)));
        }

        md.AppendLine("## 2010년 초: 앞 사업연도(2008)가 없어 재무 없음인 날");
        md.AppendLine();
        md.AppendLine(inv, $"{DartOldReports.FirstYear} 사업연도 사업보고서가 있는 회사마다, 피드 첫날 {OldFeedFrom:yyyy-MM-dd}(KRX 일봉)부터 그 사업보고서의 첫 판이 피드에 들기 전(접수일 + `--filing-lag-days {filingLagDays}`)까지의 평일입니다. 그날의 피드에는 2008 사업연도가 있어야 하지만 받지 않으므로 (`fetch --dart-old`는 {DartOldReports.FirstYear}부터) 재무 없음으로 남습니다. 평일로 세므로 휴장일도 들어 있습니다.");
        md.AppendLine();
        md.AppendLine("| | 수 |");
        md.AppendLine("| --- | --- |");
        md.AppendLine(inv, $"| {DartOldReports.FirstYear} 사업연도 사업보고서가 있는 회사 | {waits.Count:N0} |");
        md.AppendLine(inv, $"| — 그 가운데 읽은 판이 없음 (그 회사는 {DartOldReports.FirstYear + 1} 사업연도까지 재무 없음) | {notRead:N0} |");
        md.AppendLine(inv, $"| 2008 사업연도가 필요한 평일 (회사 × 날) | {waits.Sum(w => w.Days):N0} |");
        if (waits.Count > 0)
        {
            var sorted = waits.Select(w => w.Days).Order().ToList();
            md.AppendLine(inv, $"| 회사마다 평일: 가장 적음 / 가운데 / 가장 많음 | {sorted[0]:N0} / {sorted[sorted.Count / 2]:N0} / {sorted[^1]:N0} |");
            md.AppendLine(inv, $"| 그런 날의 마지막 날 (회사 가운데 가장 늦은) | {(sorted[^1] == 0 ? "-" : waits.Max(w => w.Last).ToString("yyyy-MM-dd", inv))} |");
        }

        md.AppendLine();
    }

    /// <summary>The weekdays from <paramref name="from"/> up to, not including, <paramref name="to"/>.</summary>
    public static int Weekdays(DateOnly from, DateOnly to)
    {
        var count = 0;
        for (var d = from; d < to; d = d.AddDays(1))
        {
            if (d.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday))
            {
                count++;
            }
        }

        return count;
    }

    private static string Cell(string text) => text.Replace("|", "/", StringComparison.Ordinal).ReplaceLineEndings(" ");
}
