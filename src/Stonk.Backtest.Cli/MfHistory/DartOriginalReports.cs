using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Stonk.Backtest.Cli.MfHistory;

/// <summary>
/// <c>mf-history fetch --dart-orig</c> (P2, docs/magic-formula-history.md): for every 2015-on period whose
/// <c>fnlttSinglAcntAll</c> answer came from a later correction (filed strictly after an earlier report of the same
/// period), fetches the original/earlier filings' XBRL (<c>fnlttXbrl.xml</c>) by receipt number and parses them into
/// <c>derived/dart-orig/&lt;corp_code&gt;/&lt;rcept_no&gt;.json.gz</c> shaped like an API answer.
/// <list type="bullet">
/// <item>Raw ZIPs go to <c>raw/dart/orig/&lt;corp_code&gt;/&lt;rcept_no&gt;-xbrl.zip</c>; <c>013</c>/<c>014</c> (no
/// file) go to <c>state/orig-missing.json</c> and are not asked again.</item>
/// <item>Every run parses from <c>raw/dart/orig/</c> again, so a better XBRL reader needs zero API calls.</item>
/// <item>Same-day corrections (original and correction filed on the same date) are skipped because they create no
/// point-in-time gap.</item>
/// <item>When an earlier filing has no XBRL or cannot be read, <c>mf-history filings</c> falls back cleanly to P3 for
/// that period.</item>
/// </list>
/// </summary>
public sealed class DartOriginalReports(MfHistoryStore store, DartClient client, DailyBudget budget, TextWriter output)
{
    public const string SourceOrigXbrl = "orig-xbrl";
    public const string ReportPath = "reports/dart-orig.md";
    public const string UnreadablePath = "reports/dart-orig-unreadable.tsv";
    public const string MissingPath = "state/orig-missing.json";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly List<string> _failures = [];
    private SortedDictionary<string, string> _missing = new(StringComparer.Ordinal);
    private DartAnswer? _stop;

    public static string XbrlFile(string corpCode, string rceptNo) =>
        Path.Combine(MfHistoryStore.Raw, "dart", "orig", corpCode, rceptNo + "-xbrl.zip");

    public static string AnswerFile(string corpCode, string rceptNo) =>
        Path.Combine(MfHistoryStore.Derived, "dart-orig", corpCode, rceptNo + ".json.gz");

    /// <summary>One earlier filing of a corrected 2015-on period that P2 fetches to bridge the pre-correction gap.</summary>
    public sealed record Target(
        DartFinancialStatements.Period Period,
        DateOnly End,
        int BsnsYear,
        string ApiFsDiv,
        DateOnly ApiValuesFiled,
        DartCompanies.Filing Version);

    public enum Outcome
    {
        Xbrl,
        Unreadable,
        NoFile,
        Pending
    }

    private sealed record VersionResult(
        Target Target,
        Outcome Outcome,
        string? FsDiv,
        string? Currency,
        string? Problem);

    /// <summary>
    /// All earlier filings (<c>r.Filed &lt; apiValuesFiled</c>) for periods whose kept <c>fnlttSinglAcntAll</c> answer
    /// came from a later correction. Same-day corrections are skipped.
    /// </summary>
    internal static List<Target> TargetsOf(MfHistoryStore store, DartFinancialStatements.Company company, IReadOnlyList<DartFinancialStatements.Period> periods)
    {
        var targets = new List<Target>();
        if (company.Filings is null)
        {
            return targets;
        }

        foreach (var period in periods)
        {
            if (DartFinancialStatements.FindAnswer(store, period) is not { } answer)
            {
                continue;
            }

            var reports = company.Filings
                .Where(f => period.ReceiptNumbers.Contains(f.RceptNo))
                .OrderBy(f => f.Filed)
                .ThenBy(f => f.RceptNo, StringComparer.Ordinal)
                .ToList();
            var filed = PointInTime.ValuesFiled(reports, answer.RceptNo);
            if (filed is not { FromCorrection: true })
            {
                continue;
            }

            var end = new DateOnly(period.EndYear, period.EndMonth, DateTime.DaysInMonth(period.EndYear, period.EndMonth));
            foreach (var report in reports)
            {
                if (report.Filed >= filed.Value.Filed)
                {
                    break;
                }

                targets.Add(new Target(period, end, answer.Year, answer.FsDiv, filed.Value.Filed, report));
            }
        }

        return targets;
    }

