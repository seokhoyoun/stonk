using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Stonk.Core.MarketData;

namespace Stonk.Backtest.Data;

/// <summary>What happened to one archive.</summary>
public enum DailyArchiveOutcome
{
    /// <summary>The day was not in the data folder and has been added.</summary>
    Added,

    /// <summary>The day came from a newer archive than the one in the data folder and has been replaced.</summary>
    Updated,

    /// <summary>The data folder already holds this very archive's day.</summary>
    Unchanged,

    /// <summary>
    /// The data folder holds the day from the same or a newer archive, or from somewhere else with every side file
    /// already there; it is not touched.
    /// </summary>
    Kept,

    /// <summary>The archive is damaged or not what its name says; nothing was changed for it.</summary>
    Refused,

    /// <summary>
    /// The day folder did not come from an archive (no <c>import.json</c>) and holds files of its own; its minute bars
    /// were left as they are and only the archive's <c>daily.csv</c> / <c>base-prices.csv</c> it lacked were added.
    /// </summary>
    SideFilesAdded
}

public sealed record DailyArchiveResult(string FileName, DateOnly Date, DailyArchiveOutcome Outcome, string Detail);

/// <summary>The result of one import, with the trading days the data folder still lacks.</summary>
/// <param name="MissingTradingDays">
/// Days the server's calendar named as trading days (the previous business day of a day
/// in the folder) that the folder does not hold.
/// </param>
/// <param name="UnknownWeekdays">
/// Weekdays between the first and last day of the folder that it does not hold and
/// whose status no record tells (a holiday, or a day the server did not record).
/// </param>
/// <param name="Extras">
/// What happened to the extra archives in <c>&lt;archives&gt;/extra/</c> (<see cref="ExtraArchiveImporter"/>);
/// null when that folder does not exist.
/// </param>
public sealed record DailyArchiveImport(
    IReadOnlyList<DailyArchiveResult> Results,
    IReadOnlyList<DateOnly> LocalDays,
    IReadOnlyList<DateOnly> MissingTradingDays,
    IReadOnlyList<DateOnly> UnknownWeekdays,
    ExtraArchiveImport? Extras = null)
{
    public int Count(DailyArchiveOutcome outcome) => Results.Count(r => r.Outcome == outcome);
}

/// <summary>
/// Brings a local data folder up to date from a folder of daily archives fetched from
/// the server (docs/data-sync.md). Every archive is checked against its manifest and
/// hashes in a temporary folder first; only a day that passes is moved into the data
/// folder, in one rename, so a damaged archive never touches good data and an
/// interrupted run leaves no half day behind.
///
/// The data folder is a plain minute-bar folder (<c>&lt;data&gt;/YYYY-MM-DD/&lt;symbol&gt;.csv</c>,
/// docs/minute-bar-format.md) that <c>backtest run --data</c> reads as it is. Each day
/// folder also holds the day's record (<c>day.json</c>, the watchlist the worker watched)
/// and <c>import.json</c> (which archive it came from, and which extra archives added symbols to it).
/// Archives of version 2 and 3 are both taken; a version 3 archive also leaves the server's daily bars of the
/// day in the day folder as <c>daily.csv</c> (docs/daily-bar-format.md), which the minute-bar readers skip.
///
/// After the daily archives, the extra archives in <c>&lt;archives&gt;/extra/</c> are added symbol file by
/// symbol file (<see cref="ExtraArchiveImporter"/>, docs/magic-formula-history.md section 7). Because they run
/// after every daily archive on every import, a day a daily archive replaced gets its extra symbols back.
/// </summary>
public static class DailyArchiveImporter
{
    public const string ImportFileName = "import.json";
    internal const string TemporaryPrefix = ".import-";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    /// <summary>The folder inside the archive folder that <c>sync</c> puts the extra archives into.</summary>
    public const string ExtraFolder = "extra";

