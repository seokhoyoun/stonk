using System.IO.Compression;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Stonk.Backtest.Cli.MfHistory;
using Stonk.Tests.TestDoubles;

namespace Stonk.Tests.MarketData;

/// <summary>
/// <see cref="DartClient"/> against a fake OpenDART that speaks real HTTP over TLS on the loopback (issue #56), so
/// the answers go through .NET's own HTTP parsing with the client's own handler settings, byte for byte as the real
/// server sends them: the <c>corpCode.xml</c> zip with its headers (<c>application/x-msdownload</c>, the
/// <c>Content-Disposition</c> that starts with a stray colon, <c>Content-Transfer-Encoding: binary</c>), with a
/// length or chunked; the XML error with HTTP 200; the <c>302</c> to <c>/error1.html</c> a request without a
/// User-Agent gets. The earlier fakes answered inside the process, without headers, and took a request without a
/// User-Agent, which the real server does not. All values are made up.
/// </summary>
public sealed class MfHistoryDartHttpTests : IDisposable
{
    // Made up, shaped like a DART key (40 characters). Not anyone's key.
    private const string FakeDartKey = "fakedartkey0000000000000000000000http056";

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"stonk-mf-darthttp-{Guid.NewGuid():N}");
    private readonly FakeTimeProvider _time = FakeTimeProvider.FromKst(2025, 1, 20, 14, 0);
    private readonly List<SocketsHttpHandler> _handlers = [];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public MfHistoryDartHttpTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        foreach (var handler in _handlers)
        {
            handler.Dispose();
        }

        Directory.Delete(_root, recursive: true);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CorpCodeZipWithTheRealHeadersIsTakenAndReads(bool chunked)
    {
        var zip = CorpCodeZip();
        await using var server = new RawDartServer(request => RealAnswer(request, () => ZipAnswer(zip, chunked)));
        var (client, _) = Client(server);
        using (client)
        {
            var answer = await client.GetAsync("corpCode.xml", [], Ct);

            Assert.Equal(DartOutcome.Ok, answer.Outcome);
            Assert.Equal(zip, answer.Body);
            var corps = DartCompanies.ParseCorpCodes(answer.Body!);
            Assert.Equal(["00000010", "00000099"], corps.Select(c => c.CorpCode));
            Assert.Equal("000010", corps[0].StockCode);
            Assert.Equal(string.Empty, corps[1].StockCode);
            Assert.Equal(1, client.Calls);
        }

        var request = Assert.Single(server.Requests);
        Assert.StartsWith("GET /api/corpCode.xml?crtfc_key=" + FakeDartKey + " HTTP/1.1", request, StringComparison.Ordinal);
        Assert.Contains("User-Agent: " + DartClient.UserAgent, request, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task XmlErrorOfCorpCodeIsReadForItsStatus()
    {
        await using var server = new RawDartServer(request => RealAnswer(request, () => Chunked(
            "200 OK",
            "Content-Type: application/xml;charset=UTF-8",
            Encoding.UTF8.GetBytes("""<?xml version="1.0" encoding="UTF-8" standalone="yes"?><result><status>010</status><message>등록되지 않은 인증키입니다.</message></result>"""))));
        var (client, _) = Client(server);
        using (client)
        {
            var answer = await client.GetAsync("corpCode.xml", [], Ct);

            Assert.Equal(DartOutcome.KeyRefused, answer.Outcome);
            Assert.Equal("status=010 message=등록되지 않은 인증키입니다.", answer.Message);
            Assert.Equal(1, client.Calls);
        }
    }

    [Fact]
    public async Task RedirectSaysWhereAndWhyAndIsNotAskedAgain()
    {
        // What the real server answers a request without a User-Agent; here to every request, to see the message.
        await using var server = new RawDartServer(_ => Refusal());
        var (client, _) = Client(server);
        using (client)
        {
            var answer = await client.GetAsync("corpCode.xml", [], Ct);

            Assert.Equal(DartOutcome.Unexpected, answer.Outcome);
            Assert.Contains("HTTP 302", answer.Message, StringComparison.Ordinal);
            Assert.Contains("/error1.html", answer.Message, StringComparison.Ordinal);
            Assert.Contains("User-Agent", answer.Message, StringComparison.Ordinal);
            Assert.Equal(1, client.Calls);
        }
    }

    [Fact]
    public async Task AnswerNetCannotParseNamesTheLineHidesTheKeyAndIsNotAskedAgain()
    {
        // A header line with no colon that repeats the request (the key in it): .NET refuses the response; curl would not.
        await using var server = new RawDartServer(request =>
        {
            var target = request.Split(' ')[1];
            return Bytes("HTTP/1.1 200 OK\r\nContent-Type: application/x-msdownload\r\n" + target + "\r\nContent-Length: 2\r\n\r\nPK");
        });
        var (client, _) = Client(server);
        using (client)
        {
            var answer = await client.GetAsync("corpCode.xml", [], Ct);

            Assert.Equal(DartOutcome.Unexpected, answer.Outcome);
            Assert.Contains("읽을 수 없는 HTTP 응답 (InvalidResponse)", answer.Message, StringComparison.Ordinal);
            Assert.Contains("/api/corpCode.xml?crtfc_key=" + SecretRedactor.Mask, answer.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(FakeDartKey, answer.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("연결 오류", answer.Message, StringComparison.Ordinal);
            Assert.Equal(1, client.Calls);
        }
    }

    [Fact]
    public async Task BodyThatDoesNotDecodeSaysSoAndIsNotAskedAgain()
    {
        // Content-Encoding: gzip over a body that is a plain zip: decompression fails.
        var zip = CorpCodeZip();
        await using var server = new RawDartServer(_ => Bytes(
            $"HTTP/1.1 200 OK\r\nContent-Type: application/x-msdownload;charset=UTF-8\r\nContent-Encoding: gzip\r\nContent-Length: {zip.Length}\r\n\r\n",
            zip));
        var (client, _) = Client(server);
        using (client)
        {
            var answer = await client.GetAsync("corpCode.xml", [], Ct);

            Assert.Equal(DartOutcome.Unexpected, answer.Outcome);
            Assert.StartsWith("본문을 풀 수 없음", answer.Message, StringComparison.Ordinal);
            Assert.Equal(1, client.Calls);
        }
    }

    [Fact]
    public async Task AnswerThatIsNeitherZipNorStatusNamesItsContentType()
    {
        var page = Encoding.UTF8.GetBytes("<html>점검 중</html>");
        await using var server = new RawDartServer(_ => Bytes(
            $"HTTP/1.1 200 OK\r\nContent-Type: text/html;charset=UTF-8\r\nContent-Length: {page.Length}\r\n\r\n", page));
        var (client, _) = Client(server);
        using (client)
        {
            var answer = await client.GetAsync("corpCode.xml", [], Ct);

            Assert.Equal(DartOutcome.Failed, answer.Outcome); // could be maintenance: asked again, then given up
            Assert.Contains("Content-Type text/html; charset=UTF-8", answer.Message, StringComparison.Ordinal);
            Assert.Contains("<html>점검 중</html>", answer.Message, StringComparison.Ordinal);
            Assert.Equal(DartClient.RetryDelays.Length + 1, client.Calls);
        }
    }

    [Fact]
    public async Task ConnectionThatBreaksIsTriedAgainOnANewOneAndLaterCallsDoNotReuseConnections()
    {
        // Drops every connection whose request would keep it alive. .NET tries a dropped request once more by itself
        // on a new connection; when that is dropped too, the client's own retry asks for a connection of its own.
        await using var server = new RawDartServer(request =>
            !request.Contains("Connection: close", StringComparison.OrdinalIgnoreCase)
                ? null
                : RealAnswer(request, () => Chunked("200 OK", "Content-Type: application/json;charset=UTF-8",
                    Encoding.UTF8.GetBytes("""{"status":"000","message":"정상","corp_code":"00000010"}"""))));
        var (client, _) = Client(server);
        using (client)
        {
            Assert.False(client.FreshConnections);
            var answer = await client.GetAsync("company.json", [new("corp_code", "00000010")], Ct);
            Assert.Equal(DartOutcome.Ok, answer.Outcome);
            Assert.True(client.FreshConnections);
            Assert.Equal(2, client.Calls);

            var again = await client.GetAsync("company.json", [new("corp_code", "00000010")], Ct);
            Assert.Equal(DartOutcome.Ok, again.Outcome);
            Assert.Equal(3, client.Calls);
        }

        var requests = server.Requests;
        Assert.Contains("Connection: close", requests[^1], StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Connection: close", requests[^2], StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Connection: close", requests[0], StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task KeepAliveOffSendsConnectionCloseFromTheFirstCall()
    {
        await using var server = new RawDartServer(request => RealAnswer(request, () => Chunked("200 OK", "Content-Type: application/json;charset=UTF-8",
            Encoding.UTF8.GetBytes("""{"status":"013","message":"조회된 데이타가 없습니다."}"""))));
        var (client, _) = Client(server, DartConnection.From(new DartConnectionSettings { KeepAlive = false, UserAgent = "curl/8.5.0" }));
        using (client)
        {
            Assert.Equal(DartOutcome.NoData, (await client.GetAsync("company.json", [], Ct)).Outcome);
            Assert.Equal(DartOutcome.NoData, (await client.GetAsync("company.json", [], Ct)).Outcome);
        }

        Assert.All(server.Requests, r =>
        {
            Assert.Contains("Connection: close", r, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("User-Agent: curl/8.5.0", r, StringComparison.OrdinalIgnoreCase);
        });
    }

    [Theory]
    [InlineData("1.1")]
    [InlineData("tls1.2")]
    public void ConnectionSettingsRefuseATlsVersionTheyDoNotKnow(string tls) =>
        Assert.Throws<InvalidOperationException>(() => DartConnection.From(new DartConnectionSettings { Tls = tls }));

    /// <summary>
    /// OpenDART's TLS (issue #56): 1.2 only, RSA key exchange, no ECDHE. .NET on Linux offers only ECDHE suites by
    /// itself, so the handshake fails; the client's own handler offers RSA too and gets through. Linux only: on
    /// Windows the cipher suites cannot be set and SChannel offers RSA anyway.
    /// </summary>
    [Fact]
    public async Task OnLinuxTheClientGetsThroughToAServerWithoutEcdhe()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "cipher suites can be set only on Linux");
        await using var server = new RawDartServer(
            request => RealAnswer(request, () => Chunked("200 OK", "Content-Type: application/json;charset=UTF-8",
                Encoding.UTF8.GetBytes("""{"status":"010","message":"등록되지 않은 인증키입니다."}"""))),
            tls =>
            {
                tls.EnabledSslProtocols = SslProtocols.Tls12;
                if (OperatingSystem.IsLinux())
                {
                    tls.CipherSuitesPolicy = new CipherSuitesPolicy(
                        [TlsCipherSuite.TLS_RSA_WITH_AES_256_GCM_SHA384, TlsCipherSuite.TLS_RSA_WITH_AES_128_GCM_SHA256]);
                }
            });

        var (client, _) = Client(server);
        using (client)
        {
            var answer = await client.GetAsync("company.json", [], Ct);
            Assert.Equal(DartOutcome.KeyRefused, answer.Outcome);
        }

        // What .NET does by itself (unless the system's OpenSSL config names a list): the handshake fails.
        var (plain, _) = Client(server, DartConnection.Default with { WideCiphers = false });
        using (plain)
        {
            var answer = await plain.GetAsync("company.json", [], Ct);
            TestContext.Current.SendDiagnosticMessage(".NET default cipher suites against a server without ECDHE: " + answer.Outcome + " " + answer.Message);
            Assert.Equal(DartOutcome.Failed, answer.Outcome);
            Assert.Contains("SecureConnectionError", answer.Message, StringComparison.Ordinal);
        }
    }

    // ---- the real server's answers ----

    /// <summary>The real rule first: no User-Agent, a 302 to the error page.</summary>
    private static byte[] RealAnswer(string request, Func<byte[]> answer) =>
        request.Split("\r\n").Skip(1).Any(h => h.StartsWith("User-Agent:", StringComparison.OrdinalIgnoreCase))
            ? answer()
            : Refusal();

    private static byte[] Refusal() => Bytes(
        "HTTP/1.1 302 Found\r\nDate: Mon, 20 Jan 2025 05:00:00 GMT\r\nConnection: close\r\nContent-Length: 0\r\nLocation: https://opendart.fss.or.kr/error1.html\r\n\r\n");

    /// <summary>The headers the real server sends with the zip (the order and the stray colon included).</summary>
    private static byte[] ZipAnswer(byte[] zip, bool chunked)
    {
        var head =
            "Cache-Control: no-cache, no-store\r\nConnection: keep-alive\r\n"
            + "Set-Cookie: WMONID=fakecookie0; Expires=Tue, 20-Jan-2026 05:00:00 GMT; Path=/\r\n"
            + "Pragma: no-cache\r\nExpires: 0\r\nContent-Transfer-Encoding: binary\r\n"
            + "Content-Disposition: : attachment; filename=CORPCODE.zip\r\n"
            + "Date: Mon, 20 Jan 2025 05:00:00 GMT\r\nContent-Type: application/x-msdownload;charset=UTF-8";
        return chunked
            ? Chunked("200 OK", head, zip)
            : Bytes($"HTTP/1.1 200 OK\r\n{head}\r\nContent-Length: {zip.Length}\r\n\r\n", zip);
    }

    private static byte[] Chunked(string status, string headers, byte[] body)
    {
        using var output = new MemoryStream();
        output.Write(Encoding.Latin1.GetBytes($"HTTP/1.1 {status}\r\n{headers}\r\nTransfer-Encoding: chunked\r\n\r\n"));
        for (var at = 0; at < body.Length; at += 1000)
        {
            var size = Math.Min(1000, body.Length - at);
            output.Write(Encoding.Latin1.GetBytes($"{size:x}\r\n"));
            output.Write(body, at, size);
            output.Write("\r\n"u8);
        }

        output.Write("0\r\n\r\n"u8);
        return output.ToArray();
    }

    private static byte[] Bytes(string head, byte[]? body = null) =>
        [.. Encoding.UTF8.GetBytes(head), .. body ?? []];

    private static byte[] CorpCodeZip()
    {
        // Big enough to take several chunks; the names repeat what the real file has.
        var xml = new StringBuilder("""<?xml version="1.0" encoding="UTF-8"?>""").Append("<result>")
            .Append("<list><corp_code>00000010</corp_code><corp_name>가상전자</corp_name><corp_eng_name>X</corp_eng_name><stock_code>000010</stock_code><modify_date>20240101</modify_date></list>")
            .Append("<list><corp_code>00000099</corp_code><corp_name>비상장회사</corp_name><corp_eng_name>Y</corp_eng_name><stock_code> </stock_code><modify_date>20240101</modify_date></list>")
            .Append("<!-- ").Append(string.Concat(Enumerable.Range(0, 2000).Select(i => i.ToString("x8", System.Globalization.CultureInfo.InvariantCulture)))).Append(" -->")
            .Append("</result>");
        using var zip = new MemoryStream();
        using (var archive = new ZipArchive(zip, ZipArchiveMode.Create, leaveOpen: true))
        {
            using var entry = archive.CreateEntry("CORPCODE.xml", CompressionLevel.NoCompression).Open();
            entry.Write(Encoding.UTF8.GetBytes(xml.ToString()));
        }

        return zip.ToArray();
    }

    // ---- the client, pointed at the fake ----

    private (DartClient Client, DailyBudget Budget) Client(RawDartServer server, DartConnection? connection = null)
    {
        var store = new MfHistoryStore(_root, new SecretRedactor([FakeDartKey]));
        var budget = DailyBudget.Load(store, _time, 100, 0);
        var handler = DartClient.CreateHandler(connection);
        _handlers.Add(handler);
        handler.UseProxy = false; // the process-wide proxy (if a test set one) must not take the loopback call
        handler.ConnectCallback = async (_, ct) =>
        {
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(new IPEndPoint(IPAddress.Loopback, server.Port), ct);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        };
        handler.SslOptions.RemoteCertificateValidationCallback = (_, certificate, _, _) =>
            certificate is not null && certificate.GetCertHashString() == server.Certificate.GetCertHashString();
        var client = new DartClient(new Uri(DartClient.DefaultBaseUrl), FakeDartKey, budget, _time,
            (wait, _) =>
            {
                _time.Advance(wait);
                return Task.CompletedTask;
            },
            handler,
            connection);
        return (client, budget);
    }

    /// <summary>
    /// HTTP/1.1 over TLS on the loopback, writing whatever bytes it is told: requests are read up to their blank
    /// line, several on one connection (keep-alive), until the client closes it or the answer says <c>close</c>.
    /// </summary>
    private sealed class RawDartServer : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly Func<string, byte[]?> _answer;
        private readonly Action<SslServerAuthenticationOptions>? _tls;
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _loop;
        private readonly List<string> _requests = [];

        /// <param name="answer">The bytes to answer a request with; null drops the connection without a word (a reset).</param>
        /// <param name="tls">Changes the server's TLS settings (protocols, cipher suites).</param>
        public RawDartServer(Func<string, byte[]?> answer, Action<SslServerAuthenticationOptions>? tls = null)
        {
            _answer = answer;
            _tls = tls;
            Certificate = SelfSigned();
            _listener.Start();
            _loop = Task.Run(AcceptAsync);
        }

        public X509Certificate2 Certificate { get; }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public IReadOnlyList<string> Requests
        {
            get
            {
                lock (_requests)
                {
                    return [.. _requests];
                }
            }
        }

        private async Task AcceptAsync()
        {
            var connections = new List<Task>();
            try
            {
                while (!_stop.IsCancellationRequested)
                {
                    var tcp = await _listener.AcceptTcpClientAsync(_stop.Token);
                    connections.Add(Task.Run(() => ServeAsync(tcp)));
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException
                                       || (ex is InvalidOperationException && _stop.IsCancellationRequested))
            {
            }
            finally
            {
                await Task.WhenAll(connections);
            }
        }

        private async Task ServeAsync(TcpClient tcp)
        {
            using (tcp)
            {
                try
                {
                    await using var tls = new SslStream(tcp.GetStream());
                    var options = new SslServerAuthenticationOptions { ServerCertificate = Certificate };
                    _tls?.Invoke(options);
                    await tls.AuthenticateAsServerAsync(options, _stop.Token);
                    while (await ReadRequestAsync(tls) is { } request)
                    {
                        lock (_requests)
                        {
                            _requests.Add(request);
                        }

                        if (_answer(request) is not { } answer)
                        {
                            tcp.Client.LingerState = new LingerOption(true, 0); // close with a reset
                            break;
                        }

                        await tls.WriteAsync(answer, _stop.Token);
                        await tls.FlushAsync(_stop.Token);
                        var head = Encoding.Latin1.GetString(answer, 0, Math.Min(answer.Length, 2048));
                        if (head.Contains("Connection: close", StringComparison.OrdinalIgnoreCase))
                        {
                            break;
                        }
                    }
                }
                catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or AuthenticationException or ObjectDisposedException)
                {
                    // The client went away (or refused what it got); nothing to do.
                }
            }
        }

        private async Task<string?> ReadRequestAsync(Stream stream)
        {
            var bytes = new List<byte>();
            var one = new byte[1];
            while (bytes.Count < 16_384)
            {
                if (await stream.ReadAsync(one, _stop.Token) == 0)
                {
                    return null;
                }

                bytes.Add(one[0]);
                if (bytes.Count >= 4 && bytes[^4] == '\r' && bytes[^3] == '\n' && bytes[^2] == '\r' && bytes[^1] == '\n')
                {
                    return Encoding.Latin1.GetString([.. bytes]);
                }
            }

            return null;
        }

        private static X509Certificate2 SelfSigned()
        {
            using var key = RSA.Create(2048);
            var request = new CertificateRequest("CN=opendart.fss.or.kr", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            var names = new SubjectAlternativeNameBuilder();
            names.AddDnsName("opendart.fss.or.kr");
            request.CertificateExtensions.Add(names.Build());
            using var made = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
            // Through PKCS#12 so that Windows (SChannel) can use the key.
            return X509CertificateLoader.LoadPkcs12(made.Export(X509ContentType.Pkcs12), null);
        }

        public async ValueTask DisposeAsync()
        {
            // Cancel before stopping the listener: TcpListener.AcceptTcpClientAsync checks whether the
            // listener is active before checking the cancellation token, so Stop() before _loop ends
            // can make AcceptAsync throw InvalidOperationException ("Not listening").
            await _stop.CancelAsync();
            try
            {
                await _loop;
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
            {
            }
            finally
            {
                _listener.Dispose();
                Certificate.Dispose();
                _stop.Dispose();
            }
        }
    }
}
