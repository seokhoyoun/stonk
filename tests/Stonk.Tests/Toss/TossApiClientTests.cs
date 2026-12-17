using System.Net;
using Microsoft.Extensions.Logging;
using Stonk.Broker.Toss;
using Stonk.Tests.TestDoubles;

namespace Stonk.Tests.Toss;

/// <summary>What every call has in common: the bearer token, the account header, 401, 429 and the error envelope.</summary>
public sealed class TossApiClientTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ARequest_CarriesTheBearerToken_AndTheAccountHeaderOnlyWhenAnAccountIsGiven()
    {
        using var h = new TossHarness();
        h.Server.On("GET", "/api/v1/prices", TossExamples.Prices);
        h.Server.On("GET", "/api/v1/holdings", TossExamples.EmptyHoldings);

        var prices = await h.Api.GetAsync(TossRateLimitGroup.MarketData, "price query", "/api/v1/prices?symbols=005930", null, Ct);
        await h.Api.GetAsync(TossRateLimitGroup.Asset, "holdings query", "/api/v1/holdings", 1, Ct);

        Assert.Equal("72000", prices.Result[0].GetProperty("lastPrice").GetString());
        var requests = h.Server.ApiRequests;
        Assert.Equal(("GET", "/api/v1/prices", "symbols=005930", "test-access-token-1", null), (requests[0].Method, requests[0].Path, requests[0].Query, requests[0].Bearer, requests[0].Account));
        Assert.Equal(("/api/v1/holdings", "1"), (requests[1].Path, requests[1].Account));
        Assert.Equal(1, h.Server.TokensIssued);
        Assert.All(h.Server.Handler.Requests, r => Assert.Equal("openapi.tossinvest.com", r.RequestUri.Host));
    }

    [Fact]
    public async Task A401_GetsOneNewToken_AndOneMoreTry()
    {
        using var h = new TossHarness();
        h.Server.OnSequence("GET", "/api/v1/prices",
            _ => FakeTossServer.Error(HttpStatusCode.Unauthorized, "expired-token", "토큰이 만료되었습니다."),
            _ => FakeTossServer.Result(TossExamples.Prices));
        h.Time.Advance(TimeSpan.FromMinutes(5)); // not at the very start of the process

        await h.Tokens.GetAccessTokenAsync(Ct);
        h.Time.Advance(TimeSpan.FromMinutes(5));
        var response = await h.Api.GetAsync(TossRateLimitGroup.MarketData, "price query", "/api/v1/prices?symbols=005930", null, Ct);

        Assert.Equal(1, response.Result.GetArrayLength());
        Assert.Equal(["test-access-token-1", "test-access-token-2"], h.Server.RequestsTo("GET", "/api/v1/prices").Select(r => r.Bearer));
        Assert.Equal(2, h.Server.TokensIssued);
    }

    [Fact]
    public async Task ASecond401_IsReported_NotAnsweredWithYetAnotherToken()
    {
        using var h = new TossHarness();
        h.Server.On("GET", "/api/v1/prices", _ => FakeTossServer.Error(HttpStatusCode.Unauthorized, "login-user-not-found", "로그인 정보를 찾을 수 없습니다."));
        await h.Tokens.GetAccessTokenAsync(Ct);
        h.Time.Advance(TimeSpan.FromMinutes(5));

        var error = await Assert.ThrowsAsync<TossApiException>(() =>
            h.Api.GetAsync(TossRateLimitGroup.MarketData, "price query", "/api/v1/prices?symbols=005930", null, Ct));

        Assert.Equal(HttpStatusCode.Unauthorized, error.StatusCode);
        Assert.Equal("login-user-not-found", error.Code);
        Assert.Equal("01HXYZABCDEFG123456789", error.RequestId);
        Assert.Equal(2, h.Server.RequestsTo("GET", "/api/v1/prices").Count);
        Assert.Equal(2, h.Server.TokensIssued); // one renewal, no more
    }

    [Fact]
    public async Task A429_WaitsAsLongAsRetryAfterSays_ThenTriesAgain()
    {
        using var h = new TossHarness();
        h.Server.OnSequence("GET", "/api/v1/prices",
            _ => FakeTossServer.RateLimited(retryAfterSeconds: 7),
            _ => FakeTossServer.Result(TossExamples.Prices));
        await h.Tokens.GetAccessTokenAsync(Ct);
        h.Time.Waits.Clear();
        var before = h.Time.GetUtcNow();

        await h.Api.GetAsync(TossRateLimitGroup.MarketData, "price query", "/api/v1/prices?symbols=005930", null, Ct);

        // Seven seconds plus a little, not less and not much more.
        var waited = h.Time.GetUtcNow() - before;
        Assert.InRange(waited, TimeSpan.FromSeconds(7), TimeSpan.FromSeconds(7.5));
        Assert.Equal(2, h.Server.RequestsTo("GET", "/api/v1/prices").Count);
        Assert.Contains(h.Logs.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("hit the rate limit of group MarketData", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A429ThatKeepsComing_IsGivenUpAfterAFewTries_AndSaysHowLongToWait()
    {
        using var h = new TossHarness();
        h.Server.On("GET", "/api/v1/prices", _ => FakeTossServer.RateLimited(retryAfterSeconds: 2));

        var error = await Assert.ThrowsAsync<TossApiException>(() =>
            h.Api.GetAsync(TossRateLimitGroup.MarketData, "price query", "/api/v1/prices?symbols=005930", null, Ct));

        Assert.Equal(HttpStatusCode.TooManyRequests, error.StatusCode);
        Assert.Equal("rate-limit-exceeded", error.Code);
        Assert.Equal(2, error.RetryAfterSeconds);
        Assert.Equal(1 + h.Options.MaxRateLimitRetries, h.Server.RequestsTo("GET", "/api/v1/prices").Count);
    }

    [Fact]
    public async Task A429InOneGroup_DoesNotHoldBackAnotherGroup()
    {
        using var h = new TossHarness();
        h.Options.MaxRateLimitRetries = 0;
        h.Server.On("GET", "/api/v1/candles", _ => FakeTossServer.RateLimited(retryAfterSeconds: 30));
        h.Server.On("POST", "/api/v1/orders", TossExamples.OrderCreated);
        await Assert.ThrowsAsync<TossApiException>(() =>
            h.Api.GetAsync(TossRateLimitGroup.MarketDataChart, "candle query", "/api/v1/candles?symbol=005930&interval=1m", null, Ct));
        var before = h.Time.GetUtcNow();

        await h.Api.PostAsync(TossRateLimitGroup.Order, "order create", "/api/v1/orders", 1, TossExamples.KrLimitBuyBody, Ct);

        Assert.True(h.Time.GetUtcNow() - before < TimeSpan.FromSeconds(1), "the order group must not wait for the candle group");
    }

    [Theory]
    [InlineData(403, """{"error":{"requestId":"01HXYZABCDEFG123456789","code":"ip-not-allowed","message":"허용되지 않은 IP 입니다."}}""", "ip-not-allowed", "01HXYZABCDEFG123456789")]
    [InlineData(404, """{"error":{"requestId":"01HXYZABCDEFG123456789","code":"stock-not-found","message":"종목을 찾을 수 없습니다."}}""", "stock-not-found", "01HXYZABCDEFG123456789")]
    [InlineData(500, """{"error":{"requestId":"01HXYZABCDEFG123456789","code":"internal-error","message":"처리 중 문제가 생겼어요. 잠시 후 다시 시도해주세요."}}""", "internal-error", "01HXYZABCDEFG123456789")]
    [InlineData(502, "<html>bad gateway</html>", "unknown", null)]
    public async Task AnErrorAnswer_BecomesAnExceptionWithTheApisCodeAndRequestId_AndIsNotRetried(int status, string body, string code, string? requestId)
    {
        using var h = new TossHarness();
        h.Server.On("GET", "/api/v1/prices", _ => FakeTossServer.Json((HttpStatusCode)status, body));

        var error = await Assert.ThrowsAsync<TossApiException>(() =>
            h.Api.GetAsync(TossRateLimitGroup.MarketData, "price query", "/api/v1/prices?symbols=005930", null, Ct));

        Assert.Equal((HttpStatusCode)status, error.StatusCode);
        Assert.Equal(code, error.Code);
        Assert.Equal(requestId, error.RequestId);
        Assert.StartsWith($"Toss price query failed: HTTP {status} {code}", error.Message, StringComparison.Ordinal);
        Assert.Single(h.Server.RequestsTo("GET", "/api/v1/prices"));
    }

    [Fact]
    public async Task A200WithoutAResult_IsAnError()
    {
        using var h = new TossHarness();
        h.Server.On("GET", "/api/v1/prices", _ => FakeTossServer.Json(HttpStatusCode.OK, """{"unexpected":true}"""));

        var error = await Assert.ThrowsAsync<TossApiException>(() =>
            h.Api.GetAsync(TossRateLimitGroup.MarketData, "price query", "/api/v1/prices?symbols=005930", null, Ct));

        Assert.Equal("invalid-response", error.Code);
    }

    // ---- the limiter itself

    [Theory]
    // Documented per-second limits (API overview 1.2.32); the limiter uses half of each.
    [InlineData(TossRateLimitGroup.Auth, 5)]
    [InlineData(TossRateLimitGroup.Account, 1)]
    [InlineData(TossRateLimitGroup.Asset, 5)]
    [InlineData(TossRateLimitGroup.MarketInfo, 3)]
    [InlineData(TossRateLimitGroup.MarketData, 15)]
    [InlineData(TossRateLimitGroup.MarketDataChart, 20)]
    [InlineData(TossRateLimitGroup.Order, 10)]
    [InlineData(TossRateLimitGroup.OrderHistory, 5)]
    [InlineData(TossRateLimitGroup.OrderInfo, 6)]
    public async Task EachGroup_IsSpacedToHalfItsDocumentedLimit(TossRateLimitGroup group, int documentedPerSecond)
    {
        var time = AutoAdvanceTimeProvider.FromKst(2026, 12, 16, 11, 0, 0);
        var limiter = new TossRateLimiter(time, share: 0.5);
        Assert.Equal(documentedPerSecond, TossRateLimiter.DocumentedLimit(group, time.GetUtcNow()));
        var start = time.GetUtcNow();

        for (var i = 0; i < 11; i++)
        {
            await limiter.WaitAsync(group, Ct);
        }

        // Eleven requests take ten intervals of 1 / (limit x 0.5) seconds.
        var expected = TimeSpan.FromSeconds(10.0 / (documentedPerSecond * 0.5));
        Assert.InRange(time.GetUtcNow() - start, expected - TimeSpan.FromMilliseconds(1), expected + TimeSpan.FromMilliseconds(1));
    }

    [Fact]
    public void Between0900And0910_TheOrderInfoLimitIsHalved()
    {
        DateTimeOffset At(int hour, int minute, int second = 0) => new(2026, 12, 16, hour, minute, second, TimeSpan.FromHours(9));

        Assert.Equal(6, TossRateLimiter.DocumentedLimit(TossRateLimitGroup.OrderInfo, At(8, 59, 59)));
        Assert.Equal(3, TossRateLimiter.DocumentedLimit(TossRateLimitGroup.OrderInfo, At(9, 0)));
        Assert.Equal(3, TossRateLimiter.DocumentedLimit(TossRateLimitGroup.OrderInfo, At(9, 9, 59)));
        Assert.Equal(6, TossRateLimiter.DocumentedLimit(TossRateLimitGroup.OrderInfo, At(9, 10)));
        Assert.Equal(10, TossRateLimiter.DocumentedLimit(TossRateLimitGroup.Order, At(9, 5))); // only that group

        var limiter = new TossRateLimiter(AutoAdvanceTimeProvider.FromKst(2026, 12, 16, 9, 5), share: 0.5);
        Assert.Equal(TimeSpan.FromSeconds(1.0 / 1.5), limiter.IntervalFor(TossRateLimitGroup.OrderInfo, At(9, 5)));
        Assert.Equal(TimeSpan.FromSeconds(1.0 / 3.0), limiter.IntervalFor(TossRateLimitGroup.OrderInfo, At(9, 10)));
    }

    [Fact]
    public async Task GroupsDoNotWaitForEachOther()
    {
        var time = AutoAdvanceTimeProvider.FromKst(2026, 12, 16, 11, 0, 0);
        var limiter = new TossRateLimiter(time, share: 0.5);
        var start = time.GetUtcNow();

        await limiter.WaitAsync(TossRateLimitGroup.Account, Ct);
        await limiter.WaitAsync(TossRateLimitGroup.Order, Ct);
        await limiter.WaitAsync(TossRateLimitGroup.MarketDataChart, Ct);

        Assert.Equal(start, time.GetUtcNow()); // the first request of each group goes at once
    }
}
