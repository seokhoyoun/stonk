using System.Globalization;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Stonk.Core.Interfaces;
using Stonk.Core.Models;

namespace Stonk.Broker.Kis;

/// <summary>
/// Scaffold for KIS domestic real-time execution WebSocket streaming (TR ID: H0STCNT0).
/// </summary>
public sealed class KisWebSocketClient : IMarketDataStream
{
    public const string RealtimeExecutionTrId = "H0STCNT0";
    private const string ApprovalEndpoint = "/oauth2/Approval";
    private const int ExecutionRecordFieldCount = 46;

    private readonly HttpClient _httpClient;
    private readonly KisOptions _options;
    private readonly ILogger<KisWebSocketClient> _logger;
    private readonly TimeProvider _timeProvider;

    private readonly Channel<MarketTick> _tickChannel = Channel.CreateBounded<MarketTick>(
        new BoundedChannelOptions(1024)
        {
            SingleWriter = true,
            SingleReader = false,
            FullMode = BoundedChannelFullMode.DropOldest
        });

    private ClientWebSocket? _webSocket;
    private CancellationTokenSource? _receiveCts;
    private Task? _receiveLoopTask;
    private string? _approvalKey;

    public KisWebSocketClient(
        HttpClient httpClient,
        IOptions<KisOptions> options,
        ILogger<KisWebSocketClient> logger,
        TimeProvider? timeProvider = null)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _options = (options ?? throw new ArgumentNullException(nameof(options))).Value;
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        if (_webSocket is { State: WebSocketState.Open })
        {
            return;
        }

        _approvalKey = await RequestApprovalKeyAsync(cancellationToken).ConfigureAwait(false);

        _webSocket?.Dispose();
        _webSocket = new ClientWebSocket();

        var wsUri = new Uri(_options.WebSocketUrl);
        _logger.LogInformation("Connecting KIS WebSocket to {WebSocketUrl} (IsPaper={IsPaper})", wsUri, _options.IsPaper);

        await _webSocket.ConnectAsync(wsUri, cancellationToken).ConfigureAwait(false);