    /// <param name="closes">
    /// The day's official close of a symbol (data.go.kr), to check an extra file against before it is added;
    /// null when there is none. Without it no extra file is added (they wait for the next import).
    /// </param>
    public static DailyArchiveImport Import(string archivesDirectory, string dataDirectory, ExtraCloseLookup? closes = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(archivesDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        if (!Directory.Exists(archivesDirectory))
        {
            throw new DirectoryNotFoundException($"Archive folder '{archivesDirectory}' does not exist.");
        }

        var data = Path.GetFullPath(dataDirectory);
        Directory.CreateDirectory(data);
        RemoveLeftovers(data);

        var archives = Directory.EnumerateFiles(archivesDirectory)
            .Select(path => (Path: path, Ok: DailyArchive.TryParseFileName(Path.GetFileName(path), out var date), Date: date))
            .Where(a => a.Ok)
            .OrderBy(a => a.Date)
            .ToList();

        var results = new List<DailyArchiveResult>();
        foreach (var (path, _, date) in archives)
        {
            results.Add(ImportOne(path, date, data));
        }

        var extraDirectory = Path.Combine(archivesDirectory, ExtraFolder);
        var extras = Directory.Exists(extraDirectory) ? ExtraArchiveImporter.Import(extraDirectory, data, closes) : null;

        var store = new MinuteBarStore(data);
        var localDays = store.ListDates().Where(d => store.ListSymbols(d).Count > 0).ToList();
        var (missing, unknown) = FindGaps(data, localDays);
        return new DailyArchiveImport(results, localDays, missing, unknown, extras);
    }

    private static DailyArchiveResult ImportOne(string archivePath, DateOnly date, string data)
    {
        var name = Path.GetFileName(archivePath);
        var dayDirectory = Path.Combine(data, Format(date));
        string archiveSha;
        try
        {
            archiveSha = Sha256OfFile(archivePath);
        }
        catch (IOException ex)
        {
            return new DailyArchiveResult(name, date, DailyArchiveOutcome.Refused, "읽을 수 없습니다: " + ex.Message);
        }

        var local = ReadImportInfo(dayDirectory);
        if (local is not null && local.ArchiveSha256 == archiveSha)
        {
            return new DailyArchiveResult(name, date, DailyArchiveOutcome.Unchanged, "이미 있습니다");
        }

        var temporary = Path.Combine(data, $"{TemporaryPrefix}{Guid.NewGuid():N}");
        try
        {
            MinuteBarBundleManifest manifest;
            try
            {
                manifest = MinuteBarBundle.Extract(archivePath, temporary);
                CheckOneDay(manifest, date);
            }
            catch (MinuteBarBundleException ex)
            {
                return new DailyArchiveResult(name, date, DailyArchiveOutcome.Refused, ex.Message);
            }

            var unpackedDay = Path.Combine(temporary, MinuteBarBundle.BarsFolder, Format(date));
            var info = new ImportInfo(name, archiveSha, manifest.CreatedAt);
            WriteImportInfo(unpackedDay, info);
            var summary = $"종목 {manifest.SymbolCount}개, 봉 {manifest.BarCount}개" +
                          (HasWatchlist(unpackedDay, date) ? ", 그날의 감시 종목 있음" : ", 그날의 감시 종목 기록 없음") +
                          (manifest.DailyBars is { Count: > 0 } daily ? $", 토스 일봉 {daily[0].Rows}종목" : string.Empty) +
                          (manifest.BasePrices is { Count: > 0 } bp ? $", 아침 기준가 추정 {bp[0].Rows}종목" : string.Empty);

            if (!Directory.Exists(dayDirectory))
            {
                Directory.Move(unpackedDay, dayDirectory);
                return new DailyArchiveResult(name, date, DailyArchiveOutcome.Added, summary);
            }

            var adopted = false;
            if (local is null)
            {
                // A day folder without import.json: put there by hand, or by a copy that left import.json out.
                // When every file in it is byte for byte the archive's, nothing in it is the operator's own: the
                // day is taken as the archive's and swapped below like a newer archive. Otherwise the minute bars
                // stay as they are and only the side files the folder lacks (daily.csv, base-prices.csv, which
                // the minute-bar readers skip) are added (issue #85).
                if (!IsCopyOf(dayDirectory, unpackedDay))
                {
                    return AddSideFiles(name, date, unpackedDay, dayDirectory, summary);
                }

                adopted = true;
            }
            else if (local.ArchiveSha256 is not null && manifest.CreatedAt <= local.CreatedAt)
            {
                return new DailyArchiveResult(name, date, DailyArchiveOutcome.Kept, "있는 것이 같거나 더 새 묶음에서 왔습니다");
            }

            var onlyExtras = local is not null && local.ArchiveSha256 is null;

            // A newer archive of a day already here (the server re-wrote it after the backfill
            // added a symbol or final bars), or the first daily archive of a day that so far held only
            // extra symbols. Swap whole folders so the day is never half old, half new. The extra
            // archives are added again right after (ExtraArchiveImporter), so their symbols stay.
            var old = Path.Combine(data, $"{TemporaryPrefix}old-{Guid.NewGuid():N}");
            Directory.Move(dayDirectory, old);
            try
            {
                Directory.Move(unpackedDay, dayDirectory);
            }
            catch
            {
                Directory.Move(old, dayDirectory);
                throw;
            }

            DeleteQuietly(old);
            return adopted
                ? new DailyArchiveResult(name, date, DailyArchiveOutcome.Updated, summary + " (import.json 없던 폴더가 묶음과 같은 파일뿐이라 묶음으로 바꿈)")
                : onlyExtras
                    ? new DailyArchiveResult(name, date, DailyArchiveOutcome.Added, summary + " (더하는 묶음만 있던 날)")
                    : new DailyArchiveResult(name, date, DailyArchiveOutcome.Updated, summary + " (더 새 묶음으로 바꿈)");
        }
        finally
        {
            DeleteQuietly(temporary);
        }
    }

    /// <summary>The side files of a day that the minute-bar readers skip and a version 3 archive may carry.</summary>
    private static readonly string[] SideFiles = [DailyBarFile.DayFolderFileName, BasePriceEstimateFile.DayFolderFileName];

    /// <summary>
    /// Whether every file in <paramref name="dayDirectory"/> is in <paramref name="unpackedDay"/> with the same bytes
    /// (so replacing the folder with the archive's day loses nothing). A sub-folder means no.
    /// </summary>
    private static bool IsCopyOf(string dayDirectory, string unpackedDay)
    {
        if (Directory.EnumerateDirectories(dayDirectory).Any())
        {
            return false;
        }

        foreach (var file in Directory.EnumerateFiles(dayDirectory))
        {
            var fileName = Path.GetFileName(file);
            var twin = Path.Combine(unpackedDay, fileName);
            if (fileName == ImportFileName || !File.Exists(twin) || Sha256OfFile(file) != Sha256OfFile(twin))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// For a day folder that did not come from an archive: leaves every file in it as it is and only moves in the
    /// archive's side files (<see cref="SideFiles"/>) that the folder does not have. No import.json is written, so the
    /// folder stays the operator's.
    /// </summary>
    private static DailyArchiveResult AddSideFiles(string name, DateOnly date, string unpackedDay, string dayDirectory, string summary)
    {
        var added = new List<string>();
        foreach (var side in SideFiles)
        {
            var source = Path.Combine(unpackedDay, side);
            var target = Path.Combine(dayDirectory, side);
            if (File.Exists(source) && !File.Exists(target))
            {
                File.Move(source, target, overwrite: false);
                added.Add(side);
            }
        }

        return added.Count == 0
            ? new DailyArchiveResult(name, date, DailyArchiveOutcome.Kept, "이 날의 폴더가 묶음에서 온 것이 아니라 건드리지 않았습니다")
            : new DailyArchiveResult(name, date, DailyArchiveOutcome.SideFilesAdded,
                $"이 날의 폴더가 묶음에서 온 것이 아니라 분봉은 그대로 두고 {string.Join(", ", added)}만 더했습니다 ({summary})");
    }

    /// <summary>The archive must hold exactly the day its name says, with that day's record.</summary>
    private static void CheckOneDay(MinuteBarBundleManifest manifest, DateOnly date)
    {
        if (manifest.Days is null)
        {
            throw new MinuteBarBundleException("This is not a daily archive (its manifest lists no day record).");
        }

        if (manifest.FileCount == 0 || manifest.FirstDate != date || manifest.LastDate != date)
        {
            throw new MinuteBarBundleException(
                $"The archive is named for {Format(date)} but holds {manifest.FirstDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "no bars"}" +
                (manifest.LastDate != manifest.FirstDate ? $" to {manifest.LastDate:yyyy-MM-dd}" : string.Empty) + ".");
        }

        if (manifest.Days.Count != 1 || manifest.Days[0].Date != date)
        {
            throw new MinuteBarBundleException($"The archive for {Format(date)} does not hold exactly that day's record.");
        }
    }

    private static bool HasWatchlist(string dayDirectory, DateOnly date)
    {
        try
        {
            return TradingDayRecordFile.TryRead(Path.Combine(dayDirectory, TradingDayRecord.FileName), date)?.Watchlist is not null;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    /// <summary>
    /// Days the folder lacks. A day's record names the business day before it; that day
    /// is a trading day, and every weekday strictly between the two is a holiday.
    /// </summary>
    private static (List<DateOnly> Missing, List<DateOnly> Unknown) FindGaps(string data, IReadOnlyList<DateOnly> localDays)
    {
        var have = localDays.ToHashSet();
        var trading = new HashSet<DateOnly>();
        var closed = new HashSet<DateOnly>();
        foreach (var day in localDays)
        {
            TradingDayRecord? record;
            try
            {
                record = TradingDayRecordFile.TryRead(Path.Combine(data, Format(day), TradingDayRecord.FileName), day);
            }
            catch (FormatException)
            {
                continue;
            }

            if (record?.Session.PreviousBusinessDay is { } previous && previous < day)
            {
                trading.Add(previous);
                for (var d = previous.AddDays(1); d < day; d = d.AddDays(1))
                {
                    closed.Add(d);
                }
            }
        }

        var missing = trading.Where(d => !have.Contains(d)).Order().ToList();
        var unknown = new List<DateOnly>();
        if (localDays.Count > 0)
        {
            for (var d = localDays[0]; d <= localDays[^1]; d = d.AddDays(1))
            {
                if (d.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday)
                    && !have.Contains(d) && !trading.Contains(d) && !closed.Contains(d))
                {
                    unknown.Add(d);
                }
            }
        }

        return (missing, unknown);
    }

    /// <summary>The symbols extra archives added to the day folder (its <c>import.json</c>'s <c>extras</c>).</summary>
    public static IReadOnlySet<string> ExtraSymbols(string dayDirectory) =>
        (ReadImportInfo(dayDirectory)?.Extras ?? []).SelectMany(e => e.Symbols).ToHashSet(StringComparer.Ordinal);

    internal static ImportInfo? ReadImportInfo(string dayDirectory)
    {
        var path = Path.Combine(dayDirectory, ImportFileName);
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<ImportInfo>(File.ReadAllText(path), JsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Writes <c>import.json</c> under a temporary name first, so it is never half written.</summary>
    internal static void WriteImportInfo(string dayDirectory, ImportInfo info)
    {
        var path = Path.Combine(dayDirectory, ImportFileName);
        var temporary = Path.Combine(dayDirectory, $".{ImportFileName}.{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(info, JsonOptions) + "\n");
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary))
            {
                File.Delete(temporary);
            }
        }
    }

    /// <summary>Temporary folders of a run that was interrupted.</summary>
    private static void RemoveLeftovers(string data)
    {
        foreach (var directory in Directory.EnumerateDirectories(data, TemporaryPrefix + "*"))
        {
            DeleteQuietly(directory);
        }
    }

    internal static string Sha256OfFile(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    internal static void DeleteQuietly(string directory)
    {
        try
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A leftover temporary folder is removed by the next run.
        }
    }

    internal static string Format(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>
    /// Which archive a day folder came from (all three null when only extra archives made it), and which
    /// extra archives added which symbols to it.
    /// </summary>
    internal sealed record ImportInfo(
        string? ArchiveFile,
        string? ArchiveSha256,
        DateTimeOffset? CreatedAt,
        IReadOnlyList<ExtraImportInfo>? Extras = null);

    /// <summary>One extra archive that added symbols to a day: its name, SHA-256 and the symbols it added.</summary>
    internal sealed record ExtraImportInfo(string Archive, string Sha256, IReadOnlyList<string> Symbols);
}
