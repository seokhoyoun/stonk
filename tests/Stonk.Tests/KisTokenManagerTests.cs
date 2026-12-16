using System.Net;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Stonk.Broker.Kis;
using Stonk.Tests.TestDoubles;

namespace Stonk.Tests;

public sealed class KisTokenManagerTests
{
    private static KisOptions CreateOptions() => new()
    {
        IsPaper = true,
        DryRun = true,
        AppKey = "test-app-key",
        AppSecret = "test-app-secret",
        TokenRefreshBuffer = TimeSpan.FromMinutes(10)
    };

    [Fact]
    public async Task GetAccessTokenAsync_CachesTokenAndRefreshesProactivelyBeforeExpiry()
    {
        var tokenCounter = 0;
        var handler = new StubHttpMessageHandler((_, _) =>
        {
            var seq = Interlocked.Increment(ref tokenCounter);
            var json = $$"""
                {
                  "access_token": "token-{{seq}}",
                  "token_type": "Bearer",
                  "expires_in": 3600
                }
                """;

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            });
        });

        var time = FakeTimeProvider.FromKst(2026, 12, 16, 9, 0);
        using var httpClient = new HttpClient(handler);
        using var manager = new KisTokenManager(
            httpClient,
            Options.Create(CreateOptions()),
            NullLogger<KisTokenManager>.Instance,
            time);

        var ct = TestContext.Current.CancellationToken;

        // First call acquires token-1.
        var first = await manager.GetAccessTokenAsync(ct);
        Assert.Equal("token-1", first);
        Assert.Equal(1, handler.CallCount);
        Assert.Equal("/oauth2/tokenP", handler.Requests[0].RequestUri.AbsolutePath);

        // 49 minutes later (11 minutes left > 10m refresh buffer): still cached.
        time.Advance(TimeSpan.FromMinutes(49));
        var cached = await manager.GetAccessTokenAsync(ct);
        Assert.Equal("token-1", cached);
        Assert.Equal(1, handler.CallCount);

        // 1 minute later (10 minutes left == refresh buffer): proactively refreshes to token-2.
        time.Advance(TimeSpan.FromMinutes(1));
        var refreshed = await manager.GetAccessTokenAsync(ct);
        Assert.Equal("token-2", refreshed);
        Assert.Equal(2, handler.CallCount);
    }

    [Fact]
    public async Task GetAccessTokenAsync_ConcurrentCalls_TriggerSingleHttpRequest()
    {
        var handler = new StubHttpMessageHandler(async (_, ct) =>
        {
            await Task.Delay(30, ct);
            var json = """
                {
                  "access_token": "shared-token",
                  "token_type": "Bearer",
                  "expires_in": 3600
                }
                """;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
        });

        var time = FakeTimeProvider.FromKst(2026, 12, 16, 9, 0);
        using var httpClient = new HttpClient(handler);
        using var manager = new KisTokenManager(
            httpClient,
            Options.Create(CreateOptions()),
            NullLogger<KisTokenManager>.Instance,
            time);

        var ct = TestContext.Current.CancellationToken;
        var tasks = Enumerable.Range(0, 8)
            .Select(_ => manager.GetAccessTokenAsync(ct))
            .ToArray();

        var tokens = await Task.WhenAll(tasks);

        Assert.All(tokens, t => Assert.Equal("shared-token", t));
        Assert.Equal(1, handler.CallCount);
    }

    [Fact]
    public async Task InvalidateToken_ForcesNewAcquisition()
    {
        var seq = 0;
        var handler = new StubHttpMessageHandler((_, _) =>
        {
            var current = Interlocked.Increment(ref seq);
            var json = $$"""{"access_token":"tok-{{current}}","token_type":"Bearer","expires_in":3600}""";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            });
        });

        var time = FakeTimeProvider.FromKst(2026, 12, 16, 9, 0);
        using var httpClient = new HttpClient(handler);
        using var manager = new KisTokenManager(
            httpClient,
            Options.Create(CreateOptions()),
            NullLogger<KisTokenManager>.Instance,
            time);

        var ct = TestContext.Current.CancellationToken;
        Assert.Equal("tok-1", await manager.GetAccessTokenAsync(ct));
        manager.InvalidateToken();
        Assert.Equal("tok-2", await manager.GetAccessTokenAsync(ct));
        Assert.Equal(2, handler.CallCount);
    }
}
