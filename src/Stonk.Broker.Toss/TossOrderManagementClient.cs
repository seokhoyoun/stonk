using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Stonk.Core.Interfaces;
using Stonk.Core.Models;
using Stonk.Core.Trading;

namespace Stonk.Broker.Toss;

/// <summary>
/// Order status and cancelling on the Toss Securities Open API (OpenAPI 1.2.32):
///   - <c>GET /api/v1/orders?status=OPEN</c>: every open order of the account in one answer;
///   - <c>GET /api/v1/orders?status=CLOSED&amp;from=&amp;to=</c>: ended orders, paged with a cursor;
///   - <c>GET /api/v1/orders/{orderId}</c>: one order in any state;
///   - <c>POST /api/v1/orders/{orderId}/cancel</c>: cancel what is left of an order.
///
/// The answers carry totals per order (<c>execution.filledQuantity</c>, average
/// price, amount, commission, tax), not single executions, and they do not carry
/// the <c>clientOrderId</c> an order was created with.
///
/// A cancel is an order request: it is not sent while DryRun is on.
/// </summary>
public sealed class TossOrderManagementClient : IOrderManagementClient
{
    public const string DryRunBlockedCode = "dryrun-blocked";
    public const string UnknownCode = "unknown";

    private const int ClosedPageSize = 100;
    private const int MaxClosedPages = 20;

    private readonly TossApiClient _api;
    private readonly TossAccountResolver _accounts;
    private readonly OrderSubmissionGate _gate;
    private readonly ILogger<TossOrderManagementClient> _logger;

    internal TossOrderManagementClient(
        TossApiClient api,
        TossAccountResolver accounts,
        OrderSubmissionGate gate,
        ILogger<TossOrderManagementClient> logger)
    {
        _api = api ?? throw new ArgumentNullException(nameof(api));
        _accounts = accounts ?? throw new ArgumentNullException(nameof(accounts));
        _gate = gate ?? throw new ArgumentNullException(nameof(gate));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<IReadOnlyList<OrderStatusReport>> GetOpenOrdersAsync(CancellationToken cancellationToken = default)
    {
        var accountSeq = await _accounts.GetAccountSeqAsync(cancellationToken).ConfigureAwait(false);
        var response = await _api
            .GetAsync(TossRateLimitGroup.OrderHistory, "open order query", "/api/v1/orders?status=OPEN", accountSeq, cancellationToken)
            .ConfigureAwait(false);
        return ReadOrders(response.Result, fromClosedList: false);
    }

    public async Task<IReadOnlyList<OrderStatusReport>> GetClosedOrdersAsync(DateOnly marketDate, CancellationToken cancellationToken = default)
    {
        var accountSeq = await _accounts.GetAccountSeqAsync(cancellationToken).ConfigureAwait(false);
        var day = marketDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var orders = new List<OrderStatusReport>();
        string? cursor = null;
        for (var page = 0; page < MaxClosedPages; page++)
        {
            var query = $"/api/v1/orders?status=CLOSED&from={day}&to={day}&limit={ClosedPageSize}"
                        + (cursor is null ? string.Empty : "&cursor=" + Uri.EscapeDataString(cursor));
            var response = await _api
                .GetAsync(TossRateLimitGroup.OrderHistory, "closed order query", query, accountSeq, cancellationToken)
                .ConfigureAwait(false);
            orders.AddRange(ReadOrders(response.Result, fromClosedList: true));

            var hasNext = response.Result.TryGetProperty("hasNext", out var next) && next.ValueKind == JsonValueKind.True;
            var nextCursor = TossApiClient.GetString(response.Result, "nextCursor");
            if (!hasNext || string.IsNullOrEmpty(nextCursor) || nextCursor == cursor)
            {
                break;
            }

            cursor = nextCursor;
        }

        return orders.AsReadOnly();
    }

    public async Task<OrderStatusReport> GetOrderAsync(string orderId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(orderId);
        var accountSeq = await _accounts.GetAccountSeqAsync(cancellationToken).ConfigureAwait(false);
        var response = await _api
            .GetAsync(TossRateLimitGroup.OrderHistory, "order query", "/api/v1/orders/" + Uri.EscapeDataString(orderId), accountSeq, cancellationToken)
            .ConfigureAwait(false);
        return ReadOrder(response.Result, fromClosedList: false)
               ?? throw new InvalidOperationException("Toss order query answered without an order.");
    }

    public async Task<OrderCancelResult> CancelOrderAsync(string orderId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(orderId);
        if (_gate.IsDryRun)
        {
            _logger.LogError("A cancel request reached the Toss adapter while DryRun is on. It was NOT sent.");
            return new OrderCancelResult(false, DryRunBlockedCode, "DryRun is on: the cancel request was not sent to the broker.");
        }

        var accountSeq = await _accounts.GetAccountSeqAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _api
                .PostAsync(TossRateLimitGroup.Order, "order cancel", $"/api/v1/orders/{Uri.EscapeDataString(orderId)}/cancel", accountSeq, "{}", cancellationToken)
                .ConfigureAwait(false);
            return new OrderCancelResult(true);
        }
        catch (TossApiException ex) when ((int)ex.StatusCode is >= 400 and < 500)
        {
            // already-filled, already-canceled, already-processing, cancel-restricted ...: the order's own status tells the rest.
            return new OrderCancelResult(false, ex.Code, ex.ApiMessage ?? ex.Message);
        }
        catch (Exception ex) when (ex is TossApiException or HttpRequestException
                                   || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            // Whether the cancel was taken is not known. Asking again is harmless: a
            // second cancel of the same order is answered with "already cancelled".
            return new OrderCancelResult(false, UnknownCode, ex.Message);
        }
    }

