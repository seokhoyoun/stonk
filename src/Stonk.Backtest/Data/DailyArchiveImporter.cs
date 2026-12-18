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

    /// <summary>The data folder holds the day from the same or a newer archive, or from somewhere else; it is not touched.</summary>
    Kept,

    /// <summary>The archive is damaged or not what its name says; nothing was changed for it.</summary>
    Refused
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
public sealed record DailyArchiveImport(
    IReadOnlyList<DailyArchiveResult> Results,
    IReadOnlyList<DateOnly> LocalDays,
    IReadOnlyList<DateOnly> MissingTradingDays,
    IReadOnlyList<DateOnly> UnknownWeekdays)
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
/// and <c>import.json</c> (which archive it came from).
/// </summary>
public static class DailyArchiveImporter
{
    public const string ImportFileName = "import.json";
    private const string TemporaryPrefix = ".import-";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    public static DailyArchiveImport Import(string archivesDirectory, string dataDirectory)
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

        var store = new MinuteBarStore(data);
        var localDays = store.ListDates().Where(d => store.ListSymbols(d).Count > 0).ToList();
        var (missing, unknown) = FindGaps(data, localDays);
        return new DailyArchiveImport(results, localDays, missing, unknown);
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
            File.WriteAllText(Path.Combine(unpackedDay, ImportFileName), JsonSerializer.Serialize(info, JsonOptions) + "\n");
            var summary = $"종목 {manifest.SymbolCount}개, 봉 {manifest.BarCount}개" +
                          (HasWatchlist(unpackedDay, date) ? ", 그날의 감시 종목 있음" : ", 그날의 감시 종목 기록 없음");

            if (!Directory.Exists(dayDirectory))
            {
                Directory.Move(unpackedDay, dayDirectory);
                return new DailyArchiveResult(name, date, DailyArchiveOutcome.Added, summary);
            }

            if (local is null)
            {
                return new DailyArchiveResult(name, date, DailyArchiveOutcome.Kept,
                    "이 날의 폴더가 묶음에서 온 것이 아니라 건드리지 않았습니다");
            }

            if (manifest.CreatedAt <= local.CreatedAt)
            {
                return new DailyArchiveResult(name, date, DailyArchiveOutcome.Kept, "있는 것이 같거나 더 새 묶음에서 왔습니다");
            }

            // A newer archive of a day already here (the server re-wrote it after the backfill
            // added a symbol or final bars). Swap whole folders so the day is never half old, half new.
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
            return new DailyArchiveResult(name, date, DailyArchiveOutcome.Updated, summary + " (더 새 묶음으로 바꿈)");
        }
        finally
        {
            DeleteQuietly(temporary);
        }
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

    private static ImportInfo? ReadImportInfo(string dayDirectory)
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

    /// <summary>Temporary folders of a run that was interrupted.</summary>
    private static void RemoveLeftovers(string data)
    {
        foreach (var directory in Directory.EnumerateDirectories(data, TemporaryPrefix + "*"))
        {
            DeleteQuietly(directory);
        }
    }

    private static string Sha256OfFile(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    private static void DeleteQuietly(string directory)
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

    private static string Format(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>Which archive a day folder came from.</summary>
    private sealed record ImportInfo(string ArchiveFile, string ArchiveSha256, DateTimeOffset CreatedAt);
}
