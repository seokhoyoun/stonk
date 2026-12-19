using System.Net;
using System.Net.Sockets;
using System.Text;
using Stonk.Backtest.Cli;
using Stonk.Backtest.Cli.MfHistory;
using Stonk.Tests.TestDoubles;

namespace Stonk.Tests.MarketData;

/// <summary>
/// DART through curl (issue #56): <see cref="CurlHandler"/> against a stand-in curl (a shell script that records its
/// arguments and the config it reads on stdin, writes the header file it is told to and prints a body), the switch
/// from .NET to curl after connection errors in a row, the curl line of <c>diag dart</c> and its CONNECT line
/// against a fake proxy on the loopback. The key is made up; nothing here touches a network.
/// </summary>
public sealed class MfHistoryDartCurlTests : IDisposable
{
    // Made up, shaped like a DART key (40 characters). Not anyone's key.
    private const string FakeDartKey = "fakedartkey0000000000000000000000curl056";

    private const string GitBash = @"C:\Program Files\Git\bin\bash.exe";

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"stonk-mf-dartcurl-{Guid.NewGuid():N}");
    private readonly FakeTimeProvider _time = FakeTimeProvider.FromKst(2026, 12, 19, 18, 0);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public MfHistoryDartCurlTests()
    {
        Directory.CreateDirectory(_root);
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

    private string Fake => Path.Combine(_root, "fake");

    private string ArgsLog => Path.Combine(Fake, "args.log");

    private string ConfigLog => Path.Combine(Fake, "config.log");

    // ---- CurlHandler through DartClient ----

    [Fact]
    public async Task CurlGetsTheKeyOnStdinOnly_TakesTheProxyTheToolChose_AndTheAnswerIsReadAsOnDotNet()
    {
        var curl = FakeCurl();
        Answer("HTTP/1.1 200 Connection established\r\n\r\nHTTP/1.1 200 OK\r\nContent-Type: application/json;charset=UTF-8\r\nContent-Length: 999\r\n\r\n",
            """{"status":"000","message":"정상","corp_code":"00126380"}""");
        var proxy = OutboundProxy.FromEnvironment(n => n == OutboundProxy.Https ? "socks5://proxyuser:proxypass@127.0.0.1:1080" : null);
        var (client, budget) = Client(new CurlHandler(DartConnection.Default with { Client = DartConnection.Curl }, proxy, curl.Program, curl.Leading),
            DartConnection.Default with { Client = DartConnection.Curl });
        using (client)
        {
            var answer = await client.GetAsync("company.json", [new("corp_code", "00126380")], Ct);

            Assert.Equal(DartOutcome.Ok, answer.Outcome);
            Assert.True(client.UsesCurl);
            Assert.Equal(1, budget.Used(MfApi.Dart));
        }

        var args = File.ReadAllText(ArgsLog);
        Assert.DoesNotContain(FakeDartKey, args, StringComparison.Ordinal);
        Assert.Contains("-K\n-\n", args, StringComparison.Ordinal);
        var config = File.ReadAllText(ConfigLog);
        Assert.Contains($"url = \"https://opendart.fss.or.kr/api/company.json?crtfc_key={FakeDartKey}&corp_code=00126380\"", config, StringComparison.Ordinal);
        Assert.Contains("proxy = \"socks5h://127.0.0.1:1080\"", config, StringComparison.Ordinal);
        Assert.Contains("proxy-user = \"proxyuser:proxypass\"", config, StringComparison.Ordinal);
        Assert.Contains("header = \"User-Agent: stonk-research/1\"", config, StringComparison.Ordinal);
        Assert.Contains("http1.1", config, StringComparison.Ordinal);
        Assert.DoesNotContain("location", config, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WithNoProxyForTheHostCurlIsToldToGoDirect()
    {
        var curl = FakeCurl();
        Answer("HTTP/1.1 200 OK\r\nContent-Type: application/json\r\n\r\n", """{"status":"013","message":"조회된 데이타가 없습니다."}""");
        var proxy = OutboundProxy.FromEnvironment(n => n switch
        {
            OutboundProxy.Https => "http://127.0.0.1:3128",
            OutboundProxy.No => "opendart.fss.or.kr",
            _ => null
        });
        var (client, _) = Client(new CurlHandler(DartConnection.Default, proxy, curl.Program, curl.Leading), DartConnection.Default with { Client = DartConnection.Curl });
        using (client)
        {
            Assert.Equal(DartOutcome.NoData, (await client.GetAsync("company.json", [], Ct)).Outcome);
        }

        var config = File.ReadAllText(ConfigLog);
        Assert.Contains("noproxy = \"*\"", config, StringComparison.Ordinal);
        Assert.DoesNotContain("proxy = \"http", config, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ARedirectIsReadFromTheLastHeaderBlockAndNotAskedAgain()
    {
        var curl = FakeCurl();
        Answer("HTTP/1.1 200 Connection established\r\n\r\nHTTP/1.1 302 Found\r\nLocation: https://opendart.fss.or.kr/error1.html\r\nContent-Length: 0\r\n\r\n", string.Empty);
        var (client, _) = Client(new CurlHandler(DartConnection.Default, null, curl.Program, curl.Leading), DartConnection.Default with { Client = DartConnection.Curl });
        using (client)
        {
            var answer = await client.GetAsync("company.json", [], Ct);

            Assert.Equal(DartOutcome.Unexpected, answer.Outcome);
            Assert.Contains("HTTP 302, /error1.html", answer.Message, StringComparison.Ordinal);
            Assert.Equal(1, client.Calls);
        }
    }

    [Fact]
    public async Task AnEmptyReplyIsAConnectionErrorTriedAgainAndEachTryTakesFromTodaysShare()
    {
        var curl = FakeCurl();
        Fail(52, "curl: (52) Empty reply from server");
        var (client, budget) = Client(new CurlHandler(DartConnection.Default, null, curl.Program, curl.Leading), DartConnection.Default with { Client = DartConnection.Curl });
        using (client)
        {
            var answer = await client.GetAsync("company.json", [], Ct);

            Assert.Equal(DartOutcome.Failed, answer.Outcome);
            Assert.Contains("연결 오류 (ResponseEnded): curl 끝 코드 52: curl: (52) Empty reply from server", answer.Message, StringComparison.Ordinal);
            Assert.Equal(DartClient.RetryDelays.Length + 1, client.Calls);
            Assert.Equal(DartClient.RetryDelays.Length + 1, budget.Used(MfApi.Dart));
        }
    }

    [Fact]
    public async Task CurlsTimeoutIsATimeout()
    {
        var curl = FakeCurl();
        Fail(28, "curl: (28) Operation timed out");
        var (client, _) = Client(new CurlHandler(DartConnection.Default, null, curl.Program, curl.Leading), DartConnection.Default with { Client = DartConnection.Curl });
        using (client)
        {
            var answer = await client.GetAsync("company.json", [], Ct);

            Assert.Equal(DartOutcome.Failed, answer.Outcome);
            Assert.Equal("시간 초과", answer.Message);
        }
    }

    [Fact]
    public async Task NoCurlSaysSo()
    {
        var missing = Path.Combine(_root, "no-such-curl");
        var (client, _) = Client(new CurlHandler(DartConnection.Default, null, missing), DartConnection.Default with { Client = DartConnection.Curl });
        using (client)
        {
            var ex = await Assert.ThrowsAsync<CurlNotFoundException>(() => client.GetAsync("company.json", [], Ct));
            Assert.Contains("curl 을 실행하지 못했습니다", ex.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void ConnectionSettingsTakeCurlAndDotnetOnly()
    {
        Assert.True(DartConnection.From(new DartConnectionSettings { Client = "curl" }).UsesCurl);
        Assert.Equal("dotnet", DartConnection.From(new DartConnectionSettings { Client = "dotnet" }).Client);
        Assert.Throws<InvalidOperationException>(() => DartConnection.From(new DartConnectionSettings { Client = "wget" }));
    }

    // ---- the switch from .NET to curl ----

    [Fact]
    public async Task AfterConnectionErrorsInARowTheClientMovesToCurlSaysSoOnceAndStays()
    {
        using var dotnet = new StubHttpMessageHandler((request, _) =>
            throw new HttpRequestException(HttpRequestError.ResponseEnded, "The response ended prematurely."));
        var curlCalls = 0;
        var made = 0;
        var log = new List<string>();
        var store = new MfHistoryStore(Folder, new SecretRedactor([FakeDartKey]));
        var budget = DailyBudget.Load(store, _time, 100, 0);
        using var client = new DartClient(new Uri(DartClient.DefaultBaseUrl), FakeDartKey, budget, _time, Advance, dotnet, DartConnection.Default,
            () =>
            {
                made++;
                return new StubHttpMessageHandler((_, _) =>
                {
                    curlCalls++;
                    return Task.FromResult(Json("""{"status":"000","message":"정상"}"""));
                });
            },
            log.Add);

        var first = await client.GetAsync("company.json", [], Ct);
        var second = await client.GetAsync("company.json", [], Ct);

        Assert.Equal(DartOutcome.Ok, first.Outcome);
        Assert.Equal(DartOutcome.Ok, second.Outcome);
        Assert.Equal(DartClient.SwitchToCurlAfter, dotnet.CallCount);
        Assert.Equal(2, curlCalls);
        Assert.Equal(1, made);
        Assert.True(client.UsesCurl);
        Assert.Equal(DartClient.SwitchToCurlAfter + 2, budget.Used(MfApi.Dart));
        var line = Assert.Single(log);
        Assert.Contains("curl 로 바꿔 계속합니다", line, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DotnetInTheSettingsNeverMovesToCurl()
    {
        using var dotnet = new StubHttpMessageHandler((_, _) =>
            throw new HttpRequestException(HttpRequestError.ResponseEnded, "The response ended prematurely."));
        var store = new MfHistoryStore(Folder, new SecretRedactor([FakeDartKey]));
        var budget = DailyBudget.Load(store, _time, 100, 0);
        using var client = new DartClient(new Uri(DartClient.DefaultBaseUrl), FakeDartKey, budget, _time, Advance, dotnet,
            DartConnection.Default with { Client = DartConnection.DotNet },
            () => throw new InvalidOperationException("must not switch"));

        var answer = await client.GetAsync("company.json", [], Ct);

        Assert.Equal(DartOutcome.Failed, answer.Outcome);
        Assert.False(client.UsesCurl);
        Assert.Equal(DartClient.RetryDelays.Length + 1, dotnet.CallCount);
    }

    [Fact]
    public async Task TimeoutsAndDartsOwnFailuresDoNotMoveToCurl()
    {
        var n = 0;
        using var dotnet = new StubHttpMessageHandler((_, _) =>
            n++ % 2 == 0
                ? throw new TaskCanceledException("timeout")
                : Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("busy") }));
        var store = new MfHistoryStore(Folder, new SecretRedactor([FakeDartKey]));
        var budget = DailyBudget.Load(store, _time, 100, 0);
        using var client = new DartClient(new Uri(DartClient.DefaultBaseUrl), FakeDartKey, budget, _time, Advance, dotnet, DartConnection.Default,
            () => throw new InvalidOperationException("must not switch"));

        Assert.Equal(DartOutcome.Failed, (await client.GetAsync("company.json", [], Ct)).Outcome);
        Assert.False(client.UsesCurl);
    }

    // ---- diag dart ----

    [Fact]
    public async Task DiagHasACurlLine_AndWhenOnlyCurlGetsThroughItSaysToWriteClientCurl()
    {
        using var dotnet = new StubHttpMessageHandler((_, _) =>
            throw new HttpRequestException(HttpRequestError.ResponseEnded, "The response ended prematurely."));
        var curlMade = 0;
        var (code, output, error) = await Diag(dotnet, _ =>
        {
            curlMade++;
            return new StubHttpMessageHandler((_, _) => Task.FromResult(Json("""{"status":"010","message":"등록되지 않은 인증키입니다."}""")));
        });

        Assert.Equal(1, code);
        Assert.Contains("curl (시험용)", output, StringComparison.Ordinal);
        Assert.Matches(@"\[\d+\] curl 로 부름: HTTP 200, status=010", output);
        Assert.Contains("\"mfHistoryDartConnection\": {\"client\": \"curl\"}", output, StringComparison.Ordinal);
        Assert.Equal(2, curlMade); // the version, and the curl way
        Assert.DoesNotContain(FakeDartKey, output + error, StringComparison.Ordinal);
        var budget = DailyBudget.Load(new MfHistoryStore(Folder, new SecretRedactor([FakeDartKey])), _time, 18_000, 8_000);
        Assert.Equal(DartDiagnosis.CallsFor(DartDiagnosis.Ways(DartConnection.Default, proxyInUse: false, curlThere: true)), budget.Used(MfApi.Dart));
    }

    [Fact]
    public async Task DiagWithoutCurlSaysSoAndSkipsTheCurlWay()
    {
        using var dotnet = new StubHttpMessageHandler((_, _) => Task.FromResult(Json("""{"status":"010","message":"x"}""")));

        var (code, output, _) = await Diag(dotnet, curl: null);

        Assert.Equal(0, code);
        Assert.Contains("curl 없음 (curl 방식은 건너뜁니다)", output, StringComparison.Ordinal);
        Assert.DoesNotContain("curl 로 부름", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DiagShowsWhatTheProxySaysToConnect_ClosedWithoutAnAnswer()
    {
        using var proxy = new FakeProxy(answer: null);
        using var dotnet = new StubHttpMessageHandler((_, _) => Task.FromResult(Json("""{"status":"010","message":"x"}""")));

        var (_, output, _) = await Diag(dotnet, curl: null, environment: n => n == "https_proxy" ? $"http://127.0.0.1:{proxy.Port}" : null);

        Assert.Contains("[프록시] CONNECT 시험 (키 없이, 몫 안 씀): CONNECT → 응답 없이 닫힘", output, StringComparison.Ordinal);
        Assert.StartsWith("CONNECT opendart.fss.or.kr:443 HTTP/1.1", proxy.Received, StringComparison.Ordinal);
        Assert.DoesNotContain(FakeDartKey, proxy.Received, StringComparison.Ordinal);
        Assert.DoesNotContain(proxy.Port.ToString(System.Globalization.CultureInfo.InvariantCulture), output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ProbeShowsTheConnectAnswerAndThenTheTlsStep()
    {
        using var proxy = new FakeProxy(answer: "HTTP/1.1 200 Connection established\r\n\r\n");

        var line = await ProxyTunnelProbe.RunAsync(new Uri($"http://127.0.0.1:{proxy.Port}"), new Uri("https://opendart.fss.or.kr/api/company.json"),
            TimeSpan.FromSeconds(5), Ct);

        Assert.Contains("CONNECT → HTTP/1.1 200 Connection established", line, StringComparison.Ordinal);
        Assert.Contains("TLS → 실패", line, StringComparison.Ordinal);
    }

    // ---- helpers ----

    private Task Advance(TimeSpan wait, CancellationToken _)
    {
        _time.Advance(wait);
        return Task.CompletedTask;
    }

    private static HttpResponseMessage Json(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private (DartClient Client, DailyBudget Budget) Client(HttpMessageHandler handler, DartConnection connection)
    {
        var store = new MfHistoryStore(Folder, new SecretRedactor([FakeDartKey]));
        var budget = DailyBudget.Load(store, _time, 100, 0);
        return (new DartClient(new Uri(DartClient.DefaultBaseUrl), FakeDartKey, budget, _time, Advance, handler, connection), budget);
    }

    private async Task<(int ExitCode, string Output, string Error)> Diag(
        StubHttpMessageHandler handler,
        Func<DartConnection, HttpMessageHandler>? curl,
        Func<string, string?>? environment = null)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var research = new ResearchEnvironment
        {
            DefaultConfigPath = Path.Combine(KeyDirectory, "config.json"),
            Time = _time,
            CurrentVersion = "1.0.0",
            UpdateCheckDisabledByEnvironment = true,
            GetEnvironmentVariable = environment ?? (_ => null),
            MfHistoryHttpHandler = handler,
            MfHistoryCurlHandler = curl
        };
        var code = await ResearchCommandLine.RunAsync(["mf-history", "diag", "dart"], output, error, research, Ct);
        return (code, output.ToString(), error.ToString());
    }

    private sealed record Curl(string Program, IReadOnlyList<string> Leading);

    /// <summary>
    /// The stand-in curl: records its arguments and the config it reads on stdin, then fails with the code in
    /// <c>fake/exit</c> or copies <c>fake/headers</c> to the dump-header file and prints <c>fake/body</c>. Linux and
    /// macOS run it directly; Windows needs Git's bash.
    /// </summary>
    private Curl FakeCurl()
    {
        if (OperatingSystem.IsWindows() && !File.Exists(GitBash))
        {
            Assert.Skip("the stand-in curl is a bash script; no Git bash here");
        }

        Directory.CreateDirectory(Fake);
        var dir = Fake.Replace('\\', '/');
        var script = Path.Combine(Fake, "curl");
        File.WriteAllText(
            script,
            $$"""
            #!/usr/bin/env bash
            printf '%s\n' "$@" >> '{{dir}}/args.log'
            config=$(cat)
            printf '%s\n---\n' "$config" >> '{{dir}}/config.log'
            if [ -f '{{dir}}/exit' ]; then
              cat '{{dir}}/error' >&2
              exit "$(cat '{{dir}}/exit')"
            fi
            headers=$(printf '%s\n' "$config" | sed -n 's/^dump-header = "\(.*\)"$/\1/p')
            headers=${headers//\\\\/\\}
            cp '{{dir}}/headers' "$headers"
            cat '{{dir}}/body'
            """.ReplaceLineEndings("\n"));
        if (OperatingSystem.IsWindows())
        {
            return new Curl(GitBash, [script]);
        }

        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return new Curl(script, []);
    }

    private void Answer(string headers, string body)
    {
        File.WriteAllText(Path.Combine(Fake, "headers"), headers, Encoding.Latin1);
        File.WriteAllText(Path.Combine(Fake, "body"), body, new UTF8Encoding(false));
    }

    private void Fail(int exitCode, string error)
    {
        File.WriteAllText(Path.Combine(Fake, "exit"), exitCode.ToString(System.Globalization.CultureInfo.InvariantCulture));
        File.WriteAllText(Path.Combine(Fake, "error"), error + "\n");
    }

    /// <summary>A proxy on the loopback that reads one request header and answers with <c>answer</c> (null: closes without a word).</summary>
    private sealed class FakeProxy : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly Task _serving;
        private readonly StringBuilder _received = new();

        public FakeProxy(string? answer)
        {
            _listener.Start();
            _serving = Task.Run(async () =>
            {
                try
                {
                    using var socket = await _listener.AcceptTcpClientAsync();
                    var stream = socket.GetStream();
                    var buffer = new byte[4096];
                    while (!_received.ToString().Contains("\r\n\r\n", StringComparison.Ordinal))
                    {
                        var n = await stream.ReadAsync(buffer);
                        if (n == 0)
                        {
                            break;
                        }

                        lock (_received)
                        {
                            _received.Append(Encoding.ASCII.GetString(buffer, 0, n));
                        }
                    }

                    if (answer is not null)
                    {
                        await stream.WriteAsync(Encoding.ASCII.GetBytes(answer));
                        await stream.FlushAsync();
                        // Then close, which the TLS step reads as a failure.
                    }
                }
                catch (Exception ex) when (ex is SocketException or IOException or ObjectDisposedException)
                {
                    // the test is over
                }
            });
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public string Received
        {
            get
            {
                lock (_received)
                {
                    return _received.ToString();
                }
            }
        }

        public void Dispose()
        {
            _listener.Stop();
            _serving.Wait(TimeSpan.FromSeconds(5));
        }
    }
}
