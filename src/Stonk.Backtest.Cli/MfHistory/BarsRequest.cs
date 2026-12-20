using System.Globalization;
using Stonk.Backtest.Data;
using Stonk.Core.MarketData;
using Stonk.Core.Models;

namespace Stonk.Backtest.Cli.MfHistory;

/// <summary>
/// <c>mf-history bars-request</c> (docs/magic-formula-history.md, 7 and 9, step 9): the (symbol, day) pairs the
/// backtest will look for with <c>--feed-history feeds/</c> and finds no bars for in the price folder, written as a
/// list of missing minute bars (docs/bar-request-format.md) for the server to fetch.
/// </summary>
/// <remarks>
/// Each trading day T of the fetched data.go.kr days gets the watchlist <c>--feed-history</c> would give it (the same
/// <see cref="DatedFeedWatchlist"/>: the newest feed made before T's open, its first <c>--top-n</c>). A pair is left
/// out when the price folder has <c>T/&lt;symbol&gt;.csv</c> (on a day that closes after 15:30, a CSAT day of
/// <see cref="KrxSessionDays"/>, only when that file reaches the day's closing bar: a file cut at 15:30 is listed again,
/// and the server fetches it to 16:30), or when data.go.kr gave the symbol no trading volume
/// that day (halted: no bars is right), and when the server's status file (<see cref="ExtraStatus"/>, step 12) says the
/// broker has no bars for it (<c>no-bars</c>, <c>unknown-symbol</c>). The list holds share codes and dates only; it passes the same
/// <see cref="BarRequestFile"/> check the server runs before anything is written.
/// </remarks>
public sealed class BarsRequest(MfHistoryStore store, MinuteBarStore bars, TextWriter output, ExtraStatus? status = null)
{
    public const int DefaultTopN = 30;
    public const int MaxTopN = 200;

    /// <summary>The list to upload, at the top of the mf-history folder.</summary>
    public const string RequestPath = "request.json";

    /// <summary>Every list written, kept: <c>state/bar-requests/request-&lt;requestId&gt;.json</c>.</summary>
    public static string HistoryPath(string requestId) =>
        Path.Combine(MfHistoryStore.State, "bar-requests", $"request-{requestId}.json");

    /// <summary>What one run found, for the summary and the tests.</summary>
    /// <param name="CutShort">Pairs listed although the price folder has a file: a CSAT day's file that stops at 15:30.</param>
    public sealed record Counts(int Days, int Watched, int WithBars, int Halted, int MissingPairs, int MissingSymbols, int NotAtBroker = 0, int CutShort = 0);

    public async Task<int> RunAsync(int topN, DateOnly? from, DateOnly? to, TimeProvider time, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(time);
        var today = BarRequestFile.KoreanToday(time);
        var pairs = await WatchedPairs.LoadAsync(store, topN, from, to, today, cancellationToken).ConfigureAwait(false);
        var days = pairs.Days;

        var missing = new SortedDictionary<string, List<DateOnly>>(StringComparer.Ordinal);
        int watched = 0, withBars = 0, halted = 0, notAtBroker = 0, cutShort = 0;
        foreach (var (day, symbols) in pairs.Watched)
        {
            foreach (var symbol in symbols)
            {
                watched++;
                if (bars.Exists(day, symbol))
                {
                    if (!LacksLateClose(day, symbol))
                    {
                        withBars++;
                        continue;
                    }

                    cutShort++; // asked for again: the server now fetches the day to its close
                    AddMissing(missing, symbol, day);
                    continue;
                }

                if (pairs.ZeroVolume(day, symbol))
                {
                    halted++;
                    continue;
                }

                if (status?.NotAtBroker(symbol, day) == true)
                {
                    notAtBroker++; // the server asked and the broker had nothing: asking again gives nothing
                    continue;
                }

                AddMissing(missing, symbol, day);
            }
        }

        var session = new RiskConfig().MarketSession;
        var feedDays = pairs.Watched.Count;
        var now = TimeZoneInfo.ConvertTime(time.GetUtcNow(), MarketTimeZone.Resolve(session.TimeZoneId));
        var request = new BarRequest(
            now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture),
            now.AddTicks(-(now.Ticks % TimeSpan.TicksPerSecond)),
            missing.Select(kv => new BarRequestItem(kv.Key, kv.Value.AsReadOnly())).ToList().AsReadOnly());
        var counts = new Counts(feedDays, watched, withBars, halted, request.PairCount, request.Items.Count, notAtBroker, cutShort);

