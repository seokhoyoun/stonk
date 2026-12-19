using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Stonk.Backtest.Cli.MfHistory;

/// <summary>
/// The two 금융위원회 services on data.go.kr that mf-history reads (docs/magic-formula-history.md, 1):
/// the stock prices of one day (close, listed shares, market cap; KOSPI, KOSDAQ and KONEX) and the
/// listed items of one day (name, ISIN, company registration number; no preferred shares). One call
/// per service per day: <c>basDt=YYYYMMDD</c>, <see cref="RowsPerPage"/> rows, JSON.
/// </summary>
public sealed record DataGoApi(string Name, string Service, string Operation)
{
    /// <summary>The address in the user guide (2026-12). <c>"mfHistoryDataGoUrl"</c> in the config overrides it.</summary>
    public const string DefaultBaseUrl = "https://apis.data.go.kr/1160100/";

    /// <summary>The most one page may hold (user guide 0.1). One day is about 2,800 rows.</summary>
    public const int RowsPerPage = 10_000;

    public static readonly DataGoApi StockPrice = new("stock-price", "GetStockSecuritiesInfoService_V3", "getStockPriceInfo_V3");
    public static readonly DataGoApi ListedInfo = new("listed-info", "GetKrxListedInfoService_V3", "getItemInfo_V3");

    /// <summary>In the order a day is fetched: prices first (an empty day is a closed day), then the listed items.</summary>
    public static readonly DataGoApi[] All = [StockPrice, ListedInfo];

    /// <summary><c>raw/datago/&lt;name&gt;/&lt;yyyy&gt;/&lt;yyyyMMdd&gt;.json.gz</c>: the answer as received.</summary>
    public string RawPath(DateOnly day) =>
        Path.Combine(MfHistoryStore.Raw, "datago", Name, day.Year.ToString(CultureInfo.InvariantCulture),
            day.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + ".json.gz");
}

/// <summary>What one data.go.kr call came to.</summary>
public enum DataGoOutcome
{
    /// <summary>An answer with its rows (possibly none: a closed day, or a day not out yet).</summary>
    Rows,

    /// <summary>Today's share is used up; nothing was sent.</summary>
    NoShareLeft,

    /// <summary>The key is not registered, expired, or the service is not approved for it. Stop; check the key.</summary>
    KeyRefused,

    /// <summary>The service's daily quota is used up. Count the day used up; do not knock again.</summary>
    LimitReached,

    /// <summary>Timeouts, network errors, 5xx, the gateway's own temporary errors, after all retries.</summary>
    Failed,

    /// <summary>Too many failures in a row: stop for today.</summary>
    GaveUp,

    /// <summary>An answer this tool does not know, or a day that did not fit in one page. Stop and look.</summary>
    Unexpected
}

public sealed record DataGoAnswer(DataGoOutcome Outcome, byte[]? Body = null, int RowCount = 0, string? Message = null);

/// <summary>
/// Calls one data.go.kr service for one day. The key goes in the <c>serviceKey</c> query parameter (the
/// service allows nothing else), so the request address is never written anywhere; what is printed passes
/// through the <see cref="SecretRedactor"/>, which also masks <c>serviceKey=</c>. One call at a time, at least
/// <see cref="Spacing"/> between the starts of two calls (the service allows 30 a second); each attempt takes
/// one call from today's share first. Timeouts, network errors, 5xx and the gateway's temporary errors are
/// tried again after 2, 4 and 8 seconds (four attempts, like the screener); <see cref="GiveUpAfter"/> failed
/// attempts in a row end the day.
/// </summary>
public sealed partial class DataGoClient : IDisposable
{
    public static readonly TimeSpan Spacing = TimeSpan.FromMilliseconds(500);
    public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan[] RetryDelays = [TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(8)];
    public const int GiveUpAfter = 20;

    private readonly HttpClient _client;
    private readonly Uri _baseUrl;
    private readonly string _key;
    private readonly DailyBudget _budget;
    private readonly TimeProvider _time;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private DateTimeOffset? _lastStart;
    private int _failuresInARow;

    public DataGoClient(
        Uri baseUrl,
        string key,
        DailyBudget budget,
        TimeProvider time,
        Func<TimeSpan, CancellationToken, Task>? delay,
        HttpMessageHandler? handler)
    {
        if (baseUrl.Scheme != Uri.UriSchemeHttps)
        {
            throw new InvalidOperationException("data.go.kr 주소는 https여야 합니다 (키가 주소에 들어갑니다).");
        }

        _baseUrl = baseUrl.AbsoluteUri.EndsWith('/') ? baseUrl : new Uri(baseUrl.AbsoluteUri + "/");
        _key = key;
        _budget = budget;
        _time = time;
        _delay = delay ?? ((t, ct) => Task.Delay(t, ct));
        var ownHandler = handler is null;
        handler ??= new SocketsHttpHandler
        {
            UseCookies = false,
            AllowAutoRedirect = false, // a redirect would carry the key in its address to wherever it points
            AutomaticDecompression = DecompressionMethods.All,
            ConnectTimeout = TimeSpan.FromSeconds(10)
        };
        _client = new HttpClient(handler, disposeHandler: ownHandler) { Timeout = Timeout.InfiniteTimeSpan };
    }

