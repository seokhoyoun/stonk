using System.Formats.Tar;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Stonk.Core.MarketData;

/// <summary>One symbol's file in a long daily history bundle.</summary>
/// <param name="Path">Path inside the bundle, e.g. <c>raw/005930.csv</c>.</param>
public sealed record DailyHistoryBundleFile(
    string Path,
    string Symbol,
    bool Adjusted,
    int Rows,
    DateOnly? First,
    DateOnly? Last,
    long Bytes,
    string Sha256);

/// <summary>What a long daily history bundle holds (docs/market-data.md "긴 일봉").</summary>
/// <param name="From">The oldest day asked for.</param>
/// <param name="Through">The newest day asked for.</param>
/// <param name="Symbols">Every symbol of the list the command was given, in order.</param>
/// <param name="NotFound">Symbols the broker answered <c>404</c> for (delisted or unknown): no file.</param>
/// <param name="Unfinished">Symbols without both files yet (failed, or not reached): the bundle is partial when any.</param>
/// <param name="SurvivorOnly">Always true for the Toss history: only symbols listed today (docs/long-history.md 2.3).</param>
public sealed record DailyHistoryBundleManifest(
    string Format,
    int Version,
    DateTimeOffset CreatedAt,
    string Source,
    DateOnly From,
    DateOnly Through,
    bool SurvivorOnly,
    IReadOnlyList<string> Symbols,
    IReadOnlyList<string> NotFound,
    IReadOnlyList<string> Unfinished,
    IReadOnlyList<DailyHistoryBundleFile> Files);

/// <summary>
/// Packs the per-symbol long daily history files the server fetched into one <c>.tar.gz</c> with a manifest, and unpacks
/// and checks it on the research PC. Only <c>raw/&lt;symbol&gt;.csv</c>, <c>adjusted/&lt;symbol&gt;.csv</c> and
/// <c>manifest.json</c> may be in it: no key, no account, no other file of the server.
/// </summary>
public static partial class DailyHistoryBundle
{
    public const string FormatName = "stonk-daily-history-bundle";
    public const int FormatVersion = 1;
    public const string ManifestName = "manifest.json";

    private const long MaxEntryBytes = 64L * 1024 * 1024;
    private const int MaxEntries = 100_000;

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    public static string DefaultFileName(DateOnly from, DateOnly through) =>
        $"stonk-daily-history-{from.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}_{through.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}.tar.gz";

    /// <summary>
    /// Writes the files of <paramref name="symbols"/> found under <paramref name="folder"/> (each read and checked first)
    /// into one bundle at <paramref name="outputPath"/>, which appears under its final name only when complete.
    /// </summary>
    public static DailyHistoryBundleManifest Pack(
        string folder,
        IReadOnlyList<string> symbols,
        IReadOnlyCollection<string> notFound,
        DateOnly from,
        DateOnly through,
        string source,
        string outputPath,
        TimeProvider? timeProvider = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        ArgumentNullException.ThrowIfNull(symbols);
        ArgumentNullException.ThrowIfNull(notFound);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);
        var fullOutput = Path.GetFullPath(outputPath);
        var directory = Path.GetDirectoryName(fullOutput)!;
        Directory.CreateDirectory(directory);
        var temporary = Path.Combine(directory, $".{Path.GetFileName(fullOutput)}.{Guid.NewGuid():N}.tmp");
        var files = new List<DailyHistoryBundleFile>();
        var unfinished = new List<string>();
        DailyHistoryBundleManifest manifest;
        try
        {
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var gzip = new GZipStream(output, CompressionLevel.Optimal))
            using (var tar = new TarWriter(gzip, TarEntryFormat.Pax, leaveOpen: false))
            {
                foreach (var symbol in symbols)
                {
                    if (notFound.Contains(symbol))
                    {
                        continue;
                    }

                    var paths = new[] { false, true }
                        .Select(adjusted => (Adjusted: adjusted, Path: Path.Combine(folder, DailyHistoryFile.FolderOf(adjusted), symbol + DailyHistoryFile.FileExtension)))
                        .ToList();
                    if (paths.Any(p => !File.Exists(p.Path)))
                    {
                        unfinished.Add(symbol);
                        continue;
                    }

                    foreach (var (adjusted, path) in paths)
                    {
                        var bytes = File.ReadAllBytes(path);
                        var content = DailyHistoryFile.Parse(Utf8NoBom.GetString(bytes), path);
                        if (content.Symbol != symbol || content.Adjusted != adjusted)
                        {
                            throw new InvalidDataException($"{path} holds {content.Symbol} adjusted={content.Adjusted}, not what its name says.");
                        }

                        var entry = $"{DailyHistoryFile.FolderOf(adjusted)}/{symbol}{DailyHistoryFile.FileExtension}";
                        WriteEntry(tar, entry, bytes);
                        files.Add(new DailyHistoryBundleFile(entry, symbol, adjusted, content.Bars.Count, content.First, content.Last, bytes.LongLength, Sha256Hex(bytes)));
                    }
                }

                manifest = new DailyHistoryBundleManifest(
                    FormatName,
                    FormatVersion,
                    (timeProvider ?? TimeProvider.System).GetUtcNow(),
                    source,
                    from,
                    through,
                    SurvivorOnly: true,
                    symbols.ToList(),
                    symbols.Where(notFound.Contains).ToList(),
                    unfinished,
                    files);
                WriteEntry(tar, ManifestName, Utf8NoBom.GetBytes(JsonSerializer.Serialize(manifest, JsonOptions) + "\n"));
            }

