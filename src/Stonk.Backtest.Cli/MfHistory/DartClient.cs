using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Stonk.Backtest.Cli.MfHistory;

/// <summary>What one OpenDART call came to.</summary>
public enum DartOutcome
{
    /// <summary>status 000 (or, for <c>corpCode.xml</c>, a zip file).</summary>
    Ok,

    /// <summary>status 013: no data for what was asked. The answer is kept, so it is not asked again.</summary>
    NoData,

    /// <summary>status 014: document file does not exist (<c>document.xml</c>).</summary>
    NoFile,

    /// <summary>Today's share is used up; nothing was sent.</summary>
    NoShareLeft,

    /// <summary>010 (not registered), 011 (not usable), 012 (address not allowed), 901 (expired). Stop; check the key.</summary>
    KeyRefused,

    /// <summary>020: the daily limit is reached. Count the day used up; do not knock again.</summary>
    LimitReached,

    /// <summary>Timeouts, network errors, 5xx, 800 (maintenance), 900, after all retries.</summary>
    Failed,

    /// <summary>Too many failures in a row: stop for today.</summary>
    GaveUp,

    /// <summary>An answer this tool does not know (100, 101, 021, …). Stop and look.</summary>
    Unexpected
}

public sealed record DartAnswer(DartOutcome Outcome, byte[]? Body = null, string? Message = null);

/// <summary>
/// How DartClient connects to OpenDART (issue #56: a Linux PC whose every DART call was reset while curl's went
/// through). The defaults are what worked everywhere so far; the config's <c>"mfHistoryDartConnection"</c> changes
/// them, and <c>mf-history diag dart</c> tries each one to show which to change.
/// </summary>
/// <param name="KeepAlive">False: every call on a new connection (<c>Connection: close</c>, no pooled connection is reused).</param>
/// <param name="Tls">Null: whatever the system offers; <c>"1.2"</c> or <c>"1.3"</c>: only that version.</param>
/// <param name="UserAgent">Sent with every call; OpenDART refuses a call without one.</param>
/// <param name="Ipv4Only">True: connect over IPv4 only.</param>
/// <param name="Compression">False: no <c>Accept-Encoding</c> (curl sends none by default).</param>
/// <param name="UseProxy">False: straight to OpenDART even when a proxy variable is set (only the diagnosis uses it).</param>
/// <param name="WideCiphers">
/// Linux only: also offer the TLS 1.2 cipher suites without ECDHE that OpenDART needs (see
/// <see cref="DartClient.LinuxCipherSuites"/>). False (only the diagnosis uses it) leaves .NET's own list.
/// </param>
/// <param name="Client">
/// Null: .NET's own connection, and on Linux, when <see cref="DartClient.SwitchToCurlAfter"/> calls in a row break
/// and curl is there, curl from then on. <c>"curl"</c>: curl from the first call (<see cref="CurlHandler"/>).
/// <c>"dotnet"</c>: .NET only, never curl.
/// </param>
public sealed record DartConnection(
    bool KeepAlive = true,
    string? Tls = null,
    string UserAgent = DartClient.UserAgent,
    bool Ipv4Only = false,
    bool Compression = true,
    bool UseProxy = true,
    bool WideCiphers = true,
    string? Client = null)
{
    public const string Curl = "curl";
    public const string DotNet = "dotnet";

    /// <summary>True when calls go through curl.</summary>
    public bool UsesCurl => Client == Curl;

    public static readonly DartConnection Default = new();

    /// <summary>From the config file's <c>"mfHistoryDartConnection"</c> (null: the defaults). Throws for a value it cannot use.</summary>
    public static DartConnection From(DartConnectionSettings? settings)
    {
        if (settings is null)
        {
            return Default;
        }

        if (settings.Tls is not (null or "1.2" or "1.3"))
        {
            throw new InvalidOperationException("설정의 \"mfHistoryDartConnection\".\"tls\" 는 \"1.2\" 나 \"1.3\" 입니다.");
        }

        if (settings.UserAgent is { } agent && (string.IsNullOrWhiteSpace(agent) || agent.Any(char.IsControl)))
        {
            throw new InvalidOperationException("설정의 \"mfHistoryDartConnection\".\"userAgent\" 가 비었거나 한 줄이 아닙니다.");
        }

        if (settings.Client is not (null or Curl or DotNet))
        {
            throw new InvalidOperationException("설정의 \"mfHistoryDartConnection\".\"client\" 는 \"curl\" 이나 \"dotnet\" 입니다.");
        }

        return new DartConnection(
            settings.KeepAlive ?? true,
            settings.Tls,
            settings.UserAgent?.Trim() ?? DartClient.UserAgent,
            settings.Ipv4Only ?? false,
            settings.Compression ?? true,
            Client: settings.Client);
    }

    /// <summary>What differs from the defaults, for the log (empty: nothing).</summary>
    public string Describe()
    {
        var parts = new List<string>();
        if (!KeepAlive)
        {
            parts.Add("연결 재사용 안 함");
        }

        if (Tls is not null)
        {
            parts.Add("TLS " + Tls + "만");
        }

        if (UserAgent != DartClient.UserAgent)
        {
            parts.Add("User-Agent " + UserAgent);
        }

        if (Ipv4Only)
        {
            parts.Add("IPv4만");
        }

        if (!Compression)
        {
            parts.Add("압축 요청 안 함");
        }

        if (!UseProxy)
        {
            parts.Add("프록시 안 씀");
        }

        if (!WideCiphers)
        {
            parts.Add(".NET 기본 암호 묶음");
        }

        if (Client == Curl)
        {
            parts.Add("curl로 부름");
        }
        else if (Client == DotNet)
        {
            parts.Add(".NET만 (curl로 바꾸지 않음)");
        }

        return string.Join(", ", parts);
    }
}

