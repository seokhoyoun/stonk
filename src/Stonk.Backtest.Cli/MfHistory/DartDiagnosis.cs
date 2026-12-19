using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace Stonk.Backtest.Cli.MfHistory;

/// <summary>
/// <c>mf-history diag dart</c> (issue #56): calls OpenDART's <c>company.json</c> once in each of several ways and
/// prints one line per way: the HTTP status and DART status, or the exception's kind and what it says, and how long
/// it took. Each call is taken from today's share like any other. The key is in the address only and every line
/// passes through the redactor. The way that goes through when the default does not names the setting to write.
/// <para>
/// Every way goes through the proxy the tool chose (<see cref="OutboundProxy"/>), the curl way too (given to curl
/// explicitly), except "프록시 안 씀". When the proxy is an HTTP one, one more line shows what it answers to a bare
/// <c>CONNECT</c> (its first line, or that it closed without one), and, after a 200, whether a TLS handshake and a
/// GET without the key go through that tunnel (<see cref="ProxyTunnelProbe"/>); the proxy's address is not printed.
/// </para>
/// </summary>
/// <param name="handler">Tests: the handler every .NET way uses. Null: a real one per way.</param>
/// <param name="curl">Makes the curl way's handler; null: curl is not there and the curl way is skipped.</param>
/// <param name="proxy">The tool's proxy (null: none or unreadable), for the CONNECT line.</param>
public sealed class DartDiagnosis(
    Uri baseUrl,
    string key,
    DailyBudget budget,
    SecretRedactor redactor,
    TextWriter output,
    HttpMessageHandler? handler,
    Func<DartConnection, HttpMessageHandler>? curl = null,
    OutboundProxy? proxy = null)
{
    /// <summary>The company asked about: 삼성전자, which any key may ask about. The answer is not kept.</summary>
    public const string ProbeCorpCode = "00126380";

    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    /// <summary>One way of calling, and the setting that makes fetch call that way (null: none, only for looking).</summary>
    public sealed record Way(string Name, DartConnection Connection, string? Setting, Version? HttpVersion = null, bool Twice = false);

    public static IReadOnlyList<Way> Ways(DartConnection configured, bool proxyInUse, bool curlThere = false)
    {
        var asConfigured = configured;
        configured = configured with { Client = configured.UsesCurl ? null : configured.Client };
        var ways = new List<Way>
        {
            new("지금 설정 그대로", asConfigured, null),
            new("HTTP/1.1 고정", configured, null, HttpVersion.Version11),
            new("HTTP/2 시도", configured, null, HttpVersion.Version20),
            new("연결 재사용 끔 (Connection: close)", configured with { KeepAlive = false }, "\"keepAlive\": false"),
            new("같은 연결로 두 번", configured with { KeepAlive = true }, null, Twice: true),
            new("TLS 1.2만", configured with { Tls = "1.2" }, "\"tls\": \"1.2\""),
            new("TLS 1.3만", configured with { Tls = "1.3" }, "\"tls\": \"1.3\""),
            new("IPv4만", configured with { Ipv4Only = true }, "\"ipv4Only\": true"),
            new("압축 요청 안 함 (Accept-Encoding 없음)", configured with { Compression = false }, "\"compression\": false"),
            new("User-Agent curl 꼴", configured with { UserAgent = "curl/8.5.0" }, "\"userAgent\": \"curl/8.5.0\"")
        };
        if (curlThere)
        {
            ways.Add(new Way("curl 로 부름", configured with { Client = DartConnection.Curl }, "\"client\": \"curl\""));
        }

        if (OperatingSystem.IsLinux())
        {
            ways.Add(new Way("암호 묶음 .NET 기본 (리눅스, 넓히기 전)", configured with { WideCiphers = false }, null));
        }

        if (proxyInUse)
        {
            ways.Add(new Way("프록시 안 씀 (직접)", configured with { UseProxy = false }, null));
        }

        return ways;
    }

    /// <summary>Calls needed for <paramref name="ways"/>.</summary>
    public static int CallsFor(IReadOnlyList<Way> ways) => ways.Sum(w => w.Twice ? 2 : 1);

    /// <summary>Runs every way; 0 when the configured way went through, 1 when it did not.</summary>
    public async Task<int> RunAsync(DartConnection configured, bool proxyInUse, CancellationToken ct)
    {
        var ways = Ways(configured, proxyInUse, curl is not null);
        var curlVersion = curl is null ? null : await CurlVersionAsync(configured, ct).ConfigureAwait(false);
        output.WriteLine($"실행 환경: {RuntimeInformation.OSDescription.Trim()}, {RuntimeInformation.FrameworkDescription}{TlsLibrary()}, " +
                         (curl is null ? "curl 없음 (curl 방식은 건너뜁니다)" : curlVersion ?? "curl 있음 (판을 읽지 못함)"));
        output.WriteLine("DART 연결 설정: " + (configured.Describe() is { Length: > 0 } d ? d : "기본") + $" (User-Agent {configured.UserAgent})");
        output.WriteLine($"company.json 을 {ways.Count}가지 방식으로 부릅니다: {CallsFor(ways)}건, 오늘 몫에서 뺍니다 (남은 몫 {budget.Remaining(MfApi.Dart):N0}건). 키는 가립니다.");
        if (!proxyInUse)
        {
            output.WriteLine("  (프록시 변수가 없어 '프록시 안 씀'은 '지금 설정 그대로'와 같으므로 건너뜁니다.)");
        }

        await ProbeProxyAsync(ct).ConfigureAwait(false);
        var through = new List<Way>();
        var defaultThrough = false;
        for (var i = 0; i < ways.Count; i++)
        {
            var way = ways[i];
            var results = await TryAsync(way, ct).ConfigureAwait(false);
            if (results is null)
            {
                output.WriteLine($"  [{i + 1}] {way.Name}: 오늘 몫이 남지 않아 부르지 않았습니다. 여기서 멈춥니다.");
                break;
            }

            for (var r = 0; r < results.Count; r++)
            {
                var label = way.Twice ? $"{way.Name} ({r + 1}번째)" : way.Name;
                output.WriteLine($"  [{i + 1}] {label}: {results[r].Text}");
            }

            if (results.All(x => x.ReachedDart))
            {
                through.Add(way);
                defaultThrough |= i == 0;
            }
        }

        output.WriteLine();
        if (defaultThrough)
        {
            output.WriteLine("결과: 지금 설정으로 DART에 닿습니다 (HTTP 200과 DART status가 온 줄). fetch 가 실패하면 그 출력을 #56에 붙여 주십시오.");
            return BacktestCommandLine.ExitOk;
        }

        if (through.FirstOrDefault(w => w.Setting is not null) is { } fix)
        {
            output.WriteLine($"결과: 지금 설정으로는 닿지 않고 '{fix.Name}'으로는 닿습니다. 설정 파일에 " +
                             $"\"mfHistoryDartConnection\": {{{fix.Setting}}} 를 적고 fetch 를 다시 돌려 주십시오." +
                             (fix.Connection.UsesCurl && OperatingSystem.IsLinux()
                                 ? $" (적지 않아도 리눅스에서는 .NET 호출이 {DartClient.SwitchToCurlAfter}번 잇달아 끊기면 fetch 가 curl 로 바꿉니다.)"
                                 : string.Empty));
        }
        else if (through.Count > 0)
        {
            output.WriteLine("결과: 지금 설정으로는 닿지 않고 다음 방식으로만 닿습니다: " + string.Join(", ", through.Select(w => w.Name)) +
                             ". 이 출력을 #56에 붙여 주십시오.");
        }
        else
        {
            output.WriteLine("결과: 어느 방식으로도 닿지 않습니다. 이 PC의 .NET 연결이 DART까지 가지 못합니다. " +
                             "같은 때 curl 로 company.json 을 부른 결과(상태 줄만)와 함께 이 출력을 #56에 붙여 주십시오.");
        }

        return BacktestCommandLine.ExitFailed;
    }

    private sealed record Result(bool ReachedDart, string Text);

    /// <summary>The way's call (two for <see cref="Way.Twice"/>, on one client), or null when today's share is used up.</summary>
    private async Task<List<Result>?> TryAsync(Way way, CancellationToken ct)
    {
        if (way.Connection.UsesCurl && curl is null)
        {
            return [new Result(false, "curl 을 찾지 못해 부르지 않았습니다 (PATH)")];
        }

        var useCurl = way.Connection.UsesCurl;
        var ownHandler = useCurl || handler is null;
        using var client = new HttpClient(
            useCurl ? curl!(way.Connection) : handler ?? DartClient.CreateHandler(way.Connection),
            disposeHandler: ownHandler)
        {
            Timeout = System.Threading.Timeout.InfiniteTimeSpan
        };
        var results = new List<Result>();
        for (var n = 0; n < (way.Twice ? 2 : 1); n++)
        {
            if (!budget.Take(MfApi.Dart))
            {
                return results.Count == 0 ? null : results;
            }

            results.Add(await CallAsync(client, way, ct).ConfigureAwait(false));
        }

        return results;
    }

    private async Task<Result> CallAsync(HttpClient client, Way way, CancellationToken ct)
    {
        var address = DartClient.Address(baseUrl, key, "company.json", [new("corp_code", ProbeCorpCode)]);
        using var request = DartClient.Request(address, way.Connection, freshConnection: false);
        if (way.HttpVersion is { } version)
        {
            request.Version = version;
            request.VersionPolicy = version == HttpVersion.Version11
                ? HttpVersionPolicy.RequestVersionExact
                : HttpVersionPolicy.RequestVersionOrLower;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(Timeout);
        var watch = Stopwatch.StartNew();
        try
        {
            using var response = await client.SendAsync(request, timeout.Token).ConfigureAwait(false);
            var body = await response.Content.ReadAsByteArrayAsync(timeout.Token).ConfigureAwait(false);
            var took = Took(watch);
            var status = (int)response.StatusCode;
            var text = new StringBuilder($"HTTP {status}");
            if (response.Version != HttpVersion.Version11)
            {
                text.Append(CultureInfo.InvariantCulture, $" (HTTP/{response.Version})");
            }

            if (response.Headers.Location is { } location)
            {
                text.Append(", ").Append(location.IsAbsoluteUri ? location.AbsolutePath : location.OriginalString.Split('?')[0]).Append("(으)로 보냄");
            }

            var (dartStatus, message) = DartClient.StatusOf(body);
            if (dartStatus is not null)
            {
                text.Append($", status={dartStatus} {message}");
            }
            else
            {
                text.Append($", DART 답이 아님 ({body.Length}바이트)");
            }

            return new Result(status == 200 && dartStatus is not null, Clean(text.Append(' ').Append(took).ToString()));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new Result(false, $"시간 초과 ({Timeout.TotalSeconds:0}초) {Took(watch)}");
        }
        catch (CurlNotFoundException ex)
        {
            return new Result(false, Clean($"curl 을 실행하지 못함: {DartClient.ErrorText(ex, redactor)} {Took(watch)}"));
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or System.Security.Authentication.AuthenticationException or InvalidDataException)
        {
            var kind = ex is HttpRequestException h ? $"{ex.GetType().Name}({h.HttpRequestError})" : ex.GetType().Name;
            var inner = ex;
            while (inner.InnerException is not null)
            {
                inner = inner.InnerException;
            }

            if (!ReferenceEquals(inner, ex))
            {
                kind += inner is System.Net.Sockets.SocketException s ? $" ← SocketException({s.SocketErrorCode})" : " ← " + inner.GetType().Name;
            }

            return new Result(false, Clean($"{kind}: {DartClient.ErrorText(ex, redactor)} {Took(watch)}"));
        }
    }

    private async Task<string?> CurlVersionAsync(DartConnection configured, CancellationToken ct)
    {
        using var probe = curl!(configured with { Client = DartConnection.Curl });
        return probe is CurlHandler real ? await real.VersionAsync(ct).ConfigureAwait(false) : "curl (시험용)";
    }

    /// <summary>The CONNECT line (see the class comment); one line, nothing taken from today's share.</summary>
    private async Task ProbeProxyAsync(CancellationToken ct)
    {
        var target = new Uri(baseUrl, "company.json");
        var entry = proxy?.For(target);
        if (entry is null)
        {
            return;
        }

        if (entry.Kind != "http")
        {
            output.WriteLine($"  [프록시] {entry.Kind} 프록시라 CONNECT 시험은 건너뜁니다 (아래 줄들은 모두 이 프록시를 지납니다).");
            return;
        }

        var result = await ProxyTunnelProbe.RunAsync(entry.Address, target, ProxyTunnelProbe.Timeout, ct).ConfigureAwait(false);
        output.WriteLine(Clean("  [프록시] " + result));
    }

    private static string Took(Stopwatch watch) => string.Create(CultureInfo.InvariantCulture, $"({watch.ElapsedMilliseconds}ms)");

    private string Clean(string text) => redactor.Redact(text).ReplaceLineEndings(" ");

    /// <summary>The OpenSSL .NET uses, on Linux and macOS (empty on Windows, where it is SChannel).</summary>
    private static string TlsLibrary()
    {
        if (OperatingSystem.IsWindows())
        {
            return ", TLS: SChannel";
        }

        try
        {
            var v = SafeEvpPKeyHandle.OpenSslVersion;
            return string.Create(CultureInfo.InvariantCulture, $", OpenSSL {(v >> 28) & 0xF}.{(v >> 20) & 0xFF}.{(v >> 4) & 0xFF}");
        }
        catch (Exception ex) when (ex is PlatformNotSupportedException or TypeInitializationException or DllNotFoundException)
        {
            return string.Empty;
        }
    }
}
