using System.Globalization;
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
/// Reads and writes the price adjustment table, version 1 (docs/price-adjustment-format.md): UTF-8 CSV, one header
/// line, then one line per (symbol, day) whose factor is not 1, sorted by date then symbol. The research tool writes
/// it (<c>mf-history adjustments</c>); the backtest and, later, the server read it with <see cref="Read(TextReader, string)"/>.
/// Writing the same rows always gives the same bytes.
/// </summary>
public static class PriceAdjustmentFile
{
    public const string Header = "symbol,date,previous_date,previous_close,base_price,factor,share_ratio,cash_dividend,kind,flags";

    /// <summary>Decimal places kept for <c>factor</c>.</summary>
    public const int FactorDecimals = 12;

    /// <summary>Decimal places kept for <c>share_ratio</c>.</summary>
    public const int ShareRatioDecimals = 6;

    /// <summary>The largest allowed gap, in won, between <c>previous_close × factor</c> and <c>base_price</c> (the factor is rounded).</summary>
    public const decimal BasePriceTolerance = 0.01m;

    private const int Columns = 10;

    public static string KindName(PriceAdjustmentKind kind) => kind switch
    {
        PriceAdjustmentKind.SplitMerge => "split-merge",
        PriceAdjustmentKind.Rights => "rights",
        PriceAdjustmentKind.Relisting => "relisting",
        _ => "other"
    };

    public static PriceAdjustmentKind? ParseKind(string text) => text switch
    {
        "split-merge" => PriceAdjustmentKind.SplitMerge,
        "rights" => PriceAdjustmentKind.Rights,
        "relisting" => PriceAdjustmentKind.Relisting,
        "other" => PriceAdjustmentKind.Other,
        _ => null
    };

    /// <summary>Rounds a factor the way the file keeps it.</summary>
    public static decimal RoundFactor(decimal factor) => Math.Round(factor, FactorDecimals, MidpointRounding.ToEven);

    public static string Format(IEnumerable<PriceAdjustment> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        var text = new StringBuilder();
        text.Append(Header).Append('\n');
        foreach (var row in rows.OrderBy(r => r.Date).ThenBy(r => r.Symbol, StringComparer.Ordinal))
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

        return text.ToString();
    }

    /// <summary>UTF-8 without a byte order mark, <c>\n</c> line ends.</summary>
    public static byte[] ToBytes(IEnumerable<PriceAdjustment> rows) => new UTF8Encoding(false).GetBytes(Format(rows));

    public static IReadOnlyList<PriceAdjustment> Read(string path)
    {
        using var reader = new StreamReader(path, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: true);
        return Read(reader, path);
    }

    /// <summary>
    /// Reads every row and checks each one (docs/price-adjustment-format.md, "검사"). Any problem refuses the whole
    /// file: a table that is partly wrong would silently change the prices of some symbols.
    /// </summary>
    public static IReadOnlyList<PriceAdjustment> Read(TextReader reader, string source)
    {
        ArgumentNullException.ThrowIfNull(reader);
        var header = reader.ReadLine();
        if (header is null || header.TrimEnd('\r') != Header)
        {
            throw new PriceAdjustmentFormatException($"the first line must be '{Header}'.", source, 1);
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

            var row = ParseRow(line, source, lineNumber);
            if (!seen.Add((row.Symbol, row.Date)))
            {
                throw new PriceAdjustmentFormatException($"{row.Symbol} {row.Date:yyyy-MM-dd} appears twice.", source, lineNumber);
            }

            rows.Add(row);
        }

        return rows;
    }

    private static PriceAdjustment ParseRow(string line, string source, int lineNumber)
    {
        var cells = line.Split(',');
        if (cells.Length != Columns)
        {
            throw new PriceAdjustmentFormatException($"expected {Columns} columns, found {cells.Length}.", source, lineNumber);
        }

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
        if (factor == 1m)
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

        var kind = ParseKind(cells[8])
                   ?? throw new PriceAdjustmentFormatException($"unknown kind '{cells[8]}'.", source, lineNumber);
        var flags = cells[9].Length == 0 ? [] : cells[9].Split(';');
        foreach (var flag in flags)
        {
            if (flag.Length == 0 || !flag.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-'))
            {
                throw new PriceAdjustmentFormatException($"flag '{flag}' is not lower-case letters, digits and '-'.", source, lineNumber);
            }
        }

        return new PriceAdjustment(symbol, date, previousDate, previousClose, basePrice, factor, shareRatio, dividend, kind, flags);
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
