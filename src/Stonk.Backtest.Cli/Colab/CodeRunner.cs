using System.Text.Json;
using System.Text.Json.Nodes;

namespace Stonk.Backtest.Cli.Colab;

/// <summary>What one execute_code call returned.</summary>
public sealed record ExecuteResult(
    string ExecutionId,
    string Stdout,
    string Stderr,
    string? ErrorName,
    string? ErrorValue,
    IReadOnlyList<string> Traceback,
    bool Truncated)
{
    /// <summary>The marker before the one JSON line each driver snippet prints last.</summary>
    public const string Marker = "STONK_COLAB_JSON ";

    public static ExecuteResult FromJson(JsonElement element, string executionId)
    {
        string? errorName = null, errorValue = null;
        var traceback = new List<string>();
        if (element.TryGetProperty("executionError", out var error) && error.ValueKind == JsonValueKind.Object)
        {
            errorName = RuntimeSpec.Text(error, "name");
            errorValue = RuntimeSpec.Text(error, "value");
            if (error.TryGetProperty("traceback", out var tb) && tb.ValueKind == JsonValueKind.Array)
            {
                traceback.AddRange(tb.EnumerateArray().Where(t => t.ValueKind == JsonValueKind.String).Select(t => t.GetString()!));
            }
        }

        return new ExecuteResult(
            executionId,
            RuntimeSpec.Text(element, "stdout"),
            RuntimeSpec.Text(element, "stderr"),
            errorName,
            errorValue,
            traceback,
            element.TryGetProperty("outputTruncated", out var t) && t.ValueKind == JsonValueKind.True);
    }

    /// <summary>
    /// The JSON the snippet printed after <see cref="Marker"/> (the last such line). Throws
    /// <see cref="RemoteCodeException"/> when the code raised or printed no such line.
    /// </summary>
    public JsonElement Payload()
    {
        if (ErrorName is not null)
        {
            throw new RemoteCodeException($"런타임의 코드가 실패했습니다: {ErrorName}: {ErrorValue}");
        }

        var lines = Stdout.Split('\n');
        for (var i = lines.Length - 1; i >= 0; i--)
        {
            var line = lines[i].TrimEnd('\r');
            if (line.StartsWith(Marker, StringComparison.Ordinal))
            {
                using var document = JsonDocument.Parse(line[Marker.Length..]);
                return document.RootElement.Clone();
            }
        }

        throw new RemoteCodeException(
            "런타임의 코드가 결과 줄을 찍지 않았습니다" + (Truncated ? " (출력이 잘림)." : ".") +
            (Stderr.Length > 0 ? " stderr: " + ColabApiException.Shorten(Stderr.Trim()) : ""));
    }
}

public sealed class RemoteCodeException(string message) : Exception(message);

/// <summary>
/// Runs Python in one session of the runtime with execute_code. Every call gets a new executionId; when the call is
/// cut off (DEADLINE_EXCEEDED after 600 s, UNAVAILABLE) or the connection breaks, the identical call (same session,
/// same executionId) is sent again, which reattaches to the running code instead of running it a second time. The id
/// is never used again once its result has come back.
/// </summary>
public sealed class CodeRunner(IColabTools tools, Func<TimeSpan, CancellationToken, Task> delay, Action<string>? log = null)
{
    public int MaxAttempts { get; init; } = 10;

    public Func<string> NewExecutionId { get; init; } = () => Guid.NewGuid().ToString();

    public async Task<ExecuteResult> RunAsync(string session, string code, CancellationToken cancellationToken)
    {
        var executionId = NewExecutionId();
        var arguments = new JsonObject
        {
            ["code"] = code,
            ["executionId"] = executionId,
            ["session"] = session
        };

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                var result = await tools.CallToolAsync("execute_code", arguments, cancellationToken).ConfigureAwait(false);
                return ExecuteResult.FromJson(result, executionId);
            }
            catch (Exception ex) when (attempt < MaxAttempts && Retry.Classify(ex, cancellationToken) is { } kind)
            {
                log?.Invoke($"execute_code {StepName(code)}: {Retry.Describe(ex)}; 같은 executionId로 다시 붙습니다 ({attempt}/{MaxAttempts - 1}).");
                if (kind == RetryKind.Backoff)
                {
                    await delay(Retry.Backoff(attempt), cancellationToken).ConfigureAwait(false);
                }
            }
        }
    }

    /// <summary>The step name from the snippet's first line (<c># stonk-colab:&lt;step&gt;</c>), for messages.</summary>
    public static string StepName(string code)
    {
        const string prefix = "# stonk-colab:";
        var end = code.IndexOf('\n');
        var first = end < 0 ? code : code[..end];
        return first.StartsWith(prefix, StringComparison.Ordinal) ? first[prefix.Length..].Trim() : "?";
    }
}