/// <summary>The config file's <c>"mfHistoryDartConnection"</c>: <c>{"keepAlive": false, "tls": "1.2", "userAgent": "…", "ipv4Only": true, "compression": false, "client": "curl"}</c>, each optional.</summary>
public sealed class DartConnectionSettings
{
    public bool? KeepAlive { get; init; }

    public string? Tls { get; init; }

    public string? UserAgent { get; init; }

    public bool? Ipv4Only { get; init; }

    public bool? Compression { get; init; }

    /// <summary><c>"curl"</c> or <c>"dotnet"</c>; see <see cref="DartConnection.Client"/>.</summary>
    public string? Client { get; init; }
}

/// <summary>
/// Calls OpenDART (docs/magic-formula-history.md, 1). The key goes in the <c>crtfc_key</c> query parameter, so the
/// request address is never written anywhere; what is printed passes through the <see cref="SecretRedactor"/>, which
/// also masks <c>crtfc_key=</c>. One call at a time, at least <see cref="Spacing"/> between the starts of two calls
/// (240 a minute, a quarter of the 1,000 a minute that gets an address blocked for an hour); each attempt takes one
/// call from today's share first. Timeouts, network errors, 5xx, 800 and 900 are tried again after 2, 4 and 8 seconds
/// (four attempts); <see cref="GiveUpAfter"/> failed attempts in a row end the day.
/// <para>
/// Every request carries a <see cref="UserAgent"/>: OpenDART answers a request without one with
/// <c>302 Found</c> to <c>/error1.html</c> and an empty body, for every operation (issue #56: curl sends one, .NET
/// does not). An answer this tool cannot read (a 3xx, a response .NET cannot parse, a body it cannot decode) is not
/// tried again and says what was wrong; the key is taken out of every message.
/// </para>
/// <para>
/// A connection that breaks (reset, closed before the answer, TLS failure) is not used again: the call is tried again
/// on a new connection, and from then on every call of this client goes on its own connection (<c>Connection:
/// close</c>), in case the trouble is a kept-alive connection the other side or something between has dropped. A
/// <see cref="DartConnection"/> with <c>KeepAlive</c> false does that from the first call.
/// </para>
/// <para>
/// OpenDART speaks TLS 1.2 only, with RSA or DHE key exchange and no ECDHE (checked 2026-12-19 with
/// <c>openssl s_client</c>: DHE-RSA-AES256-GCM-SHA384, AES128-GCM-SHA256 and older CBC ones). .NET on Linux offers
/// only ECDHE suites unless the system's OpenSSL config names its own list, so every call from Linux fails in the
/// handshake, while Windows (SChannel) and curl offer RSA and go through (issue #56). On Linux the handler offers
/// <see cref="LinuxCipherSuites"/>: the usual ones first, then DHE, then plain RSA, all AEAD.
/// </para>
/// <para>
/// With <see cref="DartConnection.Client"/> <c>"curl"</c> every call goes through a curl child process
/// (<see cref="CurlHandler"/>), read the same way. With no client named, a client given a curl fallback (on Linux,
/// when curl is on the PATH) moves to curl after <see cref="SwitchToCurlAfter"/> connection errors in a row on .NET's
/// own connection, says so in one line, and stays on curl (issue #56: a Linux PC whose only way out is an HTTP proxy
/// that ends every .NET call early, while curl gets through it).
/// </para>
/// </summary>
public sealed partial class DartClient : IDisposable
{
    /// <summary>The address in the developer guide (2026-12). <c>"mfHistoryDartUrl"</c> in the config overrides it.</summary>
    public const string DefaultBaseUrl = "https://opendart.fss.or.kr/api/";

