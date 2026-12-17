using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Stonk.Core.Interfaces;
using Stonk.Core.MarketData;
using Stonk.Core.Models;
using Stonk.Core.Trading;

namespace Stonk.Broker.Toss;

/// <summary>
/// The Toss Securities Open API behind <see cref="IBrokerClient"/>: latest prices,
/// the account's cash and holdings, and orders. Request and answer shapes follow
/// the official OpenAPI document (version 1.2.32, read 2026-12-17):
/// https://openapi.tossinvest.com/openapi-docs/latest/openapi.json
///
/// Orders are the dangerous part. There is no paper-trading server, so:
///   - Nothing is sent while the order gate says DryRun. The gate is checked in
///     front of this class (DryRunBrokerClient) and once more here.
///   - Every order carries a clientOrderId. When no answer comes back, the same
///     request with the same clientOrderId is sent again, which the API answers
///     with the result of the first attempt instead of creating a second order.
///     A different order is never sent to find out.
///   - When the outcome still cannot be told, no further order is sent that day.
/// </summary>
public sealed partial class TossBrokerClient : IBrokerClient
{
    public const string AcceptedReturnCode = "accepted";
    public const string UnknownOutcomeReturnCode = "unknown-outcome";
    public const string OrderPathClosedReturnCode = "order-path-closed";
    public const string DryRunBlockedReturnCode = "dryrun-blocked";
    public const string InvalidOrderReturnCode = "invalid-order";
    public const string AccountNotSelectedReturnCode = "account-not-selected";

    private const int MaxSymbolsPerPriceRequest = 200;
    private const int MaxClientOrderIdLength = 36;

    private readonly TossApiClient _api;
    private readonly TossAccountResolver _accounts;
    private readonly OrderSubmissionGate _gate;
    private readonly TossOptions _options;
    private readonly ILogger<TossBrokerClient> _logger;
    private readonly TimeProvider _timeProvider;

    private string? _orderPathClosedReason;
    private DateOnly _orderPathClosedOn;

