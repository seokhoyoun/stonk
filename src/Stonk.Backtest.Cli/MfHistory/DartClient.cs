using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Stonk.Backtest.Cli.MfHistory;

/// <summary>What one OpenDART call came to.</summary>
public enum DartOutcome
{
    /// <summary>status 000 (or, for <c>corpCode.xml</c>, a zip file).</summary>
    Ok,

    /// <summary>status 013: no data for what was asked. The answer is kept, so it is not asked again.</summary>
    NoData,

    /// <summary>Today's share is used up; nothing was sent.</summary>
    NoShareLeft,

    /// <summary>010 (not registered), 011 (not usable), 012 (address not allowed), 901 (expired). Stop; check the key.</summary>
    KeyRefused,

    /// <summary>020: the daily limit is reached. Count the day used up; do not knock again.</summary>
    LimitReached,

    /// <summary>Timeouts, network errors, 5xx, 800 (maintenance), 900, after all retries.</summary>
    Failed,

    /// <summary>Too many failures in a row: stop for today.</summary>
    GaveUp,

    /// <summary>An answer this tool does not know (100, 101, 021, …). Stop and look.</summary>
    Unexpected
}

public sealed record DartAnswer(DartOutcome Outcome, byte[]? Body = null, string? Message = null);

/// <summary>
/// Calls OpenDART (docs/magic-formula-history.md, 1). The key goes in the <c>crtfc_key</c> query parameter, so the
/// request address is never written anywhere; what is printed passes through the <see cref="SecretRedactor"/>, which
/// also masks <c>crtfc_key=</c>. One call at a time, at least <see cref="Spacing"/> between the starts of two calls
/// (240 a minute, a quarter of the 1,000 a minute that gets an address blocked for an hour); each attempt takes one
/// call from today's share first. Timeouts, network errors, 5xx, 800 and 900 are tried again after 2, 4 and 8 seconds
/// (four attempts); <see cref="GiveUpAfter"/> failed attempts in a row end the day.
/// </summary>
public sealed partial class DartClient : IDisposable
{
    /// <summary>The address in the developer guide (2026-12). <c>"mfHistoryDartUrl"</c> in the config overrides it.</summary>
    public const string DefaultBaseUrl = "https://opendart.fss.or.kr/api/";

    public static readonly TimeSpan Spacing = TimeSpan.FromMilliseconds(250);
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

