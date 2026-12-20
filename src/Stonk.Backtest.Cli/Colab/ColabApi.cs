using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Stonk.Backtest.Cli.Colab;

/// <summary>A runtime spec: variant (VARIANT_CPU …), accelerator ("NONE" for CPU) and shape (SHAPE_HIGHMEM …).</summary>
public sealed record RuntimeSpec(string Variant, string Accelerator, string Shape)
{
    public const string CpuVariant = "VARIANT_CPU";
    public const string HighMemShape = "SHAPE_HIGHMEM";

    /// <summary>The one spec the search uses: CPU, high RAM (docs/colab-api.md).</summary>
    public bool IsCpuHighMem => Variant == CpuVariant && Shape == HighMemShape;

    public override string ToString() => $"{Variant}/{Accelerator}/{Shape}";

    public JsonObject ToJson() => new() { ["variant"] = Variant, ["accelerator"] = Accelerator, ["shape"] = Shape };

    public static RuntimeSpec? FromJson(JsonElement element) =>
        element.ValueKind != JsonValueKind.Object
            ? null
            : new RuntimeSpec(Text(element, "variant"), Text(element, "accelerator"), Text(element, "shape"));

    internal static string Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";
}

/// <summary>Where and how to send files to a runtime. The token is a secret: it is never logged.</summary>
public sealed record ConnectionInfo(string Url, string Token, DateTimeOffset ExpireTime)
{
    public override string ToString() => $"ConnectionInfo(expires {ExpireTime:O})";
}

public sealed record RuntimeInfo(string Name, RuntimeSpec? Spec, ConnectionInfo? Connection)
{
    public static RuntimeInfo FromJson(JsonElement element)
    {
        var name = RuntimeSpec.Text(element, "name");
        var spec = element.TryGetProperty("runtimeSpec", out var s) ? RuntimeSpec.FromJson(s) : null;
        ConnectionInfo? connection = null;
        if (element.TryGetProperty("connectionInfo", out var c) && c.ValueKind == JsonValueKind.Object)
        {
            var url = RuntimeSpec.Text(c, "url");
            var token = RuntimeSpec.Text(c, "token");
            var expire = RuntimeSpec.Text(c, "expireTime");
            if (url.Length > 0 && token.Length > 0)
            {
                connection = new ConnectionInfo(
                    url,
                    token,
                    DateTimeOffset.TryParse(expire, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at)
                        ? at
                        : DateTimeOffset.MinValue);
            }
        }

        return new RuntimeInfo(name, spec, connection);
    }
}

/// <summary>The Colab MCP tools the driver uses, typed. Retries of create_runtime keep the same requestId.</summary>
public sealed class ColabApi(IColabTools tools, Func<TimeSpan, CancellationToken, Task> delay, Action<string>? log = null)
{
    public IColabTools Tools { get; } = tools;

    public int MaxAttempts { get; init; } = 8;

    public Func<string> NewRequestId { get; init; } = () => Guid.NewGuid().ToString();

    public async Task<IReadOnlyList<(RuntimeSpec Spec, bool Eligible)>> ListRuntimeSpecsAsync(CancellationToken cancellationToken)
    {
        var result = await CallWithRetryAsync("list_runtime_specs", new JsonObject(), cancellationToken).ConfigureAwait(false);
        var list = new List<(RuntimeSpec, bool)>();
        if (result.TryGetProperty("runtimeSpecs", out var specs) && specs.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in specs.EnumerateArray())
            {
                if (item.TryGetProperty("key", out var key) && RuntimeSpec.FromJson(key) is { } spec)
                {
                    list.Add((spec, item.TryGetProperty("eligible", out var e) && e.ValueKind == JsonValueKind.True));
                }
            }
        }