    private static IReadOnlyList<OrderStatusReport> ReadOrders(JsonElement result, bool fromClosedList)
    {
        var orders = new List<OrderStatusReport>();
        if (result.ValueKind == JsonValueKind.Object
            && result.TryGetProperty("orders", out var array)
            && array.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in array.EnumerateArray())
            {
                if (ReadOrder(item, fromClosedList) is { } order)
                {
                    orders.Add(order);
                }
            }
        }

        return orders.AsReadOnly();
    }

    /// <summary>One order object of an answer, or <c>null</c> when it is not a Korean stock order this program can read.</summary>
    private static OrderStatusReport? ReadOrder(JsonElement item, bool fromClosedList)
    {
        var orderId = TossApiClient.GetString(item, "orderId");
        var symbol = TossApiClient.GetString(item, "symbol");
        var rawStatus = TossApiClient.GetString(item, "status") ?? string.Empty;
        var orderedAt = TossApiClient.GetDateTime(item, "orderedAt");
        if (orderId is null || symbol is null || orderedAt is null || TossApiClient.GetString(item, "currency") != "KRW")
        {
            return null;
        }

        var execution = item.TryGetProperty("execution", out var e) ? e : default;
        return new OrderStatusReport(
            OrderId: orderId,
            Symbol: symbol,
            Side: TossApiClient.GetString(item, "side") == "SELL" ? OrderSide.Sell : OrderSide.Buy,
            Type: TossApiClient.GetString(item, "orderType") == "LIMIT" ? OrderType.Limit : OrderType.Market,
            Status: MapStatus(rawStatus, fromClosedList),
            RawStatus: rawStatus,
            Quantity: (int)decimal.Truncate(TossApiClient.GetDecimal(item, "quantity") ?? 0m),
            Price: TossApiClient.GetDecimal(item, "price") ?? 0m,
            FilledQuantity: (int)decimal.Truncate(TossApiClient.GetDecimal(execution, "filledQuantity") ?? 0m),
            FilledAmount: TossApiClient.GetDecimal(execution, "filledAmount") ?? 0m,
            Commission: TossApiClient.GetDecimal(execution, "commission") ?? 0m,
            Tax: TossApiClient.GetDecimal(execution, "tax") ?? 0m,
            OrderedAt: orderedAt.Value,
            FilledAt: TossApiClient.GetDateTime(execution, "filledAt"));
    }

    /// <summary>
    /// The API's status words. PARTIAL_FILLED is in both the open and the closed
    /// group: in the closed list it is an order that ended partly filled; from the
    /// single-order query it cannot be told which, so there it stays "working" and
    /// the caller decides. A word this code does not know also keeps the order
    /// "working", so that it stays watched.
    /// </summary>
    internal static BrokerOrderStatus MapStatus(string rawStatus, bool fromClosedList) => rawStatus switch
    {
        "FILLED" => BrokerOrderStatus.Filled,
        "CANCELED" or "REPLACED" => BrokerOrderStatus.Canceled,
        "REJECTED" or "CANCEL_REJECTED" or "REPLACE_REJECTED" => BrokerOrderStatus.Rejected,
        "PARTIAL_FILLED" when fromClosedList => BrokerOrderStatus.Canceled,
        _ => BrokerOrderStatus.Working
    };
}
