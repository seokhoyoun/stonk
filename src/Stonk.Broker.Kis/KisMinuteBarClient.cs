using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Stonk.Core.Interfaces;
using Stonk.Core.MarketData;
using Stonk.Core.Models;

namespace Stonk.Broker.Kis;

/// <summary>
/// Minute bars from two KIS quotation queries. Read-only: this class has no
/// order code and never touches the account.
///
/// - 주식당일분봉조회 (inquire-time-itemchartprice, FHKST03010200): today's bars,
///   at most 30 per call, same TR ID for real and paper accounts.
/// - 주식일별분봉조회 (inquire-time-dailychartprice, FHKST03010230): bars of a past
///   date, at most 120 per call on a real account, kept by KIS for up to one year.
///
/// Source for the paths, TR IDs, parameters, field names and limits: the official
/// sample repository https://github.com/koreainvestment/open-trading-api
/// (examples_llm/domestic_stock/inquire_time_itemchartprice and
/// inquire_time_dailychartprice, read 2026-12-17). Not stated there, and so only
/// assumed here: that rows come newest first ending at FID_INPUT_HOUR_1, that an
/// older page is asked for by moving FID_INPUT_HOUR_1 back, that
/// stck_cntg_hour is the start of the minute, and whether a paper account may
/// call the past-date query. See docs/market-data.md.
/// </summary>
public sealed class KisMinuteBarClient : IMinuteBarHistoryClient
{
    private const string TodayPath = "/uapi/domestic-stock/v1/quotations/inquire-time-itemchartprice";
    private const string DailyPath = "/uapi/domestic-stock/v1/quotations/inquire-time-dailychartprice";

    private static readonly TimeOnly SessionStart = new(9, 0);
    private static readonly TimeOnly SessionEnd = new(15, 30);

    // A full session is 391 minutes: 14 pages of 30. More pages than this means the
    // answers are not moving back in time as assumed.
    private const int MaxPages = 20;

    private readonly HttpClient _httpClient;
    private readonly IKisTokenManager _tokenManager;
    private readonly KisOptions _options;
    private readonly ILogger<KisMinuteBarClient> _logger;
    private readonly TimeProvider _timeProvider;
    private DateTimeOffset _nextRequestAt = DateTimeOffset.MinValue;

    public KisMinuteBarClient(
        HttpClient httpClient,
        IKisTokenManager tokenManager,
        IOptions<KisOptions> options,
        ILogger<KisMinuteBarClient> logger,
        TimeProvider? timeProvider = null)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _tokenManager = tokenManager ?? throw new ArgumentNullException(nameof(tokenManager));
        _options = (options ?? throw new ArgumentNullException(nameof(options))).Value;
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task<IReadOnlyList<MinuteBar>> GetMinuteBarsAsync(
        string symbol,
        DateOnly date,
        DateOnly today,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(symbol);
        _options.EnsureApiCredentials();
        if (date > today)
        {
            return [];
        }

        var normalizedSymbol = symbol.Trim();
        var isToday = date == today;
        var bars = new SortedDictionary<TimeOnly, MinuteBar>();
        var cursor = SessionEnd;

        for (var page = 0; page < MaxPages; page++)
        {
            var rows = await RequestPageAsync(isToday, normalizedSymbol, date, cursor, cancellationToken).ConfigureAwait(false);

            TimeOnly? oldest = null;
            foreach (var row in rows)
            {
                var bar = ParseRow(row, normalizedSymbol, date);
                if (bar is null || bar.Time > cursor)
                {
                    continue;
                }

                bars.TryAdd(bar.Time, bar);
                if (oldest is null || bar.Time < oldest)
                {
                    oldest = bar.Time;
                }
            }

            // Nothing for this date on the page, or the start of the session is reached.
            if (oldest is null || oldest <= SessionStart)
            {
                break;
            }

            var next = oldest.Value.AddMinutes(-1);
            if (next >= cursor)
            {
                break; // the answer did not move back in time
            }

            cursor = next;
        }

        if (isToday)
        {
            // The minute still being traded is not a finished bar.
            var nowLocal = TimeZoneInfo.ConvertTime(_timeProvider.GetUtcNow(), MarketTimeZone.Seoul);
            if (DateOnly.FromDateTime(nowLocal.DateTime) == date)
            {
                var currentMinute = new TimeOnly(nowLocal.Hour, nowLocal.Minute);
                foreach (var time in bars.Keys.Where(t => t >= currentMinute).ToList())
                {
                    bars.Remove(time);
                }
            }
        }

        return bars.Values.ToList().AsReadOnly();
    }