        var inv = CultureInfo.InvariantCulture;
        output.WriteLine(string.Create(inv,
            $"피드가 감시 종목을 고른 거래일 {counts.Days:N0}일 ({days[0]:yyyy-MM-dd}~{days[^1]:yyyy-MM-dd}, 상위 {topN}): 종목·날 {counts.Watched:N0}개"));
        output.WriteLine(string.Create(inv,
            $"  시세 폴더에 분봉이 있음 {counts.WithBars:N0}, 그날 거래량 0(거래정지 등) {counts.Halted:N0}, 빠짐 {counts.MissingPairs:N0}"));
        if (counts.CutShort > 0)
        {
            output.WriteLine(string.Create(inv,
                $"  빠짐 가운데 {counts.CutShort:N0}개는 파일이 있지만 16:30 마감인 수능 날에 15:30에서 끊긴 것이라 다시 받도록 넣었습니다 (docs/market-data.md \"장 시간이 다른 날\")."));
        }

        output.WriteLine(status is null
            ? "  서버의 상태 파일(stonk-extra-status.json)이 없어 토스에 없는 쌍을 빼지 않았습니다 (sync 가 받으면 뺍니다)."
            : string.Create(inv, $"  서버가 토스에 없다고 한 것(봉 없음, 없는 종목) {counts.NotAtBroker:N0}개는 뺐습니다 (상태 파일의 목록 {status.RequestId ?? "?"})."));
        output.WriteLine(string.Create(inv,
            $"목록: 종목 {counts.MissingSymbols:N0}개, 쌍 {counts.MissingPairs:N0}개 (종목코드와 날짜만)"));

        // The same check the server runs, on the very bytes to be written. A list the server would refuse is not written.
        var bytes = BarRequestFile.Serialize(request);
        var check = BarRequestFile.Parse(bytes, today);
        output.WriteLine("검사 (서버와 같은 bar-request verify): " + BarRequestFile.Describe(check));
        if (check.Request is null)
        {
            output.WriteLine("  서버가 받지 않을 목록이라 쓰지 않았습니다.");
            return BacktestCommandLine.ExitFailed;
        }

        store.WriteAtomic(HistoryPath(request.RequestId), bytes);
        store.WriteAtomic(RequestPath, bytes);
        output.WriteLine($"썼습니다: {store.PathOf(RequestPath)}");
        output.WriteLine($"  (같은 것을 {store.PathOf(HistoryPath(request.RequestId))} 에도)");
        if (counts.MissingPairs == 0)
        {
            output.WriteLine("빠진 것이 없습니다. 올릴 것이 없습니다.");
        }
        else
        {
            output.WriteLine("올리기 (사람이 돌림, <remote>와 폴더는 sync 와 같은 것, docs/bar-request-format.md):");
            output.WriteLine($"  rclone copyto \"{store.PathOf(RequestPath)}\" \"<remote>:stonk-data/bar-requests/history/request-{request.RequestId}.json\"");
            output.WriteLine($"  rclone copyto \"{store.PathOf(RequestPath)}\" \"<remote>:stonk-data/bar-requests/current.json\"");
        }

        LastCounts = counts;
        return BacktestCommandLine.ExitOk;
    }

    private static void AddMissing(SortedDictionary<string, List<DateOnly>> missing, string symbol, DateOnly day)
    {
        if (!missing.TryGetValue(symbol, out var list))
        {
            missing[symbol] = list = [];
        }

        list.Add(day);
    }

    /// <summary>Whether the price folder's file of a day that closes after 15:30 stops before that close. Read only on such a day.</summary>
    private bool LacksLateClose(DateOnly day, string symbol)
    {
        var hours = KrxSessionDays.For(day);
        if (!hours.ClosesLate)
        {
            return false;
        }

        try
        {
            return bars.TryRead(day, symbol) is not { } content || hours.LacksLateClose(content.Bars);
        }
        catch (MinuteBarFormatException)
        {
            return false; // a damaged file is another matter; it is not asked for here
        }
    }

    /// <summary>The counts of the last run (tests).</summary>
    public Counts? LastCounts { get; private set; }
}