        return list;
    }

    public async Task<IReadOnlyList<RuntimeInfo>> ListRuntimesAsync(CancellationToken cancellationToken)
    {
        var result = await CallWithRetryAsync("list_runtimes", new JsonObject(), cancellationToken).ConfigureAwait(false);
        return result.TryGetProperty("runtimes", out var runtimes) && runtimes.ValueKind == JsonValueKind.Array
            ? runtimes.EnumerateArray().Select(RuntimeInfo.FromJson).ToList()
            : [];
    }

    /// <summary>Creates a runtime. On DEADLINE_EXCEEDED the identical call (same requestId) waits for the same runtime.</summary>
    public async Task<RuntimeInfo> CreateRuntimeAsync(RuntimeSpec spec, CancellationToken cancellationToken)
    {
        var arguments = new JsonObject
        {
            ["runtime"] = new JsonObject { ["runtimeSpec"] = spec.ToJson() },
            ["requestId"] = NewRequestId()
        };
        var result = await CallWithRetryAsync("create_runtime", arguments, cancellationToken).ConfigureAwait(false);
        return RuntimeInfo.FromJson(result);
    }

    public async Task<RuntimeInfo> GetRuntimeAsync(string name, CancellationToken cancellationToken) =>
        RuntimeInfo.FromJson(await CallWithRetryAsync("get_runtime", new JsonObject { ["name"] = name }, cancellationToken).ConfigureAwait(false));

    public async Task DeleteRuntimeAsync(string name, CancellationToken cancellationToken)
    {
        try
        {
            await CallWithRetryAsync("delete_runtime", new JsonObject { ["name"] = name }, cancellationToken).ConfigureAwait(false);
        }
        catch (ColabApiException ex) when (ex.Status == ColabStatus.NotFound)
        {
            // already gone
        }
    }

    public Task<JsonElement> GetSubscriptionAsync(CancellationToken cancellationToken) =>
        CallWithRetryAsync("get_subscription", new JsonObject(), cancellationToken);

    /// <summary>
    /// Calls a tool and retries the identical call on DEADLINE_EXCEEDED / UNAVAILABLE (at once) and on
    /// RESOURCE_EXHAUSTED or a broken connection (with a growing wait). Only for tools that are safe to repeat.
    /// </summary>
    public async Task<JsonElement> CallWithRetryAsync(string tool, JsonObject arguments, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await Tools.CallToolAsync(tool, arguments, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (attempt < MaxAttempts && Retry.Classify(ex, cancellationToken) is { } kind)
            {
                log?.Invoke($"{tool}: {Retry.Describe(ex)}; 같은 호출을 다시 합니다 ({attempt}/{MaxAttempts - 1}).");
                if (kind == RetryKind.Backoff)
                {
                    await delay(Retry.Backoff(attempt), cancellationToken).ConfigureAwait(false);
                }
            }
        }
    }
}

public enum RetryKind
{
    /// <summary>The call was cut off but the work goes on: repeat it at once (same ids) to reattach.</summary>
    Reattach,

    /// <summary>Nothing ran, or the connection broke: wait, then repeat the same call.</summary>
    Backoff
}

public static class Retry
{
    /// <summary>Whether and how a failed call may be repeated. Null: do not repeat.</summary>
    public static RetryKind? Classify(Exception exception, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return null;
        }

        return exception switch
        {
            ColabApiException { Status: ColabStatus.DeadlineExceeded or ColabStatus.Unavailable } => RetryKind.Reattach,
            ColabApiException { Status: ColabStatus.ResourceExhausted } => RetryKind.Backoff,
            HttpRequestException => RetryKind.Backoff,
            TaskCanceledException => RetryKind.Backoff, // the HTTP client's own timeout, not ours
            IOException => RetryKind.Backoff,
            _ => null
        };
    }

    /// <summary>2, 4, 8, … seconds, at most 2 minutes.</summary>
    public static TimeSpan Backoff(int attempt) => TimeSpan.FromSeconds(Math.Min(120, Math.Pow(2, Math.Min(attempt, 7))));

    public static string Describe(Exception exception) => exception switch
    {
        ColabApiException api => api.Status + ": " + ColabApiException.Shorten(api.Message),
        TaskCanceledException => "응답 시간 초과",
        _ => exception.GetType().Name + ": " + exception.Message
    };
}
