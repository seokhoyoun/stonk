using System.Net;

namespace Stonk.Backtest.Cli;

/// <summary>A proxy variable the tool cannot read. The message names the variable, never its value (it may hold a password).</summary>
public sealed class OutboundProxyException(string message) : Exception(message);

/// <summary>
/// The proxy for every outside call of stonk-research (DART, data.go.kr, Naver, the release check), from the usual
/// environment variables (docs/magic-formula-history.md, "프록시"): <c>HTTPS_PROXY</c> for https addresses,
/// <c>HTTP_PROXY</c> for http ones, <c>ALL_PROXY</c> for either when its own is not set, and <c>NO_PROXY</c> for hosts
/// that go direct. The lower-case names win over the upper-case ones, as in curl (on Windows they are the same
/// variable). Kinds: <c>http://</c>, <c>https://</c>, <c>socks4://</c>, <c>socks4a://</c>, <c>socks5://</c> and
/// <c>socks5h://</c> (the same as socks5 here: .NET hands the host name to a SOCKS5 proxy, which looks it up);
/// no kind means http. A user and password in the address go to the proxy as credentials and are kept out of the
/// address .NET sees, so they never show in an error. A value that cannot be read is an error, not a quiet direct
/// connection. .NET reads these variables by itself too, but quietly: an unknown kind (socks5h) or a typo made it
/// connect directly without a word.
/// </summary>
public sealed class OutboundProxy : IWebProxy
{
    public const string Https = "HTTPS_PROXY";
    public const string Http = "HTTP_PROXY";
    public const string All = "ALL_PROXY";
    public const string No = "NO_PROXY";

    private readonly string[] _noProxy;

    private OutboundProxy(Entry? https, Entry? http, string[] noProxy)
    {
        HttpsProxy = https;
        HttpProxy = http;
        _noProxy = noProxy;
        Credentials = new[] { https, http }.Any(e => e?.Credential is not null) ? new ProxyCredentials(this) : null;
    }

    /// <summary>One proxy: its kind (<c>http</c>, <c>https</c>, <c>socks4</c>, <c>socks4a</c>, <c>socks5</c>), its address without user or password, and the variable it came from.</summary>
    public sealed record Entry(string Variable, string Kind, Uri Address, NetworkCredential? Credential);

    /// <summary>The proxy for https addresses (every API this tool calls), or null for direct.</summary>
    public Entry? HttpsProxy { get; }

    /// <summary>The proxy for http addresses, or null for direct.</summary>
    public Entry? HttpProxy { get; }

    /// <summary>True when any proxy variable is set.</summary>
    public bool InUse => HttpsProxy is not null || HttpProxy is not null;

    /// <summary>Proxy user names and passwords, for the redactor.</summary>
    public IEnumerable<string> Secrets =>
        new[] { HttpsProxy, HttpProxy }
            .Select(e => e?.Credential)
            .Where(c => c is not null)
            .SelectMany(c => new[] { c!.UserName, c.Password })
            .Where(s => !string.IsNullOrEmpty(s));

    public ICredentials? Credentials { get; set; }

