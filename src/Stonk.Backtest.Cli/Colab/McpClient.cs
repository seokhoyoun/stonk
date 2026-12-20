using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Stonk.Backtest.Cli.Colab;

/// <summary>The canonical status of a failed Colab call (the gRPC names the Colab MCP server uses).</summary>
public enum ColabStatus
{
    Other,
    DeadlineExceeded,
    Unavailable,
    ResourceExhausted,
    NotFound,
    FailedPrecondition,
    AlreadyExists,
    PermissionDenied,
    Unauthenticated,
    InvalidArgument
}

/// <summary>A Colab tool call that failed. The message is the server's text; it never holds a token.</summary>
public sealed class ColabApiException(ColabStatus status, string message) : Exception(message)
{
    public ColabStatus Status { get; } = status;

    private static readonly (string Name, ColabStatus Status)[] Names =
    [
        ("DEADLINE_EXCEEDED", ColabStatus.DeadlineExceeded),
        ("UNAVAILABLE", ColabStatus.Unavailable),
        ("RESOURCE_EXHAUSTED", ColabStatus.ResourceExhausted),
        ("NOT_FOUND", ColabStatus.NotFound),
        ("FAILED_PRECONDITION", ColabStatus.FailedPrecondition),
        ("ALREADY_EXISTS", ColabStatus.AlreadyExists),
        ("PERMISSION_DENIED", ColabStatus.PermissionDenied),
        ("UNAUTHENTICATED", ColabStatus.Unauthenticated),
        ("INVALID_ARGUMENT", ColabStatus.InvalidArgument)
    ];

    /// <summary>Reads the status from the error text (the server names it, e.g. "DEADLINE_EXCEEDED: …").</summary>
    public static ColabStatus StatusFromText(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return ColabStatus.Other;
        }

        foreach (var (name, status) in Names)
        {
            if (text.Contains(name, StringComparison.Ordinal))
            {
                return status;
            }
        }

        return ColabStatus.Other;
    }

    public static ColabApiException FromText(string text) => new(StatusFromText(text), Shorten(text));

    public static ColabStatus StatusFromHttp(HttpStatusCode code) => code switch
    {
        HttpStatusCode.TooManyRequests => ColabStatus.ResourceExhausted,
        HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout => ColabStatus.Unavailable,
        HttpStatusCode.Unauthorized => ColabStatus.Unauthenticated,
        HttpStatusCode.Forbidden => ColabStatus.PermissionDenied,
        HttpStatusCode.NotFound => ColabStatus.NotFound,
        _ => ColabStatus.Other
    };

    internal static string Shorten(string text) => text.Length <= 600 ? text : text[..600] + "…";
}

/// <summary>Calls one tool of the Colab MCP server. The seam the tests replace.</summary>
public interface IColabTools
{
    /// <summary>
    /// Calls <paramref name="name"/> with <paramref name="arguments"/> and returns its structured result.
    /// Throws <see cref="ColabApiException"/> when the tool reports an error.
    /// </summary>
    Task<JsonElement> CallToolAsync(string name, JsonObject arguments, CancellationToken cancellationToken);
}

/// <summary>Gives an OAuth access token for the Colab scope.</summary>
public interface IAccessTokenSource
{
    Task<string> GetAccessTokenAsync(bool forceRefresh, CancellationToken cancellationToken);
}

/// <summary>
/// A small MCP client over streamable HTTP (JSON-RPC 2.0 POSTs, JSON or server-sent-event answers) for
/// <c>https://colaboratory.googleapis.com/mcp</c>. It sends the bearer token and the quota project
/// (<c>x-goog-user-project</c>) on every request and never writes either anywhere.
/// </summary>
public sealed class McpHttpClient : IColabTools
{
    public const string DefaultEndpoint = "https://colaboratory.googleapis.com/mcp";
    public const string ProtocolVersion = "2025-06-18";

