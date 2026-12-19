using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;

namespace Stonk.Backtest.Cli.MfHistory;

/// <summary>curl is not there (not on the PATH, or the program named cannot be started).</summary>
public sealed class CurlNotFoundException(string program, Exception? inner = null)
    : InvalidOperationException(
        $"curl 을 실행하지 못했습니다 ('{program}'). curl 을 설치하거나(우분투: sudo apt install curl), " +
        "설정의 \"mfHistoryDartConnection\" 에서 \"client\": \"curl\" 을 빼 주십시오.",
        inner);

/// <summary>
/// Sends a GET through a <c>curl</c> child process instead of .NET's own connection (issue #56: on a Linux PC whose
/// only way out is an HTTP proxy, every .NET call to OpenDART ended early while curl's went through the same proxy).
/// Whatever is known about the call goes to curl on its standard input (<c>curl -K -</c>), so the address, which holds
/// the key, is never on the command line (where <c>ps</c> shows it) and never in a file. The proxy is the one the tool
/// itself chose from <c>HTTPS_PROXY</c>/<c>ALL_PROXY</c>/<c>NO_PROXY</c> (<see cref="OutboundProxy"/>), given to curl
/// explicitly (<c>proxy</c>, <c>proxy-user</c>, or <c>noproxy "*"</c> for direct), so the tool's proxy line and curl
/// agree and curl does not read the variables its own way; a SOCKS5 proxy is <c>socks5h</c> for curl, so the proxy
/// looks the host up, as with .NET. The answer comes back as an ordinary <see cref="HttpResponseMessage"/>, so
/// <see cref="DartClient"/> reads status, body, retries and today's share exactly as on the .NET path; a curl
/// failure becomes the exception .NET would have thrown for it (<see cref="HttpRequestException"/> with its kind,
/// <see cref="OperationCanceledException"/> for a timeout, <see cref="InvalidDataException"/> for a body that does
/// not decode).
/// </summary>
/// <param name="connection">TLS version, IPv4, compression and proxy use; the headers come from the request.</param>
/// <param name="proxy">The tool's proxy (null: the variables could not be read; curl is then left to them).</param>
/// <param name="program">The curl to run (tests give a stand-in).</param>
/// <param name="leadingArguments">Put before <c>-K -</c> (tests: the script a shell runs).</param>
public sealed class CurlHandler(
    DartConnection connection,
    OutboundProxy? proxy,
    string program = CurlHandler.DefaultProgram,
    IReadOnlyList<string>? leadingArguments = null)
    : HttpMessageHandler
{
    public const string DefaultProgram = "curl";

    public static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(10);

    public string Program => program;

    /// <summary>The tool's proxy from the process's environment variables, or null when they cannot be read.</summary>
    public static OutboundProxy? ProxyFromEnvironment(Func<string, string?> getEnvironmentVariable)
    {
        try
        {
            return OutboundProxy.FromEnvironment(getEnvironmentVariable);
        }
        catch (OutboundProxyException)
        {
            return null;
        }
    }

    /// <summary>The full path of <paramref name="name"/> on the PATH (or itself when it is a path that exists), else null.</summary>
    public static string? Find(string name = DefaultProgram)
    {
        if (name.Contains(Path.DirectorySeparatorChar) || name.Contains(Path.AltDirectorySeparatorChar))
        {
            return File.Exists(name) ? Path.GetFullPath(name) : null;
        }

        var extensions = OperatingSystem.IsWindows() ? new[] { ".exe", ".cmd", ".bat", string.Empty } : [string.Empty];
        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var extension in extensions)
            {
                var path = Path.Combine(directory.Trim('"'), name + extension);
                if (File.Exists(path))
                {
                    return path;
                }
            }
        }

        return null;
    }

    /// <summary>The first line of <c>curl --version</c> cut to its first two words (e.g. <c>curl 8.5.0</c>), or null.</summary>
    public async Task<string?> VersionAsync(CancellationToken ct)
    {
        try
        {
            var info = StartInfo();
            info.ArgumentList.Add("--version");
            using var process = Process.Start(info);
            if (process is null)
            {
                return null;
            }

            process.StandardInput.Close();
            var text = await process.StandardOutput.ReadToEndAsync(ct).ConfigureAwait(false);
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
            var words = text.Split('\n')[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            return process.ExitCode == 0 && words.Length >= 2 ? words[0] + " " + words[1] : null;
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException)
        {
            return null;
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.Method != HttpMethod.Get || request.RequestUri is not { IsAbsoluteUri: true } address)
        {
            throw new NotSupportedException("CurlHandler sends absolute GETs only.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        var headerFile = Path.Combine(Path.GetTempPath(), $"stonk-curl-{Guid.NewGuid():N}.headers");
        try
        {
            var info = StartInfo();
            info.ArgumentList.Add("-K");
            info.ArgumentList.Add("-");
            Process process;
            try
            {
                process = Process.Start(info) ?? throw new Win32Exception("could not start");
            }
            catch (Win32Exception ex)
            {
                throw new CurlNotFoundException(program, ex);
            }

            using (process)
            {
                using var kill = cancellationToken.Register(() =>
                {
                    try
                    {
                        process.Kill(entireProcessTree: true);
                    }
                    catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
                    {
                        // already gone
                    }
                });
                var body = new MemoryStream();
                var reading = process.StandardOutput.BaseStream.CopyToAsync(body, CancellationToken.None);
                var errors = process.StandardError.ReadToEndAsync(CancellationToken.None);
                try
                {
                    await process.StandardInput.WriteAsync(Config(request, address, headerFile).AsMemory(), CancellationToken.None).ConfigureAwait(false);
                    process.StandardInput.Close();
                }
                catch (IOException)
                {
                    // curl stopped before reading all of it; its exit code says why
                }

                await Task.WhenAll(reading, errors).ConfigureAwait(false);
                await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                if (process.ExitCode != 0)
                {
                    throw Failure(process.ExitCode, errors.Result);
                }

                return Response(request, headerFile, body.ToArray());
            }
        }
        finally
        {
            try
            {
                File.Delete(headerFile);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // a leftover file of response headers holds nothing secret
            }
        }
    }

    private ProcessStartInfo StartInfo()
    {
        var info = new ProcessStartInfo(program)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var argument in leadingArguments ?? [])
        {
            info.ArgumentList.Add(argument);
        }

        return info;
    }

    /// <summary>The curl config (<c>-K -</c>) for one call. Holds the address, key included: only ever written to curl's standard input.</summary>
    public string Config(HttpRequestMessage request, Uri address, string headerFile)
    {
        var config = new StringBuilder();
        void Line(string name, string? value = null) =>
            config.Append(name).Append(value is null ? string.Empty : " = " + Quote(value)).Append('\n');

        Line("url", address.AbsoluteUri);
        Line("silent");
        Line("show-error");
        Line("dump-header", headerFile);
        Line("connect-timeout", ConnectTimeout.TotalSeconds.ToString(CultureInfo.InvariantCulture));
        Line(request.Version >= HttpVersion.Version20 ? "http2" : "http1.1");
        if (connection.Compression)
        {
            Line("compressed");
        }

        if (connection.Tls == "1.2")
        {
            Line("tlsv1.2");
            Line("tls-max", "1.2");
        }
        else if (connection.Tls == "1.3")
        {
            Line("tlsv1.3");
        }

        if (connection.Ipv4Only)
        {
            Line("ipv4");
        }

        var through = connection.UseProxy ? proxy?.For(address) : null;
        if (through is not null)
        {
            var kind = through.Kind == "socks5" ? "socks5h" : through.Kind;
            Line("proxy", $"{kind}://{through.Address.Authority}");
            if (through.Credential is { } credential)
            {
                Line("proxy-user", credential.UserName + ":" + credential.Password);
            }
        }
        else if (!connection.UseProxy || proxy is not null)
        {
            Line("noproxy", "*");
        }

        foreach (var (name, values) in request.Headers)
        {
            Line("header", $"{name}: {string.Join(", ", values)}");
        }

        return config.ToString();
    }

    private static string Quote(string value)
    {
        if (value.Any(c => c is '\r' or '\n'))
        {
            throw new ArgumentException("A curl config value cannot hold a line break.", nameof(value));
        }

        return "\"" + value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";
    }

    /// <summary>The last header block curl wrote (a proxy's <c>CONNECT</c> answer and any 1xx come before it) and the body.</summary>
    private HttpResponseMessage Response(HttpRequestMessage request, string headerFile, byte[] body)
    {
        var text = File.Exists(headerFile) ? File.ReadAllText(headerFile, Encoding.Latin1) : string.Empty;
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var start = Array.FindLastIndex(lines, l => l.StartsWith("HTTP/", StringComparison.Ordinal));
        if (start < 0)
        {
            throw new HttpRequestException(HttpRequestError.InvalidResponse, "curl: 응답 머리가 없습니다 (상태 줄을 읽지 못함).");
        }

        var status = lines[start].Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
        if (status.Length < 2 || !int.TryParse(status[1], NumberStyles.None, CultureInfo.InvariantCulture, out var code) || code is < 100 or > 999)
        {
            throw new HttpRequestException(HttpRequestError.InvalidResponse, "curl: 읽을 수 없는 상태 줄: " + lines[start]);
        }

        var response = new HttpResponseMessage((HttpStatusCode)code)
        {
            RequestMessage = request,
            ReasonPhrase = status.Length > 2 ? status[2] : null,
            Version = status[0] switch
            {
                "HTTP/2" or "HTTP/2.0" => HttpVersion.Version20,
                "HTTP/1.0" => HttpVersion.Version10,
                "HTTP/3" => HttpVersion.Version30,
                _ => HttpVersion.Version11
            },
            Content = new ByteArrayContent(body)
        };
        for (var i = start + 1; i < lines.Length && lines[i].Length > 0; i++)
        {
            var colon = lines[i].IndexOf(':');
            if (colon <= 0)
            {
                continue;
            }

            var name = lines[i][..colon].Trim();
            var value = lines[i][(colon + 1)..].Trim();
            // curl already took the body apart (--compressed) and the content knows its own length.
            if (name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)
                || (connection.Compression && name.Equals("Content-Encoding", StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            if (!response.Headers.TryAddWithoutValidation(name, value))
            {
                response.Content.Headers.TryAddWithoutValidation(name, value);
            }
        }

        return response;
    }

    /// <summary>curl's exit code as the exception .NET throws for the same trouble (see <c>man curl</c>, EXIT CODES).</summary>
    private static Exception Failure(int exitCode, string error)
    {
        var said = error.ReplaceLineEndings(" ").Trim();
        var message = $"curl 끝 코드 {exitCode}" + (said.Length > 0 ? ": " + (said.Length <= 300 ? said : said[..300] + "…") : string.Empty);
        return exitCode switch
        {
            28 => new TaskCanceledException(message, new TimeoutException(message)),
            61 => new InvalidDataException(message),
            5 or 6 => new HttpRequestException(HttpRequestError.NameResolutionError, message),
            7 or 55 => new HttpRequestException(HttpRequestError.ConnectionError, message),
            8 or 1 or 3 => new HttpRequestException(HttpRequestError.InvalidResponse, message),
            18 or 52 or 56 => new HttpRequestException(HttpRequestError.ResponseEnded, message),
            35 or 51 or 58 or 59 or 60 or 77 or 80 or 83 or 90 or 91 => new HttpRequestException(HttpRequestError.SecureConnectionError, message),
            92 or 16 => new HttpRequestException(HttpRequestError.HttpProtocolError, message),
            97 => new HttpRequestException(HttpRequestError.ProxyTunnelError, message),
            _ => new HttpRequestException(HttpRequestError.Unknown, message)
        };
    }
}
