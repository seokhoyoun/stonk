using System.Diagnostics;
using System.Globalization;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;

namespace Stonk.Backtest.Cli.MfHistory;

/// <summary>
/// One look at an HTTP proxy's tunnel to OpenDART, without the key (issue #56: every .NET call through a proxy ended
/// early while curl's went through, and it was not known at which step). Sends a bare <c>CONNECT host:443</c> and
/// reads the proxy's first line; after a 200, makes a TLS handshake through the tunnel the way <see cref="DartClient"/>
/// does (same versions, same cipher suites on Linux) and sends a GET of the address without its query, reading the
/// first line again. Each step says what came back and how long it took. Nothing is taken from today's share: no key
/// is sent. The proxy's address is never in the result.
/// </summary>
public static class ProxyTunnelProbe
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private const int MaxHeader = 16 * 1024;

    /// <summary>One line: <c>CONNECT → …; TLS → …; GET(키 없이) → …</c>.</summary>
    public static async Task<string> RunAsync(Uri proxyAddress, Uri target, TimeSpan timeout, CancellationToken ct)
    {
        var steps = new List<string>();
        var watch = Stopwatch.StartNew();
        using var tcp = new TcpClient { NoDelay = true };
        try
        {
            using (var connect = Limit(timeout, ct))
            {
                await tcp.ConnectAsync(proxyAddress.Host, proxyAddress.Port, connect.Token).ConfigureAwait(false);
            }

            var stream = tcp.GetStream();
            var authority = $"{target.IdnHost}:{target.Port}";
            var connectRequest = $"CONNECT {authority} HTTP/1.1\r\nHost: {authority}\r\nUser-Agent: {DartClient.UserAgent}\r\n\r\n";
            watch.Restart();
            var answer = await AskAsync(stream, connectRequest, timeout, ct).ConfigureAwait(false);
            steps.Add("CONNECT → " + answer.Text + Took(watch));
            if (answer.Status != 200)
            {
                return Line(steps);
            }

            watch.Restart();
            await using var tls = new SslStream(stream, leaveInnerStreamOpen: true);
            var options = new SslClientAuthenticationOptions
            {
                TargetHost = target.IdnHost,
                EnabledSslProtocols = SslProtocols.None
            };
            if (OperatingSystem.IsLinux())
            {
                options.CipherSuitesPolicy = new CipherSuitesPolicy(DartClient.LinuxCipherSuites);
            }

            try
            {
                using var handshake = Limit(timeout, ct);
                await tls.AuthenticateAsClientAsync(options, handshake.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                steps.Add($"TLS → 시간 초과 ({timeout.TotalSeconds:0}초)" + Took(watch));
                return Line(steps);
            }
            catch (Exception ex) when (ex is AuthenticationException or IOException)
            {
                steps.Add($"TLS → 실패 {Describe(ex)}" + Took(watch));
                return Line(steps);
            }

            steps.Add($"TLS → {tls.SslProtocol} {tls.NegotiatedCipherSuite}" + Took(watch));
            watch.Restart();
            var get = $"GET {target.AbsolutePath} HTTP/1.1\r\nHost: {target.IdnHost}\r\nUser-Agent: {DartClient.UserAgent}\r\nAccept: */*\r\nConnection: close\r\n\r\n";
            var reply = await AskAsync(tls, get, timeout, ct).ConfigureAwait(false);
            steps.Add("GET(키 없이) → " + reply.Text + Took(watch));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            steps.Add($"{(steps.Count == 0 ? "프록시 연결" : "응답")} → 시간 초과 ({timeout.TotalSeconds:0}초)" + Took(watch));
        }
        catch (Exception ex) when (ex is SocketException or IOException)
        {
            steps.Add((steps.Count == 0 ? "프록시 연결 → 못 함 " : "→ 끊김 ") + Describe(ex) + Took(watch));
        }

        return Line(steps);
    }

    private sealed record Answer(int? Status, string Text);

    /// <summary>Sends <paramref name="request"/> and reads the answer's header (up to the blank line), returning its first line.</summary>
    private static async Task<Answer> AskAsync(Stream stream, string request, TimeSpan timeout, CancellationToken ct)
    {
        using var limit = Limit(timeout, ct);
        try
        {
            await stream.WriteAsync(Encoding.ASCII.GetBytes(request), limit.Token).ConfigureAwait(false);
            await stream.FlushAsync(limit.Token).ConfigureAwait(false);
            var header = new List<byte>();
            var one = new byte[1];
            while (header.Count < MaxHeader)
            {
                if (await stream.ReadAsync(one, limit.Token).ConfigureAwait(false) == 0)
                {
                    break;
                }

                header.Add(one[0]);
                if (header.Count >= 4 && header[^4] == '\r' && header[^3] == '\n' && header[^2] == '\r' && header[^1] == '\n')
                {
                    break;
                }
            }

            var text = Encoding.Latin1.GetString(header.ToArray());
            var first = text.Split('\n')[0].Trim();
            if (first.Length == 0)
            {
                return new Answer(null, "응답 없이 닫힘");
            }

            var parts = first.Split(' ', 3);
            int? status = parts.Length >= 2 && int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var code) ? code : null;
            var complete = text.EndsWith("\r\n\r\n", StringComparison.Ordinal);
            return new Answer(status, first + (complete ? string.Empty : " (머리가 끝나기 전에 닫힘)"));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new Answer(null, $"시간 초과 ({timeout.TotalSeconds:0}초)");
        }
        catch (IOException ex)
        {
            return new Answer(null, "응답 없이 끊김 " + Describe(ex));
        }
    }

    private static CancellationTokenSource Limit(TimeSpan timeout, CancellationToken ct)
    {
        var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout);
        return limit;
    }

    private static string Describe(Exception ex)
    {
        var inner = ex;
        while (inner.InnerException is not null)
        {
            inner = inner.InnerException;
        }

        // A socket's message can name the proxy's address (Windows adds it): its error code says enough.
        return inner is SocketException s
            ? $"SocketException({s.SocketErrorCode})"
            : $"{inner.GetType().Name}: {inner.Message}".ReplaceLineEndings(" ");
    }

    private static string Took(Stopwatch watch) => string.Create(CultureInfo.InvariantCulture, $" ({watch.ElapsedMilliseconds}ms)");

    private static string Line(List<string> steps) => "CONNECT 시험 (키 없이, 몫 안 씀): " + string.Join("; ", steps);
}
