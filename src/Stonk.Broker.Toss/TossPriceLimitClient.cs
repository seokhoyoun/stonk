using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Stonk.Core.Interfaces;
using Stonk.Core.Models;

namespace Stonk.Broker.Toss;

/// <summary>
/// Today's upper and lower price limits from <c>GET /api/v1/price-limits?symbol={symbol}</c>
/// (OpenAPI 1.2.32, docs/holding-period.md 5.2 and 5.4). Read-only market data: no account header,
/// no order code. Goes through the existing <see cref="TossApiClient"/> so it shares the one access
/// token and the <see cref="TossRateLimitGroup.MarketData"/> rate limiter.
///
/// Documented response:
/// <code>
/// { "result": { "timestamp": "2026-03-25T09:30:00.123+09:00", "upperLimitPrice": "93000", "lowerLimitPrice": "50400", "currency": "KRW" } }
/// </code>
/// <c>upperLimitPrice</c> and <c>lowerLimitPrice</c> are <c>null</c> when the security has no price limit.
/// </summary>
public sealed class TossPriceLimitClient : IPriceLimitClient
{
    private readonly TossApiClient _api;
    private readonly ILogger<TossPriceLimitClient> _logger;

    internal TossPriceLimitClient(TossApiClient api, ILogger<TossPriceLimitClient> logger)
    {
        _api = api ?? throw new ArgumentNullException(nameof(api));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<PriceLimit> GetPriceLimitAsync(string symbol, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(symbol);
        var normalized = symbol.Trim();
        var query = $"/api/v1/price-limits?symbol={Uri.EscapeDataString(normalized)}";
        var response = await _api
            .GetAsync(TossRateLimitGroup.MarketData, "price limit query", query, accountSeq: null, cancellationToken)
            .ConfigureAwait(false);

        return Parse(normalized, response.Result);
    }

    internal PriceLimit Parse(string symbol, JsonElement result)
    {
        var timestamp = TossApiClient.GetDateTime(result, "timestamp");
        var currency = TossApiClient.GetString(result, "currency");
        if (timestamp is null || string.IsNullOrWhiteSpace(currency))
        {
            _logger.LogWarning("Toss price limit response for {Symbol} is missing timestamp or currency.", symbol);
            throw new TossApiException(
                HttpStatusCode.OK,
                "invalid-response",
                $"price limit response for {symbol} is missing timestamp or currency",
                null,
                "price limit query");
        }

        var upper = ParseNullablePrice(symbol, result, "upperLimitPrice");
        var lower = ParseNullablePrice(symbol, result, "lowerLimitPrice");
        return new PriceLimit(symbol, timestamp.Value, upper, lower, currency.Trim());
    }

    private decimal? ParseNullablePrice(string symbol, JsonElement result, string property)
    {
        if (result.ValueKind != JsonValueKind.Object || !result.TryGetProperty(property, out var element)
            || element.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        var value = TossApiClient.GetDecimal(result, property);
        if (value is null || value <= 0m)
        {
            _logger.LogWarning("Toss price limit response for {Symbol} has invalid {Property}.", symbol, property);
            throw new TossApiException(
                HttpStatusCode.OK,
                "invalid-response",
                $"price limit response for {symbol} has invalid {property}",
                null,
                "price limit query");
        }

        return value;
    }
}
