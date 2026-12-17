using System.Net;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Stonk.Broker.Toss;
using Stonk.Core.Interfaces;
using Stonk.Core.MarketData;
using Stonk.Core.Models;
using Stonk.Tests.TestDoubles;
using Stonk.Worker;
using Stonk.Worker.Broker;
using Stonk.Worker.MarketData;

namespace Stonk.Tests.Toss;

/// <summary>
/// <c>Stonk.Worker broker check</c>, the command a person runs on the server the
/// first time: read-only, never an order, and nothing secret on the screen.
/// </summary>
public sealed class BrokerCommandTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"stonk-broker-command-tests-{Guid.NewGuid():N}");
    private readonly FakeTossServer _server = new();
    private readonly AutoAdvanceTimeProvider _time = AutoAdvanceTimeProvider.FromKst(2026, 12, 16, 10, 5, 30);

    public BrokerCommandTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "stonk-worker"));
        _server
            .On("GET", "/api/v1/market-calendar/KR", TossExamples.CalendarAnswer(
                TossExamples.CalendarDay("2026-12-16"), TossExamples.CalendarDay("2026-12-15"), TossExamples.CalendarDay("2026-12-17")))
            .On("GET", "/api/v1/prices", """[{"symbol":"005930","timestamp":"2026-12-16T10:05:29.000+09:00","lastPrice":"72000","currency":"KRW"},{"symbol":"000660","timestamp":"2026-12-16T10:05:28.000+09:00","lastPrice":"150000","currency":"KRW"}]""")
            .On("GET", "/api/v1/candles", "{\"candles\":[" + string.Join(",",
                TossExamples.Candle("2026-12-16T10:06:00+09:00", 72_000m, 72_000m, 72_000m, 72_000m, 10),
                TossExamples.Candle("2026-12-16T10:05:00+09:00", 71_900m, 72_100m, 71_900m, 72_000m, 15_200),
                TossExamples.Candle("2026-12-16T10:04:00+09:00", 71_800m, 71_900m, 71_800m, 71_900m, 9_000)) + "],\"nextBefore\":null}")
            .On("GET", "/api/v1/accounts", TossExamples.OneAccount)
            .On("GET", "/api/v1/holdings", TossExamples.Holdings)
            .On("GET", "/api/v1/buying-power", TossExamples.BuyingPower)
            .On("GET", "/api/v1/commissions", TossExamples.Commissions)
            .On("POST", "/api/v1/orders", TossExamples.OrderCreated); // must never be reached
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private ServiceProvider Services(bool withCredentials = true, bool tokenFolderUsable = true, string? dryRun = null)
    {
        var settings = new Dictionary<string, string?>
        {
            ["MarketData:DataDirectory"] = Path.Combine(_root, "stonk-worker", "market-data"),
            ["Worker:WatchSymbols:0"] = "005930",
            ["Worker:WatchSymbols:1"] = "000660",
            ["MalphiteFeed:Enabled"] = "false",
            ["STONK_DRY_RUN"] = dryRun,
            ["Toss:TokenFilePath"] = tokenFolderUsable
                ? Path.Combine(_root, "stonk-worker", "toss", "token.json")
                : Path.Combine(_root, "not-installed", "toss", "token.json")
        };
        if (withCredentials)
        {
            settings["TOSS_CLIENT_ID"] = FakeTossServer.ClientId;
            settings["TOSS_CLIENT_SECRET"] = FakeTossServer.ClientSecret;
        }

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(_time);
        services.AddStonkWorkerCore(configuration);

        // Every HTTP request of the adapter ends in the fake server inside this process.
        services.AddHttpClient(TossTokenManager.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => _server.Handler);
        return services.BuildServiceProvider();
    }

    private static async Task<(int ExitCode, string Output, string Error)> RunAsync(ServiceProvider services, params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var exitCode = await BrokerCommand.RunAsync(args, output, error, services, TestContext.Current.CancellationToken);
        return (exitCode, output.ToString(), error.ToString());
    }

    private void AssertNothingSecretIn(string text)
    {
        Assert.DoesNotContain(FakeTossServer.ClientSecret, text, StringComparison.Ordinal);
        Assert.DoesNotContain(FakeTossServer.ClientId, text, StringComparison.Ordinal);
        Assert.DoesNotContain(FakeTossServer.TokenPrefix, text, StringComparison.Ordinal);
        Assert.DoesNotContain(TossExamples.ExampleAccountNo, text, StringComparison.Ordinal);
        Assert.DoesNotContain("5000000", text, StringComparison.Ordinal);  // cash
        Assert.DoesNotContain("7200000", text, StringComparison.Ordinal);  // holdings
        Assert.DoesNotContain("5,000,000", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Check_AsksOnlyReadOnlyQuestions_SaysWhatWorks_AndShowsNothingSecret()
    {
        await using var services = Services();

        var (exitCode, output, error) = await RunAsync(services, "check");

        Assert.Equal(string.Empty, error);
        Assert.Equal(BrokerCommand.ExitOk, exitCode);
        Assert.Contains("브로커: Toss (모드 LIVE", output, StringComparison.Ordinal);
        Assert.Contains("주문 미전송(DryRun): 켜짐 (default (no value set)). 주문을 보내지 않습니다.", output, StringComparison.Ordinal);
        Assert.Contains("[ 확인 ] 키: 설정되어 있음", output, StringComparison.Ordinal);
        Assert.Contains("[ 확인 ] 토큰: 이 명령이 새로 받음, 만료까지 1440분, 공유 됨", output, StringComparison.Ordinal);
        Assert.Contains("[ 확인 ] 장 운영 정보: 오늘(2026-12-16)은 거래일, 정규장 09:00~15:30", output, StringComparison.Ordinal);
        Assert.Contains("[ 확인 ] 현재가 조회: 2종목을 물어 2종목의 가격을 받음 (005930, 000660)", output, StringComparison.Ordinal);
        Assert.Contains("[ 확인 ] 1분봉 조회: 005930: 가장 최근에 끝난 정규장 봉 2개, 마지막 봉은 2026-12-16 10:04 시작 (토스증권이 10:05로 찍은 봉), 거래량 15200", output, StringComparison.Ordinal);
        Assert.Contains("[ 확인 ] 계좌와 잔고 조회: 응답 받음, 국내 보유 종목 1개", output, StringComparison.Ordinal);
        Assert.Contains("[ 확인 ] 매매 수수료율 조회: 국내 주식 수수료율 0.00015 (= 0.015%)", output, StringComparison.Ordinal);
        Assert.Contains("확인하지 않은 것: 주문.", output, StringComparison.Ordinal);
        Assert.Contains("결과: 조회는 모두 됩니다.", output, StringComparison.Ordinal);
        AssertNothingSecretIn(output);

        // One token request, then GETs only. No order, no cancel, nothing that changes anything.
        Assert.Equal(("POST", "/oauth2/token"), (_server.Requests[0].Method, _server.Requests[0].Path));
        Assert.All(_server.ApiRequests, r => Assert.Equal("GET", r.Method));
        Assert.DoesNotContain(_server.Requests, r => r.Path.StartsWith("/api/v1/orders", StringComparison.Ordinal));
        Assert.Equal(1, _server.TokensIssued);
    }

    [Fact]
    public async Task Check_UsesTheWorkersToken_WhenThereIsOne()
    {
        await using var worker = Services();
        await worker.GetRequiredService<ITossTokenManager>().GetAccessTokenAsync(TestContext.Current.CancellationToken);
        await using var command = Services();

        var (exitCode, output, _) = await RunAsync(command, "check");

        Assert.Equal(BrokerCommand.ExitOk, exitCode);
        Assert.Contains("[ 확인 ] 토큰: 워커가 받아 둔 것을 함께 씀", output, StringComparison.Ordinal);
        Assert.Equal(1, _server.TokensIssued); // the worker's token was not revoked
    }

    [Fact]
    public async Task Check_WithOrdersTurnedOn_SaysSoLoudly_AndStillSendsNoOrder()
    {
        await using var services = Services(dryRun: "false");

        var (_, output, _) = await RunAsync(services, "check");

        Assert.Contains("주문 미전송(DryRun): 꺼짐 (STONK_DRY_RUN=false). 주의: 워커가 실제 주문을 보내도록 설정되어 있습니다.", output, StringComparison.Ordinal);
        Assert.DoesNotContain(_server.Requests, r => r.Path.StartsWith("/api/v1/orders", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(401, """{"error":"invalid_client","error_description":"Client authentication failed."}""", "HTTP 401 invalid_client", "키가 틀렸습니다")]
    [InlineData(403, """{"error":"access_denied","error_description":"IP address not allowed"}""", "HTTP 403 access_denied", "허용 IP 목록에 없습니다")]
    [InlineData(400, """{"error":"invalid_request","error_description":"OAuth 2.0 Parameter: client_secret"}""", "HTTP 400 invalid_request", "토큰 요청의 형식이 틀렸습니다")]
    public async Task Check_WhenNoTokenCanBeHad_SaysWhyAndWhatToDo_AndStops(int status, string body, string expected, string hint)
    {
        _server.TokenAnswer = () => FakeTossServer.Json((HttpStatusCode)status, body);
        await using var services = Services();

        var (exitCode, output, _) = await RunAsync(services, "check");

        Assert.Equal(BrokerCommand.ExitFailed, exitCode);
        Assert.Contains("[실패] 토큰: " + expected, output, StringComparison.Ordinal);
        Assert.Contains(hint, output, StringComparison.Ordinal);
        Assert.Single(_server.Requests); // one token request, not repeated, and nothing after it
        AssertNothingSecretIn(output);
    }

    [Fact]
    public async Task Check_WhenTheIpIsNotAllowed_NamesTheCodeAndTheFix_ForEveryStep()
    {
        foreach (var path in new[] { "/api/v1/market-calendar/KR", "/api/v1/prices", "/api/v1/candles", "/api/v1/accounts", "/api/v1/holdings", "/api/v1/commissions" })
        {
            _server.On("GET", path, _ => FakeTossServer.Error(HttpStatusCode.Forbidden, "ip-not-allowed", "허용되지 않은 IP 입니다."));
        }

        await using var services = Services();

        var (exitCode, output, _) = await RunAsync(services, "check");

        Assert.Equal(BrokerCommand.ExitFailed, exitCode);
        Assert.Contains("[실패] 현재가 조회: HTTP 403 ip-not-allowed (requestId 01HXYZABCDEFG123456789)", output, StringComparison.Ordinal);
        Assert.Contains("허용 IP 관리에서 이 서버의 고정 공인 IP를 등록하십시오", output, StringComparison.Ordinal);
        Assert.Contains("결과: 5개가 되지 않았습니다.", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Check_WithSeveralAccountsAndNoneChosen_SaysSo_WithoutNamingAnAccount()
    {
        _server.On("GET", "/api/v1/accounts", """[{"accountNo":"12345678901","accountSeq":1,"accountType":"BROKERAGE"},{"accountNo":"12345678902","accountSeq":2,"accountType":"BROKERAGE"}]""");
        await using var services = Services();

        var (exitCode, output, _) = await RunAsync(services, "check");

        Assert.Equal(BrokerCommand.ExitFailed, exitCode);
        Assert.Contains("[실패] 계좌와 잔고 조회: The Toss client has 2 accounts and none is chosen. Set TOSS_ACCOUNT_SEQ", output, StringComparison.Ordinal);
        Assert.DoesNotContain("1234567890", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Check_WithoutCredentials_Fails_WithoutAnyRequest()
    {
        await using var services = Services(withCredentials: false);

        var (exitCode, output, _) = await RunAsync(services, "check");

        Assert.Equal(BrokerCommand.ExitFailed, exitCode);
        Assert.Contains("[실패] 키: TOSS_CLIENT_ID, TOSS_CLIENT_SECRET 가 설정되어 있지 않습니다", output, StringComparison.Ordinal);
        Assert.Empty(_server.Requests);
    }

    [Fact]
    public async Task Check_RefusesWhenItCannotShareTheWorkersToken_UnlessToldOtherwise()
    {
        await using var services = Services(tokenFolderUsable: false);

        var refused = await RunAsync(services, "check");
        Assert.Equal(BrokerCommand.ExitFailed, refused.ExitCode);
        Assert.Contains("[실패] 토큰 공유: 접근 토큰을 워커와 나눠 쓸 수 없습니다", refused.Output, StringComparison.Ordinal);
        Assert.Empty(_server.Requests);
        Assert.False(Directory.Exists(Path.Combine(_root, "not-installed")));

        var allowed = await RunAsync(services, "check", "--allow-separate-token");
        Assert.Equal(BrokerCommand.ExitOk, allowed.ExitCode);
        Assert.Contains("공유 안 됨", allowed.Output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData]
    [InlineData("order")]
    [InlineData("check", "--force")]
    [InlineData("check", "extra")]
    public async Task BadUsage_ExitsWithCodeTwo_WithoutAnyRequest(params string[] args)
    {
        await using var services = Services();

        var (exitCode, _, _) = await RunAsync(services, args);

        Assert.Equal(BrokerCommand.ExitUsage, exitCode);
        Assert.Empty(_server.Requests);
    }

    [Fact]
    public async Task Help_SaysTheCommandNeverTrades()
    {
        await using var services = Services();

        var (exitCode, output, _) = await RunAsync(services, "--help");

        Assert.Equal(BrokerCommand.ExitOk, exitCode);
        Assert.Contains("매매 루프를 시작하지 않으며 주문을 내지 않습니다", output, StringComparison.Ordinal);
    }

    // ---- the previous close the live rule gets

    [Fact]
    public void ThePreviousClose_ComesFromTheLastRecordedDayBeforeToday_AsInTheBacktest()
    {
        var options = Microsoft.Extensions.Options.Options.Create(new MarketDataOptions { DataDirectory = Path.Combine(_root, "stonk-worker", "market-data") });
        var storage = new MarketDataStorage(options);
        Assert.Null(storage.TryPrepare());
        var provider = new RecordedPreviousCloseProvider(storage);
        var today = new DateOnly(2026, 12, 16);
        Assert.Null(new RecordedPreviousCloseProvider(storage).GetPreviousClose("005930", today)); // nothing recorded yet

        MinuteBar Bar(DateOnly date, int hour, int minute, decimal close) => new("005930", date, new TimeOnly(hour, minute), close, close, close, close, 1);
        storage.Store.Write(new DateOnly(2026, 12, 11), "005930", MinuteBarFile.SourceTossCandles, [Bar(new DateOnly(2026, 12, 11), 15, 30, 68_000m)]);
        storage.Store.Write(new DateOnly(2026, 12, 15), "005930", MinuteBarFile.SourceTossCandles,
            [Bar(new DateOnly(2026, 12, 15), 15, 29, 69_400m), Bar(new DateOnly(2026, 12, 15), 15, 30, 69_500m)]);
        storage.Store.Write(today, "005930", MinuteBarFile.SourceTossCandlesLive, [Bar(today, 9, 0, 70_000m)]);

        storage.Store.Write(new DateOnly(2026, 12, 11), "035420", MinuteBarFile.SourceTossCandles,
            [new MinuteBar("035420", new DateOnly(2026, 12, 11), new TimeOnly(15, 30), 200_000m, 200_000m, 200_000m, 200_000m, 1)]);

        Assert.Equal(69_500m, provider.GetPreviousClose("005930", today));
        Assert.Null(provider.GetPreviousClose("000660", today));       // no file for that symbol
        Assert.Null(provider.GetPreviousClose("035420", today));       // not on the day before: the backtest would not know it either
        Assert.Null(provider.GetPreviousClose("../etc/passwd", today)); // not a symbol: nothing is opened
        Assert.IsAssignableFrom<IPreviousCloseProvider>(provider);
    }
}