    public async Task<int> RunAsync(DateOnly today, CancellationToken ct)
    {
        var inv = CultureInfo.InvariantCulture;
        var companies = DartFinancialStatements.ReadCompanies(store);
        _missing = ReadMissing();

        var targets = new List<Target>();
        var noList = 0;
        foreach (var company in companies)
        {
            if (company.Filings is null)
            {
                noList++;
                continue;
            }

            var periods = DartFinancialStatements.PeriodsOf(company.CorpCode, company.AccMt, company.Filings, today);
            targets.AddRange(TargetsOf(store, company, periods));
        }

        var decided = targets.Count(t => store.Exists(XbrlFile(t.Period.CorpCode, t.Version.RceptNo)) || _missing.ContainsKey(MissingKey(t)));
        output.WriteLine(string.Create(inv,
            $"DART 정정 전 원래 제출본 XBRL 받기 (P2): 회사 {companies.Count:N0}개, 대상 판 {targets.Count:N0}개 가운데 이미 받았거나 파일 없음 {decided:N0}개, 남은 {targets.Count - decided:N0}개. 오늘 몫 {budget.Remaining(MfApi.Dart):N0}건 남음."));

        var results = new List<VersionResult>(targets.Count);
        foreach (var target in targets)
        {
            results.Add(await VersionAsync(target, ct).ConfigureAwait(false));
        }

        SaveMissing();
        var report = Report(companies.Count, noList, results);
        store.WriteAtomic(ReportPath, Encoding.UTF8.GetBytes(report.Markdown));
        store.WriteAtomic(UnreadablePath, Encoding.UTF8.GetBytes(UnreadableList(results)));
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

        output.WriteLine("DART: 정정 전 원래 제출본 XBRL을 다 받았습니다 (받을 수 있는 것은). 다음은 'stonk-research mf-history filings'.");
        return BacktestCommandLine.ExitOk;
    }

    private static string MissingKey(Target t) => $"orig/{t.Version.RceptNo}/{t.Period.ReprtCode}";

    private async Task<VersionResult> VersionAsync(Target target, CancellationToken ct)
    {
        var corp = target.Period.CorpCode;
        var rceptNo = target.Version.RceptNo;
        var xbrl = await FileAsync(
            XbrlFile(corp, rceptNo),
            MissingKey(target),
            [new("rcept_no", rceptNo), new("reprt_code", target.Period.ReprtCode)],
            ct).ConfigureAwait(false);

        var answerFile = AnswerFile(corp, rceptNo);
        if (xbrl.Body is not null)
        {
            var reading = DartOldParser.ReadXbrl(xbrl.Body, target.End, target.Period.ReprtCode);
            if (reading.Chosen is { } statements)
            {
                store.WriteGzipAtomic(
                    answerFile,
                    DartOldParser.ToAnswer(corp, rceptNo, target.BsnsYear, SourceOrigXbrl, statements, commonShares: null, commonSharesFrom: null, reprtCode: target.Period.ReprtCode));
                return new VersionResult(target, Outcome.Xbrl, statements.FsDiv, statements.Currency, null);
            }

            if (store.Exists(answerFile))
            {
                File.Delete(store.PathOf(answerFile));
            }

            return new VersionResult(target, Outcome.Unreadable, null, null, reading.Problem);
        }

        if (store.Exists(answerFile))
        {
            File.Delete(store.PathOf(answerFile));
        }

        return new VersionResult(target, xbrl.Pending ? Outcome.Pending : Outcome.NoFile, null, null, null);
    }

    private sealed record FileResult(byte[]? Body, bool Missing, bool Pending);

    private async Task<FileResult> FileAsync(string file, string missingKey, IReadOnlyList<KeyValuePair<string, string>> query, CancellationToken ct)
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