    private readonly HttpClient _http;
    private readonly Uri _endpoint;
    private readonly IAccessTokenSource _tokens;
    private readonly string _project;
    private readonly string _clientVersion;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _sessionId;
    private string _protocol = ProtocolVersion;
    private bool _initialized;
    private long _nextId;

    public McpHttpClient(HttpClient http, Uri endpoint, IAccessTokenSource tokens, string project, string clientVersion)
    {
        _http = http;
        _endpoint = endpoint;
        _tokens = tokens;
        _project = project;
        _clientVersion = clientVersion;
    }

    public async Task<JsonElement> CallToolAsync(string name, JsonObject arguments, CancellationToken cancellationToken)
    {
        // Serialize once: the caller may pass the same object again on a retry.
        var argumentsText = arguments.ToJsonString();
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        var result = await RequestAsync(
            "tools/call",
            () => new JsonObject { ["name"] = name, ["arguments"] = JsonNode.Parse(argumentsText) },
            cancellationToken).ConfigureAwait(false);
        return ToolResult(result);
    }

    /// <summary>The structured content of a tools/call result, or its text parsed as JSON. Throws on isError.</summary>
    public static JsonElement ToolResult(JsonElement result)
    {
        var text = new StringBuilder();
        if (result.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in content.EnumerateArray())
            {
                if (item.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String)
                {
                    text.Append(t.GetString());
                }
            }
        }

        if (result.TryGetProperty("isError", out var isError) && isError.ValueKind == JsonValueKind.True)
        {
            throw ColabApiException.FromText(text.Length > 0 ? text.ToString() : result.GetRawText());
        }

        if (result.TryGetProperty("structuredContent", out var structured) && structured.ValueKind == JsonValueKind.Object)
        {
            return structured.Clone();
        }

        var body = text.ToString().Trim();
        if (body.Length > 0 && (body[0] == '{' || body[0] == '['))
        {
            try
            {
                using var document = JsonDocument.Parse(body);
                return document.RootElement.Clone();
            }
            catch (JsonException)
            {
                // fall through: plain text
            }
        }

