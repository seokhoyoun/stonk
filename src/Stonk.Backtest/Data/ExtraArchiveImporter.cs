using System.Globalization;
using Stonk.Core.MarketData;
using Stonk.Core.Models;

namespace Stonk.Backtest.Data;

/// <summary>
/// The official close (data.go.kr's <c>clpr</c>) of <paramref name="symbol"/> on <paramref name="date"/>, or null
/// when it is not known (the day's prices have not been fetched, or the symbol is not in them).
/// </summary>
public delegate decimal? ExtraCloseLookup(DateOnly date, string symbol);

/// <summary>What happened to one extra archive.</summary>
/// <param name="Refused">The archive is damaged or not an extra archive of the day its name says; nothing was changed.</param>
/// <param name="Added">The symbols whose files were added to the day.</param>
/// <param name="AlreadyThere">Symbols the day already had (from the daily archive, or added by this archive before).</param>
/// <param name="Replaced">
/// Of <paramref name="Added"/>, the symbols whose file in the day replaced one that stopped at 15:30 on a day that closes
/// at 16:30 (a CSAT day, <see cref="KrxSessionDays"/>): the archive brings the whole day and passed the close check.
/// </param>
/// <param name="Mismatched">Symbols whose closing bar's close is more than 1% off the day's official close; not added.</param>
/// <param name="NoClose">Symbols with no official close to check against; not added, tried again on the next import.</param>
/// <param name="LeftAlone">Symbols of a day folder that did not come from an archive; nothing is added to such a folder.</param>
/// <param name="NoClosingBar">
/// Symbols of a day whose session ends after 15:30 (<see cref="KrxSessionDays"/>, a CSAT day) whose file stops before
/// the day's closing bar: the bars of the session's last hour are missing, so the file is not added (and its close is not
/// compared). Tried again on the next import, so a later archive with the whole day is added.
/// </param>
public sealed record ExtraArchiveResult(
    string FileName,
    DateOnly Date,
    bool Refused,
    string Detail,
    IReadOnlyList<string> Added,
    int AlreadyThere,
    IReadOnlyList<string> Mismatched,
    IReadOnlyList<string> NoClose,
    int LeftAlone,
    IReadOnlyList<string>? NoClosingBar = null,
    IReadOnlyList<string>? Replaced = null)
{
    public IReadOnlyList<string> NoClosingBar { get; init; } = NoClosingBar ?? [];

    public IReadOnlyList<string> Replaced { get; init; } = Replaced ?? [];

    public static ExtraArchiveResult Refuse(string fileName, DateOnly date, string detail) =>
        new(fileName, date, true, detail, [], 0, [], [], 0);
}

/// <summary>The extra archives of one import.</summary>
public sealed record ExtraArchiveImport(IReadOnlyList<ExtraArchiveResult> Results)
{
    public int Archives => Results.Count;

    public int Added => Results.Sum(r => r.Added.Count);

    public int AlreadyThere => Results.Sum(r => r.AlreadyThere);

    public int Refused => Results.Count(r => r.Refused);

    public int Mismatched => Results.Sum(r => r.Mismatched.Count);

    public int NoClose => Results.Sum(r => r.NoClose.Count);

    public int LeftAlone => Results.Sum(r => r.LeftAlone);

    public int NoClosingBar => Results.Sum(r => r.NoClosingBar.Count);

    public int Replaced => Results.Sum(r => r.Replaced.Count);
}

/// <summary>
/// Adds the server's extra archives (<c>stonk-extra-YYYY-MM-DD-NN.tar.gz</c>, <see cref="ExtraArchive"/>,
/// docs/magic-formula-history.md section 7) to the price folder, one symbol file at a time:
/// <list type="bullet">
/// <item>An archive is checked like a daily archive (manifest, sizes, hashes) and must be marked <c>"kind": "extra"</c>,
/// hold only the day its name says and no day record. One that fails changes nothing.</item>
/// <item>A symbol file goes in only when the day has no file for that symbol; a file that is there (from the daily
/// archive) is not touched. The one exception: on a day that closes after 15:30 (a CSAT day), a file there that stops
/// before the day's closing bar (the server kept 09:00~15:30 only) is replaced by an archive's file that has the closing
/// bar and passes the close check below.</item>
/// <item>The close of its closing bar (the last bar at or before the day's close, <see cref="KrxSessionDays"/>: 15:30,
/// on a CSAT day 16:30) must be within 1% of the day's official close (<see cref="ExtraCloseLookup"/>): a code another
/// company took over later could bring that company's bars. Without a close nothing is added yet. On a day that closes
/// after 15:30, a file that stops before the closing bar (the server kept 09:00~15:30 only) is not added either.</item>
/// <item>What was added is written into the day's <c>import.json</c> under <c>extras</c> (archive, SHA-256, symbols).
/// A day that has no folder yet gets one made of the extra files alone, swapped in in one rename.</item>
/// </list>
/// The daily archives are imported first on every run, so when one replaces a day, the extra symbols come back in the
/// same run. Running it again changes nothing. A symbol left out (no close, a close that did not match, no closing bar)
/// is not written down anywhere, so every import checks it again.
/// </summary>
public static class ExtraArchiveImporter
{
    /// <summary>The largest difference between the last bar's close and the official close, as a share of the latter.</summary>
    public const decimal CloseTolerance = 0.01m;