    private async Task<List<JsonElement>> RequestPageAsync(
        bool isToday,
        string symbol,
        DateOnly date,
        TimeOnly upTo,
        CancellationToken cancellationToken)
    {
        await WaitForTurnAsync(cancellationToken).ConfigureAwait(false);

        var hour = upTo.ToString("HHmmss", CultureInfo.InvariantCulture);
        var query = isToday
            ? "?FID_COND_MRKT_DIV_CODE=J" +
              $"&FID_INPUT_ISCD={Uri.EscapeDataString(symbol)}" +
              $"&FID_INPUT_HOUR_1={hour}" +
              "&FID_PW_DATA_INCU_YN=Y" +
              "&FID_ETC_CLS_CODE="
            : "?FID_COND_MRKT_DIV_CODE=J" +
              $"&FID_INPUT_ISCD={Uri.EscapeDataString(symbol)}" +
              $"&FID_INPUT_HOUR_1={hour}" +
              $"&FID_INPUT_DATE_1={date.ToString("yyyyMMdd", CultureInfo.InvariantCulture)}" +
              "&FID_PW_DATA_INCU_YN=N" +
              "&FID_FAKE_TICK_INCU_YN=";
        var requestUri = new Uri(new Uri(_options.BaseUrl), (isToday ? TodayPath : DailyPath) + query);
        var trId = isToday ? _options.TodayMinuteBarsTrId : _options.DailyMinuteBarsTrId;

        var token = await _tokenManager.GetAccessTokenAsync(cancellationToken).ConfigureAwait(false);
        using var request = new HttpRequestMessage(HttpMethod.Get, requestUri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Add("appkey", _options.AppKey);
        request.Headers.Add("appsecret", _options.AppSecret);
        request.Headers.Add("tr_id", trId);
        request.Headers.Add("custtype", "P");

        _logger.LogDebug(
            "Requesting KIS minute bars: Symbol={Symbol}, Date={Date}, UpTo={UpTo}, TrId={TrId}",
            symbol, date, hour, trId);

        using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
        var root = document.RootElement;

        var rtCd = GetString(root, "rt_cd");
        if (!string.Equals(rtCd, "0", StringComparison.Ordinal))
        {
            var msgCd = GetString(root, "msg_cd") ?? "UNKNOWN";
            var msg1 = GetString(root, "msg1") ?? "Unknown KIS API error";
            throw new InvalidOperationException(
                $"KIS {(isToday ? "inquire-time-itemchartprice" : "inquire-time-dailychartprice")} failed (rt_cd={rtCd}, msg_cd={msgCd}): {msg1}");
        }

        var rows = new List<JsonElement>();
        if (root.TryGetProperty("output2", out var output2) && output2.ValueKind == JsonValueKind.Array)
        {
            foreach (var row in output2.EnumerateArray())
            {
                rows.Add(row.Clone());
            }
        }

        return rows;
    }

    /// <summary>Spaces the queries out by <see cref="KisOptions.MinuteBarRequestInterval"/>.</summary>
    private async Task WaitForTurnAsync(CancellationToken cancellationToken)
    {
        var now = _timeProvider.GetUtcNow();
        if (_nextRequestAt > now)
        {
            await Task.Delay(_nextRequestAt - now, _timeProvider, cancellationToken).ConfigureAwait(false);
        }

        _nextRequestAt = _timeProvider.GetUtcNow() + _options.MinuteBarRequestInterval;
    }

    /// <summary>One answer row as a bar, or <c>null</c> when it is for another date or not usable.</summary>
    private MinuteBar? ParseRow(JsonElement row, string symbol, DateOnly date)
    {
        // Rows of another business date are not this day's bars.
        var rowDate = GetString(row, "stck_bsop_date");
        if (!string.IsNullOrEmpty(rowDate)
            && (!DateOnly.TryParseExact(rowDate, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsedDate)
                || parsedDate != date))
        {
            return null;
        }

        var hour = GetString(row, "stck_cntg_hour");
        if (hour is null
            || hour.Length != 6
            || !int.TryParse(hour.AsSpan(0, 2), NumberStyles.None, CultureInfo.InvariantCulture, out var hh)
            || !int.TryParse(hour.AsSpan(2, 2), NumberStyles.None, CultureInfo.InvariantCulture, out var mm)
            || hh > 23
            || mm > 59)
        {
            return null;
        }

        var open = GetDecimal(row, "stck_oprc");
        var high = GetDecimal(row, "stck_hgpr");
        var low = GetDecimal(row, "stck_lwpr");
        var close = GetDecimal(row, "stck_prpr");
        var volume = GetDecimal(row, "cntg_vol");

        if (open <= 0m || high <= 0m || low <= 0m || close <= 0m
            || low > high || open < low || open > high || close < low || close > high
            || volume < 0m)
        {
            _logger.LogWarning(
                "Ignoring an unusable KIS minute-bar row: Symbol={Symbol}, Date={Date}, Time={Time}",
                symbol, date, hour);
            return null;
        }

        return new MinuteBar(symbol, date, new TimeOnly(hh, mm), open, high, low, close, (long)volume);
    }

    private static string? GetString(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static decimal GetDecimal(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var value))
        {
            return 0m;
        }

        if (value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var number))
        {
            return number;
        }

        return value.ValueKind == JsonValueKind.String
               && decimal.TryParse(value.GetString(), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : 0m;
    }
}
