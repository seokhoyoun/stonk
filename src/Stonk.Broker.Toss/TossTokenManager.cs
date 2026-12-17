using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Stonk.Broker.Toss;

public interface ITossTokenManager
{
    /// <summary>A token to send with the next request.</summary>
    Task<string> GetAccessTokenAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// The API answered 401 to this token. The next <see cref="GetAccessTokenAsync"/>
    /// returns another one: a newer token another process has put in the shared
    /// file if there is one, a newly issued one otherwise.
    /// </summary>
    void ReportRejected(string accessToken);

    /// <summary>Where the current token comes from and when it expires. Never the token itself.</summary>
    TossTokenInfo Describe();
}

/// <param name="Origin">"none", "issued by this process", or "read from the shared file".</param>
public sealed record TossTokenInfo(string Origin, DateTimeOffset? ExpiresAt, bool IsShared, string? SharingProblem, int IssuedByThisProcess);

/// <summary>
/// Gets, shares and renews the OAuth 2.0 access token (Client Credentials Grant,
/// <c>POST /oauth2/token</c>, form-encoded; no refresh token: a new token is
/// issued through the same endpoint).
///
/// One valid token per client: a newly issued token revokes the one before at
/// once (401 <c>token-revoked</c>). So a token is only ever issued under the
/// shared file's lock, after looking in the file for one that another process
/// already issued. Two processes started together end up with one token, and a
/// process whose token was replaced by another one picks the newer token up
/// from the file instead of issuing a third.
/// </summary>
public sealed class TossTokenManager : ITossTokenManager, IDisposable
{
    public const string HttpClientName = "Toss";
    private const string TokenPath = "/oauth2/token";

    private readonly IHttpClientFactory? _httpClientFactory;
    private readonly HttpClient? _httpClient;
    private readonly TossOptions _options;
    private readonly TossTokenStore _store;
    private readonly TossRateLimiter _rateLimiter;
    private readonly ILogger<TossTokenManager> _logger;
    private readonly TimeProvider _timeProvider;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly string _fingerprint;

    private TossStoredToken? _current;
    private string _origin = "none";
    private string? _rejectedToken;
    private string? _sharingProblem;
    private bool _warnedNotShared;
    private int _issued;
    private int _revokedYoung;

    public TossTokenManager(
        IHttpClientFactory httpClientFactory,
        IOptions<TossOptions> options,
        TossRateLimiter rateLimiter,
        ILogger<TossTokenManager> logger,
        TimeProvider? timeProvider = null)
        : this(options, rateLimiter, logger, timeProvider)
    {
        _httpClientFactory = httpClientFactory ?? throw new ArgumentNullException(nameof(httpClientFactory));
    }