    /// <summary>Reads the variables through <paramref name="getEnvironmentVariable"/>. Throws <see cref="OutboundProxyException"/> for a value it cannot read.</summary>
    public static OutboundProxy FromEnvironment(Func<string, string?> getEnvironmentVariable)
    {
        ArgumentNullException.ThrowIfNull(getEnvironmentVariable);
        var all = Read(getEnvironmentVariable, All);
        var https = Read(getEnvironmentVariable, Https) ?? all;
        var http = Read(getEnvironmentVariable, Http) ?? all;
        var (_, noProxy) = First(getEnvironmentVariable, No);
        var entries = (noProxy ?? string.Empty)
            .Split([',', ' ', '\t', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(NoProxyHost)
            .Where(e => e.Length > 0)
            .ToArray();
        return new OutboundProxy(https, http, entries);
    }

    /// <summary>
    /// Makes this the proxy of every HttpClient the process creates from now on, when any variable is set. With none
    /// set nothing changes: .NET's own default stays (on Windows, the system proxy if one is configured; else direct).
    /// </summary>
    public void Install()
    {
        if (InUse)
        {
            HttpClient.DefaultProxy = this;
        }
    }

    /// <summary>One line for the log: whether a proxy is used, its kind and host (no port, user or password).</summary>
    public string Describe()
    {
        if (!InUse)
        {
            return $"프록시: 안 씀 ({Https}, {Http}, {All} 이 비어 있어 직접 연결합니다)";
        }

        var https = HttpsProxy is { } s ? $"https → {s.Kind} {s.Address.Host} ({s.Variable})" : "https → 직접";
        var http = HttpProxy is null ? "http → 직접"
            : ReferenceEquals(HttpProxy, HttpsProxy) ? "http → 같은 프록시"
            : $"http → {HttpProxy.Kind} {HttpProxy.Address.Host} ({HttpProxy.Variable})";
        var bypass = _noProxy.Length > 0 ? $"; {No} {_noProxy.Length}개는 직접" : string.Empty;
        return $"프록시: 씀 ({https}; {http}{bypass})";
    }

    public Uri? GetProxy(Uri destination) => Pick(destination)?.Address;

    /// <summary>The proxy entry for <paramref name="destination"/> (kind, address, credential), or null for direct.</summary>
    public Entry? For(Uri destination) => Pick(destination);

    public bool IsBypassed(Uri host) => Pick(host) is null;

    private Entry? Pick(Uri destination)
    {
        if (Bypassed(destination.IdnHost))
        {
            return null;
        }

        return destination.Scheme is "https" or "wss" ? HttpsProxy : HttpProxy;
    }

    private bool Bypassed(string host)
    {
        host = host.Trim('[', ']').TrimEnd('.').ToLowerInvariant();
        foreach (var entry in _noProxy)
        {
            if (entry == "*" || host == entry || host.EndsWith("." + entry, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>A NO_PROXY item as a bare lower-case host: <c>.example.com</c>, <c>*.example.com</c> and <c>example.com:443</c> all become <c>example.com</c>.</summary>
    private static string NoProxyHost(string item)
    {
        if (item == "*")
        {
            return item;
        }

        if (item.StartsWith("*.", StringComparison.Ordinal))
        {
            item = item[2..];
        }

        item = item.TrimStart('.');
        if (item.StartsWith('['))
        {
            var close = item.IndexOf(']');
            item = close > 0 ? item[1..close] : item.Trim('[');
        }
        else if (item.Count(c => c == ':') == 1)
        {
            item = item[..item.IndexOf(':')];
        }

        return item.TrimEnd('.').ToLowerInvariant();
    }

    private static (string Name, string? Value) First(Func<string, string?> get, string upper)
    {
        var lower = upper.ToLowerInvariant();
        var value = get(lower);
        if (!string.IsNullOrWhiteSpace(value))
        {
            return (lower, value);
        }

        value = get(upper);
        return (upper, string.IsNullOrWhiteSpace(value) ? null : value);
    }

    private static Entry? Read(Func<string, string?> get, string upper)
    {
        var (name, value) = First(get, upper);
        return value is null ? null : Parse(name, value.Trim());
    }

    private static Entry Parse(string variable, string value)
    {
        var problem = $"{variable} 를 프록시 주소로 읽지 못했습니다. 꼴: socks5://<호스트>:<포트> 또는 http://<호스트>:<포트> " +
                      "(쓸 수 있는 것: http, https, socks4, socks4a, socks5, socks5h). 값은 보여 주지 않습니다.";
        var text = value.Contains("://", StringComparison.Ordinal) ? value : "http://" + value;
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || string.IsNullOrEmpty(uri.Host))
        {
            throw new OutboundProxyException(problem);
        }

        var kind = uri.Scheme.ToLowerInvariant() switch
        {
            "http" => "http",
            "https" => "https",
            "socks4" => "socks4",
            "socks4a" => "socks4a",
            "socks5" or "socks5h" => "socks5",
            _ => throw new OutboundProxyException(problem)
        };

        var port = uri.Port > 0 ? uri.Port : kind switch { "http" => 80, "https" => 443, _ => 1080 };
        NetworkCredential? credential = null;
        if (uri.UserInfo.Length > 0)
        {
            var colon = uri.UserInfo.IndexOf(':');
            credential = colon < 0
                ? new NetworkCredential(Uri.UnescapeDataString(uri.UserInfo), string.Empty)
                : new NetworkCredential(Uri.UnescapeDataString(uri.UserInfo[..colon]), Uri.UnescapeDataString(uri.UserInfo[(colon + 1)..]));
        }

        return new Entry(variable, kind, new UriBuilder(kind, uri.Host, port).Uri, credential);
    }

    /// <summary>The user and password of whichever proxy .NET asks about.</summary>
    private sealed class ProxyCredentials(OutboundProxy proxy) : ICredentials
    {
        public NetworkCredential? GetCredential(Uri uri, string authType) =>
            new[] { proxy.HttpsProxy, proxy.HttpProxy }
                .FirstOrDefault(e => e is not null
                                     && string.Equals(e.Address.Host, uri.Host, StringComparison.OrdinalIgnoreCase)
                                     && e.Address.Port == uri.Port)
                ?.Credential;
    }
}
