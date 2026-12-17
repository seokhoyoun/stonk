using System.Net;

namespace Stonk.Broker.Toss;

/// <summary>
/// An error answer from the Toss API (or a token endpoint error). The message
/// holds the HTTP status, the API's error code and its request id; it never
/// holds a token, a secret or an account identifier.
/// </summary>
public sealed class TossApiException : Exception
{
    public TossApiException(HttpStatusCode statusCode, string code, string? apiMessage, string? requestId, string operation)
        : base(BuildMessage(statusCode, code, apiMessage, requestId, operation))
    {
        StatusCode = statusCode;
        Code = code;
        ApiMessage = apiMessage;
        RequestId = requestId;
        Operation = operation;
    }

    public HttpStatusCode StatusCode { get; }

    /// <summary>The API's error code, e.g. <c>token-revoked</c>, <c>ip-not-allowed</c>, <c>rate-limit-exceeded</c>.</summary>
    public string Code { get; }

    public string? ApiMessage { get; }

    public string? RequestId { get; }

    public string Operation { get; }

    /// <summary>Seconds the API asked to wait (the <c>Retry-After</c> header of a 429), when it said so.</summary>
    public int? RetryAfterSeconds { get; init; }

    private static string BuildMessage(HttpStatusCode statusCode, string code, string? apiMessage, string? requestId, string operation)
    {
        var text = $"Toss {operation} failed: HTTP {(int)statusCode} {code}";
        if (!string.IsNullOrWhiteSpace(apiMessage))
        {
            text += $" ({apiMessage})";
        }

        return string.IsNullOrWhiteSpace(requestId) ? text + "." : text + $". requestId={requestId}.";
    }
}

/// <summary>Thrown when the account to use cannot be told (none, or several and none chosen).</summary>
public sealed class TossAccountSelectionException : InvalidOperationException
{
    public TossAccountSelectionException(string message)
        : base(message)
    {
    }
}