    public static readonly TimeSpan Spacing = TimeSpan.FromMilliseconds(250);
    public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan[] RetryDelays = [TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(8)];
    public const int GiveUpAfter = 20;

    /// <summary>Connection errors in a row on .NET's own connection after which a client with a curl fallback moves to curl.</summary>
    public const int SwitchToCurlAfter = 2;

    /// <summary>Sent with every call. Any value will do for OpenDART; none at all is refused (see above).</summary>
    public const string UserAgent = "stonk-research/1";

    private HttpClient _client;
    private Func<HttpMessageHandler>? _curlFallback;
    private readonly Action<string>? _log;
    private int _connectionErrorsInARow;
    private readonly Uri _baseUrl;
    private readonly string _key;
    private readonly SecretRedactor _redactor;
    private readonly DailyBudget _budget;
    private readonly TimeProvider _time;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly DartConnection _connection;
    private DateTimeOffset? _lastStart;
    private int _failuresInARow;

    public DartClient(
        Uri baseUrl,
        string key,
        DailyBudget budget,
        TimeProvider time,
        Func<TimeSpan, CancellationToken, Task>? delay,
        HttpMessageHandler? handler,
        DartConnection? connection = null,
        Func<HttpMessageHandler>? curlFallback = null,
        Action<string>? log = null)
    {
        if (baseUrl.Scheme != Uri.UriSchemeHttps)
        {
            throw new InvalidOperationException("DART 주소는 https여야 합니다 (키가 주소에 들어갑니다).");
        }

        _baseUrl = baseUrl.AbsoluteUri.EndsWith('/') ? baseUrl : new Uri(baseUrl.AbsoluteUri + "/");
        _key = key;
        _redactor = new SecretRedactor([key]);
        _budget = budget;
        _time = time;
        _delay = delay ?? ((t, ct) => Task.Delay(t, ct));
        _connection = connection ?? DartConnection.Default;
        FreshConnections = !_connection.KeepAlive;
        var ownHandler = handler is null;
        handler ??= _connection.UsesCurl
            ? new CurlHandler(_connection, CurlHandler.ProxyFromEnvironment(Environment.GetEnvironmentVariable))
            : CreateHandler(_connection);
        _client = new HttpClient(handler, disposeHandler: ownHandler) { Timeout = Timeout.InfiniteTimeSpan };
        UsesCurl = _connection.UsesCurl;
        _curlFallback = _connection.Client is null ? curlFallback : null;
        _log = log;
    }

    /// <summary>True when calls go through curl: from the start, or since the switch.</summary>
    public bool UsesCurl { get; private set; }

    /// <summary>The handler used when none is given (tests take it and point it at a fake server).</summary>
    public static SocketsHttpHandler CreateHandler(DartConnection? connection = null)
    {
        connection ??= DartConnection.Default;
        var handler = new SocketsHttpHandler
        {
            UseCookies = false,
            AllowAutoRedirect = false, // a redirect would carry the key in its address to wherever it points
            AutomaticDecompression = connection.Compression ? DecompressionMethods.All : DecompressionMethods.None,
            ConnectTimeout = TimeSpan.FromSeconds(10),
            // Servers and the boxes between often drop a connection idle for a few seconds; do not wait to find out.
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(5),
            UseProxy = connection.UseProxy
        };
        if (!connection.KeepAlive)
        {
            handler.PooledConnectionLifetime = TimeSpan.Zero;
        }

        if (connection.Tls is { } tls)
        {
            handler.SslOptions.EnabledSslProtocols = tls == "1.3" ? SslProtocols.Tls13 : SslProtocols.Tls12;
        }

        if (connection.Ipv4Only)
        {
            handler.ConnectCallback = ConnectIpv4Async;
        }

        if (connection.WideCiphers && OperatingSystem.IsLinux())
        {
            handler.SslOptions.CipherSuitesPolicy = new CipherSuitesPolicy(LinuxCipherSuites);
        }

        return handler;
    }

