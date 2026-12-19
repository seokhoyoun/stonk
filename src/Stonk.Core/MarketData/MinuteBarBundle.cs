using System.Formats.Tar;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Stonk.Core.MarketData;

/// <summary>One minute-bar file inside a bundle.</summary>
/// <param name="Path">Path inside the bundle, e.g. <c>bars/2026-12-16/005930.csv</c>.</param>
/// <param name="Sha256">SHA-256 of the file's bytes, lowercase hex.</param>
public sealed record MinuteBarBundleFile(
    string Path,
    string Symbol,
    DateOnly Date,
    string Source,
    int Bars,
    long Bytes,
    string Sha256);

/// <summary>One trading-day record (<c>day.json</c>) inside a bundle of version 2.</summary>
/// <param name="Path">Path inside the bundle, e.g. <c>bars/2026-12-16/day.json</c>.</param>
public sealed record MinuteBarBundleDayFile(
    string Path,
    DateOnly Date,
    long Bytes,
    string Sha256);

/// <summary>One day's daily-bar file (docs/daily-bar-format.md) inside a bundle of version 3.</summary>
/// <param name="Path">Path inside the bundle, e.g. <c>bars/2026-12-16/daily.csv</c>.</param>
/// <param name="Rows">How many symbols the file has a bar for.</param>
public sealed record MinuteBarBundleDailyFile(
    string Path,
    DateOnly Date,
    string Source,
    int Rows,
    long Bytes,
    string Sha256);

/// <summary>One day's morning base-price estimate file (docs/price-adjustment-format.md) inside a bundle of version 3.</summary>
/// <param name="Path">Path inside the bundle, e.g. <c>bars/2026-12-16/base-prices.csv</c>.</param>
/// <param name="Rows">How many symbols the file holds an estimate or failure row for.</param>
public sealed record MinuteBarBundleBasePriceFile(
    string Path,
    DateOnly Date,
    string Source,
    int Rows,
    long Bytes,
    string Sha256);

/// <summary>What a bundle holds, so the receiving side can tell that nothing is missing or damaged.</summary>
/// <param name="Days">
/// Version 2 only: the trading-day records (watchlist and session, <see cref="TradingDayRecord"/>)
/// the bundle holds. Absent in version 1.
/// </param>
/// <param name="DailyBars">
/// Version 3 only: the daily-bar files (<see cref="DailyBarFile"/>) the bundle holds, one per day at most.
/// Absent in versions 1 and 2.
/// </param>
/// <param name="BasePrices">
/// Optional in version 3: the server's morning base-price estimate files (<see cref="BasePriceEstimateFile"/>),
/// one per day at most. Absent in versions 1 and 2, and omitted in version 3 bundles that carry none.
/// </param>
/// <param name="Kind">
/// Optional. <c>"extra"</c> marks an archive of extra bars the server fetched for the research PC's list
/// (<see cref="ExtraArchive"/>); absent in every other bundle.
/// </param>
public sealed record MinuteBarBundleManifest(
    string Format,
    int Version,
    DateTimeOffset CreatedAt,
    DateOnly RequestedFrom,
    DateOnly RequestedTo,
    DateOnly? FirstDate,
    DateOnly? LastDate,
    int DateCount,
    int SymbolCount,
    int FileCount,
    long BarCount,
    long TotalBytes,
    IReadOnlyList<string> Sources,
    IReadOnlyList<MinuteBarBundleFile> Files,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<MinuteBarBundleDayFile>? Days = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    string? Kind = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<MinuteBarBundleDailyFile>? DailyBars = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<MinuteBarBundleBasePriceFile>? BasePrices = null);

