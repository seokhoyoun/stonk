using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Stonk.Core.Interfaces;
using Stonk.Core.Models;

namespace Stonk.Broker.Kis;

public sealed class KisBrokerClient : IBrokerClient
{
    private const string InquirePricePath = "/uapi/domestic-stock/v1/quotations/inquire-price";
    private const string InquireBalancePath = "/uapi/domestic-stock/v1/trading/inquire-balance";
    private const string OrderCashPath = "/uapi/domestic-stock/v1/trading/order-cash";

    private readonly HttpClient _httpClient;
    private readonly IKisTokenManager _tokenManager;
    private readonly KisOptions _options;
    private readonly ILogger<KisBrokerClient> _logger;
    private readonly TimeProvider _timeProvider;

    public KisBrokerClient(
        HttpClient httpClient,
        IKisTokenManager tokenManager,
        IOptions<KisOptions> options,
        ILogger<KisBrokerClient> logger,
        TimeProvider? timeProvider = null)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _tokenManager = tokenManager ?? throw new ArgumentNullException(nameof(tokenManager));
        _options = (options ?? throw new ArgumentNullException(nameof(options))).Value;
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task<StockQuote> GetCurrentPriceAsync(string symbol, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(symbol);
        _options.EnsureApiCredentials();

        var normalizedSymbol = symbol.Trim();
        var query = $"?FID_COND_MRKT_DIV_CODE=J&FID_INPUT_ISCD={Uri.EscapeDataString(normalizedSymbol)}";
        var requestUri = new Uri(new Uri(_options.BaseUrl), InquirePricePath + query);

        using var request = await CreateAuthorizedRequestAsync(
            HttpMethod.Get,
            requestUri,
            _options.CurrentPriceTrId,
            cancellationToken).ConfigureAwait(false);

        using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);

        EnsureKisSuccess(document.RootElement, "inquire-price");