    public static ExtraArchiveImport Import(string extraDirectory, string dataDirectory, ExtraCloseLookup? closes)
    {
        var archives = Directory.EnumerateFiles(extraDirectory)
            .Select(path => (Path: path, Ok: ExtraArchive.TryParseFileName(System.IO.Path.GetFileName(path), out var date, out var number), Date: date, Number: number))
            .Where(a => a.Ok)
            .OrderBy(a => a.Date)
            .ThenBy(a => a.Number)
            .ToList();

        var results = new List<ExtraArchiveResult>();
        foreach (var archive in archives)
        {
            results.Add(ImportOne(archive.Path, archive.Date, dataDirectory, closes));
        }

        return new ExtraArchiveImport(results);
    }

    private static ExtraArchiveResult ImportOne(string archivePath, DateOnly date, string data, ExtraCloseLookup? closes)
    {
        var name = Path.GetFileName(archivePath);
        string archiveSha;
        try
        {
            archiveSha = DailyArchiveImporter.Sha256OfFile(archivePath);
        }
        catch (IOException ex)
        {
            return ExtraArchiveResult.Refuse(name, date, "읽을 수 없습니다: " + ex.Message);
        }

        var temporary = Path.Combine(data, $"{DailyArchiveImporter.TemporaryPrefix}{Guid.NewGuid():N}");
        try
        {
            MinuteBarBundleManifest manifest;
            try
            {
                manifest = MinuteBarBundle.Extract(archivePath, temporary);
                CheckExtra(manifest, date);
            }
            catch (MinuteBarBundleException ex)
            {
                return ExtraArchiveResult.Refuse(name, date, ex.Message);
            }

            var unpackedDay = Path.Combine(temporary, MinuteBarBundle.BarsFolder, DailyArchiveImporter.Format(date));
            var dayDirectory = Path.Combine(data, DailyArchiveImporter.Format(date));
            var dayExists = Directory.Exists(dayDirectory);
            var local = dayExists ? DailyArchiveImporter.ReadImportInfo(dayDirectory) : null;
            if (dayExists && local is null)
            {
                return new ExtraArchiveResult(name, date, false, "그날 폴더가 묶음에서 온 것이 아니라 건드리지 않았습니다", [], 0, [], [], manifest.FileCount);
            }

            var recorded = local?.Extras?.FirstOrDefault(e => e.Sha256 == archiveSha)?.Symbols.ToHashSet(StringComparer.Ordinal)
                           ?? new HashSet<string>(StringComparer.Ordinal);
            var toAdd = new List<string>();
            var noted = new List<string>(); // already in the day folder with this archive's very bytes, but not written down (an interrupted run)
            var mismatched = new List<string>();
            var noClose = new List<string>();
            var noClosingBar = new List<string>();
            var replace = new List<string>(); // CSAT-day files cut at 15:30 that this archive's whole day replaces
            var hours = KrxSessionDays.For(date);
            var already = 0;
            foreach (var file in manifest.Files.OrderBy(f => f.Symbol, StringComparer.Ordinal))
            {
                var target = Path.Combine(dayDirectory, file.Symbol + MinuteBarFile.FileExtension);
                var replacing = false;
                if (File.Exists(target))
                {
                    if (!recorded.Contains(file.Symbol) && DailyArchiveImporter.Sha256OfFile(target) == file.Sha256 && local is not null)
                    {
                        noted.Add(file.Symbol);
                        continue;
                    }

                    if (!IsCutShort(target, hours)
                        || hours.LacksLateClose(MinuteBarFile.Read(Path.Combine(unpackedDay, file.Symbol + MinuteBarFile.FileExtension)).Bars))
                    {
                        already++;
                        continue;
                    }

                    replacing = true; // checked like a new file below; left as it is when that fails
                }

                var close = closes?.Invoke(date, file.Symbol);
                if (close is not > 0m)
                {
                    noClose.Add(file.Symbol);
                    continue;
                }

                var bars = MinuteBarFile.Read(Path.Combine(unpackedDay, file.Symbol + MinuteBarFile.FileExtension)).Bars;
                var closing = ClosingBar(bars, hours);
                if (hours.ClosesLate && (closing is null || closing.Time < hours.Close.AddMinutes(-1)))
                {
                    // The closing auction of a non-NXT symbol is in the bar before the close (15:29 on an ordinary day),
                    // so either of the last two minutes counts as the closing bar.
                    noClosingBar.Add(file.Symbol);
                    continue;
                }

                if (closing is null || Math.Abs(closing.Close - close.Value) > close.Value * CloseTolerance)
                {
                    mismatched.Add(file.Symbol);
                    continue;
                }

                toAdd.Add(file.Symbol);
                if (replacing)
                {
                    replace.Add(file.Symbol);
                }
            }

            var added = toAdd.Concat(noted).Order(StringComparer.Ordinal).ToList();
            if (added.Count > 0)
            {
                var symbols = recorded.Concat(added).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
                var extras = (local?.Extras ?? []).Where(e => e.Sha256 != archiveSha)
                    .Append(new DailyArchiveImporter.ExtraImportInfo(name, archiveSha, symbols))
                    .OrderBy(e => e.Archive, StringComparer.Ordinal)
                    .ToList();
                var info = (local ?? new DailyArchiveImporter.ImportInfo(null, null, null)) with { Extras = extras };
                if (!dayExists)
                {
                    // A new day made of the extra files alone: prepare it whole, then one rename.
                    foreach (var file in Directory.EnumerateFiles(unpackedDay))
                    {
                        if (!toAdd.Contains(Path.GetFileNameWithoutExtension(file), StringComparer.Ordinal))
                        {
                            File.Delete(file);
                        }
                    }

                    DailyArchiveImporter.WriteImportInfo(unpackedDay, info);
                    Directory.Move(unpackedDay, dayDirectory);
                }
                else
                {
                    foreach (var symbol in toAdd)
                    {
                        File.Move(
                            Path.Combine(unpackedDay, symbol + MinuteBarFile.FileExtension),
                            Path.Combine(dayDirectory, symbol + MinuteBarFile.FileExtension),
                            overwrite: replace.Contains(symbol, StringComparer.Ordinal));
                    }

                    DailyArchiveImporter.WriteImportInfo(dayDirectory, info);
                }
            }

            var detail = string.Create(CultureInfo.InvariantCulture,
                $"종목 {manifest.FileCount}개: 더함 {added.Count}, 이미 있음 {already}, 종가 어긋남 {mismatched.Count}, 종가 없음 {noClose.Count}");
            if (noClosingBar.Count > 0)
            {
                detail += string.Create(CultureInfo.InvariantCulture,
                    $", 마감 봉 없음 {noClosingBar.Count} ({hours.Close:HH\\:mm} 마감인 날인데 파일이 그 전에 끝남)");
            }

            if (replace.Count > 0)
            {
                detail += string.Create(CultureInfo.InvariantCulture,
                    $" (더함 가운데 {replace.Count}개는 15:30에서 끊긴 파일을 {hours.Close:HH\\:mm}까지 있는 것으로 바꿈: {string.Join(", ", replace)})");
            }

            if (mismatched.Count > 0)
            {
                detail += " (종가 어긋남: " + string.Join(", ", mismatched) + ")";
            }

            if (noClosingBar.Count > 0)
            {
                detail += " (마감 봉 없음: " + string.Join(", ", noClosingBar) + ")";
            }

            return new ExtraArchiveResult(name, date, false, detail, added, already, mismatched, noClose, 0, noClosingBar, replace);
        }
        finally
        {
            DailyArchiveImporter.DeleteQuietly(temporary);
        }
    }