        using var empty = JsonDocument.Parse("{}");
        return empty.RootElement.Clone();
    }

    private async Task EnsureInitializedAsync(CancellationToken cancellationToken)
    {
        if (_initialized)
        {
            return;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_initialized)
            {
                return;
            }

            _sessionId = null;
            var result = await SendOnceAsync(
                "initialize",
                () => new JsonObject
                {
                    ["protocolVersion"] = ProtocolVersion,
                    ["capabilities"] = new JsonObject(),
                    ["clientInfo"] = new JsonObject { ["name"] = "stonk-research", ["version"] = _clientVersion }
                },
                notification: false,
                cancellationToken).ConfigureAwait(false);
            if (result is { } r && r.TryGetProperty("protocolVersion", out var version) && version.ValueKind == JsonValueKind.String)
            {
                _protocol = version.GetString() ?? ProtocolVersion;
            }

            await SendOnceAsync("notifications/initialized", () => null, notification: true, cancellationToken).ConfigureAwait(false);
            _initialized = true;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<JsonElement> RequestAsync(string method, Func<JsonObject?> parameters, CancellationToken cancellationToken)
    {
        try
        {
            return (await SendOnceAsync(method, parameters, notification: false, cancellationToken).ConfigureAwait(false))!.Value;
        }
        catch (McpSessionLostException)
        {
            // The server forgot the MCP session (404 with a session id): start a new one and send again once.
            _initialized = false;
            await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
            return (await SendOnceAsync(method, parameters, notification: false, cancellationToken).ConfigureAwait(false))!.Value;
        }
    }

    private async Task<JsonElement?> SendOnceAsync(string method, Func<JsonObject?> parameters, bool notification, CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            var id = Interlocked.Increment(ref _nextId);
            var message = new JsonObject { ["jsonrpc"] = "2.0", ["method"] = method };
            if (!notification)
            {
                message["id"] = id;
            }

            if (parameters() is { } p)
            {
                message["params"] = p;
            }

            var token = await _tokens.GetAccessTokenAsync(forceRefresh: attempt > 0, cancellationToken).ConfigureAwait(false);
            using var request = new HttpRequestMessage(HttpMethod.Post, _endpoint)
            {
                Content = new StringContent(message.ToJsonString(), Encoding.UTF8, "application/json")
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
            request.Headers.TryAddWithoutValidation("x-goog-user-project", _project);
            request.Headers.TryAddWithoutValidation("MCP-Protocol-Version", _protocol);
            if (_sessionId is not null)
            {
                request.Headers.TryAddWithoutValidation("Mcp-Session-Id", _sessionId);
            }

            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            if (response.Headers.TryGetValues("Mcp-Session-Id", out var sessionIds))
            {
                _sessionId = sessionIds.FirstOrDefault() ?? _sessionId;
            }

            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.Unauthorized && attempt == 0)
            {
                continue; // the token may have just expired: refresh it and send once more
            }

            if (response.StatusCode == HttpStatusCode.NotFound && _sessionId is not null && method != "initialize")
            {
                throw new McpSessionLostException();
            }

            if (!response.IsSuccessStatusCode)
            {
                var status = ColabApiException.StatusFromText(body);
                throw new ColabApiException(
                    status == ColabStatus.Other ? ColabApiException.StatusFromHttp(response.StatusCode) : status,
                    $"HTTP {(int)response.StatusCode}: {ColabApiException.Shorten(body)}");
            }

            if (notification)
            {
                return null;
            }

            var mediaType = response.Content.Headers.ContentType?.MediaType ?? "";
            var answer = FindResponse(mediaType == "text/event-stream" ? ServerSentEvents(body) : [body], id);
            if (answer.TryGetProperty("error", out var error))
            {
                var text = error.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String
                    ? m.GetString() ?? error.GetRawText()
                    : error.GetRawText();
                if (error.TryGetProperty("data", out var data))
                {
                    text += " " + data.GetRawText();
                }

                throw ColabApiException.FromText(text);
            }

            return answer.TryGetProperty("result", out var result) ? result.Clone() : throw new InvalidOperationException("MCP 답에 result가 없습니다.");
        }
    }

    /// <summary>The data of each server-sent event in <paramref name="body"/> (multi-line data joined with newlines).</summary>
    public static IReadOnlyList<string> ServerSentEvents(string body)
    {
        var events = new List<string>();
        var data = new StringBuilder();
        var any = false;
        foreach (var raw in body.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.Length == 0)
            {
                if (any)
                {
                    events.Add(data.ToString());
                }

                data.Clear();
                any = false;
                continue;
            }

            if (line.StartsWith("data:", StringComparison.Ordinal))
            {
                var value = line[5..];
                if (value.StartsWith(' '))
                {
                    value = value[1..];
                }

                if (any)
                {
                    data.Append('\n');
                }

                data.Append(value);
                any = true;
            }
        }

        if (any)
        {
            events.Add(data.ToString());
        }

        return events;
    }

    /// <summary>The JSON-RPC response with <paramref name="id"/> among the messages (notifications are skipped).</summary>
    public static JsonElement FindResponse(IEnumerable<string> messages, long id)
    {
        foreach (var text in messages)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                continue;
            }

            using var document = JsonDocument.Parse(text);
            var candidates = document.RootElement.ValueKind == JsonValueKind.Array
                ? document.RootElement.EnumerateArray().ToList()
                : [document.RootElement];
            foreach (var message in candidates)
            {
                if (message.TryGetProperty("id", out var messageId)
                    && messageId.ValueKind == JsonValueKind.Number
                    && messageId.GetInt64() == id
                    && (message.TryGetProperty("result", out _) || message.TryGetProperty("error", out _)))
                {
                    return message.Clone();
                }
            }
        }

        throw new InvalidOperationException("MCP 서버가 요청에 답하지 않았습니다 (답 메시지가 없음).");
    }

    private sealed class McpSessionLostException : Exception;
}