    internal TossBrokerClient(
        TossApiClient api,
        TossAccountResolver accounts,
        OrderSubmissionGate gate,
        IOptions<TossOptions> options,
        ILogger<TossBrokerClient> logger,
        TimeProvider? timeProvider = null)
    {
        _api = api ?? throw new ArgumentNullException(nameof(api));
        _accounts = accounts ?? throw new ArgumentNullException(nameof(accounts));
        _gate = gate ?? throw new ArgumentNullException(nameof(gate));
        _options = (options ?? throw new ArgumentNullException(nameof(options))).Value;
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task<StockQuote> GetCurrentPriceAsync(string symbol, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(symbol);
        var quotes = await GetCurrentPricesAsync([symbol], cancellationToken).ConfigureAwait(false);
        return quotes.FirstOrDefault(q => string.Equals(q.Symbol, symbol.Trim(), StringComparison.Ordinal))
               ?? throw new InvalidOperationException($"Toss price query answered without a price for {symbol.Trim()}.");
    }

    /// <summary>
    /// <c>GET /api/v1/prices?symbols=a,b,c</c> (up to 200 symbols per call). The answer
    /// holds the last price and its time only: no open, high, low or volume.
    /// </summary>
    public async Task<IReadOnlyList<StockQuote>> GetCurrentPricesAsync(
        IReadOnlyList<string> symbols,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(symbols);
        var wanted = symbols
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s.Trim())
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var invalid = wanted.FirstOrDefault(s => !SymbolRegex().IsMatch(s));
        if (invalid is not null)
        {
            throw new ArgumentException($"'{invalid}' is not a symbol the price query accepts.", nameof(symbols));
        }

        var quotes = new List<StockQuote>(wanted.Count);
        foreach (var chunk in wanted.Chunk(MaxSymbolsPerPriceRequest))
        {
            var response = await _api
                .GetAsync(TossRateLimitGroup.MarketData, "price query", "/api/v1/prices?symbols=" + string.Join(',', chunk), accountSeq: null, cancellationToken)
                .ConfigureAwait(false);
            if (response.Result.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            foreach (var item in response.Result.EnumerateArray())
            {
                var symbol = TossApiClient.GetString(item, "symbol");
                var lastPrice = TossApiClient.GetDecimal(item, "lastPrice");
                if (symbol is null || lastPrice is null)
                {
                    continue;
                }

                // "timestamp" is null when there has been no trade yet.
                var timestamp = TossApiClient.GetDateTime(item, "timestamp") ?? _timeProvider.GetUtcNow();
                quotes.Add(new StockQuote(symbol, lastPrice.Value, timestamp));
            }
        }

        return quotes.AsReadOnly();
    }

    /// <summary>
    /// Cash from <c>GET /api/v1/buying-power?currency=KRW</c> (cash only, no margin)
    /// and holdings from <c>GET /api/v1/holdings</c>. Only Korean holdings are taken.
    ///
    /// What the API does not give is left out rather than made up: there is no
    /// realized profit or loss for the day, so <see cref="AccountBalance.RealizedPnL"/>
    /// is <c>null</c>; and the only cash figure is the cash buying power, which is
    /// reported as both total and orderable cash.
    /// </summary>
    public async Task<AccountBalance> GetAccountBalanceAsync(CancellationToken cancellationToken = default)
    {
        var accountSeq = await _accounts.GetAccountSeqAsync(cancellationToken).ConfigureAwait(false);

        var holdings = await _api
            .GetAsync(TossRateLimitGroup.Asset, "holdings query", "/api/v1/holdings", accountSeq, cancellationToken)
            .ConfigureAwait(false);
        var buyingPower = await _api
            .GetAsync(TossRateLimitGroup.OrderInfo, "buying power query", "/api/v1/buying-power?currency=KRW", accountSeq, cancellationToken)
            .ConfigureAwait(false);

        var cash = TossApiClient.GetDecimal(buyingPower.Result, "cashBuyingPower")
                   ?? throw new InvalidOperationException("Toss buying power query answered without cashBuyingPower.");

        var positions = new List<Position>();
        if (holdings.Result.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in items.EnumerateArray())
            {
                if (TossApiClient.GetString(item, "marketCountry") != "KR" || TossApiClient.GetString(item, "currency") != "KRW")
                {
                    continue;
                }

                var quantity = (int)decimal.Truncate(TossApiClient.GetDecimal(item, "quantity") ?? 0m);
                if (quantity <= 0)
                {
                    continue;
                }

                var marketValue = item.TryGetProperty("marketValue", out var mv) ? mv : default;
                var profitLoss = item.TryGetProperty("profitLoss", out var pl) ? pl : default;
                positions.Add(new Position(
                    Symbol: TossApiClient.GetString(item, "symbol") ?? string.Empty,
                    Name: TossApiClient.GetString(item, "name") ?? string.Empty,
                    Quantity: quantity,
                    AveragePurchasePrice: TossApiClient.GetDecimal(item, "averagePurchasePrice") ?? 0m,
                    CurrentPrice: TossApiClient.GetDecimal(item, "lastPrice") ?? 0m,
                    EvaluationAmount: TossApiClient.GetDecimal(marketValue, "amount") ?? 0m,
                    UnrealizedPnL: TossApiClient.GetDecimal(profitLoss, "amount") ?? 0m,
                    // The API gives a ratio (0.1077 = 10.77%); Position.ProfitRate is in percent.
                    ProfitRate: (TossApiClient.GetDecimal(profitLoss, "rate") ?? 0m) * 100m));
            }
        }

        return new AccountBalance(
            TotalCash: cash,
            OrderableCash: cash,
            TotalEvaluationAmount: cash + positions.Sum(p => p.EvaluationAmount),
            RealizedPnL: null,
            UnrealizedPnL: positions.Sum(p => p.UnrealizedPnL),
            Positions: positions.AsReadOnly(),
            RetrievedAt: _timeProvider.GetUtcNow());
    }

