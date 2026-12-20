using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Stonk.Core.Interfaces;
using Stonk.Core.MarketData;
using Stonk.Core.Models;

namespace Stonk.Broker.Toss;

/// <summary>
/// Daily bars from <c>GET /api/v1/candles?interval=1d&amp;adjusted=false</c>. Read-only market data:
/// no account header, no order code. It goes through the same <see cref="TossApiClient"/> as every
/// other call, so the one access token and the candle rate limit group (MARKET_DATA_CHART) are shared,
/// never doubled. docs/daily-bar-format.md.
///
/// What the API documents (OpenAPI 1.2.32 and FAQ, read 2026-12-19):
///   - at most 200 candles per call, newest first; an older page is asked for with <c>before</c>
///     (inclusive), using the answer's <c>nextBefore</c>; <c>nextBefore</c> is null on the last page;
///   - a <c>1d</c> candle's <c>timestamp</c> is the local midnight of its trading day written in Korean
///     time (the example: <c>2026-03-25T00:00:00+09:00</c> is the day 2026-03-25);
///   - <c>1d</c> has no earliest-date limit (unlike <c>1m</c>);
///   - <c>adjusted</c> defaults to true; this client always asks for <c>adjusted=false</c> (the prices that
///     really traded; docs/holding-period.md 5.3 keeps the originals and adjusts when reading);
///   - a domestic daily bar is KRX and NXT together: the volume counts every kind of trade, and the
///     close is the last trade of either market, which can differ from KRX's official close;
///   - a delisted symbol answers <c>404 stock-not-found</c> (thrown to the caller as a <see cref="TossApiException"/>).
///
/// <see cref="GetDailyHistoryPageAsync"/> is one page of the long history (docs/long-history.md L3) for the one-off
/// command a person runs on the server; it may ask for <c>adjusted=true</c> as well (5.1 of that document). The worker
/// itself only calls <see cref="GetDailyBarsAsync"/>.
/// </summary>
public sealed class TossDailyBarClient : IDailyBarClient, IDailyHistoryClient
{
    private const int MaxCandlesPerCall = 200;

    /// <summary>Enough pages for any count this program asks for (about 260 trading days), with room.</summary>
    private const int MaxPages = 4;

    private readonly TossApiClient _api;
    private readonly ILogger<TossDailyBarClient> _logger;

    internal TossDailyBarClient(TossApiClient api, ILogger<TossDailyBarClient> logger)
    {
        _api = api ?? throw new ArgumentNullException(nameof(api));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<IReadOnlyList<DailyBar>> GetDailyBarsAsync(
        string symbol,
        DateOnly through,
        int count,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(symbol);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(count);
        var normalized = symbol.Trim();
        count = Math.Min(count, MaxCandlesPerCall * MaxPages);

        // "before" is inclusive: the candle of `through` itself (stamped at its midnight) is in the answer,
        // and nothing after it is, so a day still trading can never be part of what is asked for.
        var before = MarketTimeZone.ToInstant(MarketTimeZone.Seoul, through, TimeOnly.MinValue)
            .ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture);
        var bars = new SortedDictionary<DateOnly, DailyBar>();
        DateOnly? oldestSeen = null;

        for (var page = 0; page < MaxPages && bars.Count < count; page++)
        {
            // A following page may begin with the candle the page before ended with: ask for one more.
            var ask = Math.Min(MaxCandlesPerCall, count - bars.Count + (page == 0 ? 0 : 1));
            var (candles, nextBefore) = await RequestAsync(normalized, ask, before, adjusted: false, cancellationToken).ConfigureAwait(false);
            if (candles.Count == 0)
            {
                break;
            }

            DateOnly? oldest = null;
            foreach (var candle in candles)
            {
                var bar = ToBar(normalized, candle);
                if (bar is null)
                {
                    _logger.LogWarning("Ignoring an unusable Toss daily candle for {Symbol}.", normalized);
                    continue;
                }

                if (bar.Date > through)
                {
                    continue; // never a day after the one asked for, whatever the answer holds
                }

                bars[bar.Date] = bar;
                oldest = oldest is null || bar.Date < oldest ? bar.Date : oldest;
            }

            if (nextBefore is null || oldest is null || (oldestSeen is not null && oldest >= oldestSeen))
            {
                break; // the last page, or an answer that did not move back in time
            }

            oldestSeen = oldest;
            before = nextBefore;
        }

        return bars.Values.TakeLast(count).ToList().AsReadOnly();
    }