        var answer = await client.GetAsync("fnlttXbrl.xml", query, ct).ConfigureAwait(false);
        switch (answer.Outcome)
        {
            case DartOutcome.Ok when answer.Body is { Length: >= 2 } zip && zip[0] == (byte)'P' && zip[1] == (byte)'K':
                store.WriteAtomic(file, zip);
                return new FileResult(zip, false, false);
            case DartOutcome.Ok:
                _failures.Add($"fnlttXbrl.xml {missingKey}: ZIP이 아닌 정상 응답");
                return new FileResult(null, false, true);
            case DartOutcome.NoFile or DartOutcome.NoData:
                _missing[missingKey] = answer.Outcome == DartOutcome.NoFile ? "014" : "013";
                return new FileResult(null, true, false);
            case DartOutcome.Failed:
                _failures.Add($"fnlttXbrl.xml {missingKey} ({answer.Message})");
                output.WriteLine($"  fnlttXbrl.xml {missingKey}: 받지 못함 ({answer.Message}). 다음 실행에서 다시 합니다.");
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

    // ---- report ----

    private sealed record ReportText(string Markdown, IReadOnlyList<string> Console);

    private ReportText Report(int companies, int noList, List<VersionResult> results)
    {
        var inv = CultureInfo.InvariantCulture;
        var periods = results.GroupBy(r => (r.Target.Period.CorpCode, r.Target.End, r.Target.Period.ReprtCode)).ToList();
        var recoveredPeriods = periods.Count(g => g.Any(r => r.Outcome == Outcome.Xbrl));
        var xbrl = results.Count(r => r.Outcome == Outcome.Xbrl);
        var unreadable = results.Where(r => r.Outcome == Outcome.Unreadable).ToList();
        var noFile = results.Count(r => r.Outcome == Outcome.NoFile);
        var pending = results.Count(r => r.Outcome == Outcome.Pending);
        var fsSame = results.Count(r => r.Outcome == Outcome.Xbrl && r.FsDiv == r.Target.ApiFsDiv);
        var fsDiff = results.Count(r => r.Outcome == Outcome.Xbrl && r.FsDiv != r.Target.ApiFsDiv);
        var nonKrw = results.Count(r => r.Outcome == Outcome.Xbrl && r.Currency is not (null or "KRW"));
        var (files, bytes) = Size();

        var console = new List<string>
        {
            string.Create(inv, $"  이번 실행에서 부른 수: {client.Calls:N0}건. 오늘({budget.Day:yyyy-MM-dd}) {budget.Used(MfApi.Dart):N0} / {budget.Limit(MfApi.Dart):N0}건 씀."),
            string.Create(inv, $"  정정 기간 {periods.Count:N0}개 가운데 정정 전 XBRL 확보 {recoveredPeriods:N0}개; 판 {results.Count:N0}개: XBRL 읽음 {xbrl:N0}, 못 읽음 {unreadable.Count:N0}, 파일 없음 {noFile:N0}, 아직 {pending:N0}"),
            string.Create(inv, $"  연결·별도 일치 {fsSame:N0}, 다름 {fsDiff:N0}, 원화 아님 {nonKrw:N0}; 공시검색 없는 회사 {noList:N0}개"),
            pending == 0 ? "  남은 것: 없음" : string.Create(inv, $"  남은 판 {pending:N0}개 (판마다 1건)")
        };

        var md = new StringBuilder();
        md.AppendLine("# DART 정정 전 원래 제출본 XBRL 받기 보고서 (`fetch --dart-orig`, P2)");
        md.AppendLine();
        md.AppendLine("> 출처: 금융감독원 전자공시시스템 OpenDART (재무제표 원본파일 XBRL). 이 파일과 원본은 연구용 PC에만 둡니다 (docs/magic-formula-history.md, 1·2).");
        md.AppendLine();
        md.AppendLine(inv, $"- 회사: {companies:N0}개 (`state/symbol-map.json`에서 이은 회사), 2015 회계연도 이후 정정본 값 기간의 이전 제출본");
        md.AppendLine(inv, $"- 이번 실행에서 부른 수: {client.Calls:N0}건; 오늘({budget.Day:yyyy-MM-dd}, 한국 날짜) {budget.Used(MfApi.Dart):N0} / {budget.Limit(MfApi.Dart):N0}건 씀");
        md.AppendLine(inv, $"- 원본 `raw/dart/orig/`: 파일 {files:N0}개, {bytes / 1024.0 / 1024.0:N1}MB");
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
        md.AppendLine("| | 수 |");
        md.AppendLine("| --- | --- |");
        md.AppendLine(inv, $"| 공시검색이 다 없는 회사 | {noList:N0} |");
        md.AppendLine(inv, $"| 대상 정정 기간 (정정 접수일이 원래 보고서보다 뒤인 기간) | {periods.Count:N0} |");
        md.AppendLine(inv, $"| — 정정 전 XBRL을 하나 이상 읽은 기간 | {recoveredPeriods:N0} |");
        md.AppendLine(inv, $"| 대상 이전 판 (정정 접수일보다 앞선 접수분) | {results.Count:N0} |");
        md.AppendLine(inv, $"| — XBRL로 읽음 | {xbrl:N0} |");
        md.AppendLine(inv, $"| — 파일은 있으나 못 읽음 | {unreadable.Count:N0} |");
        md.AppendLine(inv, $"| — 파일 없음 (`013`/`014`) | {noFile:N0} |");
        md.AppendLine(inv, $"| — 아직 받지 않음 | {pending:N0} |");
        md.AppendLine(inv, $"| 정정본 API 답과 연결·별도 일치 / 다름 | {fsSame:N0} / {fsDiff:N0} |");
        md.AppendLine(inv, $"| 원화가 아닌 XBRL (`NotKrw`로 처리) | {nonKrw:N0} |");
        md.AppendLine();

        md.AppendLine("## 연도별");
        md.AppendLine();
        md.AppendLine("| 연도 | 대상 기간 | 복구 기간 | 판 | XBRL 읽음 | 못 읽음 | 파일 없음 | 아직 |");
        md.AppendLine("| --- | --- | --- | --- | --- | --- | --- | --- |");
        foreach (var year in periods.GroupBy(g => g.Key.End.Year).OrderBy(g => g.Key))
        {
            var all = year.SelectMany(g => g).ToList();
            md.AppendLine(inv,
                $"| {year.Key} | {year.Count():N0} | {year.Count(g => g.Any(r => r.Outcome == Outcome.Xbrl)):N0} | {all.Count:N0} | {all.Count(r => r.Outcome == Outcome.Xbrl):N0} | {all.Count(r => r.Outcome == Outcome.Unreadable):N0} | {all.Count(r => r.Outcome == Outcome.NoFile):N0} | {all.Count(r => r.Outcome == Outcome.Pending):N0} |");
        }

        md.AppendLine();
        md.AppendLine("## 보고서 종류별");
        md.AppendLine();
        md.AppendLine("| 보고서 종류 | 대상 판 | XBRL 읽음 | 못 읽음 | 파일 없음 | 아직 |");
        md.AppendLine("| --- | --- | --- | --- | --- | --- |");
        foreach (var code in new[] { "11013", "11012", "11014", "11011" })
        {
            var subset = results.Where(r => r.Target.Period.ReprtCode == code).ToList();
            md.AppendLine(inv,
                $"| {DartFinancialStatements.ReprtName(code)} (`{code}`) | {subset.Count:N0} | {subset.Count(r => r.Outcome == Outcome.Xbrl):N0} | {subset.Count(r => r.Outcome == Outcome.Unreadable):N0} | {subset.Count(r => r.Outcome == Outcome.NoFile):N0} | {subset.Count(r => r.Outcome == Outcome.Pending):N0} |");
        }

        md.AppendLine();
        if (unreadable.Count > 0)
        {
            md.AppendLine("## 못 읽은 판의 까닭별 수");
            md.AppendLine();
            md.AppendLine(inv, $"못 읽은 판 {unreadable.Count:N0}개 모두. 고유번호·접수번호 목록은 `{UnreadablePath}`에 있습니다 (비공개 자료에만 붙임).");
            md.AppendLine();
            md.AppendLine("| 까닭 | 수 |");
            md.AppendLine("| --- | --- |");
            foreach (var g in unreadable.GroupBy(r => r.Problem ?? "-").OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal))
            {
                md.AppendLine(inv, $"| {Cell(g.Key)} | {g.Count():N0} |");
            }

            md.AppendLine();
        }

        return new ReportText(md.ToString(), console);
    }