    /// <summary>Calls actually sent by this client (each attempt counts).</summary>
    public int Calls { get; private set; }

    public async Task<DataGoAnswer> GetAsync(DataGoApi api, DateOnly day, CancellationToken ct)
    {
        string? lastProblem = null;
        for (var attempt = 0; attempt <= RetryDelays.Length; attempt++)
        {
            if (attempt > 0)
            {
                await _delay(RetryDelays[attempt - 1], ct).ConfigureAwait(false);
            }

            if (!_budget.Take(MfApi.DataGo))
            {
                return new DataGoAnswer(DataGoOutcome.NoShareLeft);
            }

            var (answer, retry) = await SendOnceAsync(api, day, ct).ConfigureAwait(false);
            if (!retry)
            {
                _failuresInARow = 0;
                return answer;
            }

            lastProblem = answer.Message;
            if (++_failuresInARow >= GiveUpAfter)
            {
                return new DataGoAnswer(DataGoOutcome.GaveUp, Message: lastProblem);
            }
        }

        return new DataGoAnswer(DataGoOutcome.Failed, Message: lastProblem);
    }

    private async Task<(DataGoAnswer Answer, bool Retry)> SendOnceAsync(DataGoApi api, DateOnly day, CancellationToken ct)
    {
        if (_lastStart is { } last)
        {
            var wait = Spacing - (_time.GetUtcNow() - last);
            if (wait > TimeSpan.Zero)
            {
                await _delay(wait, ct).ConfigureAwait(false);
            }
        }

        _lastStart = _time.GetUtcNow();
        Calls++;
        var uri = new Uri(_baseUrl, string.Create(CultureInfo.InvariantCulture,
            $"{api.Service}/{api.Operation}?serviceKey={Uri.EscapeDataString(_key)}&numOfRows={DataGoApi.RowsPerPage}&pageNo=1&resultType=json&basDt={day:yyyyMMdd}"));
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Accept.ParseAdd("application/json");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(RequestTimeout);
        HttpResponseMessage response;
        byte[] body;
        try
        {
            response = await _client.SendAsync(request, timeout.Token).ConfigureAwait(false);
            body = await response.Content.ReadAsByteArrayAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return (new DataGoAnswer(DataGoOutcome.Failed, Message: "시간 초과"), true);
        }
        catch (HttpRequestException ex)
        {
            // Only the kind of error: the exception's text may quote the address, which holds the key.
            return (new DataGoAnswer(DataGoOutcome.Failed, Message: $"연결 오류 ({ex.HttpRequestError})"), true);
        }

        using (response)
        {
            var status = (int)response.StatusCode;
            var text = Describe(body);
            if (status is 401 or 403)
            {
                return (new DataGoAnswer(DataGoOutcome.KeyRefused, Message: $"HTTP {status} {text}"), false);
            }

            if (status == 429)
            {
                // The gateway uses 429 both for "too many at once" (try again) and "today's quota is used up" (stop).
                return text.Contains("quota", StringComparison.OrdinalIgnoreCase)
                    ? (new DataGoAnswer(DataGoOutcome.LimitReached, Message: $"HTTP 429 {text}"), false)
                    : (new DataGoAnswer(DataGoOutcome.Failed, Message: $"HTTP 429 {text}"), true);
            }

            if (status == 408 || status >= 500)
            {
                return (new DataGoAnswer(DataGoOutcome.Failed, Message: $"HTTP {status} {text}"), true);
            }

            if (status != 200)
            {
                return (new DataGoAnswer(DataGoOutcome.Unexpected, Message: $"HTTP {status} {text}"), false);
            }

            return Read(body);
        }
    }