            File.Move(temporary, fullOutput, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary))
            {
                File.Delete(temporary);
            }
        }

        return manifest;
    }

    /// <summary>
    /// Unpacks a bundle into <paramref name="targetDirectory"/> (empty or absent) and checks every file against the
    /// manifest: name, size, SHA-256, format, symbol, kind and row count. Anything else in it stops the unpacking.
    /// </summary>
    public static DailyHistoryBundleManifest Extract(string bundlePath, string targetDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(bundlePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetDirectory);
        if (!File.Exists(bundlePath))
        {
            throw new InvalidDataException($"Bundle file '{bundlePath}' does not exist.");
        }

        var target = Path.GetFullPath(targetDirectory);
        if (Directory.Exists(target) && Directory.EnumerateFileSystemEntries(target).Any())
        {
            throw new InvalidDataException($"Folder '{targetDirectory}' is not empty; a bundle is only unpacked into an empty folder.");
        }

        Directory.CreateDirectory(target);
        var written = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        DailyHistoryBundleManifest? manifest = null;
        using (var input = new FileStream(bundlePath, FileMode.Open, FileAccess.Read, FileShare.Read))
        using (var gzip = new GZipStream(input, CompressionMode.Decompress))
        using (var tar = new TarReader(gzip))
        {
            var entries = 0;
            while (tar.GetNextEntry(copyData: false) is { } entry)
            {
                if (entry.EntryType is TarEntryType.GlobalExtendedAttributes or TarEntryType.ExtendedAttributes)
                {
                    continue;
                }

                var name = entry.Name;
                if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile)
                    || !(name == ManifestName || EntryRegex().IsMatch(name)))
                {
                    throw new InvalidDataException($"The bundle holds an entry that does not belong in it: '{name}' ({entry.EntryType}).");
                }

                if (++entries > MaxEntries || entry.Length > MaxEntryBytes)
                {
                    throw new InvalidDataException("The bundle is larger than any long daily history bundle can be.");
                }

                if (written.ContainsKey(name) || (name == ManifestName && manifest is not null))
                {
                    throw new InvalidDataException($"The bundle holds '{name}' twice.");
                }

                using var buffer = new MemoryStream();
                entry.DataStream?.CopyTo(buffer);
                var bytes = buffer.ToArray();
                if (name == ManifestName)
                {
                    manifest = JsonSerializer.Deserialize<DailyHistoryBundleManifest>(bytes, JsonOptions)
                               ?? throw new InvalidDataException("The manifest is empty.");
                    continue;
                }

                var path = Path.Combine(target, name.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllBytes(path, bytes);
                written[name] = bytes;
            }
        }

        if (manifest is null)
        {
            throw new InvalidDataException("The bundle has no manifest.json.");
        }

        if (manifest.Format != FormatName || manifest.Version != FormatVersion)
        {
            throw new InvalidDataException($"The bundle is '{manifest.Format}' version {manifest.Version}; this reader understands {FormatName} version {FormatVersion}.");
        }

        var listed = manifest.Files.Select(f => f.Path).ToHashSet(StringComparer.Ordinal);
        if (listed.Count != manifest.Files.Count || !listed.SetEquals(written.Keys))
        {
            throw new InvalidDataException("The bundle's files are not exactly the ones its manifest lists.");
        }

        foreach (var file in manifest.Files)
        {
            var bytes = written[file.Path];
            if (bytes.LongLength != file.Bytes || Sha256Hex(bytes) != file.Sha256)
            {
                throw new InvalidDataException($"{file.Path}: the size or SHA-256 is not what the manifest says.");
            }

            var content = DailyHistoryFile.Parse(Utf8NoBom.GetString(bytes), file.Path);
            if (content.Symbol != file.Symbol || content.Adjusted != file.Adjusted || content.Bars.Count != file.Rows
                || file.Path != $"{DailyHistoryFile.FolderOf(file.Adjusted)}/{file.Symbol}{DailyHistoryFile.FileExtension}")
            {
                throw new InvalidDataException($"{file.Path}: the symbol, kind or row count is not what the manifest says.");
            }
        }

        File.WriteAllBytes(Path.Combine(target, ManifestName), Utf8NoBom.GetBytes(JsonSerializer.Serialize(manifest, JsonOptions) + "\n"));
        return manifest;
    }

    /// <summary>Reads the manifest of an unpacked bundle folder.</summary>
    public static DailyHistoryBundleManifest ReadManifest(string folder) =>
        JsonSerializer.Deserialize<DailyHistoryBundleManifest>(File.ReadAllBytes(Path.Combine(folder, ManifestName)), JsonOptions)
        ?? throw new InvalidDataException($"{Path.Combine(folder, ManifestName)} is empty.");

    private static void WriteEntry(TarWriter tar, string name, byte[] bytes)
    {
        var entry = new PaxTarEntry(TarEntryType.RegularFile, name)
        {
            DataStream = new MemoryStream(bytes, writable: false),
            ModificationTime = DateTimeOffset.UnixEpoch,
            Mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead
        };
        tar.WriteEntry(entry);
    }

    private static string Sha256Hex(byte[] bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes)).ToLower(CultureInfo.InvariantCulture);

    [GeneratedRegex("^(raw|adjusted)/[0-9][0-9A-Z]{5}\\.csv$", RegexOptions.CultureInvariant)]
    private static partial Regex EntryRegex();
}
