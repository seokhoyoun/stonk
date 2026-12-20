using System.Globalization;
using System.Text;
using Stonk.Backtest.Data;
using Stonk.Core.MarketData;
using Stonk.Core.Models;

namespace Stonk.Backtest.Cli.MfHistory;

/// <summary>
/// <c>mf-history bars-coverage</c> (docs/magic-formula-history.md, 7 and 9, step 12): for every (symbol, day) the
/// backtest looks for with <c>--feed-history feeds/</c> (the same <see cref="WatchedPairs"/> as <c>bars-request</c>),
/// whether the price folder has its bars and, if not, why, from the server's status file (<see cref="ExtraStatus"/>).
/// Writes <c>reports/bars-coverage.md</c>. Reads only; calls nothing.
/// </summary>
public sealed class BarsCoverage(MfHistoryStore store, MinuteBarStore bars, ExtraStatus? status, string statusPath, TextWriter output)
{
    public const string ReportPath = "reports/bars-coverage.md";

    /// <summary>Where a watched pair stands. The order is the order of the report.</summary>
    public enum Kind
    {
        /// <summary>The bars came with the server's daily archive.</summary>
        InDaily,

        /// <summary>The bars came with an extra archive (the day's <c>import.json</c> says so).</summary>
        Extra,

        /// <summary>data.go.kr gave no trading volume that day: no bars is right.</summary>
        Halted,

        /// <summary>The server asked; the broker had no regular-session bar that day.</summary>
        NoBars,

        /// <summary>The server asked; the broker does not know the symbol.</summary>
        UnknownSymbol,

        /// <summary>The server fetched it, but it is not in the price folder (not synced yet, no close, or the close did not match).</summary>
        FetchedNotAdded,

        /// <summary>
        /// The server fetched it, on a day whose session ends after 15:30 (a CSAT day, <see cref="KrxSessionDays"/>), and
        /// it is not in the price folder: the server keeps 09:00~15:30 only, so its file has no closing bar and sync
        /// does not add it. It needs the server to fetch the day again to the close.
        /// </summary>
        FetchedNoClosingBar,

        /// <summary>The server's own recording has it: the daily archive brings it (not synced yet).</summary>
        OnServer,

        /// <summary>The server failed five times. A new list asks again.</summary>
        Failed,

        /// <summary>No answer yet: the server is still fetching, or the pair was in no list.</summary>
        Pending
    }

    public static string Label(Kind kind) => kind switch
    {
        Kind.InDaily => "하루 묶음에 있음",
        Kind.Extra => "받아서 더함 (더하는 묶음)",
        Kind.Halted => "거래정지 (그날 거래량 0, 봉이 없는 것이 맞음)",
        Kind.NoBars => "토스에 없음: 봉 없음 (그날 정규장 봉이 하나도 없다는 답)",
        Kind.UnknownSymbol => "토스에 없음: 없는 종목 (상장폐지 등)",
        Kind.FetchedNotAdded => "남음: 서버가 받았지만 아직 더하지 않음 (sync 전, 종가 없음이나 어긋남)",
        Kind.FetchedNoClosingBar => "남음: 서버가 받았지만 마감 봉이 없음 (16:30에 끝난 수능 날, 예전 서버가 15:30까지만 받음)",
        Kind.OnServer => "남음: 서버의 하루 묶음에 있음 (sync 전)",
        Kind.Failed => "남음: 서버가 받지 못함 (다섯 번 실패, 새 목록에서 다시)",
        _ => "남음: 아직 (서버가 받는 중이거나 목록에 없었음)"
    };

    public static bool Remaining(Kind kind) => kind is Kind.FetchedNotAdded or Kind.FetchedNoClosingBar or Kind.OnServer or Kind.Failed or Kind.Pending;

    /// <summary>The counts of the last run (tests).</summary>
    public IReadOnlyDictionary<Kind, int>? LastCounts { get; private set; }

    /// <summary>Of the pairs with bars on a day that closes after 15:30, those whose file stops before the closing bar (the last run, tests).</summary>
    public (int Pairs, int NoClosingBar) LastLateClose { get; private set; }