    public DartClient(
        Uri baseUrl,
        string key,
        DailyBudget budget,
        TimeProvider time,
        Func<TimeSpan, CancellationToken, Task>? delay,
        HttpMessageHandler? handler)
    {
        if (baseUrl.Scheme != Uri.UriSchemeHttps)
        {
            throw new InvalidOperationException("DART 주소는 https여야 합니다 (키가 주소에 들어갑니다).");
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

    /// <summary>GET <c>&lt;base&gt;/&lt;operation&gt;?crtfc_key=…&amp;…</c>, e.g. <c>company.json</c> with <c>corp_code</c>.</summary>
    public async Task<DartAnswer> GetAsync(string operation, IReadOnlyList<KeyValuePair<string, string>> query, CancellationToken ct)
    {
        string? lastProblem = null;
        for (var attempt = 0; attempt <= RetryDelays.Length; attempt++)
        {
            if (attempt > 0)
            {
                await _delay(RetryDelays[attempt - 1], ct).ConfigureAwait(false);
            }

            if (!_budget.Take(MfApi.Dart))
            {
                return new DartAnswer(DartOutcome.NoShareLeft);
            }

            var (answer, retry) = await SendOnceAsync(operation, query, ct).ConfigureAwait(false);
            if (!retry)
            {
                _failuresInARow = 0;
                return answer;
            }

            lastProblem = answer.Message;
            if (++_failuresInARow >= GiveUpAfter)
            {
                return new DartAnswer(DartOutcome.GaveUp, Message: lastProblem);
            }
        }

        return new DartAnswer(DartOutcome.Failed, Message: lastProblem);
    }

    private async Task<(DartAnswer Answer, bool Retry)> SendOnceAsync(
        string operation,
        IReadOnlyList<KeyValuePair<string, string>> query,
        CancellationToken ct)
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
        var address = new StringBuilder(operation).Append("?crtfc_key=").Append(Uri.EscapeDataString(_key));
        foreach (var (name, value) in query)
        {
            address.Append('&').Append(name).Append('=').Append(Uri.EscapeDataString(value));
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(_baseUrl, address.ToString()));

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
            return (new DartAnswer(DartOutcome.Failed, Message: "시간 초과"), true);
        }
        catch (HttpRequestException ex)
        {
            // Only the kind of error: the exception's text may quote the address, which holds the key.
            return (new DartAnswer(DartOutcome.Failed, Message: $"연결 오류 ({ex.HttpRequestError})"), true);
        }

        using (response)
        {
            var status = (int)response.StatusCode;
            if (status is 408 or 429 || status >= 500)
            {
                return (new DartAnswer(DartOutcome.Failed, Message: $"HTTP {status} {Describe(body)}"), true);
            }

            if (status != 200)
            {
                return (new DartAnswer(DartOutcome.Unexpected, Message: $"HTTP {status} {Describe(body)}"), false);
            }

            if (body.Length >= 2 && body[0] == (byte)'P' && body[1] == (byte)'K')
            {
                return (new DartAnswer(DartOutcome.Ok, body), false); // corpCode.xml: a zip file
            }

            var (code, _) = StatusOf(body);
            return code switch
            {
                "000" => (new DartAnswer(DartOutcome.Ok, body), false),
                "013" => (new DartAnswer(DartOutcome.NoData, body), false),
                "010" or "011" or "012" or "901" => (new DartAnswer(DartOutcome.KeyRefused, Message: Describe(body)), false),
                "020" => (new DartAnswer(DartOutcome.LimitReached, Message: Describe(body)), false),
                "800" or "900" => (new DartAnswer(DartOutcome.Failed, Message: Describe(body)), true),
                null => (new DartAnswer(DartOutcome.Failed, Message: "JSON도 XML도 아닌 답 (점검 중일 수 있음): " + Describe(body)), true),
                _ => (new DartAnswer(DartOutcome.Unexpected, Message: Describe(body)), false)
            };
        }
    }

    /// <summary>
    /// The <c>status</c> and <c>message</c> of an answer: a JSON object (the <c>.json</c> operations) or an XML
    /// <c>&lt;result&gt;</c> (the error answer of <c>corpCode.xml</c>). Null status when neither.
    /// </summary>
    public static (string? Status, string? Message) StatusOf(byte[] body)
    {
        try
        {
            using var json = JsonDocument.Parse(body);
            if (json.RootElement.ValueKind == JsonValueKind.Object)
            {
                var status = json.RootElement.TryGetProperty("status", out var s) ? s.ToString() : null;
                var message = json.RootElement.TryGetProperty("message", out var m) ? m.ToString() : null;
                return (status, message);
            }
        }
        catch (JsonException)
        {
            var text = Encoding.UTF8.GetString(body);
            var status = XmlStatus().Match(text);
            if (status.Success)
            {
                var message = XmlMessage().Match(text);
                return (status.Groups[1].Value, message.Success ? message.Groups[1].Value : null);
            }
        }

        return (null, null);
    }

    /// <summary>The answer's status and message if it has them, else its first characters, with the key taken out first.</summary>
    private string Describe(byte[] body)
    {
        var (status, message) = StatusOf(body);
        var text = status is not null
            ? $"status={status} message={message}"
            : Encoding.UTF8.GetString(body);
        text = text.Replace(_key, SecretRedactor.Mask, StringComparison.Ordinal)
            .Replace(Uri.EscapeDataString(_key), SecretRedactor.Mask, StringComparison.Ordinal)
            .ReplaceLineEndings(" ").Trim();
        return text.Length <= 160 ? text : text[..160] + "…";
    }

    [GeneratedRegex(@"<status>\s*(\w+)\s*</status>", RegexOptions.CultureInvariant)]
    private static partial Regex XmlStatus();

    [GeneratedRegex(@"<message>\s*([^<]*)</message>", RegexOptions.CultureInvariant)]
    private static partial Regex XmlMessage();

    public void Dispose() => _client.Dispose();

    /// <summary>Formats a day as DART wants it (<c>YYYYMMDD</c>).</summary>
    public static string Day(DateOnly day) => day.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
}
