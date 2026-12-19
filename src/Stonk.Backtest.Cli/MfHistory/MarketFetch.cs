using System.Globalization;
using System.Text;
using System.Text.Json;
using Stonk.Core.MarketData;

namespace Stonk.Backtest.Cli.MfHistory;

/// <summary>
/// <c>mf-history fetch --datago</c> (docs/magic-formula-history.md, 4 and 9 step 2): for every weekday in the
/// range, the stock prices and the listed items of that day from data.go.kr into <c>raw/datago/</c>, as
/// received (gzip). What to fetch is always worked out again as "the files that should be there − the files
/// that are there", so a run that stops anywhere (today's share, an error, Ctrl+C) is picked up by the next
/// one. A day whose price answer has no rows is a closed day: its listed items are not fetched. An empty
/// answer for a day within <see cref="RecentDays"/> of today is not written, because it may simply not be
/// out yet. At the end it writes <c>reports/datago-fetch.md</c> with U (companies at or above 500 billion
/// won on any day in the range) and the raw size.
/// </summary>
public sealed class MarketFetch(MfHistoryStore store, DataGoClient client, DailyBudget budget, TextWriter output)
{
    public const string SummaryPath = "derived/market-days.json";
    public const string ReportPath = "reports/datago-fetch.md";

    /// <summary>An empty answer this close to today may be "not out yet", not "closed" (it comes a business day late, after 13:00).</summary>
    public const int RecentDays = 7;

