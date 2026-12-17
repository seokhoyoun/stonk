namespace Stonk.Broker.Toss;

/// <summary>
/// Settings of the Toss Securities Open API adapter. There is no paper-trading
/// server: every call goes to the real account's API, and the only thing that
/// keeps orders from being sent is DryRun (Stonk.Core.Trading.OrderSubmissionGate).
/// </summary>
public sealed class TossOptions
{
    public const string SectionName = "Toss";

    public const string ClientIdEnvironmentVariable = "TOSS_CLIENT_ID";
    public const string ClientSecretEnvironmentVariable = "TOSS_CLIENT_SECRET";
    public const string AccountSeqEnvironmentVariable = "TOSS_ACCOUNT_SEQ";

    public string BaseUrl { get; set; } = "https://openapi.tossinvest.com";

    public string ClientId { get; set; } = string.Empty;

    public string ClientSecret { get; set; } = string.Empty;

    /// <summary>
    /// The account to use (the <c>accountSeq</c> of the account list), or <c>null</c> to
    /// use the only account when there is exactly one. With several accounts and no
    /// choice made here, every account call, orders included, is refused.
    /// </summary>
    public long? AccountSeq { get; set; }

    /// <summary>
    /// Set when <c>TOSS_ACCOUNT_SEQ</c> holds something that is not an account
    /// sequence. Account calls are then refused: a mistyped account must not
    /// silently become "use whatever account there is".
    /// </summary>
    public string? AccountSeqProblem { get; set; }

    /// <summary>Get a new token this long before the current one expires.</summary>
    public TimeSpan TokenRefreshBuffer { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>
    /// The file all processes on this server share the access token through. The API
    /// allows one valid token per client: a new one revokes the one before. Its
    /// folder's parent must exist (on the server: the worker's state directory).
    /// </summary>
    public string TokenFilePath { get; set; } = "/var/lib/stonk-worker/toss/token.json";

    /// <summary>
    /// Never ask for a new token sooner than this after the last one. If a token is
    /// revoked faster than that, something else is issuing tokens for the same
    /// client, and issuing again would only revoke that one in turn.
    /// </summary>
    public TimeSpan MinTokenIssueInterval { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>Time one HTTP request may take.</summary>
    public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>How many times a request that got 429 is sent again after waiting.</summary>
    public int MaxRateLimitRetries { get; set; } = 3;

    /// <summary>
    /// Part of each documented per-second limit this client lets itself use (0.5 = half).
    /// </summary>
    public double RateLimitShare { get; set; } = 0.5;

    /// <summary>How many times an order whose answer never came is sent again with the same clientOrderId.</summary>
    public int OrderUnknownOutcomeRetries { get; set; } = 2;

    /// <summary>
    /// A one-minute candle counts as finished only when the time is at least this
    /// far past its end. The candle query also returns the minute that is still
    /// trading; that one must never be taken for a finished bar.
    /// </summary>
    public TimeSpan CandleCompletionMargin { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>How long to wait before asking again for a calendar day whose lookup failed.</summary>
    public TimeSpan CalendarRetryInterval { get; set; } = TimeSpan.FromSeconds(60);

    public bool HasCredentials =>
        !string.IsNullOrWhiteSpace(ClientId) && !string.IsNullOrWhiteSpace(ClientSecret);

    public void EnsureCredentials()
    {
        if (!HasCredentials)
        {
            throw new InvalidOperationException(
                $"Toss API credentials are missing. Set {ClientIdEnvironmentVariable} and {ClientSecretEnvironmentVariable} in the environment.");
        }
    }
}