        _receiveCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _receiveLoopTask = Task.Run(() => ReceiveLoopAsync(_receiveCts.Token), CancellationToken.None);
    }

    public Task SubscribeExecutionAsync(string symbol, CancellationToken cancellationToken = default)
    {
        return SendSubscriptionMessageAsync(symbol, trType: "1", cancellationToken);
    }

    public Task UnsubscribeExecutionAsync(string symbol, CancellationToken cancellationToken = default)
    {
        return SendSubscriptionMessageAsync(symbol, trType: "2", cancellationToken);
    }

    public async IAsyncEnumerable<MarketTick> ReadTicksAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (var tick in _tickChannel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
        {
            yield return tick;
        }
    }

    public async Task DisconnectAsync(CancellationToken cancellationToken = default)
    {
        if (_receiveCts is not null)
        {
            await _receiveCts.CancelAsync().ConfigureAwait(false);
        }

        if (_webSocket is { State: WebSocketState.Open })
        {
            try
            {
                await _webSocket
                    .CloseAsync(WebSocketCloseStatus.NormalClosure, "Client disconnect", cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (WebSocketException ex)
            {
                _logger.LogDebug(ex, "WebSocket closed with warning during disconnect.");
            }
        }

        if (_receiveLoopTask is not null)
        {
            try
            {
                await _receiveLoopTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Expected during shutdown.
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await DisconnectAsync().ConfigureAwait(false);
        _tickChannel.Writer.TryComplete();
        _receiveCts?.Dispose();
        _webSocket?.Dispose();
    }

    public async Task<string> RequestApprovalKeyAsync(CancellationToken cancellationToken = default)
    {
        _options.EnsureApiCredentials();

        var requestUri = new Uri(new Uri(_options.BaseUrl), ApprovalEndpoint);
        var payload = new ApprovalRequest(
            GrantType: "client_credentials",
            AppKey: _options.AppKey,
            SecretKey: _options.AppSecret);

        using var response = await _httpClient
            .PostAsJsonAsync(requestUri, payload, cancellationToken)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        var approval = await response.Content
            .ReadFromJsonAsync<ApprovalResponse>(cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        if (approval is null || string.IsNullOrWhiteSpace(approval.ApprovalKey))
        {
            throw new InvalidOperationException("KIS WebSocket approval response did not contain approval_key.");
        }

        return approval.ApprovalKey;
    }

    /// <summary>
    /// Parses a KIS real-time execution frame (<c>0|H0STCNT0|count|fields</c>) into one or more <see cref="MarketTick"/> items.
    /// </summary>
    public static IReadOnlyList<MarketTick> ParseExecutionFrame(string rawMessage, DateTimeOffset receivedAt)
    {
        if (string.IsNullOrWhiteSpace(rawMessage))
        {
            return Array.Empty<MarketTick>();
        }

        // JSON control frames (e.g. PINGPONG, SUBSCRIBE SUCCESS) start with '{'.
        if (rawMessage[0] == '{')
        {
            return Array.Empty<MarketTick>();
        }

        var parts = rawMessage.Split('|', 4);
        if (parts.Length < 4)
        {
            return Array.Empty<MarketTick>();
        }

        var isEncrypted = parts[0] == "1";
        var trId = parts[1];
        if (isEncrypted || !string.Equals(trId, RealtimeExecutionTrId, StringComparison.Ordinal))
        {
            return Array.Empty<MarketTick>();
        }

        var fields = parts[3].Split('^');
        if (fields.Length < 14)
        {
            return Array.Empty<MarketTick>();
        }

        var recordCount = int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedCount) && parsedCount > 0
            ? parsedCount
            : 1;

        var ticks = new List<MarketTick>(recordCount);
        for (var recordIndex = 0; recordIndex < recordCount; recordIndex++)
        {
            var offset = recordIndex * ExecutionRecordFieldCount;
            if (offset + 13 >= fields.Length)
            {
                break;
            }

            var symbol = fields[offset + 0];
            var executionTime = fields[offset + 1];
            var price = ParseDecimal(fields[offset + 2]);
            var changeRate = ParseDecimal(fields[offset + 5]);
            var executionVolume = ParseLong(fields[offset + 12]);
            var accumulatedVolume = ParseLong(fields[offset + 13]);

            ticks.Add(new MarketTick(
                Symbol: symbol,
                Price: price,
                ExecutionVolume: executionVolume,
                AccumulatedVolume: accumulatedVolume,
                ChangeRate: changeRate,
                ExecutionTimeKst: executionTime,
                ReceivedAt: receivedAt));
        }

        return ticks;
    }

    private async Task SendSubscriptionMessageAsync(string symbol, string trType, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(symbol);

        if (_webSocket is not { State: WebSocketState.Open } || string.IsNullOrWhiteSpace(_approvalKey))
        {
            throw new InvalidOperationException("WebSocket must be connected before subscribing to market data.");
        }

        var envelope = new
        {
            header = new
            {
                approval_key = _approvalKey,
                custtype = "P",
                tr_type = trType,
                content_type = "utf-8"
            },
            body = new
            {
                input = new
                {
                    tr_id = RealtimeExecutionTrId,
                    tr_key = symbol.Trim()
                }
            }
        };

        // KIS expects header key "content-type" with hyphen.
        var json = JsonSerializer.Serialize(envelope).Replace("\"content_type\":", "\"content-type\":", StringComparison.Ordinal);
        var bytes = Encoding.UTF8.GetBytes(json);

        await _webSocket
            .SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, cancellationToken)
            .ConfigureAwait(false);

        _logger.LogInformation(
            "Sent KIS WebSocket {Action} request for {Symbol} (TR ID={TrId})",
            trType == "1" ? "SUBSCRIBE" : "UNSUBSCRIBE",
            symbol,
            RealtimeExecutionTrId);
    }

    private async Task ReceiveLoopAsync(CancellationToken cancellationToken)
    {
        var buffer = new byte[16 * 1024];
        var builder = new StringBuilder();

        while (!cancellationToken.IsCancellationRequested && _webSocket is { State: WebSocketState.Open })
        {
            builder.Clear();
            WebSocketReceiveResult result;
            do
            {
                result = await _webSocket.ReceiveAsync(buffer, cancellationToken).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    _logger.LogInformation("KIS WebSocket received close frame.");
                    return;
                }

                builder.Append(Encoding.UTF8.GetString(buffer, 0, result.Count));
            }
            while (!result.EndOfMessage);

            var rawMessage = builder.ToString();
            await HandleIncomingFrameAsync(rawMessage, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task HandleIncomingFrameAsync(string rawMessage, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(rawMessage))
        {
            return;
        }

        if (rawMessage[0] == '{')
        {
            // Echo PINGPONG control frames back to KIS to keep the socket alive.
            if (rawMessage.Contains("PINGPONG", StringComparison.OrdinalIgnoreCase) && _webSocket is { State: WebSocketState.Open })
            {
                var bytes = Encoding.UTF8.GetBytes(rawMessage);
                await _webSocket.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, cancellationToken).ConfigureAwait(false);
                _logger.LogDebug("Replied to KIS WebSocket PINGPONG.");
            }
            else
            {
                _logger.LogDebug("Received KIS WebSocket control frame.");
            }

            return;
        }

        var ticks = ParseExecutionFrame(rawMessage, _timeProvider.GetUtcNow());
        foreach (var tick in ticks)
        {
            await _tickChannel.Writer.WriteAsync(tick, cancellationToken).ConfigureAwait(false);
        }
    }

    private static decimal ParseDecimal(string value) =>
        decimal.TryParse(value, NumberStyles.Any, CultureInfo.InvariantCulture, out var parsed) ? parsed : 0m;

    private static long ParseLong(string value) =>
        long.TryParse(value, NumberStyles.Any, CultureInfo.InvariantCulture, out var parsed) ? parsed : 0L;

    private sealed record ApprovalRequest(
        [property: JsonPropertyName("grant_type")] string GrantType,
        [property: JsonPropertyName("appkey")] string AppKey,
        [property: JsonPropertyName("secretkey")] string SecretKey);

    private sealed record ApprovalResponse(
        [property: JsonPropertyName("approval_key")] string? ApprovalKey);
}
