using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Stonk.Broker.Toss;

namespace Stonk.Tests.Toss;

/// <summary>
/// The access token: issued with the client credentials, kept in one file that
/// every process on the server shares, renewed before it expires, and never
/// fought over. The API allows one valid token per client; a new one revokes
/// the one before.
/// </summary>
public sealed class TossTokenTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task TheFirstCall_IssuesATokenWithTheClientCredentials_FormEncoded()
    {
        using var h = new TossHarness();

        var token = await h.Tokens.GetAccessTokenAsync(Ct);

        Assert.Equal("test-access-token-1", token);
        var request = Assert.Single(h.Server.Requests);
        Assert.Equal(("POST", "/oauth2/token"), (request.Method, request.Path));
        Assert.Null(request.Bearer);
        var captured = Assert.Single(h.Server.Handler.Requests);
        Assert.Equal(new Uri("https://openapi.tossinvest.com/oauth2/token"), captured.RequestUri);
        Assert.Equal(
            new Dictionary<string, string>
            {
                ["grant_type"] = "client_credentials",
                ["client_id"] = FakeTossServer.ClientId,
                ["client_secret"] = FakeTossServer.ClientSecret
            },
            FakeTossServer.ParseForm(request.Body));

        var info = h.Tokens.Describe();
        Assert.Equal("issued by this process", info.Origin);
        Assert.True(info.IsShared);
        Assert.Equal(h.Time.GetUtcNow().AddSeconds(86_400), info.ExpiresAt);
    }

    [Fact]
    public async Task TheToken_IsReused_UntilItIsCloseToExpiring()
    {
        using var h = new TossHarness();

        for (var i = 0; i < 50; i++)
        {
            Assert.Equal("test-access-token-1", await h.Tokens.GetAccessTokenAsync(Ct));
        }

        // 24 hours minus the 10-minute buffer, minus a second: still the same token.
        h.Time.Advance(TimeSpan.FromSeconds(86_400 - 600 - 1));
        Assert.Equal("test-access-token-1", await h.Tokens.GetAccessTokenAsync(Ct));
        Assert.Equal(1, h.Server.TokensIssued);

        h.Time.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal("test-access-token-2", await h.Tokens.GetAccessTokenAsync(Ct));
        Assert.Equal(2, h.Server.TokensIssued);
    }

    [Fact]
    public async Task TheSharedFile_HoldsTheToken_ButNeitherTheClientIdNorTheSecret()
    {
        using var h = new TossHarness();

        await h.Tokens.GetAccessTokenAsync(Ct);

        var text = await File.ReadAllTextAsync(h.Options.TokenFilePath, Ct);
        var stored = JsonSerializer.Deserialize<TossStoredToken>(text)!;
        Assert.Equal("test-access-token-1", stored.AccessToken);
        Assert.Equal(TossTokenStore.Fingerprint(FakeTossServer.ClientId), stored.ClientFingerprint);
        Assert.DoesNotContain(FakeTossServer.ClientId, text, StringComparison.Ordinal);
        Assert.DoesNotContain(FakeTossServer.ClientSecret, text, StringComparison.Ordinal);

        // No temporary file is left behind next to it.
        Assert.Equal(
            ["token.json", "token.json.lock"],
            Directory.GetFiles(Path.GetDirectoryName(h.Options.TokenFilePath)!).Select(Path.GetFileName).Order());

        if (!OperatingSystem.IsWindows())
        {
            // Owner only: the file is a secret.
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(h.Options.TokenFilePath));
            Assert.Equal(
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
                File.GetUnixFileMode(Path.GetDirectoryName(h.Options.TokenFilePath)!));
        }
    }

    [Fact]
    public async Task ASecondProcess_UsesTheTokenTheFirstOneIssued_InsteadOfIssuingItsOwn()
    {
        using var h = new TossHarness();
        using var worker = h.NewTokenManager();
        using var manualCommand = h.NewTokenManager();

        var first = await worker.GetAccessTokenAsync(Ct);
        var second = await manualCommand.GetAccessTokenAsync(Ct);

        Assert.Equal(first, second);
        Assert.Equal(1, h.Server.TokensIssued); // the worker's token was not revoked
        Assert.Equal("read from the shared file", manualCommand.Describe().Origin);
        Assert.Equal(0, manualCommand.Describe().IssuedByThisProcess);
    }

    [Fact]
    public async Task ProcessesThatStartTogether_IssueOneTokenBetweenThem()
    {
        using var h = new TossHarness();
        var managers = Enumerable.Range(0, 8).Select(_ => h.NewTokenManager()).ToList();
        try
        {
            var tokens = await Task.WhenAll(managers.Select(m => Task.Run(() => m.GetAccessTokenAsync(Ct), Ct)));

            Assert.All(tokens, t => Assert.Equal("test-access-token-1", t));
            Assert.Equal(1, h.Server.TokensIssued);
        }
        finally
        {
            managers.ForEach(m => m.Dispose());
        }
    }

    [Fact]
    public async Task WhenTheTokenExpires_OneProcessRenewsIt_AndTheOthersPickTheNewOneUp()
    {
        using var h = new TossHarness();
        using var worker = h.NewTokenManager();
        using var other = h.NewTokenManager();
        await worker.GetAccessTokenAsync(Ct);
        await other.GetAccessTokenAsync(Ct);

        h.Time.Advance(TimeSpan.FromHours(24));

        Assert.Equal("test-access-token-2", await worker.GetAccessTokenAsync(Ct));
        Assert.Equal("test-access-token-2", await other.GetAccessTokenAsync(Ct));
        Assert.Equal(2, h.Server.TokensIssued);
    }

    /// <summary>
    /// The worker's token is replaced by another process (it had to renew). The
    /// worker's next call gets 401 token-revoked; it must take the newer token from
    /// the file and go on, not issue a third token and revoke the other process.
    /// </summary>
    [Fact]
    public async Task AfterA401_TheNewerTokenFromTheFileIsUsed_AndNoFurtherTokenIsIssued()
    {
        using var h = new TossHarness();
        h.Server.On("GET", "/api/v1/prices", TossExamples.Prices);
        using var other = h.NewTokenManager();
        await h.Api.GetAsync(TossRateLimitGroup.MarketData, "price query", "/api/v1/prices?symbols=005930", null, Ct); // token 1
        Assert.Equal("test-access-token-1", await other.GetAccessTokenAsync(Ct));

        // Two minutes later the other process finds token 1 refused and renews it: token 2.
        h.Time.Advance(TimeSpan.FromMinutes(2));
        other.ReportRejected("test-access-token-1");
        Assert.Equal("test-access-token-2", await other.GetAccessTokenAsync(Ct));

        // The worker still holds token 1.
        var response = await h.Api.GetAsync(TossRateLimitGroup.MarketData, "price query", "/api/v1/prices?symbols=005930", null, Ct);

        Assert.Equal(1, response.Result.GetArrayLength());
        Assert.Equal(2, h.Server.TokensIssued); // no third token
        Assert.Equal(
            ["test-access-token-1", "test-access-token-1", "test-access-token-2"],
            h.Server.RequestsTo("GET", "/api/v1/prices").Select(r => r.Bearer));
        Assert.Equal("read from the shared file", h.Tokens.Describe().Origin);
    }

    /// <summary>
    /// Two programs that use the same client but cannot share the token file (one
    /// of them is not the installed worker). Each new token revokes the other's.
    /// They must not answer every revocation with a new token: that never ends.
    /// </summary>
    [Fact]
    public async Task TwoProgramsThatCannotShare_DoNotKeepRevokingEachOther()
    {
        using var h = new TossHarness();
        using var x = h.NewTokenManager();
        using var y = h.NewTokenManager(h.OptionsWithTokenFile(Path.Combine(h.StateFolder, "elsewhere", "token.json")));

        var x1 = await x.GetAccessTokenAsync(Ct);       // token 1
        h.Time.Advance(TimeSpan.FromSeconds(1));
        var y1 = await y.GetAccessTokenAsync(Ct);       // token 2 revokes token 1
        Assert.Equal(2, h.Server.TokensIssued);

        // X is told its token is no good, seconds after it got it: it refuses to issue.
        x.ReportRejected(x1);
        var refusal = await Assert.ThrowsAsync<TossApiException>(() => x.GetAccessTokenAsync(Ct));
        Assert.Equal("token-contention", refusal.Code);
        Assert.Equal(HttpStatusCode.Unauthorized, refusal.StatusCode);
        Assert.Contains("another program is issuing tokens for the same client", refusal.Message, StringComparison.Ordinal);
        for (var i = 0; i < 20; i++)
        {
            await Assert.ThrowsAsync<TossApiException>(() => x.GetAccessTokenAsync(Ct));
        }

        Assert.Equal(2, h.Server.TokensIssued); // however often it is asked

        // After a minute it may try once.
        h.Time.Advance(TimeSpan.FromSeconds(61));
        var x2 = await x.GetAccessTokenAsync(Ct);       // token 3 revokes token 2
        Assert.Equal(3, h.Server.TokensIssued);

        // Y's token lived more than a minute: it replaces it once.
        y.ReportRejected(y1);
        await y.GetAccessTokenAsync(Ct);                // token 4 revokes token 3
        Assert.Equal(4, h.Server.TokensIssued);

        // X is revoked again. This time it waits two minutes, not one.
        x.ReportRejected(x2);
        await Assert.ThrowsAsync<TossApiException>(() => x.GetAccessTokenAsync(Ct));
        h.Time.Advance(TimeSpan.FromSeconds(61));
        await Assert.ThrowsAsync<TossApiException>(() => x.GetAccessTokenAsync(Ct));
        Assert.Equal(4, h.Server.TokensIssued);

        h.Time.Advance(TimeSpan.FromSeconds(60));
        await x.GetAccessTokenAsync(Ct);
        Assert.Equal(5, h.Server.TokensIssued);
    }

    [Fact]
    public async Task WithoutAStateFolder_TheTokenStaysInMemory_NothingIsCreated_AndItSaysSoOnce()
    {
        // A machine that is not an installed server: /var/lib/stonk-worker does not exist.
        using var h = new TossHarness(createStateFolder: false);

        Assert.Equal("test-access-token-1", await h.Tokens.GetAccessTokenAsync(Ct));
        Assert.Equal("test-access-token-1", await h.Tokens.GetAccessTokenAsync(Ct));

        Assert.False(Directory.Exists(h.Root)); // nothing was created anywhere
        var info = h.Tokens.Describe();
        Assert.False(info.IsShared);
        Assert.Equal("the parent of the token folder does not exist.", info.SharingProblem);
        var warning = Assert.Single(h.Logs.Entries, e => e.Level == LogLevel.Warning);
        Assert.Contains("NOT shared with other processes", warning.Message, StringComparison.Ordinal);
        Assert.Contains("StateDirectory=stonk-worker", warning.Message, StringComparison.Ordinal);

        // It still renews its own token when the time comes, and warns no second time.
        h.Time.Advance(TimeSpan.FromHours(24));
        Assert.Equal("test-access-token-2", await h.Tokens.GetAccessTokenAsync(Ct));
        Assert.Single(h.Logs.Entries, e => e.Level == LogLevel.Warning);
    }

    [Fact]
    public async Task ATokenOfAnotherKey_OrAnUnreadableFile_IsNotUsed()
    {
        using var h = new TossHarness();
        var store = new TossTokenStore(h.Options.TokenFilePath);
        Assert.Null(store.TryPrepare());

        // A token left by a key that has since been replaced.
        store.Write(new TossStoredToken("test-token-of-the-old-key", h.Time.GetUtcNow(), h.Time.GetUtcNow().AddDays(1), TossTokenStore.Fingerprint("another-client")));
        using (var manager = h.NewTokenManager())
        {
            Assert.Equal("test-access-token-1", await manager.GetAccessTokenAsync(Ct));
        }

        await File.WriteAllTextAsync(h.Options.TokenFilePath, "{ not json", Ct);
        using (var manager = h.NewTokenManager())
        {
            Assert.Equal("test-access-token-2", await manager.GetAccessTokenAsync(Ct));
        }

        Assert.Equal("test-access-token-2", store.Read()!.AccessToken);
    }

    [Fact]
    public async Task WithoutCredentials_NoRequestIsMade()
    {
        using var h = new TossHarness();
        h.Options.ClientId = string.Empty;
        h.Options.ClientSecret = string.Empty;

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => h.Tokens.GetAccessTokenAsync(Ct));

        Assert.Contains("TOSS_CLIENT_ID", error.Message, StringComparison.Ordinal);
        Assert.Empty(h.Server.Requests);
    }

    [Theory]
    // The token endpoint's own answers, from the official document.
    [InlineData(401, """{"error":"invalid_client","error_description":"Client authentication failed."}""", "invalid_client", "Client authentication failed.")]
    [InlineData(403, """{"error":"access_denied","error_description":"IP address not allowed"}""", "access_denied", "IP address not allowed")]
    [InlineData(400, """{"error":"invalid_request","error_description":"OAuth 2.0 Parameter: client_secret"}""", "invalid_request", "OAuth 2.0 Parameter: client_secret")]
    [InlineData(429, """{"error":{"requestId":"01HXYZABCDEFG123456789","code":"rate-limit-exceeded","message":"요청 한도를 초과했습니다. 잠시 후 다시 시도해 주세요."}}""", "rate-limit-exceeded", "요청 한도를 초과했습니다. 잠시 후 다시 시도해 주세요.")]
    [InlineData(502, "<html>bad gateway</html>", "unknown", null)]
    public async Task ATokenError_IsReportedWithItsCode_AndIsNotRetried(int status, string body, string expectedCode, string? expectedMessage)
    {
        using var h = new TossHarness();
        h.Server.TokenAnswer = () => FakeTossServer.Json((HttpStatusCode)status, body);

        var error = await Assert.ThrowsAsync<TossApiException>(() => h.Tokens.GetAccessTokenAsync(Ct));

        Assert.Equal((HttpStatusCode)status, error.StatusCode);
        Assert.Equal(expectedCode, error.Code);
        Assert.Equal(expectedMessage, error.ApiMessage);
        Assert.Equal("token issue", error.Operation);
        Assert.DoesNotContain(FakeTossServer.ClientSecret, error.ToString(), StringComparison.Ordinal);
        Assert.Single(h.Server.Requests);
        Assert.False(File.Exists(h.Options.TokenFilePath));
    }

    [Theory]
    [InlineData("""{"token_type":"Bearer","expires_in":86400}""")]
    [InlineData("""{"access_token":"test-access-token-x","token_type":"Bearer"}""")]
    [InlineData("""{"access_token":"","expires_in":86400}""")]
    [InlineData("not json")]
    public async Task AnAnswerWithoutATokenOrALifetime_IsAnError_NotAToken(string body)
    {
        using var h = new TossHarness();
        h.Server.TokenAnswer = () => FakeTossServer.Json(HttpStatusCode.OK, body);

        var error = await Assert.ThrowsAsync<TossApiException>(() => h.Tokens.GetAccessTokenAsync(Ct));

        Assert.Equal("invalid-token-response", error.Code);
        Assert.False(File.Exists(h.Options.TokenFilePath));
    }

    /// <summary>Everything the token code can log, in one run: no token, no key, no secret in any line.</summary>
    [Fact]
    public async Task NoTokenAndNoSecret_EverAppearsInALogLineOrAnErrorMessage()
    {
        using var h = new TossHarness();
        h.Server.On("GET", "/api/v1/prices", TossExamples.Prices);
        using var other = h.NewTokenManager();
        using var unshared = h.NewTokenManager(h.OptionsWithTokenFile(Path.Combine(h.Root, "missing", "toss", "token.json")));
        var errors = new List<string>();

        await h.Api.GetAsync(TossRateLimitGroup.MarketData, "price query", "/api/v1/prices?symbols=005930", null, Ct); // issue
        await other.GetAccessTokenAsync(Ct);                                                                            // adopt from the file
        var unsharedToken = await unshared.GetAccessTokenAsync(Ct);                                                     // warn: not shared; revokes the others
        try
        {
            // 401 token-revoked, and the token is seconds old: refused as contention.
            await h.Api.GetAsync(TossRateLimitGroup.MarketData, "price query", "/api/v1/prices?symbols=005930", null, Ct);
        }
        catch (TossApiException ex)
        {
            errors.Add(ex.ToString());
        }

        unshared.ReportRejected(unsharedToken);
        try
        {
            await unshared.GetAccessTokenAsync(Ct);
        }
        catch (TossApiException ex)
        {
            errors.Add(ex.ToString()); // token-contention
        }

        h.Time.Advance(TimeSpan.FromHours(25));
        await other.GetAccessTokenAsync(Ct);                                                                            // renew after expiry
        h.Server.TokenAnswer = () => FakeTossServer.Json(HttpStatusCode.Unauthorized, """{"error":"invalid_client","error_description":"Client authentication failed."}""");
        h.Time.Advance(TimeSpan.FromHours(25));
        try
        {
            await other.GetAccessTokenAsync(Ct);
        }
        catch (TossApiException ex)
        {
            errors.Add(ex.ToString());
        }

        Assert.Equal(3, errors.Count);
        Assert.True(h.Logs.Entries.Count >= 4, "the run should have logged issuing, sharing, the 401 and the warning");
        h.AssertNothingSecretWasLogged();
        Assert.All(errors, e =>
        {
            Assert.DoesNotContain(FakeTossServer.ClientSecret, e, StringComparison.Ordinal);
            Assert.DoesNotContain(FakeTossServer.TokenPrefix, e, StringComparison.Ordinal);
        });
    }
}
