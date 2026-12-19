using System.Globalization;
using Stonk.Core.MarketData;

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
/// <param name="Mismatched">Symbols whose last bar's close is more than 1% off the day's official close; not added.</param>
/// <param name="NoClose">Symbols with no official close to check against; not added, tried again on the next import.</param>
/// <param name="LeftAlone">Symbols of a day folder that did not come from an archive; nothing is added to such a folder.</param>
public sealed record ExtraArchiveResult(
    string FileName,
    DateOnly Date,
    bool Refused,
    string Detail,
    IReadOnlyList<string> Added,
    int AlreadyThere,
    IReadOnlyList<string> Mismatched,
    IReadOnlyList<string> NoClose,
    int LeftAlone)
{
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
}

/// <summary>
/// Adds the server's extra archives (<c>stonk-extra-YYYY-MM-DD-NN.tar.gz</c>, <see cref="ExtraArchive"/>,
/// docs/magic-formula-history.md section 7) to the price folder, one symbol file at a time:
/// <list type="bullet">
/// <item>An archive is checked like a daily archive (manifest, sizes, hashes) and must be marked <c>"kind": "extra"</c>,
/// hold only the day its name says and no day record. One that fails changes nothing.</item>
/// <item>A symbol file goes in only when the day has no file for that symbol; a file that is there (from the daily
/// archive) is never touched.</item>
/// <item>Its last bar's close must be within 1% of the day's official close (<see cref="ExtraCloseLookup"/>): a code
/// another company took over later could bring that company's bars. Without a close nothing is added yet.</item>
/// <item>What was added is written into the day's <c>import.json</c> under <c>extras</c> (archive, SHA-256, symbols).
/// A day that has no folder yet gets one made of the extra files alone, swapped in in one rename.</item>
/// </list>
/// The daily archives are imported first on every run, so when one replaces a day, the extra symbols come back in the
/// same run. Running it again changes nothing.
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
            var already = 0;
            foreach (var file in manifest.Files.OrderBy(f => f.Symbol, StringComparer.Ordinal))
            {
                var target = Path.Combine(dayDirectory, file.Symbol + MinuteBarFile.FileExtension);
                if (File.Exists(target))
                {
                    if (!recorded.Contains(file.Symbol) && DailyArchiveImporter.Sha256OfFile(target) == file.Sha256 && local is not null)
                    {
                        noted.Add(file.Symbol);
                    }
                    else
                    {
                        already++;
                    }

                    continue;
                }

                var close = closes?.Invoke(date, file.Symbol);
                if (close is not > 0m)
                {
                    noClose.Add(file.Symbol);
                    continue;
                }

                var bars = MinuteBarFile.Read(Path.Combine(unpackedDay, file.Symbol + MinuteBarFile.FileExtension)).Bars;
                if (bars.Count == 0 || Math.Abs(bars.MaxBy(b => b.Time)!.Close - close.Value) > close.Value * CloseTolerance)
                {
                    mismatched.Add(file.Symbol);
                    continue;
                }

                toAdd.Add(file.Symbol);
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
                            overwrite: false);
                    }

                    DailyArchiveImporter.WriteImportInfo(dayDirectory, info);
                }
            }

            var detail = string.Create(CultureInfo.InvariantCulture,
                $"종목 {manifest.FileCount}개: 더함 {added.Count}, 이미 있음 {already}, 종가 어긋남 {mismatched.Count}, 종가 없음 {noClose.Count}");
            if (mismatched.Count > 0)
            {
                detail += " (종가 어긋남: " + string.Join(", ", mismatched) + ")";
            }

            return new ExtraArchiveResult(name, date, false, detail, added, already, mismatched, noClose, 0);
        }
        finally
        {
            DailyArchiveImporter.DeleteQuietly(temporary);
        }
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
