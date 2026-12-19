using System.Globalization;
using System.Text.Json;
using Stonk.Core.MarketData;
using Stonk.Core.Models;

namespace Stonk.Backtest.Cli.MfHistory;

/// <summary>
/// The (symbol, day) pairs the backtest looks for with <c>--feed-history feeds/</c>: for every fetched data.go.kr
/// trading day T, the watchlist the same <see cref="DatedFeedWatchlist"/> gives T (the newest feed made before T's
/// open, its first <c>--top-n</c>). Shared by <c>bars-request</c> and <c>bars-coverage</c>, so both count the same pairs.
/// </summary>
public sealed class WatchedPairs
{
    private readonly MfHistoryStore _store;
    private readonly Dictionary<DateOnly, HashSet<string>> _zeroVolume = [];

    private WatchedPairs(MfHistoryStore store, IReadOnlyList<DateOnly> days, IReadOnlyList<(DateOnly Day, IReadOnlyList<string> Symbols)> watched)
    {
        _store = store;
        Days = days;
        Watched = watched;
    }

    /// <summary>The fetched trading days in the range, oldest first.</summary>
    public IReadOnlyList<DateOnly> Days { get; }

    /// <summary>The days a feed chose a watchlist for, with that watchlist.</summary>
    public IReadOnlyList<(DateOnly Day, IReadOnlyList<string> Symbols)> Watched { get; }

    public static async Task<WatchedPairs> LoadAsync(
        MfHistoryStore store, int topN, DateOnly? from, DateOnly? to, DateOnly today, CancellationToken cancellationToken)
    {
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

        var watched = new List<(DateOnly, IReadOnlyList<string>)>();
        foreach (var day in days)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var selection = watchlist.GetWatchlist(day, []);
            if (selection.Symbols.Count > 0) // else no feed made before that morning
            {
                watched.Add((day, selection.Symbols));
            }
        }

        return new WatchedPairs(store, days, watched);
    }

    public int Count => Watched.Sum(w => w.Symbols.Count);

    /// <summary>Whether data.go.kr gave <paramref name="symbol"/> a trading volume (<c>trqu</c>) of 0 that day (halted: no bars is right).</summary>
    public bool ZeroVolume(DateOnly day, string symbol)
    {
        if (!_zeroVolume.TryGetValue(day, out var codes))
        {
            _zeroVolume[day] = codes = ZeroVolumeCodes(day);
        }

        return codes.Contains(symbol);
    }

    private HashSet<string> ZeroVolumeCodes(DateOnly day)
    {
        var path = DataGoApi.StockPrice.RawPath(day);
        var codes = new HashSet<string>(StringComparer.Ordinal);
        if (!_store.Exists(path))
        {
            return codes;
        }

        foreach (var row in DataGoRows.Read(_store.ReadGzip(path)))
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

/// <summary>
/// The server's <c>stonk-extra-status.json</c> (docs/bar-request-format.md, "서버가 받기"): its answer for every
/// (symbol, day) of the lists it was given. <c>sync</c> brings it into <c>&lt;archives&gt;/extra/</c> with the extra archives.
/// It came over the network, so it is read as untrusted input: a file that does not parse is reported and not used.
/// </summary>
public sealed record ExtraStatus(string? RequestId, string? UpdatedAt, IReadOnlyDictionary<(string Symbol, DateOnly Date), string> Pairs)
{
    public const string Fetched = "fetched";
    public const string NoBars = "no-bars";
    public const string UnknownSymbol = "unknown-symbol";
    public const string Failed = "failed";
    public const string OnServer = "on-server";
    public const string Pending = "pending";

    private const long MaxBytes = 64L * 1024 * 1024;

    /// <summary>Where <c>sync</c> puts it: <c>&lt;archives&gt;/extra/stonk-extra-status.json</c>.</summary>
    public static string PathIn(string archives) =>
        Path.Combine(archives, Stonk.Backtest.Data.DailyArchiveImporter.ExtraFolder, ExtraArchive.StatusFileName);

    /// <summary>The server said the broker has no bars for the pair (none that day, or no such symbol).</summary>
    public bool NotAtBroker(string symbol, DateOnly date) =>
        Pairs.TryGetValue((symbol, date), out var status) && status is NoBars or UnknownSymbol;

    /// <summary>Reads the file; null with <paramref name="problem"/> set when it is not a status file this code understands.</summary>
    public static ExtraStatus? TryRead(string path, out string? problem)
    {
        problem = null;
        try
        {
            if (new FileInfo(path).Length > MaxBytes)
            {
                problem = "파일이 너무 큽니다";
                return null;
            }

            using var json = JsonDocument.Parse(File.ReadAllBytes(path));
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("format", out var format) || format.ValueKind != JsonValueKind.String || format.GetString() != "stonk-extra-status"
                || !root.TryGetProperty("version", out var version) || version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out var v) || v != 1
                || !root.TryGetProperty("pairs", out var pairs) || pairs.ValueKind != JsonValueKind.Array)
            {
                problem = "stonk-extra-status 버전 1 파일이 아닙니다";
                return null;
            }

            var map = new Dictionary<(string, DateOnly), string>();
            foreach (var pair in pairs.EnumerateArray())
            {
                if (pair.ValueKind != JsonValueKind.Object
                    || !pair.TryGetProperty("symbol", out var s) || s.ValueKind != JsonValueKind.String || !MinuteBarFile.IsValidSymbol(s.GetString())
                    || !pair.TryGetProperty("date", out var d) || d.ValueKind != JsonValueKind.String
                    || !DateOnly.TryParseExact(d.GetString(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
                    || !pair.TryGetProperty("status", out var st) || st.ValueKind != JsonValueKind.String)
                {
                    problem = "쌍 하나가 종목코드, 날짜, 상태를 갖추지 않았습니다";
                    return null;
                }

                map[(s.GetString()!, date)] = st.GetString()!;
            }

            return new ExtraStatus(Text(root, "requestId"), Text(root, "updatedAt"), map);
        }
        catch (JsonException ex)
        {
            problem = "JSON이 아닙니다: " + ex.Message;
            return null;
        }
    }

    /// <summary>A short plain value only (it is printed into reports).</summary>
    private static string? Text(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
        && value.GetString() is { Length: > 0 and <= 64 } text && text.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' or ':' or '+')
            ? text
            : null;
}
