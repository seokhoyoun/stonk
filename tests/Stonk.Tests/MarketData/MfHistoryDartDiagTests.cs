using System.Net;
using System.Net.Sockets;
using System.Text;
using Stonk.Backtest.Cli;
using Stonk.Backtest.Cli.MfHistory;
using Stonk.Tests.TestDoubles;

namespace Stonk.Tests.MarketData;

/// <summary>
/// <c>stonk-research mf-history diag dart</c> (issue #56) against a fake OpenDART inside the process: one line per way
/// of calling, the calls taken from today's share, the key never shown, and the setting to write when only another
/// way gets through. The key is made up; nothing here touches a network.
/// </summary>
public sealed class MfHistoryDartDiagTests : IDisposable
{
    // Made up, shaped like a DART key (40 characters). Not anyone's key.
    private const string FakeDartKey = "fakedartkey0000000000000000000000diag056";

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"stonk-mf-dartdiag-{Guid.NewGuid():N}");
    private readonly FakeTimeProvider _time = FakeTimeProvider.FromKst(2026, 12, 19, 16, 30);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public MfHistoryDartDiagTests()
    {
        Directory.CreateDirectory(KeyDirectory);
        var path = Path.Combine(KeyDirectory, ApiKeys.DartFileName);
        File.WriteAllText(path, FakeDartKey);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        File.WriteAllText(
            Path.Combine(KeyDirectory, "config.json"),
            $$"""{"mfHistory": {{System.Text.Json.JsonSerializer.Serialize(Folder)}}}""");
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string KeyDirectory => Path.Combine(_root, "config");

    private string Folder => Path.Combine(_root, "mf-history");

    private async Task<(int ExitCode, string Output, string Error)> Diag(StubHttpMessageHandler handler, params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var environment = new ResearchEnvironment
        {
            DefaultConfigPath = Path.Combine(KeyDirectory, "config.json"),
            Time = _time,
            CurrentVersion = "1.0.0",
            UpdateCheckDisabledByEnvironment = true,
            GetEnvironmentVariable = _ => null,
            MfHistoryHttpHandler = handler
        };
        var code = await ResearchCommandLine.RunAsync(["mf-history", "diag", .. args], output, error, environment, Ct);
        return (code, output.ToString(), error.ToString());
    }

    private static HttpResponseMessage Refused() => new(HttpStatusCode.OK)
    {
        Content = new StringContent("""{"status":"010","message":"등록되지 않은 인증키입니다."}""", Encoding.UTF8, "application/json")
    };

    private static int ExpectedCalls => DartDiagnosis.CallsFor(DartDiagnosis.Ways(DartConnection.Default, proxyInUse: false));

    [Fact]
    public async Task EveryWayGetsOneLine_TheCallsComeFromTodaysShare_AndTheKeyIsHidden()
    {
        using var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(Refused()));

        var (code, output, error) = await Diag(handler, "dart");

        Assert.True(code == 0, output + error);
        Assert.Equal(ExpectedCalls, handler.CallCount);
        Assert.Contains("[1] 지금 설정 그대로: HTTP 200, status=010 등록되지 않은 인증키입니다.", output, StringComparison.Ordinal);
        Assert.Contains("[4] 연결 재사용 끔 (Connection: close): HTTP 200", output, StringComparison.Ordinal);
        Assert.Contains("같은 연결로 두 번 (2번째): HTTP 200", output, StringComparison.Ordinal);
        Assert.Contains("결과: 지금 설정으로 DART에 닿습니다", output, StringComparison.Ordinal);
        Assert.DoesNotContain(FakeDartKey, output + error, StringComparison.Ordinal);
        Assert.All(handler.Requests, r =>
        {
            Assert.Equal("/api/company.json", r.RequestUri.AbsolutePath);
            Assert.Contains("corp_code=" + DartDiagnosis.ProbeCorpCode, r.RequestUri.Query, StringComparison.Ordinal);
        });
        Assert.Equal("Close", handler.Requests[3].Headers.GetValueOrDefault("Connection"), StringComparer.OrdinalIgnoreCase);

        var budget = DailyBudget.Load(new MfHistoryStore(Folder, new SecretRedactor([FakeDartKey])), _time, 18_000, 8_000);
        Assert.Equal(ExpectedCalls, budget.Used(MfApi.Dart));
    }

    [Fact]
    public async Task WhenOnlyAnotherWayGetsThrough_ItSaysWhichSettingToWrite()
    {
        // Resets every call with this tool's User-Agent, as if something between refused it.
        using var handler = new StubHttpMessageHandler((request, _) =>
            request.Headers.UserAgent.ToString() == DartClient.UserAgent
                ? throw new HttpRequestException(HttpRequestError.ResponseEnded,
                    "The response ended prematurely. " + request.RequestUri,
                    new IOException("Unable to read data from the transport connection: Connection reset by peer.",
                        new SocketException((int)SocketError.ConnectionReset)))
                : Task.FromResult(Refused()));

        var (code, output, error) = await Diag(handler, "dart");

        Assert.Equal(1, code);
        Assert.Contains("[1] 지금 설정 그대로: HttpRequestException(ResponseEnded) ← SocketException(ConnectionReset): The response ended prematurely.", output, StringComparison.Ordinal);
        Assert.Contains("User-Agent curl 꼴: HTTP 200, status=010", output, StringComparison.Ordinal);
        Assert.Contains("\"mfHistoryDartConnection\": {\"userAgent\": \"curl/8.5.0\"}", output, StringComparison.Ordinal);
        Assert.DoesNotContain(FakeDartKey, output + error, StringComparison.Ordinal);
        Assert.Contains("crtfc_key=" + SecretRedactor.Mask, output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StopsWhenTodaysShareIsUsedUp()
    {
        File.WriteAllText(
            Path.Combine(KeyDirectory, "config.json"),
            $$"""{"mfHistory": {{System.Text.Json.JsonSerializer.Serialize(Folder)}}, "mfHistoryDartDailyCalls": 2}""");
        using var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(Refused()));

        var (code, output, _) = await Diag(handler, "dart");

        Assert.Equal(0, code);
        Assert.Equal(2, handler.CallCount);
        Assert.Contains("[3] HTTP/2 시도: 오늘 몫이 남지 않아 부르지 않았습니다.", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WantsDartAfterDiag()
    {
        using var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(Refused()));

        var (code, _, error) = await Diag(handler);

        Assert.Equal(BacktestCommandLine.ExitUsage, code);
        Assert.Contains("mf-history diag dart", error, StringComparison.Ordinal);
        Assert.Equal(0, handler.CallCount);
    }
}