    /// <summary>The first day with Toss minute bars, and so the first day of the history (decided 2026-12-19).</summary>
    public static readonly DateOnly DefaultFrom = new(2022, 11, 23);

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public static DateOnly KoreanToday(TimeProvider time) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(time.GetUtcNow(), MarketTimeZone.Seoul).DateTime);

    /// <summary>
    /// The newest day worth asking for: data comes "a business day after the day, from 13:00" (user guide 0.2),
    /// so yesterday from 13:00 (Korean time), else the day before. A day not out yet answers empty and is asked again.
    /// </summary>
    public static DateOnly LatestAvailable(TimeProvider time)
    {
        var now = TimeZoneInfo.ConvertTime(time.GetUtcNow(), MarketTimeZone.Seoul);
        var today = DateOnly.FromDateTime(now.DateTime);
        return now.Hour >= 13 ? today.AddDays(-1) : today.AddDays(-2);
    }

    public async Task<int> RunAsync(DateOnly from, DateOnly to, DateOnly today, CancellationToken ct)
    {
        var days = new SortedDictionary<string, MarketDay>(LoadSummaries(), StringComparer.Ordinal);
        var weekdays = Weekdays(from, to).ToList();
        var notOutYet = new List<DateOnly>();
        var failedDays = new List<DateOnly>();
        DataGoAnswer? stop = null;
        var newSinceSave = 0;

        output.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"data.go.kr 받기: {from:yyyy-MM-dd} ~ {to:yyyy-MM-dd}, 평일 {weekdays.Count:N0}일. 오늘 몫 {budget.Remaining(MfApi.DataGo):N0}건 남음."));

        try
        {
            foreach (var day in weekdays)
            {
                var key = Key(day);
                if (days.TryGetValue(key, out var known) && known.Version == MarketDay.CurrentVersion && HasAllRaw(day, known.Closed))
                {
                    continue;
                }

                days.Remove(key);
                var result = await FetchDayAsync(day, today, ct).ConfigureAwait(false);
                if (result.Status == DayStatus.Done)
                {
                    days[key] = result.Day!;
                    if (++newSinceSave >= 50)
                    {
                        SaveSummaries(days);
                        newSinceSave = 0;
                    }
                }
                else if (result.Status == DayStatus.NotOutYet)
                {
                    notOutYet.Add(day);
                }
                else if (result.Status == DayStatus.Failed)
                {
                    failedDays.Add(day);
                    output.WriteLine($"  {day:yyyy-MM-dd}: 받지 못함 ({result.Stop!.Message}). 다음 실행에서 다시 합니다.");
                }
                else
                {
                    stop = result.Stop;
                    break;
                }
            }
        }
        finally
        {
            SaveSummaries(days); // also on Ctrl+C: what was fetched is kept
        }

        var got = weekdays.Where(d => days.ContainsKey(Key(d))).Select(d => (Day: d, Summary: days[Key(d)])).ToList();
        var missing = weekdays.Count - got.Count;
        var report = Report(from, to, weekdays.Count, got, missing, notOutYet, failedDays, stop);
        store.WriteAtomic(ReportPath, Encoding.UTF8.GetBytes(report.Markdown));
        foreach (var line in report.Console)
        {
            output.WriteLine(line);
        }

        output.WriteLine($"보고서: {store.PathOf(ReportPath)}");

        switch (stop?.Outcome)
        {
            case DataGoOutcome.NoShareLeft:
                output.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"data.go.kr: 오늘 몫 {budget.Limit(MfApi.DataGo):N0}건을 다 썼습니다. 남은 {missing:N0}일은 내일 같은 명령으로 이어 받습니다."));
                return BacktestCommandLine.ExitOk;
            case DataGoOutcome.LimitReached:
                budget.MarkStoppedByProvider(MfApi.DataGo);
                output.WriteLine($"data.go.kr가 오늘의 호출 한도로 거절했습니다 ({stop.Message}). 오늘은 더 부르지 않습니다. 내일 같은 명령으로 이어 받습니다.");
                return BacktestCommandLine.ExitOk;
            case DataGoOutcome.KeyRefused:
                output.WriteLine($"data.go.kr가 키를 받지 않았습니다 ({stop.Message}). 키 파일의 키(디코딩 키)와 두 API의 활용 신청이 승인됐는지 확인하십시오.");
                return BacktestCommandLine.ExitFailed;
            case DataGoOutcome.GaveUp:
                output.WriteLine($"data.go.kr 호출이 {DataGoClient.GiveUpAfter}번 잇달아 실패해 오늘은 그만둡니다 (마지막: {stop.Message}).");
                return BacktestCommandLine.ExitFailed;
            case DataGoOutcome.Unexpected:
                output.WriteLine($"data.go.kr가 이 도구가 모르는 답을 했습니다 ({stop.Message}). 멈춥니다. 받은 것은 그대로 두었습니다.");
                return BacktestCommandLine.ExitFailed;
        }

        if (failedDays.Count > 0)
        {
            return BacktestCommandLine.ExitFailed;
        }

        output.WriteLine(missing == 0
            ? "data.go.kr: 범위의 모든 날을 받았습니다."
            : $"data.go.kr: 아직 나오지 않은 최근 날 {notOutYet.Count}일은 다음 실행에서 다시 묻습니다.");
        return BacktestCommandLine.ExitOk;
    }

    private enum DayStatus
    {
        Done,
        NotOutYet,
        Failed,
        Stop
    }

    private sealed record DayResult(DayStatus Status, MarketDay? Day = null, DataGoAnswer? Stop = null);

    private async Task<DayResult> FetchDayAsync(DateOnly day, DateOnly today, CancellationToken ct)
    {
        var recent = day > today.AddDays(-RecentDays);
        var bodies = new Dictionary<DataGoApi, byte[]>();
        foreach (var api in DataGoApi.All)
        {
            if (api == DataGoApi.ListedInfo && DataGoRows.Count(bodies[DataGoApi.StockPrice]) == 0)
            {
                return new DayResult(DayStatus.Done, MarketDay.ClosedDay(bodies[DataGoApi.StockPrice].Length));
            }

            var path = api.RawPath(day);
            if (store.Exists(path))
            {
                bodies[api] = store.ReadGzip(path);
                continue;
            }

            var answer = await client.GetAsync(api, day, ct).ConfigureAwait(false);
            switch (answer.Outcome)
            {
                case DataGoOutcome.Rows when answer.RowCount == 0 && recent:
                    return new DayResult(DayStatus.NotOutYet);
                case DataGoOutcome.Rows:
                    store.WriteGzipAtomic(path, answer.Body);
                    bodies[api] = answer.Body!;
                    break;
                case DataGoOutcome.Failed:
                    return new DayResult(DayStatus.Failed, Stop: answer);
                default:
                    return new DayResult(DayStatus.Stop, Stop: answer);
            }
        }

        return new DayResult(DayStatus.Done, MarketDay.Read(bodies[DataGoApi.StockPrice], bodies[DataGoApi.ListedInfo]));
    }

    private bool HasAllRaw(DateOnly day, bool closed) =>
        DataGoApi.All.Where(a => a == DataGoApi.StockPrice || !closed).All(a => store.Exists(a.RawPath(day)));

    private static IEnumerable<DateOnly> Weekdays(DateOnly from, DateOnly to)
    {
        for (var d = from; d <= to; d = d.AddDays(1))
        {
            if (d.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday))
            {
                yield return d;
            }
        }
    }

    private static string Key(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>The summaries are derived: a file that cannot be read is rebuilt from raw, not an error.</summary>
    private Dictionary<string, MarketDay> LoadSummaries()
    {
        var summaries = ReadSummaries(store);
        if (summaries is null)
        {
            output.WriteLine($"'{store.PathOf(SummaryPath)}'를 읽을 수 없어 받아 둔 원본에서 다시 만듭니다 (다시 받지 않습니다).");
        }

        return summaries ?? [];
    }

    /// <summary><c>derived/market-days.json</c> by day (<c>yyyy-MM-dd</c>): empty when not there yet, null when it cannot be read.</summary>
    public static Dictionary<string, MarketDay>? ReadSummaries(MfHistoryStore store)
    {
        var path = store.PathOf(SummaryPath);
        if (!File.Exists(path))
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, MarketDay>>(File.ReadAllBytes(path), JsonOptions) ?? [];
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private void SaveSummaries(SortedDictionary<string, MarketDay> days) =>
        store.WriteAtomic(SummaryPath, JsonSerializer.SerializeToUtf8Bytes(days, JsonOptions));

    private sealed record ReportText(string Markdown, IReadOnlyList<string> Console);

    private ReportText Report(
        DateOnly from,
        DateOnly to,
        int weekdayCount,
        List<(DateOnly Day, MarketDay Summary)> got,
        int missing,
        List<DateOnly> notOutYet,
        List<DateOnly> failedDays,
        DataGoAnswer? stop)
    {
        var inv = CultureInfo.InvariantCulture;
        var trading = got.Where(x => !x.Summary.Closed).ToList();
        var closed = got.Count - trading.Count;
        var u = trading.SelectMany(x => x.Summary.BigCommons).ToHashSet(StringComparer.Ordinal);
        var foreign = trading.SelectMany(x => x.Summary.BigForeign).ToHashSet(StringComparer.Ordinal);
        var unknown = trading.SelectMany(x => x.Summary.BigUnknown).ToHashSet(StringComparer.Ordinal);

        // Companies in U with no price on the last trading day: delisted (or renumbered) since. If the answers hold
        // the day's listing as it was, this is not zero over four years; zero would mean survivors only.
        var gone = 0;
        if (trading.Count > 0)
        {
            var lastCodes = MarketDay.PricedCodes(store.ReadGzip(DataGoApi.StockPrice.RawPath(trading[^1].Day)));
            gone = u.Count(c => !lastCodes.Contains(c));
        }

        var (rawFiles, rawCompressed) = RawOnDisk();
        var rawPlain = got.Sum(x => x.Summary.RawBytes);

        var console = new List<string>
        {
            string.Create(inv, $"  이번 실행에서 부른 수: {client.Calls:N0}건. 오늘({budget.Day:yyyy-MM-dd}) {budget.Used(MfApi.DataGo):N0} / {budget.Limit(MfApi.DataGo):N0}건 씀."),
            string.Create(inv, $"  받은 날: {got.Count:N0} / {weekdayCount:N0}일 (거래일 {trading.Count:N0}, 휴장일 {closed:N0}). 남은 날 {missing:N0}일."),
            string.Create(inv,
                $"  U (기간 안 어느 거래일에라도 보통주 시가총액 5,000억 원 이상인 회사): {u.Count:N0}개{(missing > 0 ? " (받은 날까지만 센 것)" : string.Empty)}, 그 가운데 마지막 거래일에 시세가 없는 회사 {gone:N0}개"),
            string.Create(inv, $"  원본 크기 (raw/datago): 파일 {rawFiles:N0}개, 압축 {Megabytes(rawCompressed)}, 풀면 {Megabytes(rawPlain)}")
        };

        var md = new StringBuilder();
        md.AppendLine("# data.go.kr 받기 보고서");
        md.AppendLine();
        md.AppendLine("> 출처: 금융위원회, 「금융위원회_주식시세정보」·「금융위원회_KRX상장종목정보」(공공데이터포털, 공공누리 제1유형). 이 파일과 원본은 연구용 PC에만 둡니다 (docs/magic-formula-history.md, 1).");
        md.AppendLine();
        md.AppendLine(inv, $"- 범위: {from:yyyy-MM-dd} ~ {to:yyyy-MM-dd}, 평일 {weekdayCount:N0}일");
        md.AppendLine(inv, $"- 받은 날: {got.Count:N0}일 (거래일 {trading.Count:N0}, 휴장일 {closed:N0}), 남은 날 {missing:N0}일");
        if (notOutYet.Count > 0)
        {
            md.AppendLine(inv, $"- 아직 나오지 않은 최근 날 (빈 답, {RecentDays}일 안): {string.Join(", ", notOutYet.Select(Key))}");
        }

        if (failedDays.Count > 0)
        {
            md.AppendLine(inv, $"- 받지 못한 날 (다음 실행에서 다시): {string.Join(", ", failedDays.Select(Key))}");
        }

        if (stop is not null)
        {
            md.AppendLine(inv, $"- 멈춘 까닭: {stop.Outcome} {stop.Message}");
        }

        md.AppendLine(inv, $"- 이번 실행에서 부른 수: {client.Calls:N0}건; 오늘({budget.Day:yyyy-MM-dd}, 한국 날짜) {budget.Used(MfApi.DataGo):N0} / {budget.Limit(MfApi.DataGo):N0}건 씀");
        md.AppendLine();
        md.AppendLine("## U: 기간 안 5,000억 원 이상 회사 수");
        md.AppendLine();
        md.AppendLine("받은 거래일 가운데 어느 하루라도 코스피·코스닥 보통주(그날의 상장종목정보에 있고 ISIN이 `KR`로 시작; 상장종목정보는 우선주를 주지 않음)의 그날 시가총액(`mrktTotAmt`)이 5,000억 원 이상이었던 종목의 수입니다. DART를 받을 회사가 이것입니다 (docs/magic-formula-history.md, 4).");
        md.AppendLine();
        md.AppendLine("| | 수 |");
        md.AppendLine("| --- | --- |");
        md.AppendLine(inv, $"| **U** | **{u.Count:N0}** |");
        md.AppendLine(inv, $"| U 가운데 마지막 거래일에 시세가 없는 회사 (그사이 상장폐지 등; 0이면 지난날에도 오늘 살아 있는 종목만 준다는 뜻이라 살펴볼 것) | {gone:N0} |");
        md.AppendLine(inv, $"| 5,000억 원 이상이었던 외국 회사 (ISIN이 `KR`가 아님, U에 넣지 않음, 네이버 목록과 견주어 정함) | {foreign.Count:N0} |");
        md.AppendLine(inv, $"| 5,000억 원 이상이었지만 상장종목정보에 없고 코드가 0으로 끝나는 코드 (종류를 모름) | {unknown.Count:N0} |");
        if (trading.Count > 0)
        {
            var fewest = trading.MinBy(x => x.Summary.BigCommons.Length);
            var most = trading.MaxBy(x => x.Summary.BigCommons.Length);
            var last = trading[^1];
            md.AppendLine(inv, $"| 하루의 5,000억 원 이상 보통주 수: 가장 적은 날 {Key(fewest.Day)} | {fewest.Summary.BigCommons.Length:N0} |");
            md.AppendLine(inv, $"| 가장 많은 날 {Key(most.Day)} | {most.Summary.BigCommons.Length:N0} |");
            md.AppendLine(inv, $"| 마지막 날 {Key(last.Day)} | {last.Summary.BigCommons.Length:N0} |");
        }

        md.AppendLine();
        md.AppendLine("## 원본 크기");
        md.AppendLine();
        md.AppendLine("| | 크기 |");
        md.AppendLine("| --- | --- |");
        md.AppendLine(inv, $"| `raw/datago/` 파일 수 | {rawFiles:N0} |");
        md.AppendLine(inv, $"| 압축 (디스크) | {Megabytes(rawCompressed)} ({rawCompressed:N0}바이트) |");
        md.AppendLine(inv, $"| 풀면 (받은 날의 답 합) | {Megabytes(rawPlain)} ({rawPlain:N0}바이트) |");
        if (trading.Count > 0)
        {
            md.AppendLine(inv, $"| 거래일 하루 평균 (압축 전) | {Megabytes(trading.Sum(x => x.Summary.RawBytes) / trading.Count)} |");
            md.AppendLine(inv, $"| 거래일 하루 평균 행 수: 코스피 / 코스닥 / 코넥스 / 상장종목정보 | {trading.Average(x => x.Summary.KospiRows):N0} / {trading.Average(x => x.Summary.KosdaqRows):N0} / {trading.Average(x => x.Summary.KonexRows):N0} / {trading.Average(x => x.Summary.ListedRows):N0} |");
        }

        md.AppendLine();
        md.AppendLine("## 살펴볼 날");
        md.AppendLine();
        var odd = new List<string>();
        foreach (var (day, s) in trading)
        {
            if (s.KospiRows == 0 || s.KosdaqRows == 0 || s.ListedRows == 0)
            {
                odd.Add(string.Create(inv, $"- {Key(day)}: 한 시장이나 상장종목정보가 비어 있음 (코스피 {s.KospiRows}, 코스닥 {s.KosdaqRows}, 상장종목정보 {s.ListedRows})"));
            }
        }

        for (var i = 1; i < trading.Count; i++)
        {
            var (before, after) = (trading[i - 1].Summary.Rows, trading[i].Summary.Rows);
            if (before > 0 && Math.Abs(after - before) > before * 0.05)
            {
                odd.Add(string.Create(inv, $"- {Key(trading[i].Day)}: 코스피·코스닥 종목 수가 앞 거래일 {before}에서 {after}로 5% 넘게 바뀜"));
            }
        }

        md.AppendLine(odd.Count == 0 ? "없음." : string.Join(Environment.NewLine, odd.Take(50)));
        if (odd.Count > 50)
        {
            md.AppendLine(inv, $"- … 그 밖에 {odd.Count - 50}개");
        }

        console.Add(odd.Count == 0 ? "  살펴볼 날: 없음" : string.Create(inv, $"  살펴볼 날: {odd.Count}개 (보고서에)"));
        return new ReportText(md.ToString(), console);
    }

    private (int Files, long Bytes) RawOnDisk()
    {
        var folder = store.PathOf(Path.Combine(MfHistoryStore.Raw, "datago"));
        if (!Directory.Exists(folder))
        {
            return (0, 0);
        }

        var files = Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Where(f => !AtomicFile.IsTemporary(f)).ToList();
        return (files.Count, files.Sum(f => new FileInfo(f).Length));
    }

    private static string Megabytes(long bytes) =>
        string.Create(CultureInfo.InvariantCulture, $"{bytes / 1024.0 / 1024.0:N1}MB");
}
