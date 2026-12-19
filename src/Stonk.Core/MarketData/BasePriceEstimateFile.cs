using System.Globalization;
using System.Text;

namespace Stonk.Core.MarketData;

/// <summary>Outcome of the morning price-limit query and ±30% base-price inversion for one symbol on one day.</summary>
public enum BasePriceEstimateStatus
{
    /// <summary>Query succeeded and KRX ±30% inversion produced one or more candidate base prices.</summary>
    Ok,

    /// <summary>Query succeeded, but the symbol has no standard ±30% price limits (e.g. clearing trade or IPO day).</summary>
    NoLimits,

    /// <summary>Query failed (broker error, network error, 404, or unusable response).</summary>
    Failed
}

/// <summary>Flags written into the <c>flags</c> column of <see cref="BasePriceEstimateFile"/>.</summary>
public static class BasePriceEstimateFlags
{
    /// <summary>More than one KRX-aligned base price matched the price limits; <c>base_price</c> is the midpoint.</summary>
    public const string Estimated = "estimated";

    /// <summary>The estimated base price differs from the recorded previous close (not one of the exact matching candidates).</summary>
    public const string Changed = "changed";

    /// <summary>The price-limit query failed.</summary>
    public const string QueryFailed = "query-failed";

    /// <summary>The broker answered 404 (unknown or delisted symbol).</summary>
    public const string NotFound = "not-found";

    /// <summary>The broker returned null upper or lower limit price.</summary>
    public const string NoLimits = "no-limits";

    /// <summary>The broker returned limit prices that do not match any KRX ±30% base price.</summary>
    public const string NonStandardLimits = "non-standard-limits";
}

/// <summary>One symbol's morning base-price estimate on a trading day (docs/holding-period.md 5.4, H3).</summary>
public sealed record BasePriceEstimate(
    string Symbol,
    BasePriceEstimateStatus Status,
    decimal? UpperLimit,
    decimal? LowerLimit,
    decimal? BasePrice,
    decimal? CandidateMin,
    decimal? CandidateMax,
    int? CandidateCount,
    decimal? PreviousClose,
    decimal? EstimatedFactor,
    DateTimeOffset QueriedAt,
    IReadOnlyList<string> Flags)
{
    public bool HasFlag(string flag) => Flags.Contains(flag, StringComparer.Ordinal);
}

/// <summary>One parsed morning base-price estimate file (one trading day, all queried symbols).</summary>
public sealed record BasePriceEstimateFileContent(
    DateOnly Date,
    string Source,
    IReadOnlyList<BasePriceEstimate> Estimates);

/// <summary>
/// Reads and writes one trading day's morning base-price estimates (<c>base-prices/YYYY-MM-DD.csv</c> on the server,
/// <c>bars/YYYY-MM-DD/base-prices.csv</c> in daily archive format 3, docs/price-adjustment-format.md).
///
/// Format: UTF-8 without BOM, LF line ends, always written atomically and terminated with a newline (a file without a
/// trailing newline is refused as truncated).
/// </summary>
public static class BasePriceEstimateFile
{
    public const string Magic = "#stonk-base-prices";
    public const string FormatVersion = "v1";
    public const string ExpectedTimeZone = "Asia/Seoul";
    public const string SourceTossPriceLimits = "toss-price-limits";
    public const string Header = "symbol,status,upper_limit,lower_limit,base_price,candidate_min,candidate_max,candidate_count,previous_close,estimated_factor,queried_at,flags";
    public const string FileExtension = ".csv";

    /// <summary>File name inside a day folder of a daily archive (version 3) and after <c>import-days</c>.</summary>
    public const string DayFolderFileName = "base-prices.csv";

    private const int Columns = 12;
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public static string StatusName(BasePriceEstimateStatus status) => status switch
    {
        BasePriceEstimateStatus.Ok => "ok",
        BasePriceEstimateStatus.NoLimits => "no-limits",
        _ => "failed"
    };