    /// <summary>
    /// The cipher suites offered on Linux (see the class comment): TLS 1.3, then TLS 1.2 with ECDHE (what .NET offers
    /// by itself), then DHE and plain RSA with AES-GCM, which is what OpenDART takes.
    /// </summary>
    public static readonly IReadOnlyList<TlsCipherSuite> LinuxCipherSuites =
    [
        TlsCipherSuite.TLS_AES_256_GCM_SHA384,
        TlsCipherSuite.TLS_AES_128_GCM_SHA256,
        TlsCipherSuite.TLS_CHACHA20_POLY1305_SHA256,
        TlsCipherSuite.TLS_ECDHE_ECDSA_WITH_AES_256_GCM_SHA384,
        TlsCipherSuite.TLS_ECDHE_ECDSA_WITH_AES_128_GCM_SHA256,
        TlsCipherSuite.TLS_ECDHE_RSA_WITH_AES_256_GCM_SHA384,
        TlsCipherSuite.TLS_ECDHE_RSA_WITH_AES_128_GCM_SHA256,
        TlsCipherSuite.TLS_ECDHE_ECDSA_WITH_CHACHA20_POLY1305_SHA256,
        TlsCipherSuite.TLS_ECDHE_RSA_WITH_CHACHA20_POLY1305_SHA256,
        TlsCipherSuite.TLS_DHE_RSA_WITH_AES_256_GCM_SHA384,
        TlsCipherSuite.TLS_DHE_RSA_WITH_AES_128_GCM_SHA256,
        TlsCipherSuite.TLS_RSA_WITH_AES_256_GCM_SHA384,
        TlsCipherSuite.TLS_RSA_WITH_AES_128_GCM_SHA256
    ];

    private static async ValueTask<Stream> ConnectIpv4Async(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            var addresses = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, AddressFamily.InterNetwork, ct).ConfigureAwait(false);
            await socket.ConnectAsync(addresses, context.DnsEndPoint.Port, ct).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>
    /// True once every call goes on a new connection: from the start when the connection settings say so, else after
    /// the first connection that broke.
    /// </summary>
    public bool FreshConnections { get; private set; }

    /// <summary>The address of one call, key included: never to be written anywhere.</summary>
    public static Uri Address(Uri baseUrl, string key, string operation, IReadOnlyList<KeyValuePair<string, string>> query)
    {
        var address = new StringBuilder(operation).Append("?crtfc_key=").Append(Uri.EscapeDataString(key));
        foreach (var (name, value) in query)
        {
            address.Append('&').Append(name).Append('=').Append(Uri.EscapeDataString(value));
        }

        return new Uri(baseUrl, address.ToString());
    }

