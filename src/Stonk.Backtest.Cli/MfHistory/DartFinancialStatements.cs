using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Stonk.Backtest.Cli.MfHistory;

/// <summary>
/// <c>mf-history fetch --dart-fs</c> (docs/magic-formula-history.md, 4 and 9 step 4): the full financial statements
/// (<c>fnlttSinglAcntAll.json</c>) of every period a company of U filed a periodic report for, from the 2021 fiscal
/// year on. What to ask comes from step 3: the companies tied in <c>state/symbol-map.json</c>, their fiscal year-end
/// month (<c>raw/dart/company/</c>) and their periodic reports (<c>raw/dart/list/</c>).
/// <list type="bullet">
/// <item>A period is the report's kind and the period end in its name, <c>분기보고서 (2025.09)</c>. The report code
/// (11013 1분기, 11012 반기, 11014 3분기, 11011 사업) follows from the kind and, for a quarterly report, how far the
/// period end is from the fiscal year-end month.</item>
/// <item>Consolidated (CFS) first; separate (OFS) only when DART has no consolidated statements (<c>013</c>).</item>
/// <item><c>bsns_year</c> is the year the fiscal year ends in; for a fiscal year not ending in December the year
/// before is asked too when that one has nothing or is another period's (the guide does not say which it is). An
/// answer is taken for a period only if its <c>rcept_no</c> is one of that period's reports.</item>
/// <item>Answers with data go to <c>raw/dart/fs/&lt;corp_code&gt;/&lt;bsns_year&gt;-&lt;reprt_code&gt;-&lt;CFS|OFS&gt;.json.gz</c>;
/// <c>013</c> goes to <c>state/none.json</c> with the day it was asked, and is asked again a week later only while
/// it may be DART not having caught up (asked within a week of the period's newest report).</item>
/// </list>
/// What to ask is worked out again on every run ("should be there − is there − answered no data"), so a run stopped
/// anywhere (today's share, a refusal) is picked up by the next one. The counts, with the (company, period) pairs
/// not got, go to <c>reports/dart-fs.md</c>.
/// </summary>
public sealed class DartFinancialStatements(
    MfHistoryStore store,
    DartClient client,
    DailyBudget budget,
    TextWriter output)
{
    public const string ReportPath = "reports/dart-fs.md";
    public const string NonePath = "state/none.json";
    public const string Operation = "fnlttSinglAcntAll.json";

    /// <summary>The first fiscal year fetched: the TTM of 2022-11-23 needs 2021's fourth quarter.</summary>
    public const int FirstFiscalYear = 2021;

    /// <summary>A "no data" answer given within this many days of the period's newest report may be DART not having caught up.</summary>
    public const int NoDataRetryDays = 7;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static readonly string FsFolder = Path.Combine(MfHistoryStore.Raw, "dart", "fs");

    private readonly List<string> _failures = [];
    private SortedDictionary<string, string> _none = new(StringComparer.Ordinal);
    private DartAnswer? _stop;

    /// <summary>A period of one company: what to ask DART, and the reports (rcept_no) that may answer it.</summary>
    public sealed record Period(
        string CorpCode,
        int EndYear,
        int EndMonth,
        string ReprtCode,
        int FiscalYearEnd,
        bool FiscalYearEndsInDecember,
        HashSet<string> ReceiptNumbers,
        HashSet<string> Corrections,
        DateOnly NewestFiled)
    {
        public string Label => string.Create(CultureInfo.InvariantCulture, $"{EndYear:0000}.{EndMonth:00} {ReprtName(ReprtCode)}");

        /// <summary>The <c>bsns_year</c> values to try, in order.</summary>
        public IReadOnlyList<int> Years => FiscalYearEndsInDecember ? [FiscalYearEnd] : [FiscalYearEnd, FiscalYearEnd - 1];
    }

    public enum Outcome
    {
        Consolidated,
        Separate,

        /// <summary>013 for consolidated and separate, every year tried.</summary>
        NoData,

        /// <summary>DART answered with data, but for another report (rcept_no not this period's).</summary>
        OtherPeriod,

        /// <summary>A call failed after its retries this run.</summary>
        Failed,

        /// <summary>Not asked: the run stopped first (today's share, a refusal).</summary>
        Pending
    }

    private sealed record Result(Period Period, Outcome Outcome, string? FsDiv = null, int? Year = null, string? RceptNo = null);

    /// <summary>A company tied in <c>state/symbol-map.json</c>, its fiscal year-end month and its report list (null when not all there).</summary>
    internal sealed record Company(string CorpCode, string Code, string Name, int AccMt, List<DartCompanies.Filing>? Filings);

    public async Task<int> RunAsync(DateOnly today, CancellationToken ct)
    {
        var inv = CultureInfo.InvariantCulture;
        var companies = ReadCompanies(store);
        _none = ReadNone();

        var periods = new List<Period>();
        var unknownPeriod = new List<(Company Company, DartCompanies.Filing Filing)>();
        foreach (var company in companies.Where(c => c.Filings is not null))
        {
            periods.AddRange(PeriodsOf(company.CorpCode, company.AccMt, company.Filings!, today, f => unknownPeriod.Add((company, f))));
        }

        var known = periods.Count(p => Decided(p, today));
        output.WriteLine(string.Create(inv,
            $"DART 재무제표 받기: 회사 {companies.Count:N0}개, (회사, 기간) {periods.Count:N0}개 가운데 이미 받았거나 자료 없음 {known:N0}개, 남은 {periods.Count - known:N0}개. 오늘 몫 {budget.Remaining(MfApi.Dart):N0}건 남음."));

        var results = new List<Result>(periods.Count);
        foreach (var period in periods)
        {
            results.Add(await FetchAsync(period, today, ct).ConfigureAwait(false));
        }

        SaveNone();
        var byCorp = companies.ToDictionary(c => c.CorpCode, StringComparer.Ordinal);
        var report = Report(companies, results, unknownPeriod, byCorp);
        store.WriteAtomic(ReportPath, Encoding.UTF8.GetBytes(report.Markdown));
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

        output.WriteLine("DART: U의 재무제표를 다 받았습니다 (받을 수 있는 것은).");
        return BacktestCommandLine.ExitOk;
    }

    // ---- what to ask, from step 3's files ----

    internal static List<Company> ReadCompanies(MfHistoryStore store)
    {
        if (!store.Exists(DartCompanies.SymbolMapPath))
        {
            throw new ResearchUsageException(
                "종목코드와 DART 고유번호가 아직 없습니다. 먼저 'stonk-research mf-history fetch --dart-companies'를 돌리십시오.");
        }

        using var map = JsonDocument.Parse(File.ReadAllBytes(store.PathOf(DartCompanies.SymbolMapPath)));
        var linked = map.RootElement.GetProperty("entries").EnumerateArray()
            .Where(e => e.TryGetProperty("corpCode", out var c) && c.ValueKind == JsonValueKind.String)
            .Select(e => (
                Corp: e.GetProperty("corpCode").GetString()!,
                Code: e.GetProperty("code").GetString() ?? string.Empty,
                Name: e.TryGetProperty("name", out var n) ? n.GetString() ?? string.Empty : string.Empty,
                Last: e.TryGetProperty("lastDay", out var l) ? l.GetString() ?? string.Empty : string.Empty))
            .GroupBy(e => e.Corp, StringComparer.Ordinal)
            .Select(g => g.OrderByDescending(e => e.Last, StringComparer.Ordinal).First())
            .OrderBy(e => e.Corp, StringComparer.Ordinal)
            .ToList();

        return linked.Select(e => new Company(e.Corp, e.Code, e.Name, AccMtOf(store, e.Corp), FilingsOf(store, e.Corp))).ToList();
    }

    private static int AccMtOf(MfHistoryStore store, string corpCode)
    {
        var relative = Path.Combine(MfHistoryStore.Raw, "dart", "company", corpCode + ".json.gz");
        if (!store.Exists(relative))
        {
            return 12;
        }

        using var json = JsonDocument.Parse(store.ReadGzip(relative));
        return json.RootElement.TryGetProperty("acc_mt", out var m)
            && int.TryParse(m.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var month)
            && month is >= 1 and <= 12
                ? month
                : 12;
    }

    /// <summary>The company's report list kept by step 3, every page; null when it is not all there.</summary>
    private static List<DartCompanies.Filing>? FilingsOf(MfHistoryStore store, string corpCode)
    {
        var filings = new List<DartCompanies.Filing>();
        for (var page = 1; ; page++)
        {
            var relative = Path.Combine(MfHistoryStore.Raw, "dart", "list", (page == 1 ? corpCode : $"{corpCode}-p{page}") + ".json.gz");
            if (!store.Exists(relative))
            {
                return null;
            }

            using var json = JsonDocument.Parse(store.ReadGzip(relative));
            var root = json.RootElement;
            if (root.TryGetProperty("list", out var list) && list.ValueKind == JsonValueKind.Array)
            {
                foreach (var row in list.EnumerateArray())
                {
                    string Field(string n) => row.TryGetProperty(n, out var v) ? v.ToString().Trim() : string.Empty;
                    if (DateOnly.TryParseExact(Field("rcept_dt"), "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var filed))
                    {
                        filings.Add(new DartCompanies.Filing(Field("rcept_no"), Field("report_nm"), filed));
                    }
                }
            }

            var totalPages = root.TryGetProperty("total_page", out var t) && int.TryParse(t.ToString(), out var n) ? n : 1;
            if (page >= totalPages)
            {
                return filings;
            }
        }
    }

    /// <summary>
    /// The periods of one company's periodic reports from fiscal year <see cref="FirstFiscalYear"/> on: one per report
    /// code and period end, holding the original report and its corrections. Reports with no <c>(YYYY.MM)</c> in the
    /// name go to <paramref name="unknown"/>.
    /// </summary>
    public static List<Period> PeriodsOf(
        string corpCode,
        int accMt,
        IEnumerable<DartCompanies.Filing> filings,
        DateOnly today,
        Action<DartCompanies.Filing>? unknown = null)
    {
        var periods = new Dictionary<(int, int, string), Period>();
        foreach (var filing in filings.Where(f => f.Periodic))
        {
            if (filing.Period is not { } end)
            {
                unknown?.Invoke(filing);
                continue;
            }

            // Months from the fiscal year-end to the period end: 0 annual, 3 first quarter, 6 half, 9 third quarter.
            var after = ((end.Month - accMt) % 12 + 12) % 12;
            var reprt = filing.Kind switch
            {
                "사업보고서" => "11011",
                "반기보고서" => "11012",
                _ => after is > 0 and <= 4 ? "11013" : "11014"
            };
            var toYearEnd = filing.Kind == "사업보고서" ? 0 : (12 - after) % 12;
            var fiscalEnd = new DateOnly(end.Year, end.Month, 1).AddMonths(toYearEnd);
            if (fiscalEnd.Year < FirstFiscalYear || new DateOnly(end.Year, end.Month, 1) > today)
            {
                continue;
            }

            var key = (end.Year, end.Month, reprt);
            if (!periods.TryGetValue(key, out var period))
            {
                periods[key] = period = new Period(corpCode, end.Year, end.Month, reprt, fiscalEnd.Year, fiscalEnd.Month == 12,
                    new HashSet<string>(StringComparer.Ordinal), new HashSet<string>(StringComparer.Ordinal), filing.Filed);
            }

            period.ReceiptNumbers.Add(filing.RceptNo);
            if (filing.Correction)
            {
                period.Corrections.Add(filing.RceptNo);
            }

            if (filing.Filed > period.NewestFiled)
            {
                periods[key] = period = period with { NewestFiled = filing.Filed };
            }
        }

        return periods.Values.OrderBy(p => p.EndYear).ThenBy(p => p.EndMonth).ThenBy(p => p.ReprtCode, StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// The answer kept for a period (step 5 reads it): consolidated first, then separate, each <c>bsns_year</c> tried,
    /// the first file whose <c>rcept_no</c> is one of the period's reports. Null when none is on disk.
    /// </summary>
    internal static (string FsDiv, int Year, byte[] Body, string RceptNo)? FindAnswer(MfHistoryStore store, Period period)
    {
        foreach (var fs in new[] { "CFS", "OFS" })
        {
            foreach (var year in period.Years)
            {
                var file = FileOf(period.CorpCode, year, period.ReprtCode, fs);
                if (store.Exists(file) && store.ReadGzip(file) is var body && Matches(body, period) is { } rceptNo)
                {
                    return (fs, year, body, rceptNo);
                }
            }
        }

        return null;
    }

    // ---- asking ----

    private static string FileOf(string corpCode, int year, string reprt, string fsDiv) =>
        Path.Combine(FsFolder, corpCode, string.Create(CultureInfo.InvariantCulture, $"{year:0000}-{reprt}-{fsDiv}.json.gz"));

    private static string NoneKey(string corpCode, int year, string reprt, string fsDiv) =>
        string.Create(CultureInfo.InvariantCulture, $"fs/{corpCode}/{year:0000}-{reprt}-{fsDiv}");

    /// <summary>True when "no data" for this request stands: asked a week after the period's newest report, or asked within the last week.</summary>
    private bool NoneStands(string key, Period period, DateOnly today)
    {
        if (!_none.TryGetValue(key, out var text)
            || !DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var asked))
        {
            return false;
        }

        return asked.DayNumber - period.NewestFiled.DayNumber >= NoDataRetryDays
            || today.DayNumber - asked.DayNumber < NoDataRetryDays;
    }

    /// <summary>Whether this period needs no call: its answer is on disk, or every request stands answered "no data".</summary>
    private bool Decided(Period period, DateOnly today)
    {
        var allNone = true;
        foreach (var fs in new[] { "CFS", "OFS" })
        {
            foreach (var year in period.Years)
            {
                var file = FileOf(period.CorpCode, year, period.ReprtCode, fs);
                if (store.Exists(file))
                {
                    if (Matches(store.ReadGzip(file), period) is not null)
                    {
                        return true;
                    }
                }
                else if (!NoneStands(NoneKey(period.CorpCode, year, period.ReprtCode, fs), period, today))
                {
                    allNone = false;
                }
            }
        }

        return allNone;
    }

    private async Task<Result> FetchAsync(Period period, DateOnly today, CancellationToken ct)
    {
        var otherPeriod = false;
        foreach (var fs in new[] { "CFS", "OFS" })
        {
            foreach (var year in period.Years)
            {
                var (body, outcome) = await RequestAsync(period, year, fs, today, ct).ConfigureAwait(false);
                switch (outcome)
                {
                    case Outcome.Pending or Outcome.Failed:
                        return new Result(period, outcome);
                    case Outcome.NoData:
                        continue;
                }

                if (Matches(body!, period) is { } rceptNo)
                {
                    return new Result(period, fs == "CFS" ? Outcome.Consolidated : Outcome.Separate, fs, year, rceptNo);
                }

                otherPeriod = true;
            }

            if (otherPeriod)
            {
                break; // it has consolidated statements, only not this period's: separate ones would not be the same kind
            }
        }

        return new Result(period, otherPeriod ? Outcome.OtherPeriod : Outcome.NoData);
    }

    /// <summary>One request: from disk, from <c>state/none.json</c>, or asked. The outcome is NoData, Pending, Failed, or (with a body) Consolidated.</summary>
    private async Task<(byte[]? Body, Outcome Outcome)> RequestAsync(Period period, int year, string fs, DateOnly today, CancellationToken ct)
    {
        var file = FileOf(period.CorpCode, year, period.ReprtCode, fs);
        if (store.Exists(file))
        {
            return (store.ReadGzip(file), Outcome.Consolidated);
        }

        var key = NoneKey(period.CorpCode, year, period.ReprtCode, fs);
        if (NoneStands(key, period, today))
        {
            return (null, Outcome.NoData);
        }

        if (_stop is not null)
        {
            return (null, Outcome.Pending);
        }

        var answer = await client.GetAsync(
            Operation,
            [
                new("corp_code", period.CorpCode),
                new("bsns_year", year.ToString(CultureInfo.InvariantCulture)),
                new("reprt_code", period.ReprtCode),
                new("fs_div", fs)
            ],
            ct).ConfigureAwait(false);
        switch (answer.Outcome)
        {
            case DartOutcome.Ok:
                store.WriteGzipAtomic(file, answer.Body);
                _none.Remove(key);
                return (answer.Body, Outcome.Consolidated);
            case DartOutcome.NoData:
                _none[key] = today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                return (null, Outcome.NoData);
            case DartOutcome.Failed:
                var what = string.Create(CultureInfo.InvariantCulture, $"재무제표 {period.CorpCode} {year} {period.ReprtCode} {fs}");
                _failures.Add($"{what} ({answer.Message})");
                output.WriteLine($"  {what}: 받지 못함 ({answer.Message}). 다음 실행에서 다시 합니다.");
                return (null, Outcome.Failed);
            default:
                _stop = answer;
                SaveNone(); // what was learnt so far is kept even if the run ends badly
                return (null, Outcome.Pending);
        }
    }

    /// <summary>The answer's rcept_no when it is one of the period's reports; null otherwise.</summary>
    public static string? Matches(byte[] body, Period period)
    {
        using var json = JsonDocument.Parse(body);
        if (!json.RootElement.TryGetProperty("list", out var list) || list.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        return list.EnumerateArray()
            .Select(row => row.TryGetProperty("rcept_no", out var r) ? r.ToString().Trim() : string.Empty)
            .FirstOrDefault(period.ReceiptNumbers.Contains);
    }

    // ---- state/none.json ----

    private SortedDictionary<string, string> ReadNone()
    {
        if (!store.Exists(NonePath))
        {
            return new SortedDictionary<string, string>(StringComparer.Ordinal);
        }

        try
        {
            using var json = JsonDocument.Parse(File.ReadAllBytes(store.PathOf(NonePath)));
            var entries = json.RootElement.GetProperty("entries");
            var result = new SortedDictionary<string, string>(StringComparer.Ordinal);
            foreach (var entry in entries.EnumerateObject())
            {
                result[entry.Name] = entry.Value.GetString() ?? string.Empty;
            }

            return result;
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            throw new InvalidOperationException(
                $"'{store.PathOf(NonePath)}'를 읽을 수 없습니다 ({ex.Message}). 지우면 \"자료 없음\"이었던 요청을 다시 묻습니다.", ex);
        }
    }

    private void SaveNone() =>
        store.WriteAtomic(NonePath, JsonSerializer.SerializeToUtf8Bytes(new { version = 1, entries = _none }, JsonOptions));

    // ---- the report ----

    private sealed record ReportText(string Markdown, IReadOnlyList<string> Console);

    private ReportText Report(
        List<Company> companies,
        List<Result> results,
        List<(Company Company, DartCompanies.Filing Filing)> unknownPeriod,
        Dictionary<string, Company> byCorp)
    {
        var inv = CultureInfo.InvariantCulture;
        int Count(Outcome o) => results.Count(r => r.Outcome == o);
        var got = results.Where(r => r.Outcome is Outcome.Consolidated or Outcome.Separate).ToList();
        var notGot = results.Where(r => r.Outcome is not (Outcome.Consolidated or Outcome.Separate)).ToList();
        var withCorrection = got.Where(r => r.Period.Corrections.Count > 0).ToList();
        var correctedValues = withCorrection.Count(r => r.Period.Corrections.Contains(r.RceptNo!));
        var noList = companies.Where(c => c.Filings is null).ToList();
        var noPeriods = companies.Where(c => c.Filings is not null && results.All(r => r.Period.CorpCode != c.CorpCode)).ToList();
        var mixed = results.Where(r => r.FsDiv is not null).GroupBy(r => r.Period.CorpCode, StringComparer.Ordinal)
            .Count(g => g.Select(r => r.FsDiv).Distinct().Count() > 1);
        var remaining = Count(Outcome.Pending) + Count(Outcome.Failed);
        var (callsLeft, daysLeft) = Estimate(remaining, budget.Limit(MfApi.Dart));
        var (files, bytes) = Size();

        var console = new List<string>
        {
            string.Create(inv, $"  이번 실행에서 부른 수: {client.Calls:N0}건. 오늘({budget.Day:yyyy-MM-dd}) {budget.Used(MfApi.Dart):N0} / {budget.Limit(MfApi.Dart):N0}건 씀."),
            string.Create(inv,
                $"  (회사, 기간) {results.Count:N0}개 가운데 받음 {got.Count:N0} (연결 {Count(Outcome.Consolidated):N0}, 별도 {Count(Outcome.Separate):N0}), 받지 못함 {notGot.Count:N0} (자료 없음 {Count(Outcome.NoData):N0}, 다른 기간의 답 {Count(Outcome.OtherPeriod):N0}, 실패 {Count(Outcome.Failed):N0}, 아직 {Count(Outcome.Pending):N0})"),
            string.Create(inv,
                $"  정정이 있는 기간 {withCorrection.Count:N0}개 가운데 받은 값이 정정본의 것 {correctedValues:N0}개. 이름에 (YYYY.MM)이 없어 기간을 정하지 못한 보고서 {unknownPeriod.Count:N0}건, 공시검색이 없는 회사 {noList.Count:N0}개"),
            remaining == 0
                ? "  남은 것: 없음"
                : string.Create(inv, $"  남은 (회사, 기간) {remaining:N0}개: 약 {callsLeft:N0}건, 하루 몫 {budget.Limit(MfApi.Dart):N0}건이면 약 {daysLeft}일")
        };

        var md = new StringBuilder();
        md.AppendLine("# DART 재무제표 받기 보고서");
        md.AppendLine();
        md.AppendLine("> 출처: 금융감독원 전자공시시스템 OpenDART (단일회사 전체 재무제표). 이 파일과 원본은 연구용 PC에만 둡니다 (docs/magic-formula-history.md, 1).");
        md.AppendLine();
        md.AppendLine(inv, $"- 회사: {companies.Count:N0}개 (`state/symbol-map.json`에서 이은 회사), 회계연도 {FirstFiscalYear}부터");
        md.AppendLine(inv, $"- 이번 실행에서 부른 수: {client.Calls:N0}건; 오늘({budget.Day:yyyy-MM-dd}, 한국 날짜) {budget.Used(MfApi.Dart):N0} / {budget.Limit(MfApi.Dart):N0}건 씀");
        md.AppendLine(inv, $"- 원본 `raw/dart/fs/`: 파일 {files:N0}개, {bytes / 1024.0 / 1024.0:N1}MB (gzip)");
        if (_stop is not null)
        {
            md.AppendLine(inv, $"- 멈춘 까닭: {_stop.Outcome} {_stop.Message}. 아래 수는 받은 데까지만 센 것입니다.");
        }

        if (_failures.Count > 0)
        {
            md.AppendLine(inv, $"- 받지 못한 것 (다음 실행에서 다시): {_failures.Count:N0}건. {string.Join("; ", _failures.Take(10))}");
        }

        md.AppendLine(remaining == 0
            ? "- 남은 것: 없음"
            : string.Create(inv, $"- 남은 (회사, 기간): {remaining:N0}개, 약 {callsLeft:N0}건 (별도를 한 번 더 묻는 몫으로 1.25배), 하루 몫 {budget.Limit(MfApi.Dart):N0}건이면 약 {daysLeft}일"));
        md.AppendLine();
        md.AppendLine("## (회사, 기간)");
        md.AppendLine();
        md.AppendLine("기간은 정기보고서(사업·반기·분기)마다의 회계기간 끝과 보고서 종류입니다. 연결(CFS)을 먼저 묻고, `013`(자료 없음)이면 별도(OFS)를 묻습니다. 받은 답의 `rcept_no`가 그 기간의 보고서(원래 또는 정정)의 것일 때만 그 기간의 값으로 씁니다.");
        md.AppendLine();
        md.AppendLine("| | 수 |");
        md.AppendLine("| --- | --- |");
        md.AppendLine(inv, $"| (회사, 기간) | {results.Count:N0} |");
        md.AppendLine(inv, $"| 받음: 연결 | {Count(Outcome.Consolidated):N0} |");
        md.AppendLine(inv, $"| 받음: 별도 (연결이 `013`) | {Count(Outcome.Separate):N0} |");
        md.AppendLine(inv, $"| **받지 못함** | **{notGot.Count:N0}** |");
        md.AppendLine(inv, $"| — 자료 없음 (연결과 별도 모두 `013`) | {Count(Outcome.NoData):N0} |");
        md.AppendLine(inv, $"| — 다른 기간의 답 (`rcept_no`가 그 기간의 보고서가 아님) | {Count(Outcome.OtherPeriod):N0} |");
        md.AppendLine(inv, $"| — 실패 (다음 실행에서 다시) | {Count(Outcome.Failed):N0} |");
        md.AppendLine(inv, $"| — 아직 묻지 않음 (몫을 다 쓰거나 멈춰서) | {Count(Outcome.Pending):N0} |");
        md.AppendLine(inv, $"| 연결과 별도가 섞인 회사 (그 4분기는 5단계에서 뺌) | {mixed:N0} |");
        md.AppendLine(inv, $"| 정정이 있는 기간 (받은 것 가운데) | {withCorrection.Count:N0} |");
        md.AppendLine(inv, $"| — 받은 값이 정정본의 것 (재무 숫자가 정정으로 바뀌었을 수 있음, 2의 P3) | {correctedValues:N0} |");
        md.AppendLine(inv, $"| 이름에 `(YYYY.MM)`이 없어 기간을 정하지 못한 보고서 (받지 않음) | {unknownPeriod.Count:N0} |");
        md.AppendLine(inv, $"| 공시검색이 다 없는 회사 (`fetch --dart-companies`를 다시) | {noList.Count:N0} |");
        md.AppendLine(inv, $"| 회계연도 {FirstFiscalYear}부터의 정기보고서가 없는 회사 | {noPeriods.Count:N0} |");
        md.AppendLine();

        var missing = notGot.Where(r => r.Outcome is Outcome.NoData or Outcome.OtherPeriod).ToList();
        if (missing.Count > 0)
        {
            md.AppendLine("받지 못한 (회사, 기간) (자료 없음, 다른 기간의 답):");
            md.AppendLine();
            md.AppendLine("| 종목코드 | 이름 | 고유번호 | 기간 | 까닭 |");
            md.AppendLine("| --- | --- | --- | --- | --- |");
            foreach (var r in missing.OrderBy(r => byCorp[r.Period.CorpCode].Code, StringComparer.Ordinal).ThenBy(r => r.Period.EndYear).ThenBy(r => r.Period.EndMonth))
            {
                var c = byCorp[r.Period.CorpCode];
                md.AppendLine(inv,
                    $"| {c.Code} | {Cell(c.Name)} | {c.CorpCode} | {r.Period.Label} | {(r.Outcome == Outcome.NoData ? "자료 없음" : "다른 기간의 답")} |");
            }

            md.AppendLine();
        }

        if (unknownPeriod.Count > 0)
        {
            md.AppendLine("기간을 정하지 못한 보고서 (앞 20개):");
            md.AppendLine();
            md.AppendLine("| 종목코드 | 이름 | 보고서명 | 접수일 |");
            md.AppendLine("| --- | --- | --- | --- |");
            foreach (var (company, filing) in unknownPeriod.Take(20))
            {
                md.AppendLine(inv, $"| {company.Code} | {Cell(company.Name)} | {Cell(filing.ReportName)} | {filing.Filed:yyyy-MM-dd} |");
            }

            md.AppendLine();
        }

        return new ReportText(md.ToString(), console);
    }

    private (int Files, long Bytes) Size()
    {
        var folder = store.PathOf(FsFolder);
        if (!Directory.Exists(folder))
        {
            return (0, 0);
        }

        var files = Directory.EnumerateFiles(folder, "*.json.gz", SearchOption.AllDirectories).Where(f => !AtomicFile.IsTemporary(f)).ToList();
        return (files.Count, files.Sum(f => new FileInfo(f).Length));
    }

    /// <summary>
    /// Calls and days for <paramref name="periods"/> (company, period) pairs not asked yet: one call each, a quarter more
    /// for the separate statements of companies with no consolidated ones (the design's estimate, 4), at
    /// <paramref name="dailyShare"/> calls a day. U = 700 companies × 23 periods comes to about 20,000 calls, two days of 18,000.
    /// </summary>
    public static (int Calls, int Days) Estimate(int periods, int dailyShare)
    {
        var calls = (int)Math.Ceiling(periods * 1.25);
        return (calls, periods == 0 ? 0 : (int)Math.Ceiling(calls / (double)Math.Max(1, dailyShare)));
    }

    public static string ReprtName(string reprt) => reprt switch
    {
        "11013" => "1분기",
        "11012" => "반기",
        "11014" => "3분기",
        "11011" => "사업",
        _ => reprt
    };

    private static string Cell(string text) => text.Replace("|", "/", StringComparison.Ordinal).ReplaceLineEndings(" ");
}