    public static BasePriceEstimateStatus? ParseStatus(string text) => text switch
    {
        "ok" => BasePriceEstimateStatus.Ok,
        "no-limits" => BasePriceEstimateStatus.NoLimits,
        "failed" => BasePriceEstimateStatus.Failed,
        _ => null
    };

    public static string Format(DateOnly date, string source, IEnumerable<BasePriceEstimate> rows)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        ArgumentNullException.ThrowIfNull(rows);
        if (source.Any(c => char.IsWhiteSpace(c) || c == '='))
        {
            throw new ArgumentException($"Source '{source}' must not contain whitespace or '='.", nameof(source));
        }

        var ordered = rows.OrderBy(r => r.Symbol, StringComparer.Ordinal).ToList();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var text = new StringBuilder();
        text.Append(Magic).Append(' ').Append(FormatVersion)
            .Append(" date=").Append(date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))
            .Append(" tz=").Append(ExpectedTimeZone)
            .Append(" source=").Append(source)
            .Append('\n')
            .Append(Header).Append('\n');

        foreach (var row in ordered)
        {
            if (!MinuteBarFile.IsValidSymbol(row.Symbol))
            {
                throw new ArgumentException($"Symbol '{row.Symbol}' is not a valid 6-character KRX code.");
            }

            if (!seen.Add(row.Symbol))
            {
                throw new ArgumentException($"Symbol '{row.Symbol}' appears twice.");
            }

            var seoulTime = TimeZoneInfo.ConvertTime(row.QueriedAt, MarketTimeZone.Seoul);
            text.Append(row.Symbol).Append(',')
                .Append(StatusName(row.Status)).Append(',')
                .Append(FormatOptional(row.UpperLimit)).Append(',')
                .Append(FormatOptional(row.LowerLimit)).Append(',')
                .Append(FormatOptional(row.BasePrice)).Append(',')
                .Append(FormatOptional(row.CandidateMin)).Append(',')
                .Append(FormatOptional(row.CandidateMax)).Append(',')
                .Append(row.CandidateCount is { } count ? count.ToString(CultureInfo.InvariantCulture) : string.Empty).Append(',')
                .Append(FormatOptional(row.PreviousClose)).Append(',')
                .Append(row.EstimatedFactor is { } f ? FormatNumber(PriceAdjustmentFile.RoundFactor(f)) : string.Empty).Append(',')
                .Append(seoulTime.ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture)).Append(',')
                .Append(string.Join(';', row.Flags))
                .Append('\n');
        }

        return text.ToString();
    }

    public static byte[] ToBytes(DateOnly date, string source, IEnumerable<BasePriceEstimate> rows) =>
        Utf8NoBom.GetBytes(Format(date, source, rows));

    public static void Write(string path, DateOnly date, string source, IEnumerable<BasePriceEstimate> rows)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var bytes = ToBytes(date, source, rows);
        var full = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(full)!;
        Directory.CreateDirectory(directory);
        var temporary = Path.Combine(directory, $".{Path.GetFileName(full)}.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }

            File.Move(temporary, full, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary))
            {
                File.Delete(temporary);
            }
        }
    }

    public static BasePriceEstimateFileContent Read(string path) =>
        Parse(File.ReadAllText(path, Utf8NoBom), path);

    public static BasePriceEstimateFileContent Parse(string text, string source)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length == 0)
        {
            throw new FormatException($"{source}:1: file is empty.");
        }

        if (text[^1] != '\n')
        {
            throw new FormatException($"{source}: file does not end with a newline (truncated).");
        }

        var lines = text.Split('\n');
        // Trailing '\n' yields an empty last element; refuse interior empty lines.
        var count = lines.Length - 1;
        if (count < 2)
        {
            throw new FormatException($"{source}:1: missing header lines.");
        }

        var (date, fileSource) = ParseMeta(lines[0].TrimEnd('\r'), source);
        if (lines[1].TrimEnd('\r') != Header)
        {
            throw new FormatException($"{source}:2: expected header '{Header}'.");
        }

        var rows = new List<BasePriceEstimate>();
        string? previousSymbol = null;
        for (var i = 2; i < count; i++)
        {
            var lineNumber = i + 1;
            var line = lines[i].TrimEnd('\r');
            if (line.Length == 0)
            {
                throw new FormatException($"{source}:{lineNumber}: blank line is not allowed.");
            }

            var row = ParseRow(line, source, lineNumber);
            if (previousSymbol is not null && string.CompareOrdinal(row.Symbol, previousSymbol) <= 0)
            {
                throw new FormatException($"{source}:{lineNumber}: symbols must be sorted and unique ('{row.Symbol}' after '{previousSymbol}').");
            }

            previousSymbol = row.Symbol;
            rows.Add(row);
        }

        return new BasePriceEstimateFileContent(date, fileSource, rows);
    }

    private static (DateOnly Date, string Source) ParseMeta(string line, string where)
    {
        var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2 || parts[0] != Magic)
        {
            throw new FormatException($"{where}:1: must start with '{Magic}'.");
        }

        if (parts[1] != FormatVersion)
        {
            throw new FormatException($"{where}:1: unsupported version '{parts[1]}' (expected '{FormatVersion}').");
        }

        DateOnly? date = null;
        string? tz = null;
        string? src = null;
        for (var i = 2; i < parts.Length; i++)
        {
            var eq = parts[i].IndexOf('=');
            if (eq <= 0)
            {
                throw new FormatException($"{where}:1: invalid metadata token '{parts[i]}'.");
            }

            var key = parts[i][..eq];
            var value = parts[i][(eq + 1)..];
            switch (key)
            {
                case "date":
                    if (!DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
                    {
                        throw new FormatException($"{where}:1: invalid date '{value}'.");
                    }

                    date = parsed;
                    break;
                case "tz":
                    tz = value;
                    break;
                case "source":
                    src = value;
                    break;
            }
        }

        if (date is null || string.IsNullOrWhiteSpace(src) || tz != ExpectedTimeZone)
        {
            throw new FormatException($"{where}:1: missing or invalid date, tz ({ExpectedTimeZone}) or source.");
        }

        return (date.Value, src);
    }

    private static BasePriceEstimate ParseRow(string line, string where, int lineNumber)
    {
        var cells = line.Split(',');
        if (cells.Length != Columns)
        {
            throw new FormatException($"{where}:{lineNumber}: expected {Columns} columns, found {cells.Length}.");
        }

        var symbol = cells[0];
        if (!MinuteBarFile.IsValidSymbol(symbol))
        {
            throw new FormatException($"{where}:{lineNumber}: symbol '{symbol}' is not a 6-character KRX code.");
        }

        var status = ParseStatus(cells[1])
                     ?? throw new FormatException($"{where}:{lineNumber}: unknown status '{cells[1]}'.");

        var upper = OptionalPositive(cells[2], "upper_limit", where, lineNumber);
        var lower = OptionalPositive(cells[3], "lower_limit", where, lineNumber);
        var basePrice = OptionalPositive(cells[4], "base_price", where, lineNumber);
        var candMin = OptionalPositive(cells[5], "candidate_min", where, lineNumber);
        var candMax = OptionalPositive(cells[6], "candidate_max", where, lineNumber);
        int? candCount = null;
        if (cells[7].Length > 0)
        {
            if (!int.TryParse(cells[7], NumberStyles.None, CultureInfo.InvariantCulture, out var parsedCount) || parsedCount <= 0)
            {
                throw new FormatException($"{where}:{lineNumber}: candidate_count '{cells[7]}' must be a positive integer.");
            }

            candCount = parsedCount;
        }

        var prevClose = OptionalPositive(cells[8], "previous_close", where, lineNumber);
        var factor = OptionalPositive(cells[9], "estimated_factor", where, lineNumber);

        if (!DateTimeOffset.TryParse(cells[10], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var queriedAt))
        {
            throw new FormatException($"{where}:{lineNumber}: queried_at '{cells[10]}' is not an ISO-8601 timestamp.");
        }

        var flags = cells[11].Length == 0 ? [] : cells[11].Split(';');
        foreach (var flag in flags)
        {
            if (flag.Length == 0 || !flag.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-'))
            {
                throw new FormatException($"{where}:{lineNumber}: flag '{flag}' is not lower-case letters, digits and '-'.");
            }
        }

        if (status == BasePriceEstimateStatus.Ok)
        {
            if (upper is null || lower is null || basePrice is null || candMin is null || candMax is null || candCount is null)
            {
                throw new FormatException($"{where}:{lineNumber}: status 'ok' requires limits, base_price and candidate bounds.");
            }

            if (upper < lower || candMin > basePrice || basePrice > candMax)
            {
                throw new FormatException($"{where}:{lineNumber}: inconsistent limit or candidate bounds.");
            }
        }
        else if (basePrice is not null || candMin is not null || candMax is not null || candCount is not null || factor is not null)
        {
            throw new FormatException($"{where}:{lineNumber}: status '{cells[1]}' must not carry base_price or estimated_factor.");
        }

        return new BasePriceEstimate(symbol, status, upper, lower, basePrice, candMin, candMax, candCount, prevClose, factor, queriedAt, flags);
    }

    private static decimal? OptionalPositive(string text, string column, string where, int lineNumber)
    {
        if (text.Length == 0)
        {
            return null;
        }

        if (text[0] == '+' || !decimal.TryParse(text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value) || value <= 0m)
        {
            throw new FormatException($"{where}:{lineNumber}: {column} '{text}' must be a positive number.");
        }

        return value;
    }

    private static string FormatOptional(decimal? value) => value is { } d ? FormatNumber(d) : string.Empty;

    private static string FormatNumber(decimal value) => value.ToString("0.############################", CultureInfo.InvariantCulture);
}