    /// <summary>One request as this client sends it.</summary>
    public static HttpRequestMessage Request(Uri address, DartConnection connection, bool freshConnection)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, address);
        request.Headers.TryAddWithoutValidation("User-Agent", connection.UserAgent);
        if (freshConnection || !connection.KeepAlive)
        {
            request.Headers.ConnectionClose = true;
        }

        return request;
    }

    /// <summary>Calls actually sent by this client (each attempt counts).</summary>
    public int Calls { get; private set; }

    /// <summary>GET <c>&lt;base&gt;/&lt;operation&gt;?crtfc_key=…&amp;…</c>, e.g. <c>company.json</c> with <c>corp_code</c>.</summary>
    public async Task<DartAnswer> GetAsync(string operation, IReadOnlyList<KeyValuePair<string, string>> query, CancellationToken ct)
    {
        string? lastProblem = null;
        for (var attempt = 0; attempt <= RetryDelays.Length; attempt++)
        {
            if (attempt > 0)
            {
                await _delay(RetryDelays[attempt - 1], ct).ConfigureAwait(false);
            }

            if (!_budget.Take(MfApi.Dart))
            {
                return new DartAnswer(DartOutcome.NoShareLeft);
            }

            var (answer, retry, connectionError) = await SendOnceAsync(operation, query, ct).ConfigureAwait(false);
            _connectionErrorsInARow = connectionError ? _connectionErrorsInARow + 1 : 0;
            if (_connectionErrorsInARow >= SwitchToCurlAfter && _curlFallback is { } fallback)
            {
                SwitchToCurl(fallback);
            }

            if (!retry)
            {
                _failuresInARow = 0;
                return answer;
            }

            lastProblem = answer.Message;
            if (++_failuresInARow >= GiveUpAfter)
            {
                return new DartAnswer(DartOutcome.GaveUp, Message: lastProblem);
            }
        }

        return new DartAnswer(DartOutcome.Failed, Message: lastProblem);
    }

    private void SwitchToCurl(Func<HttpMessageHandler> fallback)
    {
        _curlFallback = null;
        _connectionErrorsInARow = 0;
        var old = _client;
        _client = new HttpClient(fallback(), disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
        old.Dispose();
        UsesCurl = true;
        _log?.Invoke($"DART: .NET 연결이 {SwitchToCurlAfter}번 잇달아 끊겨 curl 로 바꿔 계속합니다 " +
                     "(설정 \"mfHistoryDartConnection\": {\"client\": \"curl\"} 이면 처음부터 curl, \"dotnet\" 이면 바꾸지 않음).");
    }

    private async Task<(DartAnswer Answer, bool Retry, bool ConnectionError)> SendOnceAsync(
        string operation,
        IReadOnlyList<KeyValuePair<string, string>> query,
        CancellationToken ct)
    {
        if (_lastStart is { } last)
        {
            var wait = Spacing - (_time.GetUtcNow() - last);
            if (wait > TimeSpan.Zero)
            {
                await _delay(wait, ct).ConfigureAwait(false);
            }
        }

        _lastStart = _time.GetUtcNow();
        Calls++;
        using var request = Request(Address(_baseUrl, _key, operation, query), _connection, FreshConnections);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(RequestTimeout);
        HttpResponseMessage? response = null;
        byte[] body;
        try
        {
            response = await _client.SendAsync(request, timeout.Token).ConfigureAwait(false);
            body = await response.Content.ReadAsByteArrayAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (Exception) when (LetGo(response))
        {
            throw; // never: LetGo returns false, so the handlers below run with the response let go
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            FreshConnections = true;
            return (new DartAnswer(DartOutcome.Failed, Message: "시간 초과"), true, false);
        }
        catch (HttpRequestException ex) when (ex.HttpRequestError is HttpRequestError.InvalidResponse
                                                  or HttpRequestError.ConfigurationLimitExceeded)
        {
            // The server answered, with something .NET cannot read (a malformed header line, chunk, status line):
            // asking again gets the same. What .NET says names the line.
            return (new DartAnswer(DartOutcome.Unexpected, Message: $"읽을 수 없는 HTTP 응답 ({ex.HttpRequestError}): {ErrorText(ex)}"), false, false);
        }
        catch (HttpRequestException ex)
        {
            FreshConnections = true;
            return (new DartAnswer(DartOutcome.Failed, Message: $"연결 오류 ({ex.HttpRequestError}): {ErrorText(ex)}"), true, true);
        }
        catch (InvalidDataException ex)
        {
            // The body did not decode (e.g. a Content-Encoding that does not match it): asking again gets the same.
            return (new DartAnswer(DartOutcome.Unexpected, Message: $"본문을 풀 수 없음: {ErrorText(ex)}"), false, false);
        }
        catch (IOException ex)
        {
            FreshConnections = true;
            return (new DartAnswer(DartOutcome.Failed, Message: $"연결 오류: {ErrorText(ex)}"), true, true);
        }

        using (response)
        {
            var status = (int)response.StatusCode;
            if (status is 408 or 429 || status >= 500)
            {
                return (new DartAnswer(DartOutcome.Failed, Message: $"HTTP {status} {Describe(body)}"), true, false);
            }

            if (status is >= 300 and < 400)
            {
                // Only the path of where it points: the address could repeat the query, which holds the key.
                var to = response.Headers.Location is { } location
                    ? (location.IsAbsoluteUri ? location.AbsolutePath : location.OriginalString.Split('?')[0])
                    : "(Location 없음)";
                return (new DartAnswer(DartOutcome.Unexpected,
                    Message: $"HTTP {status}, {_redactor.Redact(to)}(으)로 보냄: OpenDART가 요청을 받지 않았습니다 (User-Agent가 없거나 막힌 주소일 때 이렇게 답합니다)"), false, false);
            }

            if (status != 200)
            {
                return (new DartAnswer(DartOutcome.Unexpected, Message: $"HTTP {status} {Describe(body)}"), false, false);
            }

            if (body.Length >= 2 && body[0] == (byte)'P' && body[1] == (byte)'K')
            {
                return (new DartAnswer(DartOutcome.Ok, body), false, false); // corpCode.xml: a zip file
            }

            var (code, _) = StatusOf(body);
            return code switch
            {
                "000" => (new DartAnswer(DartOutcome.Ok, body), false, false),
                "013" => (new DartAnswer(DartOutcome.NoData, body), false, false),
                "014" => (new DartAnswer(DartOutcome.NoFile, body, Describe(body)), false, false),
                "010" or "011" or "012" or "901" => (new DartAnswer(DartOutcome.KeyRefused, Message: Describe(body)), false, false),
                "020" => (new DartAnswer(DartOutcome.LimitReached, Message: Describe(body)), false, false),
                "800" or "900" => (new DartAnswer(DartOutcome.Failed, Message: Describe(body)), true, false),
                null => (new DartAnswer(DartOutcome.Failed,
                    Message: $"zip도 JSON도 XML 상태도 아닌 답 (점검 중일 수 있음; Content-Type {ContentTypeOf(response)}, {body.Length}바이트): {Describe(body)}"), true, false),
                _ => (new DartAnswer(DartOutcome.Unexpected, Message: Describe(body)), false, false)
            };
        }
    }

    /// <summary>
    /// The <c>status</c> and <c>message</c> of an answer: a JSON object (the <c>.json</c> operations) or an XML
    /// <c>&lt;result&gt;</c> (the error answer of <c>corpCode.xml</c>). Null status when neither.
    /// </summary>
    public static (string? Status, string? Message) StatusOf(byte[] body)
    {
        try
        {
            using var json = JsonDocument.Parse(body);
            if (json.RootElement.ValueKind == JsonValueKind.Object)
            {
                var status = json.RootElement.TryGetProperty("status", out var s) ? s.ToString() : null;
                var message = json.RootElement.TryGetProperty("message", out var m) ? m.ToString() : null;
                return (status, message);
            }
        }
        catch (JsonException)
        {
            var text = Encoding.UTF8.GetString(body);
            var status = XmlStatus().Match(text);
            if (status.Success)
            {
                var message = XmlMessage().Match(text);
                return (status.Groups[1].Value, message.Success ? message.Groups[1].Value : null);
            }
        }

        return (null, null);
    }

    private static bool LetGo(IDisposable? disposable)
    {
        disposable?.Dispose();
        return false;
    }

    private static string ContentTypeOf(HttpResponseMessage response) =>
        response.Content.Headers.ContentType?.ToString() ?? "없음";

    /// <summary>What an exception and the ones inside it say, one line, with the key taken out.</summary>
    private string ErrorText(Exception ex) => ErrorText(ex, _redactor);

    /// <summary>What an exception and the ones inside it say, one line, with the secrets taken out.</summary>
    public static string ErrorText(Exception ex, SecretRedactor redactor)
    {
        var parts = new List<string>();
        for (var e = ex; e is not null; e = e.InnerException)
        {
            if (!parts.Contains(e.Message, StringComparer.Ordinal))
            {
                parts.Add(e.Message);
            }
        }

        var text = redactor.Redact(string.Join(" ← ", parts)).ReplaceLineEndings(" ").Trim();
        return text.Length <= 300 ? text : text[..300] + "…";
    }

    /// <summary>The answer's status and message if it has them, else its first characters, with the key taken out first.</summary>
    private string Describe(byte[] body)
    {
        var (status, message) = StatusOf(body);
        var text = status is not null
            ? $"status={status} message={message}"
            : Encoding.UTF8.GetString(body);
        text = _redactor.Redact(text).ReplaceLineEndings(" ").Trim();
        return text.Length <= 160 ? text : text[..160] + "…";
    }

    [GeneratedRegex(@"<status>\s*(\w+)\s*</status>", RegexOptions.CultureInvariant)]
    private static partial Regex XmlStatus();

    [GeneratedRegex(@"<message>\s*([^<]*)</message>", RegexOptions.CultureInvariant)]
    private static partial Regex XmlMessage();

    public void Dispose() => _client.Dispose();

    /// <summary>Formats a day as DART wants it (<c>YYYYMMDD</c>).</summary>
    public static string Day(DateOnly day) => day.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
}
