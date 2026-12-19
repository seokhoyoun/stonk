using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Stonk.Core.MarketData;

/// <summary>The price adjustment table could not be read: it does not follow docs/price-adjustment-format.md.</summary>
public sealed class PriceAdjustmentFormatException(string message, string source, int line)
    : Exception($"{source}:{line}: {message}")
{
    public string FilePath { get; } = source;

    public int Line { get; } = line;
}

/// <summary>
/// Reads and writes the price adjustment table, versions 1 and 2 (docs/price-adjustment-format.md): UTF-8 CSV, one
/// header line, then one line per (symbol, day) whose price factor is not 1 or that has a cash dividend (v2, H6),
/// sorted by date then symbol. The research tool writes it (<c>mf-history adjustments</c>); the backtest and the
/// server read both v1 and v2 with <see cref="Read(TextReader, string)"/>. Writing the same rows always gives the same bytes.
/// </summary>
public static class PriceAdjustmentFile
{
    public const string Header = "symbol,date,previous_date,previous_close,base_price,factor,share_ratio,cash_dividend,kind,flags";

    public const string HeaderV2 = "symbol,date,previous_date,previous_close,base_price,factor,share_ratio,cash_dividend,dividend_factor,record_date,pay_date,disclosed_date,kind,flags";

    /// <summary>Decimal places kept for <c>factor</c> and <c>dividend_factor</c>.</summary>
    public const int FactorDecimals = 12;

    /// <summary>Decimal places kept for <c>share_ratio</c>.</summary>
    public const int ShareRatioDecimals = 6;

    /// <summary>The largest allowed gap, in won, between <c>previous_close × factor</c> and <c>base_price</c> (and for dividend_factor).</summary>
    public const decimal BasePriceTolerance = 0.01m;

    /// <summary>Largest factor table file accepted by the server's fetch unit and <c>adjustments verify</c> (2 MB).</summary>
    public const int MaxBytes = 2 * 1024 * 1024;

    private const int ColumnsV1 = 10;
    private const int ColumnsV2 = 14;

    public static string KindName(PriceAdjustmentKind kind) => kind switch
    {
        PriceAdjustmentKind.SplitMerge => "split-merge",
        PriceAdjustmentKind.Rights => "rights",
        PriceAdjustmentKind.Relisting => "relisting",
        PriceAdjustmentKind.CashDividend => "cash-dividend",
        _ => "other"
    };

    public static PriceAdjustmentKind? ParseKind(string text) => text switch
    {
        "split-merge" => PriceAdjustmentKind.SplitMerge,
        "rights" => PriceAdjustmentKind.Rights,
        "relisting" => PriceAdjustmentKind.Relisting,
        "other" => PriceAdjustmentKind.Other,
        "cash-dividend" => PriceAdjustmentKind.CashDividend,
        _ => null
    };

    /// <summary>Rounds a factor the way the file keeps it.</summary>
    public static decimal RoundFactor(decimal factor) => Math.Round(factor, FactorDecimals, MidpointRounding.ToEven);

    /// <summary>Computes the rounded cash-dividend factor <c>1 − cashDividend / previousClose</c>.</summary>
    public static decimal ComputeDividendFactor(decimal previousClose, decimal cashDividend)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(previousClose);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(cashDividend);
        if (cashDividend >= previousClose)
        {
            throw new ArgumentOutOfRangeException(nameof(cashDividend), "cashDividend must be smaller than previousClose.");
        }