    public async Task<DailyHistoryPage> GetDailyHistoryPageAsync(
        string symbol,
        DateOnly through,
        bool adjusted,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(symbol);
        var normalized = symbol.Trim();
        var before = BeforeOf(through);
        var (candles, nextBefore) = await RequestAsync(normalized, MaxCandlesPerCall, before, adjusted, cancellationToken).ConfigureAwait(false);
        var bars = new SortedDictionary<DateOnly, DailyBar>();
        foreach (var candle in candles)
        {
            if (ToBar(normalized, candle) is { } bar && bar.Date <= through)
            {
                bars[bar.Date] = bar;
            }
        }

        DateOnly? next = null;
        if (nextBefore is not null
            && DateTimeOffset.TryParse(nextBefore, CultureInfo.InvariantCulture, DateTimeStyles.None, out var stamp))
        {
            var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(stamp, MarketTimeZone.Seoul).DateTime);
            // "before" is inclusive and may repeat the oldest candle of this page: never ask for a day not older than
            // the oldest one read, so the pages always move back in time.
            if (bars.Count > 0 && day >= bars.Keys.First())
            {
                day = bars.Keys.First().AddDays(-1);
            }

            next = bars.Count == 0 || day >= through ? null : day;
        }

        return new DailyHistoryPage(bars.Values.ToList().AsReadOnly(), next);
    }

    private static string BeforeOf(DateOnly through) =>
        MarketTimeZone.ToInstant(MarketTimeZone.Seoul, through, TimeOnly.MinValue)
            .ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture);

    /// <summary>
    /// The bar of a daily candle, or <c>null</c> when it is unusable. The day is the candle's timestamp read in
    /// Korean time; for a domestic candle that is its trading day's midnight.
    /// </summary>
    internal static DailyBar? ToBar(string symbol, JsonElement candle)
    {
        var stamp = TossApiClient.GetDateTime(candle, "timestamp");
        if (stamp is null)
        {
            return null;
        }

        var local = TimeZoneInfo.ConvertTime(stamp.Value, MarketTimeZone.Seoul);
        if (local.TimeOfDay != TimeSpan.Zero)
        {
            return null; // not a domestic daily candle (those are stamped at midnight in Korean time)
        }

        var open = TossApiClient.GetDecimal(candle, "openPrice");
        var high = TossApiClient.GetDecimal(candle, "highPrice");
        var low = TossApiClient.GetDecimal(candle, "lowPrice");
        var close = TossApiClient.GetDecimal(candle, "closePrice");
        var volume = TossApiClient.GetDecimal(candle, "volume");
        if (open is null || high is null || low is null || close is null || volume is null || volume < 0m)
        {
            return null;
        }

        var shares = (long)decimal.Truncate(volume.Value);
        if (DailyBarFile.DescribeProblem(open.Value, high.Value, low.Value, close.Value, shares) is not null)
        {
            return null;
        }

        return new DailyBar(symbol, DateOnly.FromDateTime(local.DateTime), open.Value, high.Value, low.Value, close.Value, shares);
    }

    private async Task<(List<JsonElement> Candles, string? NextBefore)> RequestAsync(
        string symbol, int count, string before, bool adjusted, CancellationToken cancellationToken)
    {
        // "+" of the offset must travel as %2B (OpenAPI, parameter "before").
        var query = $"/api/v1/candles?symbol={Uri.EscapeDataString(symbol)}&interval=1d&count={count.ToString(CultureInfo.InvariantCulture)}&adjusted={(adjusted ? "true" : "false")}"
                    + "&before=" + before.Replace("+", "%2B", StringComparison.Ordinal);
        var response = await _api
            .GetAsync(TossRateLimitGroup.MarketDataChart, "daily candle query", query, accountSeq: null, cancellationToken)
            .ConfigureAwait(false);

        var candles = new List<JsonElement>();
        if (response.Result.TryGetProperty("candles", out var array) && array.ValueKind == JsonValueKind.Array)
        {
            candles.AddRange(array.EnumerateArray());
        }

        return (candles, TossApiClient.GetString(response.Result, "nextBefore"));
    }
}
