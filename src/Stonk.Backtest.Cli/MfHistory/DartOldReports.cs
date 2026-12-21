using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Stonk.Backtest.Cli.MfHistory;

/// <summary>
/// <c>mf-history fetch --dart-old</c> (docs/magic-formula-history.md, "2015년 앞의 사업보고서"): the annual reports of
/// fiscal years <see cref="FirstYear"/>–<see cref="LastYear"/>, which the full-statement API does not have (013,
/// stonk#121), for every company tied in <c>state/symbol-map.json</c>.
/// <list type="bullet">
/// <item>The reports: <c>list.json</c> (<c>pblntf_ty=A</c>, <c>pblntf_detail_ty=A001</c>, <c>last_reprt_at=N</c>) from
/// <see cref="ListFrom"/> to <see cref="ListTo"/>, kept in <c>raw/dart/list-old/</c>. A period is a 사업보고서 whose
/// name ends in that fiscal year; the original and its later versions (<c>[기재정정]</c>, <c>[첨부추가]</c>, …) are
/// each a version of it.</item>
/// <item>Each version: its XBRL (<c>fnlttXbrl.xml</c>) and its original document (<c>document.xml</c>), kept in
/// <c>raw/dart/old/&lt;corp_code&gt;/</c>; <c>013</c>/<c>014</c> (no file) in <c>state/old-missing.json</c>, not asked
/// again. The document is fetched even when the XBRL is there: the common shares issued are only in it.</item>
/// <item>Each version's statements (XBRL first, the document's tables when the XBRL is missing or incomplete) go to
/// <c>derived/dart-old/&lt;corp_code&gt;/&lt;rcept_no&gt;.json.gz</c>, shaped as a 2015-on answer, for
/// <c>mf-history filings</c>. Every run reads them again from <c>raw/</c>, so a better reader needs no call.</item>
/// </list>
/// What to ask is worked out again every run, so a run stopped by today's share or a refusal is picked up by the next.
/// </summary>
public sealed class DartOldReports(MfHistoryStore store, DartClient client, DailyBudget budget, TextWriter output)
{
    public const string ReportPath = "reports/dart-old.md";
    public const string MissingPath = "state/old-missing.json";

    /// <summary>Every version not read, with its corp code and receipt number: for the private issue only, never the public one.</summary>
    public const string UnreadablePath = "reports/dart-old-unreadable.tsv";

    /// <summary>
    /// Every version read whose own document gave no common shares, with why, the version the shares came from
    /// instead and what the tables after "주식의 총수" showed: for the private issue only, never the public one.
    /// </summary>
    public const string NoSharesPath = "reports/dart-old-no-shares.tsv";

    /// <summary>Why no common shares when there is no document to read them from.</summary>
    public const string SharesNoDocument = "원문 파일 없음";

    /// <summary>
    /// The first fiscal year read: 2009, whose annual reports (filed in early 2010) are already in the report list and
    /// stand in the feeds from about 2010-04 until fiscal 2010's reports come (stonk#123). The few earlier ones in the
    /// list (fiscal 2007–2008) are not fetched: they are counted in the report only.
    /// </summary>
    public const int FirstYear = 2009;

    public const int LastYear = 2014;

    /// <summary>The report list's window: from 2010-01-01 (not moved with <see cref="FirstYear"/>, so the kept lists stay whole) to 2015-12-31.</summary>
    public static readonly DateOnly ListFrom = new(2010, 1, 1);

    public static readonly DateOnly ListTo = new(LastYear + 1, 12, 31);
    public const int ListPageSize = 100;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly List<string> _failures = [];
    private SortedDictionary<string, string> _missing = new(StringComparer.Ordinal);
    private DartAnswer? _stop;

    public static string ListFile(string corpCode, int page) =>
        Path.Combine(MfHistoryStore.Raw, "dart", "list-old", (page == 1 ? corpCode : $"{corpCode}-p{page}") + ".json.gz");

    public static string XbrlFile(string corpCode, string rceptNo) => Path.Combine(MfHistoryStore.Raw, "dart", "old", corpCode, rceptNo + "-xbrl.zip");

    public static string DocumentFile(string corpCode, string rceptNo) => Path.Combine(MfHistoryStore.Raw, "dart", "old", corpCode, rceptNo + "-document.zip");

    public static string AnswerFile(string corpCode, string rceptNo) => Path.Combine(MfHistoryStore.Derived, "dart-old", corpCode, rceptNo + ".json.gz");

