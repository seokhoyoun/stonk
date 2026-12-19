using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Stonk.Backtest.Cli.MfHistory;

/// <summary>One matched <c>현금ㆍ현물배당결정</c> row from OpenDART <c>list.json</c>.</summary>
public sealed record DividendFilingMeta(
    string RceptNo,
    DateOnly DisclosedDate,
    string CorpCode,
    string CorpName,
    string StockCode,
    string CorpCls,
    string ReportName,
    bool IsCorrection);

/// <summary>
/// <c>mf-history fetch --dart-dividends</c> (docs/holding-period.md 5.6, H6): fetches OpenDART
/// <c>현금ㆍ현물배당결정</c> exchange disclosures (<c>list.json</c> with <c>pblntf_ty=I</c>,
/// <c>pblntf_detail_ty=I001</c>, <c>corp_cls=Y/K</c>, <c>last_reprt_at=N</c> in calendar-quarter windows)
/// and downloads each disclosure's original ZIP via <c>document.xml?rcept_no=…</c>.
///
/// Raw responses are kept under <c>raw/dart/dividends/list/</c> and <c>raw/dart/dividends/docs/</c>;
/// status <c>014</c> (no file) is recorded in <c>state/dividend-doc-missing.json</c> so it is not asked again.
/// Stopping anywhere (budget, Ctrl+C, network error) leaves completed files in place and resumes cleanly.
/// </summary>
public sealed class DartDividends(
    MfHistoryStore store,
    DartClient client,
    DailyBudget budget,
    TextWriter output)
{
    public static readonly DateOnly DefaultFrom = new(2020, 1, 1);

    public static readonly string ListFolder = Path.Combine(MfHistoryStore.Raw, "dart", "dividends", "list");
    public static readonly string DocsFolder = Path.Combine(MfHistoryStore.Raw, "dart", "dividends", "docs");
    public static readonly string MissingDocsPath = Path.Combine(MfHistoryStore.State, "dividend-doc-missing.json");
    public static readonly string ReportPath = Path.Combine(MfHistoryStore.Reports, "dart-dividends-fetch.md");

    private static readonly string[] Markets = ["Y", "K"];
    private const int PageSize = 100;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private DartAnswer? _stop;
    private readonly List<string> _failures = [];

    public sealed class FetchResult
    {
        public int WindowsTotal { get; set; }

        public int ListPagesFetched { get; set; }

        public int ListPagesCached { get; set; }

        public int MatchedFilings { get; set; }

        public int DocsDownloaded { get; set; }

        public int DocsCached { get; set; }

        public int DocsMissing014 { get; set; }

        public int DocsMissing014New { get; set; }

        public int Failures { get; set; }
    }

    public FetchResult? LastResult { get; private set; }

    public static string DocPath(string rceptNo) => Path.Combine(DocsFolder, rceptNo + ".zip");

    public async Task<int> RunAsync(DateOnly from, DateOnly to, DateOnly today, CancellationToken ct)
    {
        var inv = CultureInfo.InvariantCulture;
        var windows = QuarterWindows(from, to);
        var result = new FetchResult { WindowsTotal = windows.Count * Markets.Length };

        output.WriteLine(string.Create(inv,
            $"DART 현금배당 공시 받기: {from:yyyy-MM-dd} ~ {to:yyyy-MM-dd} (유가·코스닥 {windows.Count}개 분기 창). 오늘 몫 {budget.Remaining(MfApi.Dart):N0}건 남음."));

        var filings = new Dictionary<string, DividendFilingMeta>(StringComparer.Ordinal);
        foreach (var (windowStart, windowEnd, quarterKey) in windows)
        {
            if (_stop is not null)
            {
                break;
            }

            // Full past quarters are cached permanently; partial or current quarters refresh so new filings appear.
            var immutableCache = quarterKey is not null && windowEnd < today;
            foreach (var market in Markets)
            {
                if (_stop is not null)
                {
                    break;
                }

                await FetchWindowAsync(windowStart, windowEnd, quarterKey, market, immutableCache, filings, result, ct)
                    .ConfigureAwait(false);
            }
        }

        result.MatchedFilings = filings.Count;
        var missing014 = LoadMissingDocs();
        var missingChanged = false;

        foreach (var filing in filings.Values.OrderBy(f => f.DisclosedDate).ThenBy(f => f.RceptNo, StringComparer.Ordinal))
        {
            if (_stop is not null)
            {
                break;
            }

            var docRel = DocPath(filing.RceptNo);
            if (store.Exists(docRel))
            {
                result.DocsCached++;
                continue;
            }

            if (missing014.Contains(filing.RceptNo))
            {
                result.DocsMissing014++;
                continue;
            }

            var answer = await client.GetAsync("document.xml", [new("rcept_no", filing.RceptNo)], ct).ConfigureAwait(false);
            switch (answer.Outcome)
            {
                case DartOutcome.Ok when answer.Body is { Length: >= 4 } zip && zip[0] == (byte)'P' && zip[1] == (byte)'K':
                    store.WriteAtomic(docRel, zip);
                    result.DocsDownloaded++;
                    break;
                case DartOutcome.Ok:
                    _failures.Add($"document.xml {filing.RceptNo}: ZIP 형식이 아닌 정상 응답");
                    break;
                case DartOutcome.NoFile:
                    missing014.Add(filing.RceptNo);
                    missingChanged = true;
                    result.DocsMissing014++;
                    result.DocsMissing014New++;
                    break;
                case DartOutcome.NoData:
                    missing014.Add(filing.RceptNo);
                    missingChanged = true;
                    result.DocsMissing014++;
                    result.DocsMissing014New++;
                    break;
                case DartOutcome.Failed:
                    _failures.Add($"document.xml {filing.RceptNo}: {answer.Message}");
                    break;
                default:
                    _stop = answer;
                    break;
            }
        }

        if (missingChanged)
        {
            SaveMissingDocs(missing014);
        }

        result.Failures = _failures.Count;
        LastResult = result;
        store.WriteAtomic(ReportPath, new UTF8Encoding(false).GetBytes(BuildReport(from, to, result)));

        output.WriteLine(string.Create(inv,
            $"DART 배당 공시: 목록 페이지 새로 {result.ListPagesFetched:N0}건(캐시 {result.ListPagesCached:N0}), " +
            $"현금배당 공시 {result.MatchedFilings:N0}건, 원문 ZIP 새로 {result.DocsDownloaded:N0}건(캐시 {result.DocsCached:N0}), " +
            $"파일 없음(014) {result.DocsMissing014:N0}건, 실패 {result.Failures:N0}건. 보고서: {ReportPath}"));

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

        return _failures.Count > 0 ? BacktestCommandLine.ExitFailed : BacktestCommandLine.ExitOk;
    }

    private async Task FetchWindowAsync(
        DateOnly start,
        DateOnly end,
        string? quarterKey,
        string market,
        bool immutableCache,
        Dictionary<string, DividendFilingMeta> filings,
        FetchResult result,
        CancellationToken ct)
    {
        var prefix = quarterKey is not null
            ? $"{quarterKey}-{market}"
            : $"{DartClient.Day(start)}-{DartClient.Day(end)}-{market}";

        var page = 1;
        var totalPages = 1;
        while (page <= totalPages && _stop is null)
        {
            var rel = Path.Combine(ListFolder, $"{prefix}-p{page}.json.gz");
            byte[]? body = null;
            if (immutableCache && store.Exists(rel))
            {
                body = store.ReadGzip(rel);
                result.ListPagesCached++;
            }
            else
            {
                var answer = await client.GetAsync("list.json",
                [
                    new("bgn_de", DartClient.Day(start)),
                    new("end_de", DartClient.Day(end)),
                    new("corp_cls", market),
                    new("pblntf_ty", "I"),
                    new("pblntf_detail_ty", "I001"),
                    new("last_reprt_at", "N"),
                    new("page_no", page.ToString(CultureInfo.InvariantCulture)),
                    new("page_count", PageSize.ToString(CultureInfo.InvariantCulture))
                ], ct).ConfigureAwait(false);

                switch (answer.Outcome)
                {
                    case DartOutcome.Ok or DartOutcome.NoData:
                        body = answer.Body!;
                        store.WriteGzipAtomic(rel, body);
                        result.ListPagesFetched++;
                        break;
                    case DartOutcome.Failed:
                        _failures.Add($"list.json {prefix} p{page}: {answer.Message}");
                        return;
                    default:
                        _stop = answer;
                        return;
                }
            }

            totalPages = ReadListPage(body, filings);
            page++;
        }
    }

    /// <summary>Parses one <c>list.json</c> response and adds matched dividend filings to <paramref name="filings"/>. Returns <c>total_page</c>.</summary>
    public static int ReadListPage(byte[] jsonBytes, Dictionary<string, DividendFilingMeta> filings)
    {
        using var doc = JsonDocument.Parse(jsonBytes);
        var root = doc.RootElement;
        var status = root.TryGetProperty("status", out var s) ? s.GetString() : null;
        if (status == "013")
        {
            return 1;
        }

        var totalPage = 1;
        if (root.TryGetProperty("total_page", out var tp))
        {
            if (tp.ValueKind == JsonValueKind.Number && tp.TryGetInt32(out var n) && n >= 1)
            {
                totalPage = n;
            }
            else if (tp.ValueKind == JsonValueKind.String && int.TryParse(tp.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out n) && n >= 1)
            {
                totalPage = n;
            }
        }

        if (!root.TryGetProperty("list", out var list) || list.ValueKind != JsonValueKind.Array)
        {
            return totalPage;
        }

        foreach (var item in list.EnumerateArray())
        {
            var reportName = StringProp(item, "report_nm");
            if (!DartDividendParser.IsCashDividendReport(reportName))
            {
                continue;
            }

            var corpCls = StringProp(item, "corp_cls");
            if (corpCls is not ("Y" or "K"))
            {
                continue;
            }

            var stockCode = StringProp(item, "stock_code");
            if (stockCode.Length != 6 || !stockCode.All(char.IsAsciiLetterOrDigit))
            {
                continue;
            }

            var rceptNo = StringProp(item, "rcept_no");
            if (rceptNo.Length == 0 || !rceptNo.All(char.IsAsciiDigit))
            {
                continue;
            }

            var rceptDt = StringProp(item, "rcept_dt");
            if (!DateOnly.TryParseExact(rceptDt, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var disclosed))
            {
                continue;
            }

            var corpCode = StringProp(item, "corp_code");
            var corpName = StringProp(item, "corp_name");
            filings[rceptNo] = new DividendFilingMeta(
                rceptNo,
                disclosed,
                corpCode,
                corpName,
                stockCode,
                corpCls,
                reportName,
                DartDividendParser.IsCorrectionReport(reportName));
        }

        return totalPage;
    }

    /// <summary>Splits <c>[from, to]</c> into calendar-quarter windows (each at most 3 months, matching OpenDART <c>list.json</c> limits).</summary>
    public static List<(DateOnly Start, DateOnly End, string? QuarterKey)> QuarterWindows(DateOnly from, DateOnly to)
    {
        var windows = new List<(DateOnly, DateOnly, string?)>();
        var cursor = new DateOnly(from.Year, ((from.Month - 1) / 3) * 3 + 1, 1);
        while (cursor <= to)
        {
            var q = (cursor.Month - 1) / 3 + 1;
            var qStart = cursor;
            var qEnd = cursor.AddMonths(3).AddDays(-1);
            var start = qStart < from ? from : qStart;
            var end = qEnd > to ? to : qEnd;
            var fullQuarter = start == qStart && end == qEnd;
            windows.Add((start, end, fullQuarter ? $"{qStart.Year}-Q{q}" : null));
            cursor = cursor.AddMonths(3);
        }

        return windows;
    }

    /// <summary>Loads all previously recorded <c>014</c> missing-document <c>rcept_no</c> values.</summary>
    public HashSet<string> LoadMissingDocs()
    {
        if (!store.Exists(MissingDocsPath))
        {
            return new HashSet<string>(StringComparer.Ordinal);
        }

        try
        {
            var list = JsonSerializer.Deserialize<List<string>>(File.ReadAllText(store.PathOf(MissingDocsPath), Encoding.UTF8), JsonOptions);
            return list is null ? new HashSet<string>(StringComparer.Ordinal) : new HashSet<string>(list, StringComparer.Ordinal);
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            return new HashSet<string>(StringComparer.Ordinal);
        }
    }

    private void SaveMissingDocs(HashSet<string> missing)
    {
        var sorted = missing.Order(StringComparer.Ordinal).ToList();
        var bytes = new UTF8Encoding(false).GetBytes(JsonSerializer.Serialize(sorted, JsonOptions) + "\n");
        store.WriteAtomic(MissingDocsPath, bytes);
    }

    private string BuildReport(DateOnly from, DateOnly to, FetchResult result)
    {
        var b = new StringBuilder();
        b.AppendLine("# OpenDART 현금배당 공시 받기 보고서");
        b.AppendLine();
        b.AppendLine($"`mf-history fetch --dart-dividends` 결과 (`pblntf_ty=I`, `pblntf_detail_ty=I001`, `corp_cls=Y/K`, `last_reprt_at=N`).");
        b.AppendLine();
        b.AppendLine($"- 기간: {from:yyyy-MM-dd} ~ {to:yyyy-MM-dd}");
        b.AppendLine($"- 목록 페이지: 새로 {result.ListPagesFetched:N0}건, 캐시 {result.ListPagesCached:N0}건");
        b.AppendLine($"- `현금ㆍ현물배당결정` 공시 (자회사·주주명부폐쇄 제외): **{result.MatchedFilings:N0}건**");
        b.AppendLine($"- 원문 ZIP (`document.xml`): 새로 {result.DocsDownloaded:N0}건, 캐시 {result.DocsCached:N0}건");
        b.AppendLine($"- 원문 파일 없음(`014`): **{result.DocsMissing014:N0}건** (이번 실행 신규 {result.DocsMissing014New:N0}건)");
        b.AppendLine($"- 실패: {result.Failures:N0}건");
        b.AppendLine($"- 남은 오늘 DART 호출 몫: {budget.Remaining(MfApi.Dart):N0} / {budget.Limit(MfApi.Dart):N0}건");
        if (_stop is not null)
        {
            b.AppendLine($"- 중단 사유: {_stop.Outcome} ({_stop.Message})");
        }

        if (_failures.Count > 0)
        {
            b.AppendLine();
            b.AppendLine("## 실패 목록 (상위 50건)");
            b.AppendLine();
            foreach (var f in _failures.Take(50))
            {
                b.AppendLine("- " + f);
            }
        }

        return b.ToString();
    }

    private static string StringProp(JsonElement item, string name) =>
        item.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()?.Trim() ?? string.Empty
            : string.Empty;
}