    /// <summary>
    /// The account's commission rate for Korean stocks as a ratio (0.00015 = 0.015%),
    /// from <c>GET /api/v1/commissions</c>, or <c>null</c> when the answer has none.
    /// </summary>
    public async Task<decimal?> GetDomesticCommissionRateAsync(CancellationToken cancellationToken = default)
    {
        var accountSeq = await _accounts.GetAccountSeqAsync(cancellationToken).ConfigureAwait(false);
        var response = await _api
            .GetAsync(TossRateLimitGroup.OrderInfo, "commission query", "/api/v1/commissions", accountSeq, cancellationToken)
            .ConfigureAwait(false);
        if (response.Result.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        foreach (var item in response.Result.EnumerateArray())
        {
            if (TossApiClient.GetString(item, "marketCountry") == "KR")
            {
                return TossApiClient.GetDecimal(item, "commissionRate");
            }
        }

        return null;
    }

    /// <summary><c>POST /api/v1/orders</c>. See the class summary for what is and is not retried.</summary>
    public async Task<OrderResult> PlaceOrderAsync(OrderRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        // Second check of the gate. The first one sits in front of this class; an
        // order that still arrives here while DryRun is on is a wiring mistake.
        if (_gate.IsDryRun)
        {
            _logger.LogError(
                "An order reached the Toss adapter while DryRun is on. It was NOT sent. Symbol={Symbol}, Side={Side}, Qty={Quantity}",
                request.Symbol, request.Side, request.Quantity);
            return Failed(request, DryRunBlockedReturnCode, "DryRun is on: the order was not sent to the broker.", isDryRun: true);
        }

        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(_timeProvider.GetUtcNow(), MarketTimeZone.Seoul).DateTime);
        if (_orderPathClosedReason is not null && _orderPathClosedOn == today)
        {
            return Failed(request, OrderPathClosedReturnCode, _orderPathClosedReason);
        }

        var symbol = request.Symbol?.Trim() ?? string.Empty;
        if (!SymbolRegex().IsMatch(symbol) || request.Quantity <= 0)
        {
            return Failed(request, InvalidOrderReturnCode, "The order needs a symbol and a positive whole quantity.");
        }

        if (request.Type == OrderType.Limit && (request.Price <= 0m || request.Price != decimal.Truncate(request.Price)))
        {
            return Failed(request, InvalidOrderReturnCode, "A limit order needs a positive price in whole won.");
        }

        // Always an idempotency key: without one a resend would be a second order.
        var clientOrderId = string.IsNullOrWhiteSpace(request.ClientOrderId)
            ? Guid.NewGuid().ToString("N")
            : request.ClientOrderId.Trim();
        if (clientOrderId.Length > MaxClientOrderIdLength || !ClientOrderIdRegex().IsMatch(clientOrderId))
        {
            return Failed(request, InvalidOrderReturnCode, "The clientOrderId must be at most 36 letters, digits, '-' or '_'.");
        }

        long accountSeq;
        try
        {
            accountSeq = await _accounts.GetAccountSeqAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (TossAccountSelectionException ex)
        {
            return Failed(request, AccountNotSelectedReturnCode, ex.Message);
        }

        var body = BuildOrderBody(request, symbol, clientOrderId);
        _logger.LogInformation(
            "Sending an order to Toss: Symbol={Symbol}, Side={Side}, Type={Type}, Qty={Quantity}, Price={Price}, ClientOrderId={ClientOrderId}",
            symbol, request.Side, request.Type, request.Quantity, request.Price, clientOrderId);

        for (var attempt = 0; ; attempt++)
        {
            string unknownBecause;
            try
            {
                var response = await _api
                    .PostAsync(TossRateLimitGroup.Order, "order create", "/api/v1/orders", accountSeq, body, cancellationToken)
                    .ConfigureAwait(false);
                var orderId = TossApiClient.GetString(response.Result, "orderId");
                return new OrderResult(
                    Success: true,
                    OrderId: orderId,
                    Symbol: request.Symbol!,
                    Side: request.Side,
                    Type: request.Type,
                    Quantity: request.Quantity,
                    Price: request.Price,
                    IsDryRun: false,
                    ExecutedAt: _timeProvider.GetUtcNow(),
                    Message: "The broker accepted the order. Accepted is not filled: its state has to be asked for.",
                    BrokerReturnCode: AcceptedReturnCode);
            }
            catch (TossApiException ex) when (IsDefinitiveRefusal(ex))
            {
                // The API said no (4xx with a reason): nothing was created, nothing to resend.
                _logger.LogWarning(
                    "Toss refused the order: {Code} (HTTP {Status}). Symbol={Symbol}, Side={Side}, ClientOrderId={ClientOrderId}, requestId={RequestId}",
                    ex.Code, (int)ex.StatusCode, symbol, request.Side, clientOrderId, ex.RequestId);
                return Failed(request, ex.Code, ex.ApiMessage ?? ex.Message);
            }
            catch (TossApiException ex)
            {
                // 409 request-in-progress (the first attempt is still being handled) or a 5xx:
                // whether an order exists is not known.
                unknownBecause = $"HTTP {(int)ex.StatusCode} {ex.Code}";
            }
            catch (HttpRequestException ex)
            {
                unknownBecause = $"no answer ({ex.GetType().Name})";
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                unknownBecause = "no answer in time";
            }

            if (attempt >= _options.OrderUnknownOutcomeRetries)
            {
                _orderPathClosedOn = today;
                _orderPathClosedReason =
                    $"The outcome of order {clientOrderId} could not be told ({unknownBecause}), so no further order is sent today. " +
                    "Check the account's open orders by hand, then restart the worker.";
                _logger.LogError(
                    "ORDER OUTCOME UNKNOWN: Symbol={Symbol}, Side={Side}, Qty={Quantity}, ClientOrderId={ClientOrderId} ({Reason}). " +
                    "The same request was sent {Attempts} times with the same clientOrderId and never answered. " +
                    "No further order is sent today. Check the account's open orders by hand.",
                    symbol, request.Side, request.Quantity, clientOrderId, unknownBecause, attempt + 1);
                return Failed(request, UnknownOutcomeReturnCode, _orderPathClosedReason);
            }

            // Send the very same request again: same clientOrderId, same body. Within ten
            // minutes the API answers it with the result of the first attempt.
            _logger.LogWarning(
                "No usable answer for order {ClientOrderId} ({Reason}); sending the same request again with the same clientOrderId (attempt {Attempt}).",
                clientOrderId, unknownBecause, attempt + 2);
            await Task.Delay(TimeSpan.FromSeconds(attempt + 1), _timeProvider, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// A refusal that leaves no doubt: the API answered with a client error that says
    /// why. Not among them: 409 <c>request-in-progress</c>, any 5xx, and answers
    /// without a recognizable error code.
    /// </summary>
    private static bool IsDefinitiveRefusal(TossApiException ex)
    {
        var status = (int)ex.StatusCode;
        if (status is < 400 or >= 500)
        {
            return false;
        }

        return ex.Code is not ("request-in-progress" or "unknown");
    }

    private static string BuildOrderBody(OrderRequest request, string symbol, string clientOrderId)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("clientOrderId", clientOrderId);
            writer.WriteString("symbol", symbol);
            writer.WriteString("side", request.Side == OrderSide.Buy ? "BUY" : "SELL");
            writer.WriteString("orderType", request.Type == OrderType.Limit ? "LIMIT" : "MARKET");
            writer.WriteString("quantity", request.Quantity.ToString(CultureInfo.InvariantCulture));
            if (request.Type == OrderType.Limit)
            {
                writer.WriteString("price", decimal.Truncate(request.Price).ToString(CultureInfo.InvariantCulture));
            }

            writer.WriteEndObject();
        }

        return System.Text.Encoding.UTF8.GetString(stream.ToArray());
    }

    private OrderResult Failed(OrderRequest request, string code, string message, bool isDryRun = false) => new(
        Success: false,
        OrderId: null,
        Symbol: request.Symbol ?? string.Empty,
        Side: request.Side,
        Type: request.Type,
        Quantity: request.Quantity,
        Price: request.Price,
        IsDryRun: isDryRun,
        ExecutedAt: _timeProvider.GetUtcNow(),
        Message: message,
        BrokerReturnCode: code);

    [GeneratedRegex(@"^[A-Za-z0-9.\-]+$", RegexOptions.CultureInvariant)]
    private static partial Regex SymbolRegex();

    [GeneratedRegex(@"^[A-Za-z0-9_\-]+$", RegexOptions.CultureInvariant)]
    private static partial Regex ClientOrderIdRegex();
}