/// <summary>Thrown when a bundle is damaged, incomplete, or holds something it must not.</summary>
public sealed class MinuteBarBundleException : Exception
{
    public MinuteBarBundleException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// Packs recorded minute bars into one compressed file and unpacks it again
/// (docs/market-data.md). The bundle is the only boundary between the server
/// that records prices and the machine that runs the backtest: how the file
/// travels is not this code's business.
///
/// A bundle is a gzip-compressed tar holding <c>bars/&lt;date&gt;/&lt;symbol&gt;.csv</c>
/// files and one <c>manifest.json</c>. Version 2 may also hold one
/// <c>bars/&lt;date&gt;/day.json</c> per day (<see cref="TradingDayRecord"/>); the daily
/// archive the server puts in its outbox is such a bundle (docs/data-sync.md). The export reads minute-bar files through
/// <see cref="MinuteBarStore"/> and nothing else, so no other file of the server
/// can end up in a bundle; the import refuses any entry that is not one of those.
/// </summary>
public static partial class MinuteBarBundle
{
    public const string FormatName = "stonk-minute-bar-bundle";
    public const int FormatVersion = 1;

    /// <summary>The version of a bundle that also carries trading-day records.</summary>
    public const int FormatVersionWithDays = 2;

    /// <summary>
    /// The version of a bundle that carries trading-day records and daily-bar files
    /// (<c>bars/&lt;date&gt;/daily.csv</c>, docs/daily-bar-format.md). Everything of version 2 is in it as it was.
    /// </summary>
    public const int FormatVersionWithDailyBars = 3;
    public const string ManifestName = "manifest.json";
    public const string BarsFolder = "bars";

    // Guards against a hostile or broken archive, far above any real bundle.
    private const long MaxEntryBytes = 16L * 1024 * 1024;
    private const long MaxTotalBytes = 8L * 1024 * 1024 * 1024;
    private const int MaxEntries = 2_000_000;

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    /// <summary>The default file name for a bundle covering <paramref name="from"/> to <paramref name="to"/>.</summary>
    public static string DefaultFileName(DateOnly from, DateOnly to) =>
        $"stonk-bars-{Format(from)}_{Format(to)}.tar.gz";

