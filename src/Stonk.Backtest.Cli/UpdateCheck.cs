using System.Net.Http.Headers;
using System.Text.Json;

namespace Stonk.Backtest.Cli;

/// <summary>Asks where the newest release is. Returns its tag (e.g. <c>v1.2.3</c>) or null. Never throws.</summary>
public interface IUpdateChecker
{
    Task<string?> GetLatestTagAsync(CancellationToken cancellationToken);
}

/// <summary>
/// One unauthenticated GET of the repository's latest-release endpoint (which leaves out
/// prereleases), with a short timeout. It sends nothing about the user or the machine: no
/// token, no identity, a generic client name. Any failure is a null answer.
/// </summary>
public sealed class GitHubUpdateChecker : IUpdateChecker
{
    public const string LatestReleaseUrl = "https://api.github.com/repos/seokhoyoun/stonk/releases/latest";
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(3);

    private readonly HttpMessageHandler? _handler;
    private readonly string _url;

    public GitHubUpdateChecker(HttpMessageHandler? handler = null, string url = LatestReleaseUrl)
    {
        _handler = handler;
        _url = url;
    }

    public async Task<string?> GetLatestTagAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(Timeout);
            using var client = _handler is null ? new HttpClient() : new HttpClient(_handler, disposeHandler: false);
            client.Timeout = Timeout;
            client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("stonk-research", "1"));
            client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));

            using var response = await client.GetAsync(_url, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            await using var body = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            using var document = await JsonDocument.ParseAsync(body, cancellationToken: timeout.Token).ConfigureAwait(false);
            return document.RootElement.TryGetProperty("tag_name", out var tag) && tag.ValueKind == JsonValueKind.String
                ? tag.GetString()
                : null;
        }
        catch (Exception)
        {
            return null; // offline, slow, rate limited, or not JSON: the command goes on as if nothing was asked
        }
    }
}

public static class UpdateNotice
{
    /// <summary>The message to show, or null when the running version is current, newer, or unknown.</summary>
    public static string? Build(string? latestTag, string currentVersion)
    {
        if (latestTag is null || !TryParse(latestTag, out var latest) || !TryParse(currentVersion, out var current))
        {
            return null;
        }

        // An unstamped build (from source, or a test) is 0.0.0 and says nothing about releases.
        if (current.Core == new Version(0, 0, 0) || latest.CompareTo(current) <= 0)
        {
            return null;
        }

        return $"새 릴리스가 있습니다: {latestTag.TrimStart('v')} (지금 {currentVersion}). https://github.com/seokhoyoun/stonk/releases/latest " +
               $"(자동으로 바꾸지 않습니다. 이 안내는 --no-update-check 나 설정 파일의 \"checkForUpdates\": false 로 끕니다.)";
    }

    private readonly record struct SemVer(Version Core, string? Pre) : IComparable<SemVer>
    {
        public int CompareTo(SemVer other)
        {
            var core = Core.CompareTo(other.Core);
            if (core != 0)
            {
                return core;
            }

            // No suffix is newer than any suffix (1.2.3 > 1.2.3-rc.1); two suffixes compare as text.
            return (Pre, other.Pre) switch
            {
                (null, null) => 0,
                (null, _) => 1,
                (_, null) => -1,
                _ => string.CompareOrdinal(Pre, other.Pre)
            };
        }
    }

    private static bool TryParse(string text, out SemVer version)
    {
        version = default;
        text = text.Trim().TrimStart('v');
        var plus = text.IndexOf('+');
        if (plus >= 0)
        {
            text = text[..plus];
        }

        string? pre = null;
        var dash = text.IndexOf('-');
        if (dash >= 0)
        {
            pre = text[(dash + 1)..];
            text = text[..dash];
        }

        if (text.Split('.').Length != 3 || !Version.TryParse(text, out var core))
        {
            return false;
        }

        version = new SemVer(core, pre);
        return true;
    }
}
