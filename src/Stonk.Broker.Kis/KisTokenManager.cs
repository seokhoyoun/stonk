using System.Net.Http.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Stonk.Broker.Kis;

public sealed class KisTokenManager : IKisTokenManager, IDisposable
{
    public const string HttpClientName = "KisTokenClient";
    private const string TokenEndpoint = "/oauth2/tokenP";

    private readonly IHttpClientFactory? _httpClientFactory;
    private readonly HttpClient? _httpClient;
    private readonly KisOptions _options;
    private readonly ILogger<KisTokenManager> _logger;
    private readonly TimeProvider _timeProvider;
    private readonly SemaphoreSlim _refreshLock = new(1, 1);

    private string? _cachedToken;
    private DateTimeOffset _expiresAtUtc = DateTimeOffset.MinValue;

    public KisTokenManager(
        IHttpClientFactory httpClientFactory,
        IOptions<KisOptions> options,
        ILogger<KisTokenManager> logger,
        TimeProvider? timeProvider = null)
    {
        _httpClientFactory = httpClientFactory ?? throw new ArgumentNullException(nameof(httpClientFactory));
        _options = (options ?? throw new ArgumentNullException(nameof(options))).Value;
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public KisTokenManager(
        HttpClient httpClient,
        IOptions<KisOptions> options,
        ILogger<KisTokenManager> logger,
        TimeProvider? timeProvider = null)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _options = (options ?? throw new ArgumentNullException(nameof(options))).Value;
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task<string> GetAccessTokenAsync(CancellationToken cancellationToken = default)
    {
        if (HasValidCachedToken())
        {
            return _cachedToken!;
        }

        await _refreshLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (HasValidCachedToken())
            {
                return _cachedToken!;
            }

            return await AcquireTokenCoreAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _refreshLock.Release();
        }
    }

    public void InvalidateToken()
    {
        _cachedToken = null;
        _expiresAtUtc = DateTimeOffset.MinValue;
    }

    private bool HasValidCachedToken()
    {
        if (string.IsNullOrEmpty(_cachedToken))
        {
            return false;
        }

        var nowUtc = _timeProvider.GetUtcNow();
        var refreshAtUtc = _expiresAtUtc - _options.TokenRefreshBuffer;
        return nowUtc < refreshAtUtc;
    }

    private async Task<string> AcquireTokenCoreAsync(CancellationToken cancellationToken)
    {
        _options.EnsureApiCredentials();

        var requestUri = new Uri(new Uri(_options.BaseUrl), TokenEndpoint);
        var payload = new TokenRequest(
            GrantType: "client_credentials",
            AppKey: _options.AppKey,
            AppSecret: _options.AppSecret);

        _logger.LogInformation(
            "Requesting KIS OAuth2 access token from {BaseUrl} (IsPaper={IsPaper})",
            _options.BaseUrl,
            _options.IsPaper);

        var client = _httpClient ?? _httpClientFactory!.CreateClient(HttpClientName);

        using var response = await client
            .PostAsJsonAsync(requestUri, payload, cancellationToken)
            .ConfigureAwait(false);

        response.EnsureSuccessStatusCode();

        var tokenResponse = await response.Content
            .ReadFromJsonAsync<TokenResponse>(cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        if (tokenResponse is null || string.IsNullOrWhiteSpace(tokenResponse.AccessToken))
        {
            throw new InvalidOperationException("KIS OAuth2 response did not contain a valid access_token.");
        }

        var expiresInSeconds = tokenResponse.ExpiresIn > 0 ? tokenResponse.ExpiresIn : 86400;
        var nowUtc = _timeProvider.GetUtcNow();
        _cachedToken = tokenResponse.AccessToken;
        _expiresAtUtc = nowUtc.AddSeconds(expiresInSeconds);

        _logger.LogInformation(
            "Acquired KIS OAuth2 access token (expires in {ExpiresInSeconds}s, proactive refresh at {RefreshAtUtc:O})",
            expiresInSeconds,
            _expiresAtUtc - _options.TokenRefreshBuffer);

        return _cachedToken;
    }

    public void Dispose()
    {
        _refreshLock.Dispose();
    }

    private sealed record TokenRequest(
        [property: JsonPropertyName("grant_type")] string GrantType,
        [property: JsonPropertyName("appkey")] string AppKey,
        [property: JsonPropertyName("appsecret")] string AppSecret);

    private sealed record TokenResponse(
        [property: JsonPropertyName("access_token")] string? AccessToken,
        [property: JsonPropertyName("token_type")] string? TokenType,
        [property: JsonPropertyName("expires_in")] int ExpiresIn,
        [property: JsonPropertyName("access_token_token_expired")] string? ExpiresAtKst);
}