    private static string UnreadableList(List<VersionResult> results)
    {
        var sb = new StringBuilder();
        sb.Append("corp_code\tperiod_end\treprt_code\trcept_no\treport\tfiled\treason\n");
        foreach (var r in results.Where(r => r.Outcome == Outcome.Unreadable))
        {
            sb.Append(CultureInfo.InvariantCulture,
                $"{r.Target.Period.CorpCode}\t{r.Target.End:yyyy.MM}\t{r.Target.Period.ReprtCode}\t{r.Target.Version.RceptNo}\t{Tsv(r.Target.Version.ReportName)}\t{r.Target.Version.Filed:yyyy-MM-dd}\t{Tsv(r.Problem ?? "-")}\n");
        }

        return sb.ToString();
    }

    private (int Files, long Bytes) Size()
    {
        var folder = store.PathOf(Path.Combine(MfHistoryStore.Raw, "dart", "orig"));
        if (!Directory.Exists(folder))
        {
            return (0, 0);
        }

        var files = Directory.EnumerateFiles(folder, "*.zip", SearchOption.AllDirectories).Where(f => !AtomicFile.IsTemporary(f)).ToList();
        return (files.Count, files.Sum(f => new FileInfo(f).Length));
    }

    private static string Tsv(string text) => text.Replace('\t', ' ').ReplaceLineEndings(" ");

    private static string Cell(string text) => text.Replace("|", "/", StringComparison.Ordinal).ReplaceLineEndings(" ");
}