    /// <summary>One annual period of one company: its fiscal year-end and its versions, oldest first.</summary>
    public sealed record Period(string CorpCode, DateOnly End, IReadOnlyList<DartCompanies.Filing> Versions);

    /// <summary>What one version came to this run.</summary>
    public enum Outcome
    {
        /// <summary>Statements read from the XBRL.</summary>
        Xbrl,

        /// <summary>Statements read from the document's tables.</summary>
        Document,

        /// <summary>Both files there (or missing), and neither gave complete statements.</summary>
        Unreadable,

        /// <summary>DART has neither file (013/014).</summary>
        NoFile,

        /// <summary>Not asked yet, or a call failed: the next run asks.</summary>
        Pending
    }

    /// <summary>
    /// What one version came to. <see cref="Shares"/> is its own document's count, or, when that has none, the
    /// count of the latest earlier version of the same period that has one (<see cref="SharesFrom"/>, its receipt
    /// number); <see cref="SharesProblem"/> stays why its own document had none.
    /// </summary>
    private sealed record VersionResult(
        Period Period,
        DartCompanies.Filing Version,
        Outcome Outcome,
        string? FsDiv,
        long? Shares,
        string? Problem,
        bool XbrlMissing,
        string? SharesProblem = null,
        string? SharesHint = null,
        DartOldParser.Statements? Chosen = null,
        string? Source = null,
        string? SharesFrom = null);

    public async Task<int> RunAsync(DateOnly today, CancellationToken ct)
    {
        var inv = CultureInfo.InvariantCulture;
        var companies = DartFinancialStatements.ReadCompanies(store);
        _missing = ReadMissing();
        output.WriteLine(string.Create(inv,
            $"DART 2015년 앞 사업보고서 받기: 회사 {companies.Count:N0}개, 회계연도 {FirstYear}~{LastYear}. 오늘 몫 {budget.Remaining(MfApi.Dart):N0}건 남음."));

        var results = new List<VersionResult>();
        var noList = 0;
        var before = new SortedDictionary<int, int>();
        foreach (var company in companies)
        {
            var filings = await ListAsync(company.CorpCode, ct).ConfigureAwait(false);
            if (filings is null)
            {
                noList++;
                continue;
            }

            foreach (var f in filings.Where(f => f.Kind == "사업보고서" && f.Period is { Year: < FirstYear }))
            {
                before[f.Period!.Value.Year] = before.GetValueOrDefault(f.Period!.Value.Year) + 1;
            }

            foreach (var period in PeriodsOf(company.CorpCode, filings))
            {
                var versions = new List<VersionResult>();
                foreach (var version in period.Versions)
                {
                    versions.Add(await VersionAsync(period, version, ct).ConfigureAwait(false));
                }

                foreach (var r in BorrowShares(versions))
                {
                    if (r.Chosen is { } statements)
                    {
                        store.WriteGzipAtomic(AnswerFile(period.CorpCode, r.Version.RceptNo),
                            DartOldParser.ToAnswer(period.CorpCode, r.Version.RceptNo, period.End.Year, r.Source!, statements, r.Shares, r.SharesFrom));
                    }

                    results.Add(r with { Chosen = null });
                }
            }
        }

        SaveMissing();
        var report = Report(companies.Count, noList, results, before);
        store.WriteAtomic(ReportPath, Encoding.UTF8.GetBytes(report.Markdown));
        store.WriteAtomic(UnreadablePath, Encoding.UTF8.GetBytes(UnreadableList(results)));
        store.WriteAtomic(NoSharesPath, Encoding.UTF8.GetBytes(NoSharesList(results)));
        foreach (var line in report.Console)
        {
            output.WriteLine(line);
        }

        output.WriteLine($"보고서: {store.PathOf(ReportPath)}");
        switch (_stop?.Outcome)
        {
            case DartOutcome.NoShareLeft:
                output.WriteLine(string.Create(inv,
                    $"DART: 오늘 몫 {budget.Limit(MfApi.Dart):N0}건을 다 썼습니다. 남은 것은 내일 같은 명령으로 이어 받습니다."));
                return BacktestCommandLine.ExitOk;
            case DartOutcome.LimitReached:
                budget.MarkStoppedByProvider(MfApi.Dart);
                output.WriteLine($"DART가 오늘의 호출 한도로 거절했습니다 ({_stop.Message}). 오늘은 더 부르지 않습니다. 내일 같은 명령으로 이어 받습니다.");
                return BacktestCommandLine.ExitOk;
            case DartOutcome.KeyRefused:
                output.WriteLine($"DART가 키를 받지 않았습니다 ({_stop.Message}). 키 파일의 키(40자)와 OpenDART의 키 상태를 확인하십시오.");
                return BacktestCommandLine.ExitFailed;
            case DartOutcome.GaveUp:
                output.WriteLine($"DART 호출이 {DartClient.GiveUpAfter}번 잇달아 실패해 오늘은 그만둡니다 (마지막: {_stop.Message}).");
                return BacktestCommandLine.ExitFailed;
            case DartOutcome.Unexpected:
                output.WriteLine($"DART가 이 도구가 모르는 답을 했습니다 ({_stop.Message}). 멈춥니다. 받은 것은 그대로 두었습니다.");
                return BacktestCommandLine.ExitFailed;
        }

        if (_failures.Count > 0)
        {
            output.WriteLine(string.Create(inv, $"DART: 받지 못한 것 {_failures.Count:N0}건은 다음 실행에서 다시 합니다."));
            return BacktestCommandLine.ExitFailed;
        }

        output.WriteLine("DART: 2015년 앞 사업보고서를 다 받았습니다 (받을 수 있는 것은). 다음은 'stonk-research mf-history filings'.");
        return BacktestCommandLine.ExitOk;
    }

