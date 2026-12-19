using System.Net;
using Stonk.Broker.Toss;

namespace Stonk.Tests.Toss;

/// <summary>
/// <see cref="TossPriceLimitClient"/> against the official OpenAPI 1.2.32 examples for
/// <c>GET /api/v1/price-limits</c> (<c>krStock</c> and <c>usStock</c>), sharing the single
/// <see cref="TossApiClient"/> token and <see cref="TossRateLimitGroup.MarketData"/> rate limit.
/// </summary>
public sealed class TossPriceLimitTests
{
    private const string Symbol = "005930";

    /// <summary>openapi.json 1.2.32, <c>/api/v1/price-limits</c> → 200 → examples → <c>krStock</c> → value.result.</summary>
    internal const string OfficialKrStock = """
        {
          "timestamp": "2026-03-25T09:30:00.123+09:00",
          "upperLimitPrice": "93000",
          "lowerLimitPrice": "50400",
          "currency": "KRW"
        }
        """;

    /// <summary>openapi.json 1.2.32, <c>/api/v1/price-limits</c> → 200 → examples → <c>usStock</c> → value.result.</summary>
    internal const string OfficialUsStock = """
        {
          "timestamp": "2026-03-25T22:30:00.456+09:00",
          "upperLimitPrice": null,
          "lowerLimitPrice": null,
          "currency": "USD"
        }
        """;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static TossPriceLimitClient Client(TossHarness h) => new(h.Api, h.Logs.For<TossPriceLimitClient>());

    [Fact]
    public async Task OfficialKrStockExample_ReadsLimits_WithoutAccountHeader_AndSharesTheSingleToken()
    {
        using var h = new TossHarness();
        h.Server.On("GET", "/api/v1/price-limits", OfficialKrStock);

        var limit = await Client(h).GetPriceLimitAsync(Symbol, Ct);

        Assert.Equal(Symbol, limit.Symbol);
        Assert.Equal(93_000m, limit.UpperLimitPrice);
        Assert.Equal(50_400m, limit.LowerLimitPrice);
        Assert.Equal("KRW", limit.Currency);
        Assert.Equal(DateTimeOffset.Parse("2026-03-25T09:30:00.123+09:00"), limit.Timestamp);

        var request = Assert.Single(h.Server.ApiRequests);
        Assert.Equal("/api/v1/price-limits", request.Path);
        Assert.Equal("symbol=005930", request.Query);
        Assert.Null(request.Account);
        Assert.Equal(1, h.Server.TokensIssued);
        Assert.Equal(h.Server.CurrentToken, request.Bearer);
        h.AssertNothingSecretWasLogged();
    }

    [Fact]
    public async Task PriceLimitAndMinuteBarQueries_ShareOneToken()
    {
        using var h = new TossHarness();
        h.Time.SetKst(2026, 12, 16, 8, 35, 0);
        h.Server.On("GET", "/api/v1/price-limits", OfficialKrStock);
        h.Server.On("GET", "/api/v1/candles", """{"candles":[],"nextBefore":null}""");

        await Client(h).GetPriceLimitAsync(Symbol, Ct);
        await h.Bars().GetMinuteBarsAsync(Symbol, new DateOnly(2026, 12, 15), Ct);

        Assert.Equal(1, h.Server.TokensIssued);
        Assert.All(h.Server.ApiRequests, r => Assert.Equal(h.Server.CurrentToken, r.Bearer));
        h.AssertNothingSecretWasLogged();
    }

    [Fact]
    public async Task OfficialNoLimitsExample_ReturnsNullUpperAndLower()
    {
        using var h = new TossHarness();
        h.Server.On("GET", "/api/v1/price-limits", OfficialUsStock);

        var limit = await Client(h).GetPriceLimitAsync("AAPL", Ct);

        Assert.Null(limit.UpperLimitPrice);
        Assert.Null(limit.LowerLimitPrice);
        Assert.Equal("USD", limit.Currency);
    }

    [Fact]
    public async Task NotFound_ThrowsTossApiExceptionWith404()
    {
        using var h = new TossHarness();
        h.Server.On("GET", "/api/v1/price-limits",
            _ => FakeTossServer.Error(HttpStatusCode.NotFound, "stock-not-found", "종목을 찾을 수 없습니다."));

        var ex = await Assert.ThrowsAsync<TossApiException>(() => Client(h).GetPriceLimitAsync("999999", Ct));

        Assert.Equal(HttpStatusCode.NotFound, ex.StatusCode);
        Assert.Equal("stock-not-found", ex.Code);
    }

    [Fact]
    public async Task InvalidResponse_MissingTimestampOrNonPositiveLimit_ThrowsInvalidResponse()
    {
        using var h = new TossHarness();
        h.Server.On("GET", "/api/v1/price-limits", """{ "upperLimitPrice": "93000", "lowerLimitPrice": "50400", "currency": "KRW" }""");

        var ex = await Assert.ThrowsAsync<TossApiException>(() => Client(h).GetPriceLimitAsync(Symbol, Ct));
        Assert.Equal("invalid-response", ex.Code);

        h.Server.On("GET", "/api/v1/price-limits", """{ "timestamp": "2026-03-25T09:30:00+09:00", "upperLimitPrice": "0", "lowerLimitPrice": "50400", "currency": "KRW" }""");
        var ex2 = await Assert.ThrowsAsync<TossApiException>(() => Client(h).GetPriceLimitAsync(Symbol, Ct));
        Assert.Equal("invalid-response", ex2.Code);
    }
}
