using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Unicode;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Stonk.Core.Feeds;
using Stonk.Screener.Formula;

namespace Stonk.Screener.Publishing;

/// <summary>Builds the v1.0 feed (docs/malphite-feed-spec.md) from the ranking.</summary>
public static class FeedBuilder
{
    public const string SchemaVersion = "1.0";
    public const string Producer = "stonk";
    public const string Methodology = "selffund-4196-classic-magic-formula";

    public static MagicFormulaFeed Build(IReadOnlyList<RankedCompany> ranked, DateOnly asOf, DateTimeOffset generatedAt, long minMarketCapKrw)
        => new(
            SchemaVersion,
            Producer,
            Methodology,
            asOf,
            generatedAt,
            $"stonk-magic-formula-{generatedAt:yyyyMMdd-HHmm}",
            new MagicFormulaMarketFilter(["KOSPI", "KOSDAQ"], minMarketCapKrw, true, true),
            ranked.Select(r => new MagicFormulaFeedItem(
                r.Rank,
                r.Company.Stock.Code,
                r.Company.Stock.Name,
                r.Company.Stock.Market,
                r.Company.Sector,
                r.CombinedScore,
                r.RocRank,
                r.EyRank,
                decimal.Round(r.Company.RocPercent, 2, MidpointRounding.AwayFromZero),
                decimal.Round(r.Company.EyPercent, 2, MidpointRounding.AwayFromZero),
                Krw(r.Company.AdjustedEbitKrw),
                Krw(r.Company.NetWorkingCapitalKrw),
                Krw(r.Company.NetFixedAssetsKrw),
                Krw(r.Company.InvestedTangibleCapitalKrw),
                Krw(r.Company.EnterpriseValueKrw),
                r.Company.PriceKrw,
                r.Company.Stock.ChangePercent,
                r.Company.MarketCapKrw)).ToList());

    private static long Krw(decimal value) => (long)decimal.Round(value, 0, MidpointRounding.AwayFromZero);
}

/// <summary>The feed could not be put in place; the one there stays.</summary>
public sealed class FeedPublishException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// Writes the feed where the worker reads it. Each file is written under a temporary name in
/// the same folder (<c>latest.json.tmp.&lt;pid&gt;</c>), flushed to disk, read back with the
/// worker's own reader (<see cref="JsonMagicFormulaFeedProvider"/>), and only then renamed over
/// the old one, so the worker never sees half a file or a file it would refuse. Any failure
/// removes the temporary file and leaves the old one as it was.
/// </summary>
public static class FeedPublisher
{
    public const string LatestFileName = "latest.json";
    public const string HistoryFolderName = "history";

    /// <summary>The feed: world-readable (the worker reads it through the "other" bits), group-writable.</summary>
    public const UnixFileMode FeedFileMode =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.OtherRead;

    /// <summary>history/: 2775, like the feed folder, so other members of the feed group can still write.</summary>
    public const UnixFileMode HistoryFolderMode =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
        | UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute
        | UnixFileMode.OtherRead | UnixFileMode.OtherExecute | UnixFileMode.SetGroup;

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.All)
    };

    /// <summary>Writes history/DATE.json and then latest.json. Returns the path of latest.json.</summary>
    public static async Task<string> PublishAsync(MagicFormulaFeed feed, string feedDirectory, CancellationToken ct)
    {
        if (!Directory.Exists(feedDirectory))
        {
            throw new FeedPublishException($"the feed folder {feedDirectory} does not exist");
        }

        var bytes = JsonSerializer.SerializeToUtf8Bytes(feed, JsonOptions);
        var history = Path.Combine(feedDirectory, HistoryFolderName);
        try
        {
            if (!Directory.Exists(history))
            {
                Directory.CreateDirectory(history);
                if (!OperatingSystem.IsWindows())
                {
                    File.SetUnixFileMode(history, HistoryFolderMode);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new FeedPublishException($"could not make {history}: {ex.Message}", ex);
        }

        await WriteAtomicAsync(Path.Combine(history, $"{feed.AsOfDate:yyyy-MM-dd}.json"), bytes, ct).ConfigureAwait(false);
        var latest = Path.Combine(feedDirectory, LatestFileName);
        await WriteAtomicAsync(latest, bytes, ct).ConfigureAwait(false);
        return latest;
    }

    /// <summary>
    /// Temporary file in the same folder, flushed, checked with the worker's reader, then
    /// renamed over <paramref name="path"/> (rename(2) on Linux: all or nothing).
    /// </summary>
    public static async Task WriteAtomicAsync(string path, byte[] bytes, CancellationToken ct, Action<string>? beforeRename = null)
    {
        var temp = $"{path}.tmp.{Environment.ProcessId}";
        try
        {
            await using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 4096, useAsync: true))
            {
                await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
                await stream.FlushAsync(ct).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }

            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(temp, FeedFileMode);
            }

            await CheckWithWorkerReaderAsync(temp, ct).ConfigureAwait(false);
            beforeRename?.Invoke(temp);
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or MagicFormulaFeedValidationException)
        {
            TryDelete(temp);
            throw new FeedPublishException($"could not write {path}: {ex.Message}", ex);
        }
        catch
        {
            TryDelete(temp);
            throw;
        }
    }

    private static async Task CheckWithWorkerReaderAsync(string path, CancellationToken ct)
    {
        var reader = new JsonMagicFormulaFeedProvider(
            Options.Create(new MagicFormulaFeedOptions { FeedFilePath = path }),
            NullLogger<JsonMagicFormulaFeedProvider>.Instance);
        var feed = await reader.LoadLatestAsync(ct).ConfigureAwait(false);
        if (feed is null || feed.Items.Count == 0)
        {
            throw new MagicFormulaFeedValidationException($"the worker's reader found no items in {path}");
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best effort; the next run's write replaces it.
        }
    }
}
