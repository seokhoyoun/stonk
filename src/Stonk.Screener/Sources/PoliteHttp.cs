using System.Collections.Concurrent;
using System.Net;

namespace Stonk.Screener.Sources;

/// <summary>A page that answered 200: its text and the cookies it set (name=value).</summary>
public sealed record HttpText(string Body, IReadOnlyList<string> Cookies);

/// <summary>
/// A careful HTTP client for the three sites, which are unofficial pages:
/// <list type="bullet">
/// <item>only the four known hosts; anything else (a broker, any other address) throws;</item>
/// <item>per host at most <see cref="PerHostConcurrency"/> requests at a time, and a gap of at
/// least <see cref="PerHostSpacing"/> between the starts of two requests;</item>
/// <item>a timeout per request, and retries with growing back-off (and the site's own
/// Retry-After) on timeouts, network errors, 408, 429 and 5xx; never on other answers;</item>
/// <item>a plain, generic User-Agent with no name or address in it;</item>
/// <item>after <see cref="HostGiveUpAfter"/> failures in a row a host is left alone for the
/// rest of the run, so a site that blocks this server is not hammered.</item>
/// </list>
/// </summary>
public sealed class PoliteHttp : IDisposable
{
    public const string UserAgent = "Mozilla/5.0 (X11; Linux x86_64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0 Safari/537.36";

    public const int PerHostConcurrency = 2;
    public static readonly TimeSpan PerHostSpacing = TimeSpan.FromMilliseconds(300);
    public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(20);
    public const int MaxAttempts = 4;
    public const int HostGiveUpAfter = 20;

    public static readonly IReadOnlySet<string> AllowedHosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "m.stock.naver.com",
        "navercomp.wisereport.co.kr",
        "finance.daum.net",
        "query1.finance.yahoo.com"
    };

    private readonly HttpClient _client;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly TimeProvider _time;
    private readonly ConcurrentDictionary<string, HostState> _hosts = new(StringComparer.OrdinalIgnoreCase);

    public PoliteHttp(HttpMessageHandler? handler = null, Func<TimeSpan, CancellationToken, Task>? delay = null, TimeProvider? time = null)
    {
        handler ??= new SocketsHttpHandler
        {
            UseCookies = false,
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            ConnectTimeout = TimeSpan.FromSeconds(10)
        };
        _client = new HttpClient(handler, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
        _delay = delay ?? ((t, ct) => Task.Delay(t, ct));
        _time = time ?? TimeProvider.System;
    }

    /// <summary>Requests per host so far: (sent, failed after all retries).</summary>
    public IReadOnlyDictionary<string, (int Requests, int Failures)> Counts
        => _hosts.ToDictionary(kv => kv.Key, kv => (kv.Value.Requests, kv.Value.Failures), StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// GET <paramref name="uri"/>. Returns the text of a 200 answer, or null when the page
    /// could not be had (after retries where they make sense). Throws only for a host that
    /// is not allowed, or when <paramref name="ct"/> is cancelled.
    /// </summary>
    public async Task<HttpText?> GetAsync(Uri uri, IReadOnlyDictionary<string, string>? headers, CancellationToken ct)
    {
        if (!uri.IsAbsoluteUri || uri.Scheme != Uri.UriSchemeHttps || !AllowedHosts.Contains(uri.Host))
        {
            throw new InvalidOperationException($"The screener may only call its four sources over https; refused {uri.Host}.");
        }

        var host = _hosts.GetOrAdd(uri.Host, _ => new HostState());
        if (host.GaveUp)
        {
            return null;
        }

        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            TimeSpan? retryAfter = null;
            await host.Gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await WaitForTurnAsync(host, ct).ConfigureAwait(false);
                Interlocked.Increment(ref host.Requests);
                using var request = new HttpRequestMessage(HttpMethod.Get, uri);
                request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
                request.Headers.TryAddWithoutValidation("Accept", "application/json, text/html;q=0.9, */*;q=0.8");
                request.Headers.TryAddWithoutValidation("Accept-Language", "ko-KR,ko;q=0.9,en;q=0.5");
                if (headers is not null)
                {
                    foreach (var (name, value) in headers)
                    {
                        request.Headers.TryAddWithoutValidation(name, value);
                    }
                }

                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(RequestTimeout);
                using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseContentRead, timeout.Token)
                    .ConfigureAwait(false);
                if (response.StatusCode == HttpStatusCode.OK)
                {
                    var body = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
                    var cookies = response.Headers.TryGetValues("Set-Cookie", out var set)
                        ? set.Select(c => c.Split(';', 2)[0].Trim()).Where(c => c.Contains('=')).ToList()
                        : [];
                    Interlocked.Exchange(ref host.FailuresInARow, 0);
                    return new HttpText(body, cookies);
                }

                if (!IsWorthRetrying(response.StatusCode))
                {
                    break;
                }

                retryAfter = response.Headers.RetryAfter?.Delta;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // Our own per-request timeout: worth another try.
            }
            catch (HttpRequestException)
            {
                // Network trouble: worth another try.
            }
            finally
            {
                host.Gate.Release();
            }

            if (attempt < MaxAttempts)
            {
                var backOff = TimeSpan.FromSeconds(Math.Pow(2, attempt)) + TimeSpan.FromMilliseconds(Random.Shared.Next(0, 500));
                if (retryAfter is { } ra && ra > backOff)
                {
                    backOff = ra > TimeSpan.FromSeconds(30) ? TimeSpan.FromSeconds(30) : ra;
                }

                await _delay(backOff, ct).ConfigureAwait(false);
            }
        }

        Interlocked.Increment(ref host.Failures);
        if (Interlocked.Increment(ref host.FailuresInARow) >= HostGiveUpAfter)
        {
            host.GaveUp = true;
        }

        return null;
    }

    public void Dispose() => _client.Dispose();

    private static bool IsWorthRetrying(HttpStatusCode status)
        => status is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests || (int)status >= 500;

    private async Task WaitForTurnAsync(HostState host, CancellationToken ct)
    {
        TimeSpan wait;
        lock (host)
        {
            var now = _time.GetUtcNow();
            var start = host.NextStart > now ? host.NextStart : now;
            host.NextStart = start + PerHostSpacing;
            wait = start - now;
        }

        if (wait > TimeSpan.Zero)
        {
            await _delay(wait, ct).ConfigureAwait(false);
        }
    }

    private sealed class HostState
    {
        public readonly SemaphoreSlim Gate = new(PerHostConcurrency, PerHostConcurrency);
        public DateTimeOffset NextStart = DateTimeOffset.MinValue;
        public int Requests;
        public int Failures;
        public int FailuresInARow;
        public volatile bool GaveUp;
    }
}
