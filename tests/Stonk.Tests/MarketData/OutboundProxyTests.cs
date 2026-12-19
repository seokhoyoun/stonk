using System.Net;
using System.Net.Sockets;
using System.Text;
using Stonk.Backtest.Cli;

namespace Stonk.Tests.MarketData;

/// <summary>
/// stonk-research's proxy from HTTPS_PROXY / HTTP_PROXY / ALL_PROXY / NO_PROXY (issue #56): which proxy each address
/// takes, socks5 and socks5h, credentials kept out of the address and the log line, unreadable values refused, and two
/// real round trips through a made-up proxy on the loopback address (SOCKS5 and HTTP). Nothing leaves this machine.
/// </summary>
public sealed class OutboundProxyTests
{
    private static readonly Uri Dart = new("https://opendart.fss.or.kr/api/company.json");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static OutboundProxy From(params (string Name, string Value)[] variables)
    {
        var map = variables.ToDictionary(v => v.Name, v => v.Value, StringComparer.Ordinal);
        return OutboundProxy.FromEnvironment(name => map.GetValueOrDefault(name));
    }

    [Fact]
    public void NoVariables_NoProxy_AndTheLineSaysSo()
    {
        var proxy = From();

        Assert.False(proxy.InUse);
        Assert.Null(proxy.GetProxy(Dart));
        Assert.True(proxy.IsBypassed(Dart));
        Assert.StartsWith("프록시: 안 씀", proxy.Describe(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("socks5://proxy.unit-test.invalid:1080", "socks5", 1080)]
    [InlineData("socks5h://proxy.unit-test.invalid:1081", "socks5", 1081)]
    [InlineData("socks5://proxy.unit-test.invalid", "socks5", 1080)]
    [InlineData("socks4a://proxy.unit-test.invalid:1082", "socks4a", 1082)]
    [InlineData("http://proxy.unit-test.invalid:3128", "http", 3128)]
    [InlineData("https://proxy.unit-test.invalid", "https", 443)]
    [InlineData("proxy.unit-test.invalid:3128", "http", 3128)]
    public void AllProxy_IsUsedForHttpsAndHttp(string value, string kind, int port)
    {
        var proxy = From(("ALL_PROXY", value));

        Assert.Equal(new Uri($"{kind}://proxy.unit-test.invalid:{port}"), proxy.GetProxy(Dart));
        Assert.Equal(new Uri($"{kind}://proxy.unit-test.invalid:{port}"), proxy.GetProxy(new Uri("http://apis.data.go.kr/x")));
        Assert.Equal($"프록시: 씀 (https → {kind} proxy.unit-test.invalid (ALL_PROXY); http → 같은 프록시)", proxy.Describe());
    }

    [Fact]
    public void HttpsProxy_WinsOverAllProxy_AndLowerCaseOverUpperCase()
    {
        var proxy = From(
            ("ALL_PROXY", "socks5://all.unit-test.invalid:1080"),
            ("HTTPS_PROXY", "http://upper.unit-test.invalid:3128"),
            ("https_proxy", "socks5://lower.unit-test.invalid:1080"));

        Assert.Equal(new Uri("socks5://lower.unit-test.invalid:1080"), proxy.GetProxy(Dart));
        Assert.Equal(new Uri("socks5://all.unit-test.invalid:1080"), proxy.GetProxy(new Uri("http://example.invalid/")));
        Assert.Contains("(https_proxy)", proxy.Describe(), StringComparison.Ordinal);
    }

    [Fact]
    public void OnlyHttpProxy_LeavesHttpsDirect()
    {
        var proxy = From(("HTTP_PROXY", "http://proxy.unit-test.invalid:3128"));

        Assert.Null(proxy.GetProxy(Dart));
        Assert.NotNull(proxy.GetProxy(new Uri("http://example.invalid/")));
        Assert.Contains("https → 직접", proxy.Describe(), StringComparison.Ordinal);
    }

    [Fact]
    public void NoProxy_SendsThoseHostsDirect()
    {
        var proxy = From(
            ("ALL_PROXY", "socks5://proxy.unit-test.invalid:1080"),
            ("NO_PROXY", "localhost, .corp.invalid,*.lab.invalid, 10.0.0.5:8080 ,[::1]"));

        foreach (var direct in new[] { "http://localhost:5000/", "https://a.corp.invalid/", "https://corp.invalid/", "https://x.lab.invalid/", "http://10.0.0.5/", "http://[::1]/" })
        {
            Assert.True(proxy.IsBypassed(new Uri(direct)), direct);
        }

        Assert.False(proxy.IsBypassed(Dart));
        Assert.False(proxy.IsBypassed(new Uri("https://notcorp.invalid/")));
        Assert.Contains("NO_PROXY 5개는 직접", proxy.Describe(), StringComparison.Ordinal);
        Assert.True(From(("ALL_PROXY", "socks5://p.invalid"), ("NO_PROXY", "*")).IsBypassed(Dart));
    }

    [Fact]
    public void CredentialsGoToTheProxy_NotIntoTheAddressOrTheLine()
    {
        var proxy = From(("HTTPS_PROXY", "socks5h://unit-user:unit%40pass@proxy.unit-test.invalid:1080"));

        var address = proxy.GetProxy(Dart)!;
        Assert.Equal(new Uri("socks5://proxy.unit-test.invalid:1080"), address);
        Assert.Empty(address.UserInfo);
        var credential = proxy.Credentials!.GetCredential(address, "Basic")!;
        Assert.Equal("unit-user", credential.UserName);
        Assert.Equal("unit@pass", credential.Password);
        Assert.Equal(["unit-user", "unit@pass"], proxy.Secrets.ToArray());
        Assert.DoesNotContain("unit-user", proxy.Describe(), StringComparison.Ordinal);
        Assert.DoesNotContain("pass", proxy.Describe(), StringComparison.Ordinal);
        Assert.DoesNotContain("1080", proxy.Describe(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("ftp://secret-user:secret-pass@proxy.invalid:21")]
    [InlineData("socks5://")]
    [InlineData("http://secret-user:secret-pass@")]
    [InlineData("socks6://secret-user:secret-pass@proxy.invalid")]
    public void AnUnreadableValue_IsAnError_ThatNamesTheVariableButNotTheValue(string value)
    {
        var error = Assert.Throws<OutboundProxyException>(() => From(("HTTPS_PROXY", value)));

        Assert.Contains("HTTPS_PROXY", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("secret", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Socks5_TheRequestReallyGoesThroughTheProxy_WithTheHostNameAndTheCredentials()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var proxy = From(("ALL_PROXY", $"socks5h://unit-user:unit-pass@127.0.0.1:{port}"));

        var server = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync(Ct);
            var stream = client.GetStream();
            var greeting = await ReadAsync(stream, 2);
            var methods = await ReadAsync(stream, greeting[1]);
            Assert.Contains((byte)2, methods); // username/password offered
            await stream.WriteAsync(new byte[] { 5, 2 }, Ct);
            var auth = await ReadAsync(stream, 2);
            var user = Encoding.ASCII.GetString(await ReadAsync(stream, auth[1]));
            var passwordLength = (await ReadAsync(stream, 1))[0];
            var password = Encoding.ASCII.GetString(await ReadAsync(stream, passwordLength));
            await stream.WriteAsync(new byte[] { 1, 0 }, Ct);
            var connect = await ReadAsync(stream, 4);
            Assert.Equal(3, connect[3]); // a host name, looked up by the proxy
            var hostLength = (await ReadAsync(stream, 1))[0];
            var host = Encoding.ASCII.GetString(await ReadAsync(stream, hostLength));
            var portBytes = await ReadAsync(stream, 2);
            await stream.WriteAsync(new byte[] { 5, 2, 0, 1, 0, 0, 0, 0, 0, 0 }, Ct); // "not allowed": the test stops here
            return (user, password, host, portBytes[0] << 8 | portBytes[1]);
        }, Ct);

        using var handler = new SocketsHttpHandler { Proxy = proxy, UseProxy = true };
        using var http = new HttpClient(handler);
        await Assert.ThrowsAsync<HttpRequestException>(() => http.GetAsync(Dart, Ct));

        var (seenUser, seenPassword, seenHost, seenPort) = await server;
        Assert.Equal("unit-user", seenUser);
        Assert.Equal("unit-pass", seenPassword);
        Assert.Equal("opendart.fss.or.kr", seenHost);
        Assert.Equal(443, seenPort);
    }

    [Fact]
    public async Task HttpProxy_TheRequestReallyGoesThroughTheProxy()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var proxy = From(("HTTP_PROXY", $"127.0.0.1:{port}"));

        var server = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync(Ct);
            var stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
            var requestLine = await reader.ReadLineAsync(Ct);
            while (!string.IsNullOrEmpty(await reader.ReadLineAsync(Ct)))
            {
            }

            await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok"), Ct);
            return requestLine;
        }, Ct);

        using var handler = new SocketsHttpHandler { Proxy = proxy, UseProxy = true };
        using var http = new HttpClient(handler);
        Assert.Equal("ok", await http.GetStringAsync(new Uri("http://example.invalid/x"), Ct));
        Assert.Equal("GET http://example.invalid/x HTTP/1.1", await server);
    }

    [Fact]
    public async Task MfHistoryStatus_PrintsTheProxyLine_HostOnly()
    {
        var root = Path.Combine(Path.GetTempPath(), $"stonk-proxy-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var config = Path.Combine(root, "config.json");
            File.WriteAllText(config, $$"""{"mfHistory": {{System.Text.Json.JsonSerializer.Serialize(Path.Combine(root, "mf"))}}}""");
            var variables = new Dictionary<string, string> { ["ALL_PROXY"] = "socks5://unit-user:unit-pass@proxy.unit-test.invalid:1080" };
            var output = new StringWriter();
            await ResearchCommandLine.RunAsync(
                ["mf-history", "status"],
                output,
                new StringWriter(),
                new ResearchEnvironment
                {
                    DefaultConfigPath = config,
                    CurrentVersion = "1.0.0",
                    UpdateCheckDisabledByEnvironment = true,
                    GetEnvironmentVariable = name => variables.GetValueOrDefault(name)
                },
                Ct);

            var text = output.ToString();
            Assert.Contains("프록시: 씀 (https → socks5 proxy.unit-test.invalid (ALL_PROXY); http → 같은 프록시)", text, StringComparison.Ordinal);
            Assert.DoesNotContain("unit-pass", text, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task<byte[]> ReadAsync(NetworkStream stream, int count)
    {
        var buffer = new byte[count];
        await stream.ReadExactlyAsync(buffer, Ct);
        return buffer;
    }
}