    /// <summary>
    /// Writes every minute-bar file of <paramref name="store"/> dated within
    /// [<paramref name="from"/>, <paramref name="to"/>] into one bundle at <paramref name="outputPath"/>.
    /// The bundle appears under its final name only when it is complete.
    /// With <paramref name="dayRecords"/> the bundle is version 2 and also holds the record
    /// of every exported day that has one. <paramref name="unixFileMode"/> is set on the file
    /// before it gets its final name (ignored on Windows). With <paramref name="includeSymbol"/> only
    /// the files of the symbols it accepts go in; <paramref name="kind"/> is written into the manifest.
    /// With <paramref name="dailyBarPath"/> (which needs <paramref name="dayRecords"/>), the daily-bar file it names for
    /// an exported day goes in as <c>bars/&lt;date&gt;/daily.csv</c> when that file exists; a bundle holding at least
    /// one is version 3, otherwise it stays version 2.
    /// </summary>
    public static MinuteBarBundleManifest Export(
        MinuteBarStore store,
        DateOnly from,
        DateOnly to,
        string outputPath,
        TimeProvider? timeProvider = null,
        IReadOnlyDictionary<DateOnly, TradingDayRecord>? dayRecords = null,
        UnixFileMode? unixFileMode = null,
        Func<DateOnly, string, bool>? includeSymbol = null,
        string? kind = null,
        Func<DateOnly, string?>? dailyBarPath = null,
        Func<DateOnly, string?>? basePricePath = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        if ((dailyBarPath is not null || basePricePath is not null) && dayRecords is null)
        {
            throw new ArgumentException("Daily-bar and base-price files go only into a bundle with day records (version 3 builds on version 2).");
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);
        if (from > to)
        {
            throw new ArgumentException("The start date is after the end date.");
        }

        var fullOutput = Path.GetFullPath(outputPath);
        var directory = Path.GetDirectoryName(fullOutput)!;
        Directory.CreateDirectory(directory);
        var temporary = Path.Combine(directory, $".{Path.GetFileName(fullOutput)}.{Guid.NewGuid():N}.tmp");

        var files = new List<MinuteBarBundleFile>();
        var days = dayRecords is null ? null : new List<MinuteBarBundleDayFile>();
        var dailies = new List<MinuteBarBundleDailyFile>();
        var basePrices = new List<MinuteBarBundleBasePriceFile>();
        MinuteBarBundleManifest manifest;
        try
        {
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var gzip = new GZipStream(output, CompressionLevel.Optimal))
            using (var tar = new TarWriter(gzip, TarEntryFormat.Pax, leaveOpen: false))
            {
                foreach (var date in store.ListDates())
                {
                    if (date < from || date > to)
                    {
                        continue;
                    }

                    var symbols = includeSymbol is null
                        ? store.ListSymbols(date)
                        : store.ListSymbols(date).Where(s => includeSymbol(date, s)).ToList();
                    if (days is not null && symbols.Count > 0 && dayRecords!.TryGetValue(date, out var record))
                    {
                        var recordBytes = TradingDayRecordFile.Serialize(record);
                        if (record.Date != date)
                        {
                            throw new ArgumentException($"The record given for {Format(date)} is for {Format(record.Date)}.");
                        }

                        var recordPath = $"{BarsFolder}/{Format(date)}/{TradingDayRecord.FileName}";
                        WriteEntry(tar, recordPath, recordBytes);
                        days.Add(new MinuteBarBundleDayFile(recordPath, date, recordBytes.LongLength, Sha256Hex(recordBytes)));
                    }

                    if (dailyBarPath is not null && symbols.Count > 0 && dailyBarPath(date) is { } dailySource && File.Exists(dailySource))
                    {
                        var dailyBytes = ReadAllBytesShared(dailySource);
                        var dailyPath = $"{BarsFolder}/{Format(date)}/{DailyBarFile.DayFolderFileName}";
                        var daily = ParseDaily(dailyBytes, date, dailySource);
                        WriteEntry(tar, dailyPath, dailyBytes);
                        dailies.Add(new MinuteBarBundleDailyFile(
                            dailyPath, date, daily.Source, daily.Bars.Count, dailyBytes.LongLength, Sha256Hex(dailyBytes)));
                    }

                    if (basePricePath is not null && symbols.Count > 0 && basePricePath(date) is { } baseSource && File.Exists(baseSource))
                    {
                        var baseBytes = ReadAllBytesShared(baseSource);
                        var baseEntryPath = $"{BarsFolder}/{Format(date)}/{BasePriceEstimateFile.DayFolderFileName}";
                        var parsed = ParseBasePrices(baseBytes, date, baseSource);
                        WriteEntry(tar, baseEntryPath, baseBytes);
                        basePrices.Add(new MinuteBarBundleBasePriceFile(
                            baseEntryPath, date, parsed.Source, parsed.Estimates.Count, baseBytes.LongLength, Sha256Hex(baseBytes)));
                    }

                    foreach (var symbol in symbols)
                    {
                        var bytes = ReadAllBytesShared(store.GetPath(date, symbol));
                        var content = ParseEntry(bytes, symbol, date, store.GetPath(date, symbol));
                        var entryPath = $"{BarsFolder}/{Format(date)}/{symbol}{MinuteBarFile.FileExtension}";
                        WriteEntry(tar, entryPath, bytes);
                        files.Add(new MinuteBarBundleFile(
                            entryPath, symbol, date, content.Source, content.Bars.Count, bytes.LongLength, Sha256Hex(bytes)));
                    }
                }

                var isVersion3 = dailies.Count > 0 || basePrices.Count > 0;
                manifest = BuildManifest(files, from, to, (timeProvider ?? TimeProvider.System).GetUtcNow(), days, kind,
                    isVersion3 ? dailies : null,
                    basePrices.Count > 0 ? basePrices : null);
                WriteEntry(tar, ManifestName, Utf8NoBom.GetBytes(JsonSerializer.Serialize(manifest, JsonOptions) + "\n"));
            }

            if (unixFileMode is { } mode && !OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(temporary, mode);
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
    /// Unpacks a bundle into <paramref name="targetDirectory"/> (which must be empty or
    /// absent) and checks it against its manifest. The bars end up under
    /// <c>&lt;targetDirectory&gt;/bars</c>, a folder a <see cref="MinuteBarStore"/> can read.
    /// </summary>
    public static MinuteBarBundleManifest Extract(string bundlePath, string targetDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(bundlePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetDirectory);
        if (!File.Exists(bundlePath))
        {
            throw new MinuteBarBundleException($"Bundle file '{bundlePath}' does not exist.");
        }

        var target = Path.GetFullPath(targetDirectory);
        if (Directory.Exists(target) && Directory.EnumerateFileSystemEntries(target).Any())
        {
            throw new MinuteBarBundleException($"Folder '{targetDirectory}' is not empty; a bundle is only unpacked into an empty folder.");
        }

        Directory.CreateDirectory(target);
        try
        {
            using var input = new FileStream(bundlePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var gzip = new GZipStream(input, CompressionMode.Decompress);
            using var tar = new TarReader(gzip);

            long total = 0;
            var entries = 0;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            while (tar.GetNextEntry(copyData: false) is { } entry)
            {
                if (entry.EntryType is TarEntryType.GlobalExtendedAttributes or TarEntryType.ExtendedAttributes)
                {
                    continue;
                }

                // Nothing but the manifest and bar files, each a plain file under an exact name.
                var name = entry.Name;
                if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile)
                    || !(name == ManifestName || BarEntryRegex().IsMatch(name) || DayEntryRegex().IsMatch(name)
                         || DailyEntryRegex().IsMatch(name) || BasePriceEntryRegex().IsMatch(name)))
                {
                    throw new MinuteBarBundleException(
                        $"The bundle holds an entry that does not belong in it: '{name}' ({entry.EntryType}).");
                }

                if (!seen.Add(name))
                {
                    throw new MinuteBarBundleException($"The bundle holds '{name}' twice.");
                }

                if (++entries > MaxEntries || entry.Length > MaxEntryBytes || (total += entry.Length) > MaxTotalBytes)
                {
                    throw new MinuteBarBundleException("The bundle is larger than any real bundle could be.");
                }

                var destination = Path.Combine(target, name.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                using var file = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                entry.DataStream?.CopyTo(file);
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException or FormatException)
        {
            throw new MinuteBarBundleException($"'{bundlePath}' is not a readable bundle (cut off or not a gzip-compressed tar): {ex.Message}", ex);
        }

        return VerifyDirectory(target);
    }

    /// <summary>Whether <paramref name="directory"/> looks like an unpacked bundle.</summary>
    public static bool IsExtractedBundle(string directory) =>
        Directory.Exists(directory) && File.Exists(Path.Combine(directory, ManifestName));

    /// <summary>
    /// Checks an unpacked bundle against its manifest: every listed file is there with the
    /// listed size and hash, there is no file that is not listed, every file is a valid
    /// minute-bar file for the symbol and date of its path, and the totals add up.
    /// </summary>
    public static MinuteBarBundleManifest VerifyDirectory(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        var manifestPath = Path.Combine(directory, ManifestName);
        if (!File.Exists(manifestPath))
        {
            throw new MinuteBarBundleException($"'{directory}' has no {ManifestName}; the bundle is incomplete.");
        }

        MinuteBarBundleManifest? manifest;
        try
        {
            manifest = JsonSerializer.Deserialize<MinuteBarBundleManifest>(File.ReadAllText(manifestPath), JsonOptions);
        }
        catch (JsonException ex)
        {
            throw new MinuteBarBundleException($"{ManifestName} is not valid JSON: {ex.Message}", ex);
        }

        if (manifest is null || manifest.Format != FormatName || manifest.Files is null)
        {
            throw new MinuteBarBundleException($"{ManifestName} is not a {FormatName} manifest.");
        }

        if (manifest.Version is not (FormatVersion or FormatVersionWithDays or FormatVersionWithDailyBars))
        {
            throw new MinuteBarBundleException(
                $"Bundle version {manifest.Version} is not supported (this reader understands versions {FormatVersion}, {FormatVersionWithDays} and {FormatVersionWithDailyBars}).");
        }

        if ((manifest.Version >= FormatVersionWithDays) != (manifest.Days is not null))
        {
            throw new MinuteBarBundleException(
                $"{ManifestName} of version {manifest.Version} " + (manifest.Days is null ? "has no list of day records." : "must not list day records."));
        }

        if ((manifest.Version == FormatVersionWithDailyBars) != (manifest.DailyBars is not null))
        {
            throw new MinuteBarBundleException(
                $"{ManifestName} of version {manifest.Version} " + (manifest.DailyBars is null ? "has no list of daily-bar files." : "must not list daily-bar files."));
        }

        if (manifest.Version != FormatVersionWithDailyBars && manifest.BasePrices is not null)
        {
            throw new MinuteBarBundleException($"{ManifestName} of version {manifest.Version} must not list base-price estimate files.");
        }

        var listed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in manifest.Files)
        {
            if (file?.Path is null || !BarEntryRegex().IsMatch(file.Path) || !listed.Add(file.Path))
            {
                throw new MinuteBarBundleException($"{ManifestName} lists an invalid or repeated path: '{file?.Path}'.");
            }

            var path = Path.Combine(directory, file.Path.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(path))
            {
                throw new MinuteBarBundleException($"'{file.Path}' is listed in the manifest but missing from the bundle.");
            }

            var bytes = File.ReadAllBytes(path);
            if (bytes.LongLength != file.Bytes || !string.Equals(Sha256Hex(bytes), file.Sha256, StringComparison.Ordinal))
            {
                throw new MinuteBarBundleException($"'{file.Path}' does not match its hash in the manifest; the bundle is damaged.");
            }

            var expectedPath = $"{BarsFolder}/{Format(file.Date)}/{file.Symbol}{MinuteBarFile.FileExtension}";
            if (file.Path != expectedPath)
            {
                throw new MinuteBarBundleException($"'{file.Path}' is listed for {file.Symbol} {Format(file.Date)}, which belongs at '{expectedPath}'.");
            }

            var content = ParseEntry(bytes, file.Symbol, file.Date, file.Path);
            if (content.Bars.Count != file.Bars || content.Source != file.Source)
            {
                throw new MinuteBarBundleException($"'{file.Path}' does not hold what the manifest says ({file.Bars} bars, source {file.Source}).");
            }
        }

        var barDates = manifest.Files.Select(f => f.Date).ToHashSet();
        foreach (var day in manifest.Days ?? [])
        {
            var expectedPath = $"{BarsFolder}/{Format(day?.Date ?? default)}/{TradingDayRecord.FileName}";
            if (day?.Path is null || day.Path != expectedPath || !listed.Add(day.Path))
            {
                throw new MinuteBarBundleException($"{ManifestName} lists an invalid or repeated day record: '{day?.Path}'.");
            }

            if (!barDates.Contains(day.Date))
            {
                throw new MinuteBarBundleException($"'{day.Path}' is a day record for a day without bars in the bundle.");
            }

            var path = Path.Combine(directory, day.Path.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(path))
            {
                throw new MinuteBarBundleException($"'{day.Path}' is listed in the manifest but missing from the bundle.");
            }

            var bytes = File.ReadAllBytes(path);
            if (bytes.LongLength != day.Bytes || !string.Equals(Sha256Hex(bytes), day.Sha256, StringComparison.Ordinal))
            {
                throw new MinuteBarBundleException($"'{day.Path}' does not match its hash in the manifest; the bundle is damaged.");
            }

            try
            {
                TradingDayRecordFile.Parse(bytes, day.Date, day.Path);
            }
            catch (FormatException ex)
            {
                throw new MinuteBarBundleException(ex.Message, ex);
            }
        }

        foreach (var daily in manifest.DailyBars ?? [])
        {
            var expectedPath = $"{BarsFolder}/{Format(daily?.Date ?? default)}/{DailyBarFile.DayFolderFileName}";
            if (daily?.Path is null || daily.Path != expectedPath || !listed.Add(daily.Path))
            {
                throw new MinuteBarBundleException($"{ManifestName} lists an invalid or repeated daily-bar file: '{daily?.Path}'.");
            }

            if (!barDates.Contains(daily.Date))
            {
                throw new MinuteBarBundleException($"'{daily.Path}' is a daily-bar file for a day without minute bars in the bundle.");
            }

            var path = Path.Combine(directory, daily.Path.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(path))
            {
                throw new MinuteBarBundleException($"'{daily.Path}' is listed in the manifest but missing from the bundle.");
            }

            var bytes = File.ReadAllBytes(path);
            if (bytes.LongLength != daily.Bytes || !string.Equals(Sha256Hex(bytes), daily.Sha256, StringComparison.Ordinal))
            {
                throw new MinuteBarBundleException($"'{daily.Path}' does not match its hash in the manifest; the bundle is damaged.");
            }

            var content = ParseDaily(bytes, daily.Date, daily.Path);
            if (content.Bars.Count != daily.Rows || content.Source != daily.Source)
            {
                throw new MinuteBarBundleException($"'{daily.Path}' does not hold what the manifest says ({daily.Rows} rows, source {daily.Source}).");
            }
        }

        foreach (var bp in manifest.BasePrices ?? [])
        {
            var expectedPath = $"{BarsFolder}/{Format(bp?.Date ?? default)}/{BasePriceEstimateFile.DayFolderFileName}";
            if (bp?.Path is null || bp.Path != expectedPath || !listed.Add(bp.Path))
            {
                throw new MinuteBarBundleException($"{ManifestName} lists an invalid or repeated base-price file: '{bp?.Path}'.");
            }

            if (!barDates.Contains(bp.Date))
            {
                throw new MinuteBarBundleException($"'{bp.Path}' is a base-price file for a day without minute bars in the bundle.");
            }

            var path = Path.Combine(directory, bp.Path.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(path))
            {
                throw new MinuteBarBundleException($"'{bp.Path}' is listed in the manifest but missing from the bundle.");
            }

            var bytes = File.ReadAllBytes(path);
            if (bytes.LongLength != bp.Bytes || !string.Equals(Sha256Hex(bytes), bp.Sha256, StringComparison.Ordinal))
            {
                throw new MinuteBarBundleException($"'{bp.Path}' does not match its hash in the manifest; the bundle is damaged.");
            }

            var content = ParseBasePrices(bytes, bp.Date, bp.Path);
            if (content.Estimates.Count != bp.Rows || content.Source != bp.Source)
            {
                throw new MinuteBarBundleException($"'{bp.Path}' does not hold what the manifest says ({bp.Rows} rows, source {bp.Source}).");
            }
        }

        var barsRoot = Path.Combine(directory, BarsFolder);
        var present = Directory.Exists(barsRoot)
            ? Directory.EnumerateFiles(barsRoot, "*", SearchOption.AllDirectories)
                .Select(p => BarsFolder + "/" + Path.GetRelativePath(barsRoot, p).Replace(Path.DirectorySeparatorChar, '/'))
                .ToList()
            : [];
        var unlisted = present.FirstOrDefault(p => !listed.Contains(p));
        if (unlisted is not null)
        {
            throw new MinuteBarBundleException($"'{unlisted}' is in the bundle but not in the manifest.");
        }

        var expected = BuildManifest(manifest.Files, manifest.RequestedFrom, manifest.RequestedTo, manifest.CreatedAt, null);
        if (expected.FileCount != manifest.FileCount
            || expected.DateCount != manifest.DateCount
            || expected.SymbolCount != manifest.SymbolCount
            || expected.BarCount != manifest.BarCount
            || expected.TotalBytes != manifest.TotalBytes
            || expected.FirstDate != manifest.FirstDate
            || expected.LastDate != manifest.LastDate)
        {
            throw new MinuteBarBundleException($"The totals in {ManifestName} do not match the files it lists.");
        }

        return manifest;
    }

    private static MinuteBarBundleManifest BuildManifest(
        IReadOnlyList<MinuteBarBundleFile> files,
        DateOnly from,
        DateOnly to,
        DateTimeOffset createdAt,
        IReadOnlyList<MinuteBarBundleDayFile>? days,
        string? kind = null,
        IReadOnlyList<MinuteBarBundleDailyFile>? dailies = null,
        IReadOnlyList<MinuteBarBundleBasePriceFile>? basePrices = null)
    {
        var dates = files.Select(f => f.Date).Distinct().Order().ToList();
        return new MinuteBarBundleManifest(
            Format: FormatName,
            Version: dailies is not null || basePrices is not null ? FormatVersionWithDailyBars : days is null ? FormatVersion : FormatVersionWithDays,
            CreatedAt: createdAt,
            RequestedFrom: from,
            RequestedTo: to,
            FirstDate: dates.Count == 0 ? null : dates[0],
            LastDate: dates.Count == 0 ? null : dates[^1],
            DateCount: dates.Count,
            SymbolCount: files.Select(f => f.Symbol).Distinct(StringComparer.Ordinal).Count(),
            FileCount: files.Count,
            BarCount: files.Sum(f => (long)f.Bars),
            TotalBytes: files.Sum(f => f.Bytes),
            Sources: files.Select(f => f.Source).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList(),
            Files: files.ToList(),
            Days: days?.ToList(),
            Kind: kind,
            DailyBars: dailies?.ToList(),
            BasePrices: basePrices?.ToList());
    }

    private static MinuteBarFileContent ParseEntry(byte[] bytes, string symbol, DateOnly date, string path)
    {
        MinuteBarFileContent content;
        try
        {
            content = MinuteBarFile.Parse(Utf8NoBom.GetString(bytes), path);
        }
        catch (MinuteBarFormatException ex)
        {
            throw new MinuteBarBundleException(ex.Message, ex);
        }

        if (content.Symbol != symbol || content.Date != date)
        {
            throw new MinuteBarBundleException(
                $"'{path}' says symbol={content.Symbol} date={Format(content.Date)}, but its place says {symbol} {Format(date)}.");
        }

        return content;
    }

    private static DailyBarFileContent ParseDaily(byte[] bytes, DateOnly date, string path)
    {
        DailyBarFileContent content;
        try
        {
            content = DailyBarFile.Parse(Utf8NoBom.GetString(bytes), path);
        }
        catch (FormatException ex)
        {
            throw new MinuteBarBundleException(ex.Message, ex);
        }

        if (content.Date != date)
        {
            throw new MinuteBarBundleException($"'{path}' says date={Format(content.Date)}, but its place says {Format(date)}.");
        }

        return content;
    }

    private static BasePriceEstimateFileContent ParseBasePrices(byte[] bytes, DateOnly date, string path)
    {
        BasePriceEstimateFileContent content;
        try
        {
            content = BasePriceEstimateFile.Parse(Utf8NoBom.GetString(bytes), path);
        }
        catch (FormatException ex)
        {
            throw new MinuteBarBundleException(ex.Message, ex);
        }

        if (content.Date != date)
        {
            throw new MinuteBarBundleException($"'{path}' says date={Format(content.Date)}, but its place says {Format(date)}.");
        }

        return content;
    }

    private static void WriteEntry(TarWriter tar, string name, byte[] bytes)
    {
        using var data = new MemoryStream(bytes, writable: false);
        tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, name)
        {
            DataStream = data,
            Mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead
        });
    }

    private static byte[] ReadAllBytesShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }

    private static string Sha256Hex(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static string Format(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    [GeneratedRegex(@"^bars/[0-9]{4}-[0-9]{2}-[0-9]{2}/[0-9][0-9A-Z]{5}\.csv$", RegexOptions.CultureInvariant)]
    private static partial Regex BarEntryRegex();

    [GeneratedRegex(@"^bars/[0-9]{4}-[0-9]{2}-[0-9]{2}/day\.json$", RegexOptions.CultureInvariant)]
    private static partial Regex DayEntryRegex();

    [GeneratedRegex(@"^bars/[0-9]{4}-[0-9]{2}-[0-9]{2}/daily\.csv$", RegexOptions.CultureInvariant)]
    private static partial Regex DailyEntryRegex();

    [GeneratedRegex(@"^bars/[0-9]{4}-[0-9]{2}-[0-9]{2}/base-prices\.csv$", RegexOptions.CultureInvariant)]
    private static partial Regex BasePriceEntryRegex();
}
