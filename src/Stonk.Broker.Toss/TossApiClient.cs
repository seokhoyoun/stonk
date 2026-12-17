using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Stonk.Broker.Toss;

/// <summary>A successful answer: its <c>result</c> and the time the server said it was.</summary>
internal sealed record TossResponse(JsonElement Result, DateTimeOffset? ServerDate);

/// <summary>
/// Sends one request to the Toss API and deals with what every endpoint has in
/// common: the bearer token (and one new token after a 401), the account header,
/// the rate limit group (and waiting out a 429 as its Retry-After header asks),
/// and the error envelope <c>{ "error": { requestId, code, message, data } }</c>.
///
/// It never logs a token, a secret or the account header.
/// </summary>
internal sealed class TossApiClient
{
    public const string AccountHeader = "X-Tossinvest-Account";

    private readonly IHttpClientFactory? _httpClientFactory;
    private readonly HttpClient? _httpClient;
    private readonly ITossTokenManager _tokens;
    private readonly TossRateLimiter _rateLimiter;
    private readonly TossOptions _options;
    private readonly ILogger<TossApiClient> _logger;

    public TossApiClient(
        IHttpClientFactory httpClientFactory,
        ITossTokenManager tokens,
        TossRateLimiter rateLimiter,
        IOptions<TossOptions> options,
        ILogger<TossApiClient> logger)
        : this(tokens, rateLimiter, options, logger)
    {
        _httpClientFactory = httpClientFactory ?? throw new ArgumentNullException(nameof(httpClientFactory));
    }

    public TossApiClient(
        HttpClient httpClient,
        ITossTokenManager tokens,
        TossRateLimiter rateLimiter,
        IOptions<TossOptions> options,
        ILogger<TossApiClient> logger)
        : this(tokens, rateLimiter, options, logger)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
    }

    private TossApiClient(
        ITossTokenManager tokens,
        TossRateLimiter rateLimiter,
        IOptions<TossOptions> options,
        ILogger<TossApiClient> logger)
    {
        _tokens = tokens ?? throw new ArgumentNullException(nameof(tokens));
        _rateLimiter = rateLimiter ?? throw new ArgumentNullException(nameof(rateLimiter));
        _options = (options ?? throw new ArgumentNullException(nameof(options))).Value;
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public Task<TossResponse> GetAsync(
        TossRateLimitGroup group,
        string operation,
        string pathAndQuery,
        long? accountSeq,
        CancellationToken cancellationToken) =>
        SendAsync(HttpMethod.Get, group, operation, pathAndQuery, accountSeq, jsonBody: null, cancellationToken);

    public Task<TossResponse> PostAsync(
        TossRateLimitGroup group,
        string operation,
        string path,
        long? accountSeq,
        string jsonBody,
        CancellationToken cancellationToken) =>
        SendAsync(HttpMethod.Post, group, operation, path, accountSeq, jsonBody, cancellationToken);

    private async Task<TossResponse> SendAsync(
        HttpMethod method,
        TossRateLimitGroup group,
        string operation,
        string pathAndQuery,
        long? accountSeq,
        string? jsonBody,
        CancellationToken cancellationToken)
    {
        _options.EnsureCredentials();
        var client = _httpClient ?? _httpClientFactory!.CreateClient(TossTokenManager.HttpClientName);
        var uri = new Uri(new Uri(_options.BaseUrl), pathAndQuery);
        var retriedAfterUnauthorized = false;
        var rateLimitRetries = 0;

        while (true)
        {
            await _rateLimiter.WaitAsync(group, cancellationToken).ConfigureAwait(false);
            var token = await _tokens.GetAccessTokenAsync(cancellationToken).ConfigureAwait(false);

            using var request = new HttpRequestMessage(method, uri);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            if (accountSeq is not null)
            {
                request.Headers.Add(AccountHeader, accountSeq.Value.ToString(CultureInfo.InvariantCulture));
            }

            if (jsonBody is not null)
            {
                request.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(_options.RequestTimeout);
            using var response = await client.SendAsync(request, timeout.Token).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);

            if (response.IsSuccessStatusCode)
            {
                return new TossResponse(ReadResult(body, response.StatusCode, operation), response.Headers.Date);
            }

            var (code, message, requestId) = ReadError(body, response);

            // 401: the token is no good (expired, or replaced by a newer one). Get another
            // one, once. A second 401 is reported, not answered with yet another token.
            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                _tokens.ReportRejected(token);
                if (!retriedAfterUnauthorized)
                {
                    retriedAfterUnauthorized = true;
                    _logger.LogInformation(
                        "Toss {Operation} answered 401 {Code}; getting the current access token and trying once more.",
                        operation, code);
                    continue;
                }
            }

            // 429: wait as long as the API asks (plus a little), then try again a few times.
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                var retryAfter = ReadRetryAfterSeconds(response);
                var pause = TimeSpan.FromSeconds(retryAfter ?? 1) + TimeSpan.FromMilliseconds(Random.Shared.Next(50, 300));
                _rateLimiter.PauseFor(group, pause);
                if (rateLimitRetries < _options.MaxRateLimitRetries)
                {
                    rateLimitRetries++;
                    _logger.LogWarning(
                        "Toss {Operation} hit the rate limit of group {Group} ({Code}); waiting {Seconds:F1}s (attempt {Attempt} of {Max}).",
                        operation, group, code, pause.TotalSeconds, rateLimitRetries, _options.MaxRateLimitRetries);
                    continue;
                }

                throw new TossApiException(response.StatusCode, code, message, requestId, operation) { RetryAfterSeconds = retryAfter };
            }

            throw new TossApiException(response.StatusCode, code, message, requestId, operation);
        }
    }

    private static JsonElement ReadResult(string body, HttpStatusCode status, string operation)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("result", out var result))
            {
                return result.Clone();
            }
        }
        catch (JsonException)
        {
            // handled below
        }

        throw new TossApiException(status, "invalid-response", "the answer held no result", null, operation);
    }

    private static (string Code, string? Message, string? RequestId) ReadError(string body, HttpResponseMessage response)
    {
        string? code = null;
        string? message = null;
        string? requestId = null;
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("error", out var error)
                && error.ValueKind == JsonValueKind.Object)
            {
                code = GetString(error, "code");
                message = GetString(error, "message");
                requestId = GetString(error, "requestId");
            }
        }
        catch (JsonException)
        {
            // an error without a JSON body (a proxy in front of the API)
        }

        if (string.IsNullOrEmpty(requestId) && response.Headers.TryGetValues("X-Request-Id", out var ids))
        {
            requestId = ids.FirstOrDefault();
        }

        return (string.IsNullOrEmpty(code) ? "unknown" : code, message, requestId);
    }

    private static int? ReadRetryAfterSeconds(HttpResponseMessage response)
    {
        if (response.Headers.RetryAfter?.Delta is { } delta)
        {
            return (int)Math.Ceiling(delta.TotalSeconds);
        }

        return response.Headers.TryGetValues("Retry-After", out var values)
               && int.TryParse(values.FirstOrDefault(), NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
            ? seconds
            : null;
    }

    internal static string? GetString(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    /// <summary>A decimal the API sends as a string ("72000", "0.00015"), or <c>null</c> when absent or null.</summary>
    internal static decimal? GetDecimal(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var value))
        {
            return null;
        }

        if (value.ValueKind == JsonValueKind.String
            && decimal.TryParse(value.GetString(), NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }

        return value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var number) ? number : null;
    }

    internal static DateTimeOffset? GetDateTime(JsonElement element, string name)
    {
        var text = GetString(element, name);
        return text is not null
               && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var value)
            ? value
            : null;
    }
}