    public async Task<int> RunAsync(int topN, DateOnly? from, DateOnly? to, TimeProvider time, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(time);
        var today = BarRequestFile.KoreanToday(time);
        var pairs = await WatchedPairs.LoadAsync(store, topN, from, to, today, cancellationToken).ConfigureAwait(false);

        var byKind = Enum.GetValues<Kind>().ToDictionary(k => k, _ => new SortedDictionary<string, List<DateOnly>>(StringComparer.Ordinal));
        var lateClosePairs = 0;
        var lateCloseCut = new SortedDictionary<string, List<DateOnly>>(StringComparer.Ordinal);
        foreach (var (day, symbols) in pairs.Watched)
        {
            IReadOnlySet<string>? extras = null;
            var hours = KrxSessionDays.For(day);
            foreach (var symbol in symbols)
            {
                var kind = Classify(day, symbol, pairs, ref extras);
                if (hours.ClosesLate && kind is Kind.InDaily or Kind.Extra)
                {
                    lateClosePairs++;
                    var content = bars.TryRead(day, symbol);
                    var closing = content is null ? null : ExtraArchiveImporter.ClosingBar(content.Bars, hours);
                    if (closing is null || closing.Time < hours.Close.AddMinutes(-1))
                    {
                        if (!lateCloseCut.TryGetValue(symbol, out var cut))
                        {
                            lateCloseCut[symbol] = cut = [];
                        }

                        cut.Add(day);
                    }
                }

                var list = byKind[kind];
                if (!list.TryGetValue(symbol, out var dates))
                {
                    list[symbol] = dates = [];
                }

                dates.Add(day);
            }
        }

        var counts = byKind.ToDictionary(kv => kv.Key, kv => kv.Value.Values.Sum(d => d.Count));
        var total = pairs.Count;
        var remaining = counts.Where(kv => Remaining(kv.Key)).Sum(kv => kv.Value);
        var inv = CultureInfo.InvariantCulture;
        var session = new RiskConfig().MarketSession;
        var now = TimeZoneInfo.ConvertTime(time.GetUtcNow(), MarketTimeZone.Resolve(session.TimeZoneId));
        var range = pairs.Watched.Count == 0
            ? "없음"
            : string.Create(inv, $"{pairs.Watched[0].Day:yyyy-MM-dd}~{pairs.Watched[^1].Day:yyyy-MM-dd}");

        var report = new StringBuilder();
        report.AppendLine("# 상위 종목·날의 분봉이 있는지 (bars-coverage)");
        report.AppendLine();
        report.AppendLine(string.Create(inv, $"- 만든 때: {now:yyyy-MM-dd HH:mm} (한국 시간). `stonk-research mf-history bars-coverage` (docs/magic-formula-history.md 7)"));
        report.AppendLine(string.Create(inv, $"- 피드가 감시 종목을 고른 거래일 {pairs.Watched.Count:N0}일 ({range}), 상위 {topN}: 종목·날 {total:N0}개"));
        report.AppendLine(status is null
            ? "- 서버의 상태 파일(`stonk-extra-status.json`): 없음. 시세 폴더에 없는 것은 모두 \"아직\"으로 셉니다 (`stonk-research sync` 가 받습니다)."
            : string.Create(inv, $"- 서버의 상태 파일(`stonk-extra-status.json`): 목록 {status.RequestId ?? "?"}, 서버가 쓴 때 {status.UpdatedAt ?? "?"}, 쌍 {status.Pairs.Count:N0}개"));
        report.AppendLine();
        report.AppendLine("| 나눔 | 종목·날 | 비율 |");
        report.AppendLine("| --- | ---: | ---: |");
        foreach (var kind in Enum.GetValues<Kind>())
        {
            report.AppendLine(string.Create(inv, $"| {Label(kind)} | {counts[kind]:N0} | {Share(counts[kind], total)} |"));
        }

        report.AppendLine(string.Create(inv, $"| 합 | {total:N0} | {Share(total, total)} |"));
        report.AppendLine();
        var cutCount = lateCloseCut.Values.Sum(d => d.Count);
        var lateDays = KrxSessionDays.All.Where(d => d.Hours.ClosesLate && pairs.Watched.Any(w => w.Day == d.Date)).Select(d => d.Date.ToString("yyyy-MM-dd", inv)).ToList();
        report.AppendLine(string.Create(inv,
            $"분봉이 있는 것 {counts[Kind.InDaily] + counts[Kind.Extra]:N0}개 ({Share(counts[Kind.InDaily] + counts[Kind.Extra], total)}). " +
            $"토스에 없는 것 {counts[Kind.NoBars] + counts[Kind.UnknownSymbol]:N0}개는 받을 수 없고 다음 `bars-request` 가 빼며, 검증에 그만큼 생존 편향이 남습니다. " +
            $"남은 것 {remaining:N0}개."));
        if (lateDays.Count > 0)
        {
            report.AppendLine();
            report.AppendLine(string.Create(inv,
                $"정규장이 15:30 뒤에 끝난 날(수능 날, 16:30 마감: {string.Join(", ", lateDays)})에 분봉이 있는 종목·날 {lateClosePairs:N0}개 가운데 " +
                $"마감 봉이 없는 것(파일이 16:29 전에 끝남) {cutCount:N0}개. 예전 서버가 15:30까지만 받아 그날 마지막 한 시간과 종가 단일가가 없습니다. " +
                $"`bars-request` 가 이 쌍을 다시 넣고, 고친 서버가 16:30까지 받아 오면 `sync` 가 파일을 바꿉니다 (docs/market-data.md \"장 시간이 다른 날\")."));
        }

        foreach (var kind in Enum.GetValues<Kind>().Where(k => k is not (Kind.InDaily or Kind.Extra or Kind.Halted)))
        {
            if (counts[kind] == 0)
            {
                continue;
            }

            report.AppendLine();
            report.AppendLine(string.Create(inv, $"## {Label(kind)}: {counts[kind]:N0}개, 종목 {byKind[kind].Count:N0}개"));
            report.AppendLine();
            foreach (var (symbol, dates) in byKind[kind])
            {
                const int shown = 10;
                var text = string.Join(", ", dates.Take(shown).Select(d => d.ToString("yyyy-MM-dd", inv)));
                report.AppendLine(string.Create(inv, $"- {symbol}: {dates.Count}일 ({text}{(dates.Count > shown ? $" 외 {dates.Count - shown}일" : string.Empty)})"));
            }
        }

        store.WriteAtomic(ReportPath, Encoding.UTF8.GetBytes(report.ToString()));

        output.WriteLine(string.Create(inv, $"피드가 감시 종목을 고른 거래일 {pairs.Watched.Count:N0}일 ({range}, 상위 {topN}): 종목·날 {total:N0}개"));
        output.WriteLine(status is null
            ? $"서버의 상태 파일이 없습니다 ({statusPath}). 시세 폴더에 없는 것은 모두 \"아직\"으로 셉니다."
            : string.Create(inv, $"서버의 상태 파일: 목록 {status.RequestId ?? "?"}, 서버가 쓴 때 {status.UpdatedAt ?? "?"}"));
        foreach (var kind in Enum.GetValues<Kind>())
        {
            output.WriteLine(string.Create(inv, $"  {Label(kind)}: {counts[kind]:N0}"));
        }

        if (lateDays.Count > 0)
        {
            output.WriteLine(string.Create(inv, $"  16:30에 끝난 수능 날의 분봉 {lateClosePairs:N0}개 가운데 마감 봉이 없는 것: {cutCount:N0}"));
        }

        output.WriteLine(string.Create(inv, $"남은 것 {remaining:N0}개. 썼습니다: {store.PathOf(ReportPath)}"));
        LastCounts = counts;
        LastLateClose = (lateClosePairs, cutCount);
        return BacktestCommandLine.ExitOk;
    }

    private Kind Classify(DateOnly day, string symbol, WatchedPairs pairs, ref IReadOnlySet<string>? extras)
    {
        if (bars.Exists(day, symbol))
        {
            extras ??= DailyArchiveImporter.ExtraSymbols(bars.GetDateDirectory(day));
            return extras.Contains(symbol) ? Kind.Extra : Kind.InDaily;
        }

        if (pairs.ZeroVolume(day, symbol))
        {
            return Kind.Halted;
        }

        return status?.Pairs.GetValueOrDefault((symbol, day)) switch
        {
            ExtraStatus.NoBars => Kind.NoBars,
            ExtraStatus.UnknownSymbol => Kind.UnknownSymbol,
            ExtraStatus.Fetched => KrxSessionDays.For(day).ClosesLate ? Kind.FetchedNoClosingBar : Kind.FetchedNotAdded,
            ExtraStatus.OnServer => Kind.OnServer,
            ExtraStatus.Failed => Kind.Failed,
            _ => Kind.Pending
        };
    }

    private static string Share(int part, int total) =>
        total == 0 ? "-" : (100.0 * part / total).ToString("0.0", CultureInfo.InvariantCulture) + "%";
}