        var output = document.RootElement.GetProperty("output");
        return new StockQuote(
            Symbol: normalizedSymbol,
            CurrentPrice: ParseDecimal(output, "stck_prpr"),
            OpenPrice: ParseDecimal(output, "stck_oprc"),
            HighPrice: ParseDecimal(output, "stck_hgpr"),
            LowPrice: ParseDecimal(output, "stck_lwpr"),
            PreviousClosePrice: ParseDecimal(output, "stck_sdpr"),
            ChangeRate: ParseDecimal(output, "prdy_ctrt"),
            AccumulatedVolume: ParseLong(output, "acml_vol"),
            Timestamp: _timeProvider.GetUtcNow(),
            Name: GetOptionalString(output, "rprs_mrkt_kor_name"));
    }

    public async Task<AccountBalance> GetAccountBalanceAsync(CancellationToken cancellationToken = default)
    {
        _options.EnsureAccountCredentials();

        var query = string.Join("&", new[]
        {
            $"CANO={Uri.EscapeDataString(_options.AccountNo)}",
            $"ACNT_PRDT_CD={Uri.EscapeDataString(_options.AccountProductCode)}",
            "AFHR_FLPR_YN=N",
            "OFL_YN=",
            "INQR_DVSN=02",
            "UNPR_DVSN=01",
            "FUND_STTL_ICLD_YN=N",
            "FNCG_AMT_AUTO_RDPT_YN=N",
            "PRCS_DVSN=00",
            "CTX_AREA_FK100=",
            "CTX_AREA_NK100="
        });

        var requestUri = new Uri(new Uri(_options.BaseUrl), $"{InquireBalancePath}?{query}");

        using var request = await CreateAuthorizedRequestAsync(
            HttpMethod.Get,
            requestUri,
            _options.AccountBalanceTrId,
            cancellationToken).ConfigureAwait(false);

        using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);

        EnsureKisSuccess(document.RootElement, "inquire-balance");

        var positions = new List<Position>();
        if (document.RootElement.TryGetProperty("output1", out var output1) && output1.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in output1.EnumerateArray())
            {
                var qty = ParseInt(item, "hldg_qty");
                if (qty <= 0)
                {
                    continue;
                }

                positions.Add(new Position(
                    Symbol: GetOptionalString(item, "pdno") ?? string.Empty,
                    Name: GetOptionalString(item, "prdt_name") ?? string.Empty,
                    Quantity: qty,
                    AveragePurchasePrice: ParseDecimal(item, "pchs_avg_pric"),
                    CurrentPrice: ParseDecimal(item, "prpr"),
                    EvaluationAmount: ParseDecimal(item, "evlu_amt"),
                    UnrealizedPnL: ParseDecimal(item, "evlu_pfls_amt"),
                    ProfitRate: ParseDecimal(item, "evlu_pfls_rt")));
            }
        }

        decimal totalCash = 0m;
        decimal orderableCash = 0m;
        decimal totalEvaluation = 0m;
        decimal realizedPnL = 0m;
        decimal unrealizedPnL = 0m;

        if (document.RootElement.TryGetProperty("output2", out var output2) &&
            output2.ValueKind == JsonValueKind.Array &&
            output2.GetArrayLength() > 0)
        {
            var summary = output2[0];
            totalCash = ParseDecimal(summary, "dnca_tot_amt");
            orderableCash = ParseDecimal(summary, "prvs_rcdl_excc_amt");
            if (orderableCash <= 0m)
            {
                orderableCash = totalCash;
            }

            totalEvaluation = ParseDecimal(summary, "tot_evlu_amt");
            realizedPnL = ParseDecimal(summary, "rlzt_pfls");
            unrealizedPnL = ParseDecimal(summary, "evlu_pfls_smtl_amt");
        }

        return new AccountBalance(
            TotalCash: totalCash,
            OrderableCash: orderableCash,
            TotalEvaluationAmount: totalEvaluation,
            RealizedPnL: realizedPnL,
            UnrealizedPnL: unrealizedPnL,
            Positions: positions,
            RetrievedAt: _timeProvider.GetUtcNow());
    }

    public async Task<OrderResult> PlaceOrderAsync(OrderRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var trId = _options.GetOrderTrId(request.Side);
        var nowUtc = _timeProvider.GetUtcNow();

        // STRICT DryRun interception: never issue a token or HTTP order request when DryRun is enabled.
        if (_options.DryRun)
        {
            var simulatedOrderId = $"DRYRUN-{nowUtc:yyyyMMddHHmmssfff}-{Guid.NewGuid().ToString("N")[..6].ToUpperInvariant()}";

            _logger.LogWarning(
                "[DRY-RUN] Intercepted order without HTTP call: Symbol={Symbol}, Side={Side}, Type={Type}, Qty={Quantity}, Price={Price}, IsPaper={IsPaper}, TrId={TrId}, SimulatedOrderId={OrderId}",
                request.Symbol,
                request.Side,
                request.Type,
                request.Quantity,
                request.Price,
                _options.IsPaper,
                trId,
                simulatedOrderId);

            return new OrderResult(
                Success: true,
                OrderId: simulatedOrderId,
                Symbol: request.Symbol,
                Side: request.Side,
                Type: request.Type,
                Quantity: request.Quantity,
                Price: request.Price,
                IsDryRun: true,
                ExecutedAt: nowUtc,
                Message: "DryRun mode active: order simulated locally without sending an HTTP request.",
                BrokerReturnCode: "DRYRUN");
        }

        _options.EnsureAccountCredentials();

        var ordDvsn = request.Type == OrderType.Market ? "01" : "00";
        var ordUnpr = request.Type == OrderType.Market
            ? "0"
            : decimal.Truncate(request.Price).ToString(CultureInfo.InvariantCulture);

        var payload = new Dictionary<string, string>
        {
            ["CANO"] = _options.AccountNo,
            ["ACNT_PRDT_CD"] = _options.AccountProductCode,
            ["PDNO"] = request.Symbol.Trim(),
            ["ORD_DVSN"] = ordDvsn,
            ["ORD_QTY"] = request.Quantity.ToString(CultureInfo.InvariantCulture),
            ["ORD_UNPR"] = ordUnpr
        };

        var requestUri = new Uri(new Uri(_options.BaseUrl), OrderCashPath);

        using var httpRequest = await CreateAuthorizedRequestAsync(
            HttpMethod.Post,
            requestUri,
            trId,
            cancellationToken).ConfigureAwait(false);
        httpRequest.Content = JsonContent.Create(payload);

        _logger.LogInformation(
            "Submitting KIS cash order: Symbol={Symbol}, Side={Side}, Type={Type}, Qty={Quantity}, Price={Price}, IsPaper={IsPaper}, TrId={TrId}",
            request.Symbol,
            request.Side,
            request.Type,
            request.Quantity,
            ordUnpr,
            _options.IsPaper,
            trId);

        using var response = await _httpClient.SendAsync(httpRequest, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);

        var rtCd = GetOptionalString(document.RootElement, "rt_cd");
        var msg1 = GetOptionalString(document.RootElement, "msg1");
        string? orderNo = null;

        if (document.RootElement.TryGetProperty("output", out var output) && output.ValueKind == JsonValueKind.Object)
        {
            orderNo = GetOptionalString(output, "ODNO");
        }

        var succeeded = string.Equals(rtCd, "0", StringComparison.Ordinal);

        return new OrderResult(
            Success: succeeded,
            OrderId: orderNo,
            Symbol: request.Symbol,
            Side: request.Side,
            Type: request.Type,
            Quantity: request.Quantity,
            Price: request.Price,
            IsDryRun: false,
            ExecutedAt: _timeProvider.GetUtcNow(),
            Message: msg1,
            BrokerReturnCode: rtCd);
    }

    private async Task<HttpRequestMessage> CreateAuthorizedRequestAsync(
        HttpMethod method,
        Uri requestUri,
        string trId,
        CancellationToken cancellationToken)
    {
        var token = await _tokenManager.GetAccessTokenAsync(cancellationToken).ConfigureAwait(false);

        var request = new HttpRequestMessage(method, requestUri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Add("appkey", _options.AppKey);
        request.Headers.Add("appsecret", _options.AppSecret);
        request.Headers.Add("tr_id", trId);
        request.Headers.Add("custtype", "P");
        return request;
    }

    private static void EnsureKisSuccess(JsonElement root, string operation)
    {
        var rtCd = GetOptionalString(root, "rt_cd");
        if (!string.Equals(rtCd, "0", StringComparison.Ordinal))
        {
            var msgCd = GetOptionalString(root, "msg_cd") ?? "UNKNOWN";
            var msg1 = GetOptionalString(root, "msg1") ?? "Unknown KIS API error";
            throw new InvalidOperationException($"KIS {operation} failed (rt_cd={rtCd}, msg_cd={msgCd}): {msg1}");
        }
    }

    private static string? GetOptionalString(JsonElement element, string propertyName)
    {
        if (element.TryGetProperty(propertyName, out var prop) && prop.ValueKind == JsonValueKind.String)
        {
            return prop.GetString();
        }

        return null;
    }

    private static decimal ParseDecimal(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out var prop))
        {
            return 0m;
        }

        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetDecimal(out var numericValue))
        {
            return numericValue;
        }

        if (prop.ValueKind == JsonValueKind.String &&
            decimal.TryParse(prop.GetString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }

        return 0m;
    }

    private static long ParseLong(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out var prop))
        {
            return 0L;
        }

        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt64(out var numericValue))
        {
            return numericValue;
        }

        if (prop.ValueKind == JsonValueKind.String &&
            long.TryParse(prop.GetString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }

        return 0L;
    }

    private static int ParseInt(JsonElement element, string propertyName)
    {
        return (int)ParseLong(element, propertyName);
    }
}