    /// <summary>Whether the day folder's file of a day that closes after 15:30 stops before that close (cut at 15:30). A file that cannot be read is left alone.</summary>
    private static bool IsCutShort(string path, KrxSessionHours hours)
    {
        if (!hours.ClosesLate)
        {
            return false;
        }

        try
        {
            return hours.LacksLateClose(MinuteBarFile.Read(path).Bars);
        }
        catch (MinuteBarFormatException)
        {
            return false;
        }
    }

    /// <summary>The day's closing bar: the last bar at or before the day's close, or <c>null</c> when there is none.</summary>
    public static MinuteBar? ClosingBar(IReadOnlyList<MinuteBar> bars, KrxSessionHours hours)
    {
        MinuteBar? last = null;
        foreach (var bar in bars)
        {
            if (bar.Time <= hours.Close && (last is null || bar.Time > last.Time))
            {
                last = bar;
            }
        }

        return last;
    }

    /// <summary>An extra archive holds bars of exactly the day its name says, and no day record.</summary>
    private static void CheckExtra(MinuteBarBundleManifest manifest, DateOnly date)
    {
        if (manifest.Kind != ExtraArchive.Kind)
        {
            throw new MinuteBarBundleException($"This is not an extra archive (its manifest is not marked \"kind\": \"{ExtraArchive.Kind}\").");
        }

        if (manifest.Days is { Count: > 0 })
        {
            throw new MinuteBarBundleException("An extra archive must not hold a day record (day.json).");
        }

        if (manifest.FileCount == 0 || manifest.FirstDate != date || manifest.LastDate != date)
        {
            throw new MinuteBarBundleException(
                $"The archive is named for {DailyArchiveImporter.Format(date)} but holds {manifest.FirstDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "no bars"}" +
                (manifest.LastDate != manifest.FirstDate ? $" to {manifest.LastDate:yyyy-MM-dd}" : string.Empty) + ".");
        }
    }
}