    /// <summary>
    /// A 200 answer: <c>response.header.resultCode</c> "00" with <c>response.body.items.item</c> rows; or the
    /// gateway's error (a result code in JSON, or the older XML <c>returnReasonCode</c>); or not readable at all.
    /// </summary>
    private (DataGoAnswer, bool) Read(byte[] body)
    {
        JsonDocument json;
        try
        {
            json = JsonDocument.Parse(body);
        }
        catch (JsonException)
        {
            var reason = XmlReasonCode().Match(Encoding.UTF8.GetString(body));
            return reason.Success
                ? ByCode(reason.Groups[1].Value, Describe(body))
                : (new DataGoAnswer(DataGoOutcome.Failed, Message: "JSON이 아닌 답 (점검 중일 수 있음): " + Describe(body)), true);
        }

        using (json)
        {
            if (!json.RootElement.TryGetProperty("response", out var response)
                || !response.TryGetProperty("header", out var header))
            {
                return (new DataGoAnswer(DataGoOutcome.Unexpected, Message: Describe(body)), false);
            }

            var code = header.TryGetProperty("resultCode", out var c) ? c.ToString() : string.Empty;
            if (code != "00")
            {
                return ByCode(code, Describe(body));
            }

            var rows = DataGoRows.Count(body);
            var total = response.TryGetProperty("body", out var b) && b.TryGetProperty("totalCount", out var t)
                && int.TryParse(t.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : rows;
            if (total > rows)
            {
                return (new DataGoAnswer(DataGoOutcome.Unexpected,
                    Message: $"하루가 한 쪽({DataGoApi.RowsPerPage:N0}행)에 다 들지 않음: totalCount {total}, 받은 행 {rows}"), false);
            }

            return (new DataGoAnswer(DataGoOutcome.Rows, body, rows), false);
        }
    }

    /// <summary>The gateway's codes (data.go.kr's error table): 20, 30, 31 key; 22 quota; 01, 04, 05, 23 temporary.</summary>
    private static (DataGoAnswer, bool) ByCode(string code, string text) => code switch
    {
        "20" or "30" or "31" or "32" or "33" => (new DataGoAnswer(DataGoOutcome.KeyRefused, Message: text), false),
        "22" => (new DataGoAnswer(DataGoOutcome.LimitReached, Message: text), false),
        "01" or "04" or "05" or "23" or "99" => (new DataGoAnswer(DataGoOutcome.Failed, Message: text), true),
        _ => (new DataGoAnswer(DataGoOutcome.Unexpected, Message: text), false)
    };

    /// <summary>
    /// The answer's result code and message if it has them, else its first characters. The key (plain or
    /// URL-encoded) is taken out before cutting, so a cut can never leave a piece of it behind.
    /// </summary>
    private string Describe(byte[] body)
    {
        var text = Encoding.UTF8.GetString(body)
            .Replace(_key, SecretRedactor.Mask, StringComparison.Ordinal)
            .Replace(Uri.EscapeDataString(_key), SecretRedactor.Mask, StringComparison.Ordinal);
        try
        {
            using var json = JsonDocument.Parse(body);
            if (json.RootElement.TryGetProperty("response", out var r) && r.TryGetProperty("header", out var h))
            {
                return Clip($"resultCode={Field(h, "resultCode")} resultMsg={Field(h, "resultMsg")}".Replace(_key, SecretRedactor.Mask, StringComparison.Ordinal));
            }
        }
        catch (JsonException)
        {
            var reason = XmlReasonCode().Match(text);
            var auth = XmlAuthMessage().Match(text);
            if (reason.Success || auth.Success)
            {
                return Clip($"returnReasonCode={reason.Groups[1].Value} returnAuthMsg={auth.Groups[1].Value}");
            }
        }

        return Clip(text);
    }

    private static string Field(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) ? value.ToString() : string.Empty;

    private static string Clip(string text)
    {
        text = text.ReplaceLineEndings(" ").Trim();
        return text.Length <= 160 ? text : text[..160] + "…";
    }

    [GeneratedRegex(@"<returnReasonCode>\s*(\w+)\s*</returnReasonCode>", RegexOptions.CultureInvariant)]
    private static partial Regex XmlReasonCode();

    [GeneratedRegex(@"<returnAuthMsg>\s*([^<]*)</returnAuthMsg>", RegexOptions.CultureInvariant)]
    private static partial Regex XmlAuthMessage();

    public void Dispose() => _client.Dispose();
}

/// <summary>The rows of a data.go.kr answer, <c>response.body.items.item</c>, every value as text.</summary>
public static class DataGoRows
{
    public static List<Dictionary<string, string>> Read(byte[] body)
    {
        using var json = JsonDocument.Parse(body);
        if (!json.RootElement.TryGetProperty("response", out var response)
            || !response.TryGetProperty("body", out var b)
            || !b.TryGetProperty("items", out var items)
            || items.ValueKind != JsonValueKind.Object // an empty day comes as "items": ""
            || !items.TryGetProperty("item", out var item))
        {
            return [];
        }

        var rows = item.ValueKind switch
        {
            JsonValueKind.Array => item.EnumerateArray().ToList(),
            JsonValueKind.Object => [item],
            _ => []
        };
        return rows
            .Where(r => r.ValueKind == JsonValueKind.Object)
            .Select(r => r.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.ToString(), StringComparer.Ordinal))
            .ToList();
    }

    public static int Count(byte[] body) => Read(body).Count;
}