    // ---- the periods ----

    /// <summary>
    /// The annual periods of fiscal years <see cref="FirstYear"/>–<see cref="LastYear"/> in a report list: one per
    /// period end, its versions (original, corrections, attachments added) oldest first.
    /// </summary>
    public static List<Period> PeriodsOf(string corpCode, IEnumerable<DartCompanies.Filing> filings) =>
        filings
            .Where(f => f.Kind == "사업보고서" && f.Period is { Year: >= FirstYear and <= LastYear })
            .GroupBy(f => f.Period!.Value)
            .Select(g => new Period(
                corpCode,
                new DateOnly(g.Key.Year, g.Key.Month, DateTime.DaysInMonth(g.Key.Year, g.Key.Month)),
                g.OrderBy(f => f.Filed).ThenBy(f => f.RceptNo, StringComparer.Ordinal).ToList()))
            .OrderBy(p => p.End)
            .ToList();

    /// <summary>The kept report list of a company (every page); null when it is not all there.</summary>
    public static List<DartCompanies.Filing>? ReadList(MfHistoryStore store, string corpCode)
    {
        var filings = new List<DartCompanies.Filing>();
        for (var page = 1; ; page++)
        {
            var file = ListFile(corpCode, page);
            if (!store.Exists(file))
            {
                return null;
            }

            var (rows, pages) = ParseList(store.ReadGzip(file));
            filings.AddRange(rows);
            if (page >= pages)
            {
                return filings;
            }
        }
    }

