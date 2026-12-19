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
/// out when the price folder has <c>T/&lt;symbol&gt;.csv</c>, or when data.go.kr gave the symbol no trading volume
/// that day (halted: no bars is right). The list holds share codes and dates only; it passes the same
/// <see cref="BarRequestFile"/> check the server runs before anything is written.
/// </remarks>
public sealed class BarsRequest(MfHistoryStore store, MinuteBarStore bars, TextWriter output)
{
    public const int DefaultTopN = 30;
    public const int MaxTopN = 200;

    /// <summary>The list to upload, at the top of the mf-history folder.</summary>
    public const string RequestPath = "request.json";

    /// <summary>Every list written, kept: <c>state/bar-requests/request-&lt;requestId&gt;.json</c>.</summary>
    public static string HistoryPath(string requestId) =>
        Path.Combine(MfHistoryStore.State, "bar-requests", $"request-{requestId}.json");

    /// <summary>What one run found, for the summary and the tests.</summary>
    public sealed record Counts(int Days, int Watched, int WithBars, int Halted, int MissingPairs, int MissingSymbols);

    public async Task<int> RunAsync(int topN, DateOnly? from, DateOnly? to, TimeProvider time, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(time);
        var today = BarRequestFile.KoreanToday(time);
        var feeds = store.PathOf(MfHistoryStore.Feeds);
        if (!Directory.Exists(feeds) || !Directory.EnumerateFiles(feeds, "*.json").Any())
        {
            throw new ResearchUsageException($"'{feeds}'에 피드가 없습니다. 먼저 'stonk-research mf-history build'를 돌리십시오.");
        }

        var days = (MarketFetch.ReadSummaries(store) ?? [])
            .Where(kv => !kv.Value.Closed)
            .Select(kv => DateOnly.ParseExact(kv.Key, "yyyy-MM-dd", CultureInfo.InvariantCulture))
            .Where(d => d >= BarRequestFile.FirstDay && d < today && (from is null || d >= from) && (to is null || d <= to))
            .Order()
            .ToList();
        if (days.Count == 0)
        {
            throw new ResearchUsageException("받아 둔 시세의 거래일이 (그 기간에) 없습니다. 먼저 'stonk-research mf-history fetch --datago'를 돌리십시오.");
        }

        var session = new RiskConfig().MarketSession;
        var watchlist = await DatedFeedWatchlist
            .LoadAsync(feeds, topN, fallback: null, MarketTimeZone.Resolve(session.TimeZoneId), session.MarketOpenTime, cancellationToken)
            .ConfigureAwait(false);

        var missing = new SortedDictionary<string, List<DateOnly>>(StringComparer.Ordinal);
        int feedDays = 0, watched = 0, withBars = 0, halted = 0;
        foreach (var day in days)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var selection = watchlist.GetWatchlist(day, []);
            if (selection.Symbols.Count == 0)
            {
                continue; // no feed made before that morning
            }

            feedDays++;
            HashSet<string>? noVolume = null;
            foreach (var symbol in selection.Symbols)
            {
                watched++;
                if (bars.Exists(day, symbol))
                {
                    withBars++;
                    continue;
                }

                noVolume ??= ZeroVolumeCodes(day);
                if (noVolume.Contains(symbol))
                {
                    halted++;
                    continue;
                }

                if (!missing.TryGetValue(symbol, out var list))
                {
                    missing[symbol] = list = [];
                }

                list.Add(day);
            }
        }

        var now = TimeZoneInfo.ConvertTime(time.GetUtcNow(), MarketTimeZone.Resolve(session.TimeZoneId));
        var request = new BarRequest(
            now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture),
            now.AddTicks(-(now.Ticks % TimeSpan.TicksPerSecond)),
            missing.Select(kv => new BarRequestItem(kv.Key, kv.Value.AsReadOnly())).ToList().AsReadOnly());
        var counts = new Counts(feedDays, watched, withBars, halted, request.PairCount, request.Items.Count);

        var inv = CultureInfo.InvariantCulture;
        output.WriteLine(string.Create(inv,
            $"피드가 감시 종목을 고른 거래일 {counts.Days:N0}일 ({days[0]:yyyy-MM-dd}~{days[^1]:yyyy-MM-dd}, 상위 {topN}): 종목·날 {counts.Watched:N0}개"));
        output.WriteLine(string.Create(inv,
            $"  시세 폴더에 분봉이 있음 {counts.WithBars:N0}, 그날 거래량 0(거래정지 등) {counts.Halted:N0}, 빠짐 {counts.MissingPairs:N0}"));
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

    /// <summary>The counts of the last run (tests).</summary>
    public Counts? LastCounts { get; private set; }

    /// <summary>The KOSPI/KOSDAQ codes data.go.kr gave a trading volume (<c>trqu</c>) of 0 on <paramref name="day"/>.</summary>
    private HashSet<string> ZeroVolumeCodes(DateOnly day)
    {
        var path = DataGoApi.StockPrice.RawPath(day);
        var codes = new HashSet<string>(StringComparer.Ordinal);
        if (!store.Exists(path))
        {
            return codes;
        }

        foreach (var row in DataGoRows.Read(store.ReadGzip(path)))
        {
            if (row.GetValueOrDefault("mrktCtg")?.Trim() is not ("KOSPI" or "KOSDAQ"))
            {
                continue;
            }

            var volume = row.GetValueOrDefault("trqu")?.Replace(",", string.Empty, StringComparison.Ordinal).Trim();
            if (decimal.TryParse(volume, NumberStyles.Number, CultureInfo.InvariantCulture, out var v) && v == 0)
            {
                codes.Add(MarketDay.Normalize(row.GetValueOrDefault("srtnCd")));
            }
        }

        return codes;
    }
}