        return RoundFactor(1m - cashDividend / previousClose);
    }

    public static string Format(IEnumerable<PriceAdjustment> rows) => Format(rows, formatVersion: null);

    public static string Format(IEnumerable<PriceAdjustment> rows, int? formatVersion)
    {
        ArgumentNullException.ThrowIfNull(rows);
        var ordered = rows.OrderBy(r => r.Date).ThenBy(r => r.Symbol, StringComparer.Ordinal).ToList();
        var version = formatVersion ?? (ordered.Any(NeedsV2) ? 2 : 1);
        if (version is not (1 or 2))
        {
            throw new ArgumentOutOfRangeException(nameof(formatVersion), "formatVersion must be 1 or 2.");
        }

        var text = new StringBuilder();
        text.Append(version == 2 ? HeaderV2 : Header).Append('\n');
        foreach (var row in ordered)
        {
            if (version == 1)
            {
                text.Append(row.Symbol).Append(',')
                    .Append(row.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).Append(',')
                    .Append(row.PreviousDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).Append(',')
                    .Append(Number(row.PreviousClose)).Append(',')
                    .Append(Number(row.BasePrice)).Append(',')
                    .Append(Number(RoundFactor(row.Factor))).Append(',')
                    .Append(row.ShareRatio is { } ratio ? Number(Math.Round(ratio, ShareRatioDecimals, MidpointRounding.ToEven)) : string.Empty).Append(',')
                    .Append(row.CashDividend is { } dividend ? Number(dividend) : string.Empty).Append(',')
                    .Append(KindName(row.Kind)).Append(',')
                    .Append(string.Join(';', row.Flags))
                    .Append('\n');
            }
            else
            {
                text.Append(row.Symbol).Append(',')
                    .Append(row.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).Append(',')
                    .Append(row.PreviousDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).Append(',')
                    .Append(Number(row.PreviousClose)).Append(',')
                    .Append(Number(row.BasePrice)).Append(',')
                    .Append(Number(RoundFactor(row.Factor))).Append(',')
                    .Append(row.ShareRatio is { } ratio ? Number(Math.Round(ratio, ShareRatioDecimals, MidpointRounding.ToEven)) : string.Empty).Append(',')
                    .Append(row.CashDividend is { } dividend ? Number(dividend) : string.Empty).Append(',')
                    .Append(Number(RoundFactor(row.EffectiveDividendFactor))).Append(',')
                    .Append(row.RecordDate is { } rec ? rec.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : string.Empty).Append(',')
                    .Append(row.PayDate is { } pay ? pay.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : string.Empty).Append(',')
                    .Append(row.DisclosedDate is { } disc ? disc.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : string.Empty).Append(',')
                    .Append(KindName(row.Kind)).Append(',')
                    .Append(string.Join(';', row.Flags))
                    .Append('\n');
            }
        }

        return text.ToString();
    }

    /// <summary>UTF-8 without a byte order mark, <c>\n</c> line ends.</summary>
    public static byte[] ToBytes(IEnumerable<PriceAdjustment> rows) => new UTF8Encoding(false).GetBytes(Format(rows));

    /// <summary>UTF-8 without a byte order mark, <c>\n</c> line ends, in the chosen format version (1 or 2).</summary>
    public static byte[] ToBytes(IEnumerable<PriceAdjustment> rows, int formatVersion) =>
        new UTF8Encoding(false).GetBytes(Format(rows, formatVersion));

    public static IReadOnlyList<PriceAdjustment> Read(string path)
    {
        using var reader = new StreamReader(path, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: true);
        return Read(reader, path);
    }

    /// <summary>
    /// Reads every row and checks each one (docs/price-adjustment-format.md, "검사"). Accepts both v1 (10 columns)
    /// and v2 (14 columns, with cash dividends). Any problem refuses the whole file: a table that is partly wrong
    /// would silently change the prices of some symbols.
    /// </summary>
    public static IReadOnlyList<PriceAdjustment> Read(TextReader reader, string source)
    {
        ArgumentNullException.ThrowIfNull(reader);
        var header = reader.ReadLine()?.TrimEnd('\r');
        var version = header == Header ? 1 : header == HeaderV2 ? 2 : 0;
        if (version == 0)
        {
            throw new PriceAdjustmentFormatException($"the first line must be '{Header}' or '{HeaderV2}'.", source, 1);
        }

        var rows = new List<PriceAdjustment>();
        var seen = new HashSet<(string, DateOnly)>();
        var lineNumber = 1;
        while (reader.ReadLine() is { } raw)
        {
            lineNumber++;
            var line = raw.TrimEnd('\r');
            if (line.Length == 0)
            {
                continue;
            }

            var row = version == 1 ? ParseRowV1(line, source, lineNumber) : ParseRowV2(line, source, lineNumber);
            if (!seen.Add((row.Symbol, row.Date)))
            {
                throw new PriceAdjustmentFormatException($"{row.Symbol} {row.Date:yyyy-MM-dd} appears twice.", source, lineNumber);
            }

            rows.Add(row);
        }

        return rows;
    }

    private static bool NeedsV2(PriceAdjustment row) =>
        row.HasCashDividend
        || row.Kind == PriceAdjustmentKind.CashDividend
        || row.DividendFactor != 1m
        || row.RecordDate is not null
        || row.PayDate is not null
        || row.DisclosedDate is not null;

    /// <summary>Result of checking a factor table file on disk (<see cref="VerifyFile"/>).</summary>
    public sealed record Verification(
        IReadOnlyList<PriceAdjustment>? Rows,
        string? Sha256,
        string? Error);

    /// <summary>
    /// Reads and validates a factor table file from disk, enforcing <see cref="MaxBytes"/>, non-empty content,
    /// a trailing newline (catching truncated downloads), valid UTF-8, and every row rule in <see cref="Read(TextReader, string)"/>.
    /// Never throws for I/O or format errors: returns <see cref="Verification.Error"/> instead.
    /// </summary>
    public static Verification VerifyFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return new Verification(null, null, "no file path given.");
        }

        byte[] bytes;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
            {
                return new Verification(null, null, $"file '{path}' does not exist.");
            }

            if (info.Length == 0)
            {
                return new Verification(null, null, "the file is empty.");
            }

            if (info.Length > MaxBytes)
            {
                return new Verification(null, null, $"the file is larger than {MaxBytes} bytes.");
            }

            bytes = File.ReadAllBytes(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            return new Verification(null, null, $"could not read file: {ex.Message}");
        }

        if (bytes.Length == 0)
        {
            return new Verification(null, null, "the file is empty.");
        }

        if (bytes.Length > MaxBytes)
        {
            return new Verification(null, null, $"the file is larger than {MaxBytes} bytes.");
        }

        if (bytes[^1] != (byte)'\n')
        {
            return new Verification(null, null, "the file does not end with a newline (truncated).");
        }

        string text;
        try
        {
            var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
            text = bytes.AsSpan().StartsWith("\xEF\xBB\xBF"u8)
                ? utf8.GetString(bytes.AsSpan(3))
                : utf8.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            return new Verification(null, null, "the file is not valid UTF-8.");
        }

        try
        {
            using var reader = new StringReader(text);
            var rows = Read(reader, Path.GetFileName(path));
            var sha = Convert.ToHexStringLower(SHA256.HashData(bytes));
            return new Verification(rows, sha, null);
        }
        catch (PriceAdjustmentFormatException ex)
        {
            return new Verification(null, null, ex.Message);
        }
    }

    /// <summary>One-line verdict printed by both <c>Stonk.Worker adjustments verify</c> and <c>stonk-research adjustments verify</c>.</summary>
    public static string DescribeVerification(Verification result)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (result.Rows is null || result.Sha256 is null)
        {
            return $"refused: {result.Error ?? "unknown error"}";
        }

        var rows = result.Rows;
        var symbols = rows.Select(r => r.Symbol).Distinct(StringComparer.Ordinal).Count();
        var range = rows.Count == 0
            ? "none"
            : $"{rows.Min(r => r.Date):yyyy-MM-dd}..{rows.Max(r => r.Date):yyyy-MM-dd}";
        return string.Create(
            CultureInfo.InvariantCulture,
            $"ok rows={rows.Count} symbols={symbols} range={range} sha256={result.Sha256}");
    }

    private static PriceAdjustment ParseRowV1(string line, string source, int lineNumber)
    {
        var cells = line.Split(',');
        if (cells.Length != ColumnsV1)
        {
            throw new PriceAdjustmentFormatException($"expected {ColumnsV1} columns, found {cells.Length}.", source, lineNumber);
        }

        var (symbol, date, previousDate, previousClose, basePrice, factor, shareRatio, dividend) =
            ParseCommonColumns(cells, source, lineNumber, allowFactorOne: false);

        var kind = ParseKind(cells[8]);
        if (kind is null or PriceAdjustmentKind.CashDividend)
        {
            throw new PriceAdjustmentFormatException($"unknown kind '{cells[8]}'.", source, lineNumber);
        }

        var flags = ParseFlags(cells[9], source, lineNumber);
        var dividendFactor = dividend is > 0m && dividend.Value < previousClose
            ? ComputeDividendFactor(previousClose, dividend.Value)
            : 1m;
        return new PriceAdjustment(symbol, date, previousDate, previousClose, basePrice, factor, shareRatio, dividend, kind.Value, flags)
        {
            DividendFactor = dividendFactor
        };
    }

    private static PriceAdjustment ParseRowV2(string line, string source, int lineNumber)
    {
        var cells = line.Split(',');
        if (cells.Length != ColumnsV2)
        {
            throw new PriceAdjustmentFormatException($"expected {ColumnsV2} columns, found {cells.Length}.", source, lineNumber);
        }

        var (symbol, date, previousDate, previousClose, basePrice, factor, shareRatio, dividend) =
            ParseCommonColumns(cells, source, lineNumber, allowFactorOne: true);

        var dividendFactor = Positive(cells[8], "dividend_factor", source, lineNumber);
        if (dividendFactor > 1m)
        {
            throw new PriceAdjustmentFormatException("dividend_factor must be at most 1.", source, lineNumber);
        }

        DateOnly? recordDate = cells[9].Length == 0 ? null : Date(cells[9], "record_date", source, lineNumber);
        if (recordDate is { } rec && rec < date)
        {
            throw new PriceAdjustmentFormatException("record_date must not be before date (ex-dividend date).", source, lineNumber);
        }

        DateOnly? payDate = cells[10].Length == 0 ? null : Date(cells[10], "pay_date", source, lineNumber);
        DateOnly? disclosedDate = cells[11].Length == 0 ? null : Date(cells[11], "disclosed_date", source, lineNumber);

        var kind = ParseKind(cells[12])
                   ?? throw new PriceAdjustmentFormatException($"unknown kind '{cells[12]}'.", source, lineNumber);
        var flags = ParseFlags(cells[13], source, lineNumber);

        if (kind == PriceAdjustmentKind.CashDividend)
        {
            if (factor != 1m || basePrice != previousClose)
            {
                throw new PriceAdjustmentFormatException("cash-dividend row must have factor 1 and base_price equal to previous_close.", source, lineNumber);
            }

            if (dividend is not > 0m)
            {
                throw new PriceAdjustmentFormatException("cash-dividend row must have cash_dividend above 0.", source, lineNumber);
            }
        }
        else if (factor == 1m)
        {
            throw new PriceAdjustmentFormatException("factor 1 is only allowed on cash-dividend rows.", source, lineNumber);
        }

        if (dividend is null or 0m)
        {
            if (dividendFactor != 1m)
            {
                throw new PriceAdjustmentFormatException("dividend_factor must be 1 when cash_dividend is empty or 0.", source, lineNumber);
            }
        }
        else
        {
            if (dividend.Value >= previousClose)
            {
                throw new PriceAdjustmentFormatException("cash_dividend must be smaller than previous_close.", source, lineNumber);
            }

            if (dividendFactor >= 1m)
            {
                throw new PriceAdjustmentFormatException("dividend_factor must be below 1 when cash_dividend is above 0.", source, lineNumber);
            }

            var impliedDividend = previousClose * (1m - dividendFactor);
            if (Math.Abs(impliedDividend - dividend.Value) > BasePriceTolerance)
            {
                throw new PriceAdjustmentFormatException(
                    $"previous_close × (1 − dividend_factor) ({impliedDividend.ToString(CultureInfo.InvariantCulture)}) is not cash_dividend ({cells[7]}).",
                    source,
                    lineNumber);
            }
        }

        return new PriceAdjustment(symbol, date, previousDate, previousClose, basePrice, factor, shareRatio, dividend, kind, flags)
        {
            DividendFactor = dividendFactor,
            RecordDate = recordDate,
            PayDate = payDate,
            DisclosedDate = disclosedDate
        };
    }

    private static (
        string Symbol,
        DateOnly Date,
        DateOnly PreviousDate,
        decimal PreviousClose,
        decimal BasePrice,
        decimal Factor,
        decimal? ShareRatio,
        decimal? CashDividend) ParseCommonColumns(string[] cells, string source, int lineNumber, bool allowFactorOne)
    {
        var symbol = cells[0];
        if (symbol.Length != 6 || !symbol.All(char.IsAsciiLetterOrDigit))
        {
            throw new PriceAdjustmentFormatException($"symbol '{symbol}' is not a 6-character KRX code.", source, lineNumber);
        }

        var date = Date(cells[1], "date", source, lineNumber);
        var previousDate = Date(cells[2], "previous_date", source, lineNumber);
        if (previousDate >= date)
        {
            throw new PriceAdjustmentFormatException("previous_date must be before date.", source, lineNumber);
        }

        var previousClose = Positive(cells[3], "previous_close", source, lineNumber);
        var basePrice = Positive(cells[4], "base_price", source, lineNumber);
        var factor = Positive(cells[5], "factor", source, lineNumber);
        if (!allowFactorOne && factor == 1m)
        {
            throw new PriceAdjustmentFormatException("factor 1 is not written (only days whose factor is not 1).", source, lineNumber);
        }

        if (Math.Abs(previousClose * factor - basePrice) > BasePriceTolerance)
        {
            throw new PriceAdjustmentFormatException(
                $"previous_close × factor ({(previousClose * factor).ToString(CultureInfo.InvariantCulture)}) is not base_price ({cells[4]}).",
                source,
                lineNumber);
        }

        decimal? shareRatio = cells[6].Length == 0 ? null : Positive(cells[6], "share_ratio", source, lineNumber);
        decimal? dividend = null;
        if (cells[7].Length > 0)
        {
            dividend = Number(cells[7], "cash_dividend", source, lineNumber);
            if (dividend < 0m)
            {
                throw new PriceAdjustmentFormatException("cash_dividend must not be negative.", source, lineNumber);
            }
        }

        return (symbol, date, previousDate, previousClose, basePrice, factor, shareRatio, dividend);
    }

    private static string[] ParseFlags(string cell, string source, int lineNumber)
    {
        var flags = cell.Length == 0 ? [] : cell.Split(';');
        foreach (var flag in flags)
        {
            if (flag.Length == 0 || !flag.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-'))
            {
                throw new PriceAdjustmentFormatException($"flag '{flag}' is not lower-case letters, digits and '-'.", source, lineNumber);
            }
        }

        return flags;
    }

    private static string Number(decimal value) => value.ToString("0.############################", CultureInfo.InvariantCulture);

    private static DateOnly Date(string text, string column, string source, int line) =>
        DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
            ? day
            : throw new PriceAdjustmentFormatException($"{column} '{text}' is not YYYY-MM-DD.", source, line);

    private static decimal Number(string text, string column, string source, int line) =>
        text.Length > 0 && text[0] != '+'
        && decimal.TryParse(text, NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value)
            ? value
            : throw new PriceAdjustmentFormatException($"{column} '{text}' is not a number.", source, line);

    private static decimal Positive(string text, string column, string source, int line)
    {
        var value = Number(text, column, source, line);
        return value > 0m ? value : throw new PriceAdjustmentFormatException($"{column} must be above 0.", source, line);
    }
}