    private static (List<DartCompanies.Filing> Rows, int Pages) ParseList(byte[] body)
    {
        using var json = JsonDocument.Parse(body);
        var root = json.RootElement;
        var rows = new List<DartCompanies.Filing>();
        if (root.TryGetProperty("list", out var list) && list.ValueKind == JsonValueKind.Array)
        {
            foreach (var row in list.EnumerateArray())
            {
                string Field(string n) => row.TryGetProperty(n, out var v) ? v.ToString().Trim() : string.Empty;
                if (DateOnly.TryParseExact(Field("rcept_dt"), "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var filed))
                {
                    rows.Add(new DartCompanies.Filing(Field("rcept_no"), Field("report_nm"), filed));
                }
            }
        }

        var pages = root.TryGetProperty("total_page", out var t) && int.TryParse(t.ToString(), out var n) ? n : 1;
        return (rows, pages);
    }

    private async Task<List<DartCompanies.Filing>?> ListAsync(string corpCode, CancellationToken ct)
    {
        var filings = new List<DartCompanies.Filing>();
        for (var page = 1; ; page++)
        {
            var file = ListFile(corpCode, page);
            byte[] body;
            if (store.Exists(file))
            {
                body = store.ReadGzip(file);
            }
            else
            {
                if (_stop is not null)
                {
                    return null;
                }

                var answer = await client.GetAsync(
                    "list.json",
                    [
                        new("corp_code", corpCode),
                        new("bgn_de", DartClient.Day(ListFrom)),
                        new("end_de", DartClient.Day(ListTo)),
                        new("last_reprt_at", "N"),
                        new("pblntf_ty", "A"),
                        new("pblntf_detail_ty", "A001"),
                        new("page_no", page.ToString(CultureInfo.InvariantCulture)),
                        new("page_count", ListPageSize.ToString(CultureInfo.InvariantCulture))
                    ],
                    ct).ConfigureAwait(false);
                switch (answer.Outcome)
                {
                    case DartOutcome.Ok or DartOutcome.NoData:
                        body = answer.Body!;
                        store.WriteGzipAtomic(file, body);
                        break;
                    case DartOutcome.Failed:
                        _failures.Add($"공시검색 {corpCode} {page}쪽 ({answer.Message})");
                        output.WriteLine($"  공시검색 {corpCode} {page}쪽: 받지 못함 ({answer.Message}). 다음 실행에서 다시 합니다.");
                        return null;
                    default:
                        _stop = answer;
                        return null;
                }
            }

            var (rows, pages) = ParseList(body);
            filings.AddRange(rows);
            if (page >= pages)
            {
                return filings;
            }
        }
    }

    // ---- one version ----

    private async Task<VersionResult> VersionAsync(Period period, DartCompanies.Filing version, CancellationToken ct)
    {
        var corp = period.CorpCode;
        var xbrl = await FileAsync(XbrlFile(corp, version.RceptNo), "xbrl/" + version.RceptNo, "fnlttXbrl.xml",
            [new("rcept_no", version.RceptNo), new("reprt_code", "11011")], ct).ConfigureAwait(false);
        var document = await FileAsync(DocumentFile(corp, version.RceptNo), "document/" + version.RceptNo, "document.xml",
            [new("rcept_no", version.RceptNo)], ct).ConfigureAwait(false);

        var read = Read(period, version, xbrl.Body, document.Body);
        var answerFile = AnswerFile(corp, version.RceptNo);
        if (read.Chosen is { } statements)
        {
            return new VersionResult(period, version, read.Source == DartOldParser.SourceXbrl ? Outcome.Xbrl : Outcome.Document,
                statements.FsDiv, read.Shares, null, xbrl.Missing, read.SharesProblem, read.SharesHint, statements, read.Source);
        }

        if (store.Exists(answerFile))
        {
            File.Delete(store.PathOf(answerFile)); // a reader that no longer reads it leaves no stale answer
        }

        var outcome = xbrl.Pending || document.Pending ? Outcome.Pending
            : xbrl.Missing && document.Missing ? Outcome.NoFile
            : Outcome.Unreadable;
        return new VersionResult(period, version, outcome, null, read.Shares, read.Problem, xbrl.Missing, read.SharesProblem, read.SharesHint);
    }

    /// <summary>
    /// A version whose own document gives no common shares (a correction that carries only the corrected parts has
    /// no "주식의 총수") takes the count of the latest version of the same period filed before it whose own document
    /// gives one, never of a later one (it was not known yet). Its values stay its own.
    /// </summary>
    private static List<VersionResult> BorrowShares(List<VersionResult> versions)
    {
        var result = new List<VersionResult>(versions.Count);
        VersionResult? donor = null;
        foreach (var r in versions)
        {
            if (r.Shares is not null)
            {
                donor = r;
                result.Add(r);
            }
            else
            {
                result.Add(donor is null || r.Chosen is null ? r : r with { Shares = donor.Shares, SharesFrom = donor.Version.RceptNo });
            }
        }

        return result;
    }

    /// <summary>What one version's files say: XBRL when it gives complete statements, else the document's tables; the shares from the document.</summary>
    public static (DartOldParser.Statements? Chosen, string? Source, long? Shares, string? Problem, string? SharesProblem, string? SharesHint) Read(Period period, DartCompanies.Filing version, byte[]? xbrl, byte[]? document)
    {
        var fromDocument = document is null ? null : DartOldParser.ReadDocument(document);
        var fromXbrl = xbrl is null ? null : DartOldParser.ReadXbrl(xbrl, period.End);
        var shares = fromDocument?.CommonShares;
        var sharesProblem = fromDocument is null ? SharesNoDocument : fromDocument.CommonShares is null ? fromDocument.SharesProblem ?? fromDocument.Problem : null;
        var sharesHint = fromDocument?.SharesHint;
        if (fromXbrl?.Chosen is { } x)
        {
            return (x, DartOldParser.SourceXbrl, shares, null, sharesProblem, sharesHint);
        }

        if (fromDocument?.Chosen is { } d)
        {
            return (d, DartOldParser.SourceDocument, shares, null, sharesProblem, sharesHint);
        }

        var problems = new List<string>();
        if (fromXbrl?.Problem is { } px)
        {
            problems.Add("XBRL: " + px);
        }

        if (fromDocument?.Problem is { } pd)
        {
            problems.Add("원문: " + pd);
        }

        return (null, null, shares, problems.Count == 0 ? null : string.Join("; ", problems), sharesProblem, sharesHint);
    }

    private sealed record FileResult(byte[]? Body, bool Missing, bool Pending);

    /// <summary>One file of a version: from disk, known missing, or asked.</summary>
    private async Task<FileResult> FileAsync(string file, string missingKey, string operation, IReadOnlyList<KeyValuePair<string, string>> query, CancellationToken ct)
    {
        if (store.Exists(file))
        {
            return new FileResult(File.ReadAllBytes(store.PathOf(file)), false, false);
        }

        if (_missing.ContainsKey(missingKey))
        {
            return new FileResult(null, true, false);
        }

        if (_stop is not null)
        {
            return new FileResult(null, false, true);
        }

        var answer = await client.GetAsync(operation, query, ct).ConfigureAwait(false);
        switch (answer.Outcome)
        {
            case DartOutcome.Ok when answer.Body is { Length: >= 2 } zip && zip[0] == (byte)'P' && zip[1] == (byte)'K':
                store.WriteAtomic(file, zip);
                return new FileResult(zip, false, false);
            case DartOutcome.Ok:
                _failures.Add($"{operation} {missingKey}: ZIP이 아닌 정상 응답");
                return new FileResult(null, false, true);
            case DartOutcome.NoFile or DartOutcome.NoData:
                _missing[missingKey] = answer.Outcome == DartOutcome.NoFile ? "014" : "013";
                return new FileResult(null, true, false);
            case DartOutcome.Failed:
                _failures.Add($"{operation} {missingKey} ({answer.Message})");
                output.WriteLine($"  {operation} {missingKey}: 받지 못함 ({answer.Message}). 다음 실행에서 다시 합니다.");
                return new FileResult(null, false, true);
            default:
                _stop = answer;
                SaveMissing();
                return new FileResult(null, false, true);
        }
    }

    private SortedDictionary<string, string> ReadMissing()
    {
        if (!store.Exists(MissingPath))
        {
            return new SortedDictionary<string, string>(StringComparer.Ordinal);
        }

        using var json = JsonDocument.Parse(File.ReadAllBytes(store.PathOf(MissingPath)));
        var result = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var entry in json.RootElement.GetProperty("entries").EnumerateObject())
        {
            result[entry.Name] = entry.Value.GetString() ?? string.Empty;
        }

        return result;
    }

    private void SaveMissing() =>
        store.WriteAtomic(MissingPath, JsonSerializer.SerializeToUtf8Bytes(new { version = 1, entries = _missing }, JsonOptions));

    // ---- the report ----

    private sealed record ReportText(string Markdown, IReadOnlyList<string> Console);

    private ReportText Report(int companies, int noList, List<VersionResult> results, SortedDictionary<int, int> before)
    {
        var inv = CultureInfo.InvariantCulture;
        var periods = results.GroupBy(r => (r.Period.CorpCode, r.Period.End)).ToList();
        bool Read(VersionResult r) => r.Outcome is Outcome.Xbrl or Outcome.Document;
        var withValues = periods.Count(g => g.Any(Read));
        var pending = results.Count(r => r.Outcome == Outcome.Pending);
        var tagFirst = periods.Count(g => g.First().Version.Correction);
        var corrected = periods.Count(g => g.Count() > 1);
        var noShares = results.Count(r => Read(r) && r.Shares is null);
        var borrowed = results.Count(r => Read(r) && r.SharesFrom is not null);
        var (files, bytes) = Size();

        var console = new List<string>
        {
            string.Create(inv, $"  이번 실행에서 부른 수: {client.Calls:N0}건. 오늘({budget.Day:yyyy-MM-dd}) {budget.Used(MfApi.Dart):N0} / {budget.Limit(MfApi.Dart):N0}건 씀."),
            string.Create(inv, $"  (회사, 사업연도) {periods.Count:N0}개 가운데 재무를 읽음 {withValues:N0}, 판(원래·정정) {results.Count:N0}개: XBRL {results.Count(r => r.Outcome == Outcome.Xbrl):N0}, 원문 표 {results.Count(r => r.Outcome == Outcome.Document):N0}, 못 읽음 {results.Count(r => r.Outcome == Outcome.Unreadable):N0}, 파일 없음 {results.Count(r => r.Outcome == Outcome.NoFile):N0}, 아직 {pending:N0}"),
            string.Create(inv, $"  공시검색이 없는 회사 {noList:N0}개, 주식 수를 못 찾은 판 {noShares:N0}개 (같은 사업연도의 앞 판에서 가져온 판 {borrowed:N0}개 뺌)"),
            string.Create(inv, $"  목록에 있지만 받지 않는 {FirstYear} 앞 사업연도 사업보고서 {before.Values.Sum():N0}건"),
            pending == 0 && noList == 0 ? "  남은 것: 없음" : string.Create(inv, $"  남은 판 {pending:N0}개 (판마다 2건까지), 공시검색이 남은 회사 {noList:N0}개")
        };

        var md = new StringBuilder();
        md.AppendLine("# DART 2015년 앞 사업보고서 받기 보고서");
        md.AppendLine();
        md.AppendLine("> 출처: 금융감독원 전자공시시스템 OpenDART (공시검색, 재무제표 원본파일(XBRL), 공시서류원본파일). 이 파일과 원본은 연구용 PC에만 둡니다 (docs/magic-formula-history.md, 1).");
        md.AppendLine();
        md.AppendLine(inv, $"- 회사: {companies:N0}개 (`state/symbol-map.json`에서 이은 회사), 회계연도 {FirstYear}~{LastYear}의 사업보고서");
        md.AppendLine(inv, $"- 이번 실행에서 부른 수: {client.Calls:N0}건; 오늘({budget.Day:yyyy-MM-dd}, 한국 날짜) {budget.Used(MfApi.Dart):N0} / {budget.Limit(MfApi.Dart):N0}건 씀");
        md.AppendLine(inv, $"- 원본 `raw/dart/old/`: 파일 {files:N0}개, {bytes / 1024.0 / 1024.0:N1}MB");
        md.AppendLine(inv, $"- 목록({ListFrom:yyyy-MM-dd}~{ListTo:yyyy-MM-dd})에 있지만 받지 않는 {FirstYear} 앞 사업연도 사업보고서(원래·정정): {before.Values.Sum():N0}건{(before.Count == 0 ? string.Empty : " (" + string.Join(", ", before.Reverse().Select(kv => string.Create(inv, $"{kv.Key}: {kv.Value:N0}"))) + ")")}. 그 사업연도가 필요한 날(2010년 초)의 피드는 재무 없음입니다 (`reports/filings.md`에 날 수)");
        if (_stop is not null)
        {
            md.AppendLine(inv, $"- 멈춘 까닭: {_stop.Outcome} {_stop.Message}. 아래 수는 받은 데까지만 센 것입니다.");
        }

        if (_failures.Count > 0)
        {
            md.AppendLine(inv, $"- 받지 못한 것 (다음 실행에서 다시): {_failures.Count:N0}건. {string.Join("; ", _failures.Take(10))}");
        }

        md.AppendLine();
        md.AppendLine("## 수");
        md.AppendLine();
        md.AppendLine("판은 한 사업연도의 원래 보고서와 그 뒤의 정정·첨부추가 보고서 하나하나입니다. 판마다 그 접수일부터 쓰고, 뒤의 판은 그 접수일부터 앞의 판을 대신합니다 (`filings`).");
        md.AppendLine();
        md.AppendLine("| | 수 |");
        md.AppendLine("| --- | --- |");
        md.AppendLine(inv, $"| 공시검색이 다 없는 회사 (다음 실행에서 받음) | {noList:N0} |");
        md.AppendLine(inv, $"| (회사, 사업연도) | {periods.Count:N0} |");
        md.AppendLine(inv, $"| — 재무를 읽은 판이 하나라도 있음 | {withValues:N0} |");
        md.AppendLine(inv, $"| — 판이 둘 이상 (정정·첨부추가) | {corrected:N0} |");
        md.AppendLine(inv, $"| — 목록의 첫 판이 정정·첨부추가본 (원래 보고서가 목록에 없음: 그 접수일부터만 씀) | {tagFirst:N0} |");
        md.AppendLine(inv, $"| 판 | {results.Count:N0} |");
        md.AppendLine(inv, $"| — XBRL로 읽음 | {results.Count(r => r.Outcome == Outcome.Xbrl):N0} |");
        md.AppendLine(inv, $"| — XBRL이 없거나 모자라 원문 표로 읽음 | {results.Count(r => r.Outcome == Outcome.Document):N0} |");
        md.AppendLine(inv, $"| — 둘 다 있지만 못 읽음 | {results.Count(r => r.Outcome == Outcome.Unreadable):N0} |");
        md.AppendLine(inv, $"| — 둘 다 파일 없음 (`013`/`014`) | {results.Count(r => r.Outcome == Outcome.NoFile):N0} |");
        md.AppendLine(inv, $"| — 아직 받지 않음 | {pending:N0} |");
        md.AppendLine(inv, $"| XBRL 파일 없음 (`014`) | {results.Count(r => r.XbrlMissing):N0} |");
        md.AppendLine(inv, $"| 연결로 읽음 / 별도로 읽음 | {results.Count(r => r.FsDiv == "CFS"):N0} / {results.Count(r => r.FsDiv == "OFS"):N0} |");
        md.AppendLine(inv, $"| 재무를 읽었지만 보통주 발행주식 수가 없음 (제 원문에도, 같은 사업연도의 앞 판에도 없음) | {noShares:N0} |");
        md.AppendLine(inv, $"| 제 원문에 보통주 수가 없어 같은 사업연도의 앞 판에서 가져옴 (값은 그 판의 것, 주식 수만) | {borrowed:N0} |");
        md.AppendLine();

        md.AppendLine("## 사업연도마다");
        md.AppendLine();
        md.AppendLine("| 사업연도 | (회사, 사업연도) | 읽음 | XBRL | 원문 표 | 못 읽음 | 파일 없음 | 아직 |");
        md.AppendLine("| --- | --- | --- | --- | --- | --- | --- | --- |");
        foreach (var year in periods.GroupBy(g => g.Key.End.Year).OrderBy(g => g.Key))
        {
            var all = year.SelectMany(g => g).ToList();
            md.AppendLine(inv,
                $"| {year.Key} | {year.Count():N0} | {year.Count(g => g.Any(Read)):N0} | {all.Count(r => r.Outcome == Outcome.Xbrl):N0} | {all.Count(r => r.Outcome == Outcome.Document):N0} | {all.Count(r => r.Outcome == Outcome.Unreadable):N0} | {all.Count(r => r.Outcome == Outcome.NoFile):N0} | {all.Count(r => r.Outcome == Outcome.Pending):N0} |");
        }

        md.AppendLine();
        var unreadable = results.Where(r => r.Outcome == Outcome.Unreadable).ToList();
        var years = Enumerable.Range(FirstYear, LastYear - FirstYear + 1).ToList();
        if (unreadable.Count > 0)
        {
            md.AppendLine("## 못 읽은 판의 까닭별 수 (전체)");
            md.AppendLine();
            md.AppendLine(inv, $"못 읽은 판 {unreadable.Count:N0}개 모두. 고유번호·접수번호가 든 전체 목록은 `{UnreadablePath}`에 있습니다 (비공개 자료에만 붙임).");
            md.AppendLine();
            ReasonTable(md, "까닭", unreadable.GroupBy(r => r.Problem ?? "-"), years);
        }

        var noSharesList = results.Where(r => Read(r) && r.Shares is null).ToList();
        if (noSharesList.Count > 0)
        {
            md.AppendLine("## 보통주 수를 못 찾은 판의 까닭별 수 (재무를 읽은 판)");
            md.AppendLine();
            md.AppendLine(inv, $"제 원문에도 같은 사업연도의 앞 판에도 없는 판. 판마다 \"주식의 총수\" 뒤 표의 머리와 줄 이름(숫자 없음)은 `{NoSharesPath}`에 있습니다 (비공개 자료에만 붙임).");
            md.AppendLine();
            ReasonTable(md, "까닭", noSharesList.GroupBy(r => (r.Version.Correction ? "정정·첨부추가본: " : "원래 보고서: ") + (r.SharesProblem ?? "-")), years);
        }

        var borrowedList = results.Where(r => Read(r) && r.SharesFrom is not null).ToList();
        if (borrowedList.Count > 0)
        {
            md.AppendLine("## 보통주 수를 같은 사업연도의 앞 판에서 가져온 판의 까닭별 수");
            md.AppendLine();
            md.AppendLine("제 원문에 수가 없던 까닭. 가져온 판의 접수번호는 답 파일의 `common_shares_from`과 `derived/filings`의 `commonSharesFrom`에 있습니다.");
            md.AppendLine();
            ReasonTable(md, "까닭", borrowedList.GroupBy(r => (r.Version.Correction ? "정정·첨부추가본: " : "원래 보고서: ") + (r.SharesProblem ?? "-")), years);
        }

        if (unreadable.Count > 0)
        {
            md.AppendLine("## 못 읽은 판 (앞 50개, 읽기 규칙을 고칠 곳)");
            md.AppendLine();
            md.AppendLine("| 고유번호 | 사업연도 | 보고서 | 접수일 | 까닭 |");
            md.AppendLine("| --- | --- | --- | --- | --- |");
            foreach (var r in unreadable.Take(50))
            {
                md.AppendLine(inv, $"| {r.Period.CorpCode} | {r.Period.End:yyyy.MM} | {Cell(r.Version.ReportName)} | {r.Version.Filed:yyyy-MM-dd} | {Cell(r.Problem ?? "-")} |");
            }

            md.AppendLine();
        }

        return new ReportText(md.ToString(), console);
    }

    /// <summary>A table of counts by reason, all years and each year, most first.</summary>
    private static void ReasonTable(StringBuilder md, string head, IEnumerable<IGrouping<string, VersionResult>> groups, List<int> years)
    {
        var inv = CultureInfo.InvariantCulture;
        md.AppendLine(inv, $"| {head} | 전체 | {string.Join(" | ", years)} |");
        md.AppendLine("| --- | --- |" + string.Concat(years.Select(_ => " --- |")));
        foreach (var g in groups.OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal))
        {
            md.AppendLine(inv, $"| {Cell(g.Key)} | {g.Count():N0} | {string.Join(" | ", years.Select(y => g.Count(r => r.Period.End.Year == y).ToString("N0", inv)))} |");
        }

        md.AppendLine();
    }