/// <summary>Folder of per-day morning base-price estimate files: <c>&lt;directory&gt;/YYYY-MM-DD.csv</c>.</summary>
public sealed class BasePriceEstimateStore
{
    public BasePriceEstimateStore(string directory, string source = BasePriceEstimateFile.SourceTossPriceLimits)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        DirectoryPath = Path.GetFullPath(directory);
        Source = source;
    }

    public string DirectoryPath { get; }

    public string Source { get; }

    public string GetPath(DateOnly date) =>
        Path.Combine(DirectoryPath, date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + BasePriceEstimateFile.FileExtension);

    public BasePriceEstimateFileContent? TryRead(DateOnly date)
    {
        var path = GetPath(date);
        return File.Exists(path) ? BasePriceEstimateFile.Read(path) : null;
    }

    public void Write(DateOnly date, IEnumerable<BasePriceEstimate> rows) =>
        BasePriceEstimateFile.Write(GetPath(date), date, Source, rows);

    public IReadOnlyList<DateOnly> ListDates()
    {
        if (!Directory.Exists(DirectoryPath))
        {
            return [];
        }

        var dates = new List<DateOnly>();
        foreach (var file in Directory.EnumerateFiles(DirectoryPath, "*" + BasePriceEstimateFile.FileExtension))
        {
            var name = Path.GetFileNameWithoutExtension(file);
            if (DateOnly.TryParseExact(name, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            {
                dates.Add(date);
            }
        }

        dates.Sort();
        return dates;
    }

    /// <summary>Deletes estimate files dated strictly before <paramref name="oldestKept"/>.</summary>
    public int DeleteBefore(DateOnly oldestKept)
    {
        var deleted = 0;
        foreach (var date in ListDates())
        {
            if (date >= oldestKept)
            {
                break;
            }

            var path = GetPath(date);
            if (File.Exists(path))
            {
                File.Delete(path);
                deleted++;
            }
        }

        return deleted;
    }
}