    public TossTokenManager(
        HttpClient httpClient,
        IOptions<TossOptions> options,
        TossRateLimiter rateLimiter,
        ILogger<TossTokenManager> logger,
        TimeProvider? timeProvider = null)
        : this(options, rateLimiter, logger, timeProvider)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
    }

    private TossTokenManager(
        IOptions<TossOptions> options,
        TossRateLimiter rateLimiter,
        ILogger<TossTokenManager> logger,
        TimeProvider? timeProvider)
    {
        _options = (options ?? throw new ArgumentNullException(nameof(options))).Value;
        _rateLimiter = rateLimiter ?? throw new ArgumentNullException(nameof(rateLimiter));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _timeProvider = timeProvider ?? TimeProvider.System;
        _store = new TossTokenStore(_options.TokenFilePath);
        _fingerprint = TossTokenStore.Fingerprint(_options.ClientId);
    }

    public async Task<string> GetAccessTokenAsync(CancellationToken cancellationToken = default)
    {
        var current = _current;
        if (IsUsable(current))
        {
            return current!.AccessToken;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (IsUsable(_current))
            {
                return _current!.AccessToken;
            }

            _options.EnsureCredentials();
            _sharingProblem = _store.TryPrepare();
            if (_sharingProblem is not null)
            {
                return await IssueWithoutSharingAsync(cancellationToken).ConfigureAwait(false);
            }

            using (await _store.AcquireLockAsync(_timeProvider, cancellationToken).ConfigureAwait(false))
            {
                // Another process may have issued a token while this one waited.
                var stored = _store.Read();
                if (stored is not null && stored.ClientFingerprint == _fingerprint && IsUsable(stored))
                {
                    _current = stored;
                    _origin = "read from the shared file";
                    _logger.LogInformation(
                        "Using the Toss access token another process on this server issued (expires {ExpiresAt:O}).",
                        stored.ExpiresAt);
                    return stored.AccessToken;
                }

                RefuseToFightOverTheToken(stored is not null && stored.ClientFingerprint == _fingerprint ? stored : _current);
                var issued = await IssueAsync(cancellationToken).ConfigureAwait(false);
                _store.Write(issued);
                _current = issued;
                _origin = "issued by this process";
                return issued.AccessToken;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public void ReportRejected(string accessToken)
    {
        if (string.IsNullOrEmpty(accessToken))
        {
            return;
        }

        _rejectedToken = accessToken;
    }

    public TossTokenInfo Describe() => new(_origin, _current?.ExpiresAt, _sharingProblem is null && _current is not null, _sharingProblem, _issued);

    public void Dispose() => _gate.Dispose();

    private bool IsUsable(TossStoredToken? token) =>
        token is not null
        && !string.Equals(token.AccessToken, _rejectedToken, StringComparison.Ordinal)
        && _timeProvider.GetUtcNow() < token.ExpiresAt - _options.TokenRefreshBuffer;

    private async Task<string> IssueWithoutSharingAsync(CancellationToken cancellationToken)
    {
        if (!_warnedNotShared)
        {
            _logger.LogWarning(
                "The Toss access token is NOT shared with other processes on this server: {Problem} " +
                "It is kept in memory only. Any other program that gets a token for the same client " +
                "(a manual command, a test with curl) revokes this one, and this process then revokes that one in turn. " +
                "On the server the folder comes from StateDirectory=stonk-worker in stonk-worker.service: " +
                "run deploy/linux/install.sh again and restart the worker (docs/server-setup.md).",
                _sharingProblem);
            _warnedNotShared = true;
        }

        RefuseToFightOverTheToken(_current);
        var issued = await IssueAsync(cancellationToken).ConfigureAwait(false);
        _current = issued;
        _origin = "issued by this process";
        return issued.AccessToken;
    }

    /// <summary>
    /// When the newest token was revoked almost as soon as it was issued, another
    /// program is issuing tokens for the same client. Issuing again would only
    /// revoke that program's token, which would then revoke ours: stop instead.
    /// Every time it happens again the wait doubles (1, 2, 4 ... 32 times
    /// <see cref="TossOptions.MinTokenIssueInterval"/>), so two programs that cannot
    /// share a token do not keep revoking each other minute after minute.
    /// </summary>
    private void RefuseToFightOverTheToken(TossStoredToken? newest)
    {
        if (newest is null || !string.Equals(newest.AccessToken, _rejectedToken, StringComparison.Ordinal))
        {
            _revokedYoung = 0; // nothing was revoked: there is no token yet, or it simply expired
            return;
        }

        var age = _timeProvider.GetUtcNow() - newest.IssuedAt;
        var required = _options.MinTokenIssueInterval * Math.Pow(2, Math.Min(_revokedYoung, 5));
        if (age < required)
        {
            var wait = required - age;
            throw new TossApiException(
                HttpStatusCode.Unauthorized,
                "token-contention",
                $"the access token was revoked {(int)age.TotalSeconds}s after it was issued, so another program is issuing tokens for the same client; not issuing a new one for {(int)Math.Ceiling(wait.TotalSeconds)}s",
                requestId: null,
                operation: "token issue");
        }

        // A revoked token is replaced, but the next one has to live longer before it is replaced again.
        _revokedYoung++;
    }

    private async Task<TossStoredToken> IssueAsync(CancellationToken cancellationToken)
    {
        await _rateLimiter.WaitAsync(TossRateLimitGroup.Auth, cancellationToken).ConfigureAwait(false);

        var client = _httpClient ?? _httpClientFactory!.CreateClient(HttpClientName);
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(new Uri(_options.BaseUrl), TokenPath))
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "client_credentials",
                ["client_id"] = _options.ClientId,
                ["client_secret"] = _options.ClientSecret
            })
        };

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_options.RequestTimeout);
        using var response = await client.SendAsync(request, timeout.Token).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            // The token endpoint answers in the OAuth2 form: { "error": "...", "error_description": "..." }.
            var (error, description) = ReadOAuthError(body);
            throw new TossApiException(response.StatusCode, error, description, requestId: null, operation: "token issue");
        }

        string? accessToken = null;
        long expiresIn = 0;
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.TryGetProperty("access_token", out var tokenElement) && tokenElement.ValueKind == JsonValueKind.String)
            {
                accessToken = tokenElement.GetString();
            }

            if (root.TryGetProperty("expires_in", out var expiresElement) && expiresElement.TryGetInt64(out var seconds))
            {
                expiresIn = seconds;
            }
        }
        catch (JsonException)
        {
            // handled below as "no token in the answer"
        }

        if (string.IsNullOrWhiteSpace(accessToken) || expiresIn <= 0)
        {
            throw new TossApiException(
                response.StatusCode, "invalid-token-response", "the answer held no access_token or no expires_in", null, "token issue");
        }

        var now = _timeProvider.GetUtcNow();
        _issued++;
        _logger.LogInformation(
            "Issued a new Toss access token (valid for {Minutes} minutes). Any token issued before it is now revoked.",
            expiresIn / 60);
        return new TossStoredToken(accessToken, now, now.AddSeconds(expiresIn), _fingerprint);
    }

    private static (string Error, string? Description) ReadOAuthError(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                // { "error": "invalid_client", ... } from the token endpoint itself.
                if (root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String)
                {
                    var description = root.TryGetProperty("error_description", out var d) && d.ValueKind == JsonValueKind.String
                        ? d.GetString()
                        : null;
                    return (error.GetString() ?? "unknown", description);
                }

                // { "error": { "code": "...", "message": "..." } } from the layer in front of it (429, edge-blocked).
                if (root.TryGetProperty("error", out var envelope) && envelope.ValueKind == JsonValueKind.Object)
                {
                    var code = envelope.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
                    var message = envelope.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
                    return (code ?? "unknown", message);
                }
            }
        }
        catch (JsonException)
        {
            // not JSON
        }

        return ("unknown", null);
    }
}