    /// <summary>Every version not read: corp code, year, receipt number, report, filed, reason (tab separated, UTF-8).</summary>
    private static string UnreadableList(List<VersionResult> results)
    {
        var sb = new StringBuilder();
        sb.Append("corp_code\tyear\trcept_no\treport\tfiled\treason\n");
        foreach (var r in results.Where(r => r.Outcome == Outcome.Unreadable))
        {
            sb.Append(CultureInfo.InvariantCulture,
                $"{r.Period.CorpCode}\t{r.Period.End:yyyy.MM}\t{r.Version.RceptNo}\t{Tsv(r.Version.ReportName)}\t{r.Version.Filed:yyyy-MM-dd}\t{Tsv(r.Problem ?? "-")}\n");
        }

        return sb.ToString();
    }

    /// <summary>
    /// Every version read whose own document gave no common shares: corp code, year, receipt number, report, filed,
    /// why, the receipt number the count came from (or <c>-</c>), and the heads and labels of the tables after
    /// "주식의 총수" (no numbers).
    /// </summary>
    private static string NoSharesList(List<VersionResult> results)
    {
        var sb = new StringBuilder();
        sb.Append("corp_code\tyear\trcept_no\treport\tfiled\treason\tshares_from\ttables\n");
        foreach (var r in results.Where(r => r.Outcome is Outcome.Xbrl or Outcome.Document && r.SharesProblem is not null))
        {
            sb.Append(CultureInfo.InvariantCulture,
                $"{r.Period.CorpCode}\t{r.Period.End:yyyy.MM}\t{r.Version.RceptNo}\t{Tsv(r.Version.ReportName)}\t{r.Version.Filed:yyyy-MM-dd}\t{Tsv(r.SharesProblem!)}\t{r.SharesFrom ?? "-"}\t{Tsv(r.SharesHint ?? "-")}\n");
        }

        return sb.ToString();
    }

    private static string Tsv(string text) => text.Replace('\t', ' ').ReplaceLineEndings(" ");

    private (int Files, long Bytes) Size()
    {
        var folder = store.PathOf(Path.Combine(MfHistoryStore.Raw, "dart", "old"));
        if (!Directory.Exists(folder))
        {
            return (0, 0);
        }

        var files = Directory.EnumerateFiles(folder, "*.zip", SearchOption.AllDirectories).Where(f => !AtomicFile.IsTemporary(f)).ToList();
        return (files.Count, files.Sum(f => new FileInfo(f).Length));
    }

    private static string Cell(string text) => text.Replace("|", "/", StringComparison.Ordinal).ReplaceLineEndings(" ");
}
