using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Stonk.Core.Models;

namespace Stonk.Core.MarketData;

/// <summary>What one minute-bar file holds.</summary>
/// <param name="Source">Where the bars came from, e.g. <c>synthetic</c>. See <see cref="MinuteBarFile"/>.</param>
/// <param name="HadIncompleteLastLine">
/// True when the file ended in a line without a line break (a write that was cut off).
/// That line is not in <paramref name="Bars"/>.
/// </param>
public sealed record MinuteBarFileContent(
    string Symbol,
    DateOnly Date,
    string Source,
    IReadOnlyList<MinuteBar> Bars,
    bool HadIncompleteLastLine);

/// <summary>
/// Reads and writes the minute-bar file format, version 1 (docs/minute-bar-format.md):
/// one file per symbol per trading day, a metadata line, a header line, then one
/// row per minute that has a bar.
/// </summary>
public static partial class MinuteBarFile
{
    public const string Magic = "#stonk-minute-bars";
    public const string FormatVersion = "v1";
    public const string Header = "time,open,high,low,close,volume";
    public const string FileExtension = ".csv";

    /// <summary>Bars made up by the synthetic generator. Results on them mean nothing.</summary>
    public const string SourceSynthetic = "synthetic";

    /// <summary>
    /// Bars the worker collected minute by minute during the session from the
    /// broker's candle query. Each bar is exact, but the file may miss minutes
    /// (the program was not running) and its closing bar may not be final yet.
    /// </summary>
    public const string SourceTossCandlesLive = "toss-candles-live";

    /// <summary>
    /// Bars fetched from the broker's candle query after the session ended (or for
    /// a past day): the whole regular session, with its final values.
    /// </summary>
    public const string SourceTossCandles = "toss-candles";

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public static bool IsValidSymbol(string? symbol) => symbol is not null && SymbolRegex().IsMatch(symbol);

    public static bool IsValidSource(string? source) => source is not null && SourceRegex().IsMatch(source);

    public static MinuteBarFileContent Read(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        string text;
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        using (var reader = new StreamReader(stream, Utf8NoBom, detectEncodingFromByteOrderMarks: true))
        {
            text = reader.ReadToEnd();
        }

        return Parse(text, path);
    }

    /// <summary>
    /// The <c>source</c> of a file, read from its first line only, or <c>null</c> when
    /// the file is missing or its first line is not a valid metadata line.
    /// </summary>
    public static string? TryReadSource(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Utf8NoBom, detectEncodingFromByteOrderMarks: true);
            var first = reader.ReadLine();
            return first is null ? null : ParseMetadata(first, path).Source;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or MinuteBarFormatException)
        {
            return null;
        }
    }

    public static MinuteBarFileContent Parse(string text, string? path = null)
    {
        ArgumentNullException.ThrowIfNull(text);

        // A last line without a line break is a write that was cut off: drop it.
        var hadIncompleteLastLine = text.Length > 0 && text[^1] != '\n';
        var lines = text.Split('\n');
        var completeLineCount = lines.Length - 1; // the piece after the last '\n' is not a complete line

        if (completeLineCount < 2)
        {
            throw new MinuteBarFormatException(
                "the file must start with a metadata line and a header line, each ended by a line break.", path);
        }

        var (symbol, date, source) = ParseMetadata(TrimCarriageReturn(lines[0]), path);

        if (TrimCarriageReturn(lines[1]) != Header)
        {
            throw new MinuteBarFormatException($"header must be exactly '{Header}'.", path, 2);
        }

        var bars = new List<MinuteBar>(Math.Max(0, completeLineCount - 2));
        TimeOnly? previousTime = null;
        for (var i = 2; i < completeLineCount; i++)
        {
            var lineNumber = i + 1;
            var line = TrimCarriageReturn(lines[i]);
            if (line.Length == 0)
            {
                throw new MinuteBarFormatException("empty lines are not allowed.", path, lineNumber);
            }

            var bar = ParseRow(line, symbol, date, path, lineNumber);
            if (previousTime is not null && bar.Time <= previousTime)
            {
                throw new MinuteBarFormatException(
                    $"time {bar.Time:HH\\:mm} is not after the previous row ({previousTime:HH\\:mm}); rows must be in ascending order without repeats.",
                    path,
                    lineNumber);
            }

            previousTime = bar.Time;
            bars.Add(bar);
        }

        return new MinuteBarFileContent(symbol, date, source, bars.AsReadOnly(), hadIncompleteLastLine);
    }

    /// <summary>The exact text of a file holding <paramref name="bars"/>.</summary>
    public static string Format(string symbol, DateOnly date, string source, IEnumerable<MinuteBar> bars)
    {
        ArgumentNullException.ThrowIfNull(bars);
        if (!IsValidSymbol(symbol))
        {
            throw new ArgumentException($"'{symbol}' is not a 6-character KRX stock code.", nameof(symbol));
        }

        if (!IsValidSource(source))
        {
            throw new ArgumentException($"source '{source}' must match [a-z0-9-]+.", nameof(source));
        }

        var builder = new StringBuilder();
        builder.Append(Magic).Append(' ').Append(FormatVersion)
            .Append(" symbol=").Append(symbol)
            .Append(" date=").Append(date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))
            .Append(" tz=").Append(MarketTimeZone.SeoulId)
            .Append(" source=").Append(source)
            .Append('\n');
        builder.Append(Header).Append('\n');

        TimeOnly? previousTime = null;
        foreach (var bar in bars)
        {
            ArgumentNullException.ThrowIfNull(bar);
            if (bar.Symbol != symbol || bar.Date != date)
            {
                throw new ArgumentException(
                    $"bar {bar.Symbol} {bar.Date:yyyy-MM-dd} {bar.Time:HH\\:mm} does not belong in the file for {symbol} {date:yyyy-MM-dd}.",
                    nameof(bars));
            }

            if (bar.Time.Second != 0 || bar.Time.Millisecond != 0)
            {
                throw new ArgumentException($"bar time {bar.Time:HH\\:mm\\:ss} is not a whole minute.", nameof(bars));
            }

            if (previousTime is not null && bar.Time <= previousTime)
            {
                throw new ArgumentException("bars must be in ascending time order without repeats.", nameof(bars));
            }

            var problem = DescribeProblem(bar.Open, bar.High, bar.Low, bar.Close, bar.Volume);
            if (problem is not null)
            {
                throw new ArgumentException($"bar at {bar.Time:HH\\:mm}: {problem}", nameof(bars));
            }

            previousTime = bar.Time;
            builder.Append(bar.Time.ToString("HH\\:mm", CultureInfo.InvariantCulture)).Append(',')
                .Append(FormatPrice(bar.Open)).Append(',')
                .Append(FormatPrice(bar.High)).Append(',')
                .Append(FormatPrice(bar.Low)).Append(',')
                .Append(FormatPrice(bar.Close)).Append(',')
                .Append(bar.Volume.ToString(CultureInfo.InvariantCulture))
                .Append('\n');
        }

        return builder.ToString();
    }

    /// <summary>
    /// Writes the file so that a reader never sees a half-written one: the text goes
    /// to a temporary file in the same folder, which then replaces <paramref name="path"/>.
    /// </summary>
    public static void Write(string path, string symbol, DateOnly date, string source, IEnumerable<MinuteBar> bars)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var text = Format(symbol, date, source, bars);
        var directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
        Directory.CreateDirectory(directory);

        var temporary = Path.Combine(directory, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                var bytes = Utf8NoBom.GetBytes(text);
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush(flushToDisk: true);
            }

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

    private static (string Symbol, DateOnly Date, string Source) ParseMetadata(string line, string? path)
    {
        var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2 || parts[0] != Magic)
        {
            throw new MinuteBarFormatException($"first line must start with '{Magic} {FormatVersion}'.", path, 1);
        }

        if (parts[1] != FormatVersion)
        {
            throw new MinuteBarFormatException(
                $"format version '{parts[1]}' is not supported (this reader understands {FormatVersion}).", path, 1);
        }

        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var part in parts.Skip(2))
        {
            var equals = part.IndexOf('=');
            if (equals <= 0)
            {
                throw new MinuteBarFormatException($"metadata item '{part}' is not key=value.", path, 1);
            }

            if (!values.TryAdd(part[..equals], part[(equals + 1)..]))
            {
                throw new MinuteBarFormatException($"metadata key '{part[..equals]}' appears twice.", path, 1);
            }
        }

        if (!values.TryGetValue("symbol", out var symbol) || !IsValidSymbol(symbol))
        {
            throw new MinuteBarFormatException("metadata 'symbol' is missing or not a 6-character KRX stock code.", path, 1);
        }

        if (!values.TryGetValue("date", out var dateText)
            || !DateOnly.TryParseExact(dateText, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
        {
            throw new MinuteBarFormatException("metadata 'date' is missing or not YYYY-MM-DD.", path, 1);
        }

        if (!values.TryGetValue("tz", out var zone) || zone != MarketTimeZone.SeoulId)
        {
            throw new MinuteBarFormatException($"metadata 'tz' must be {MarketTimeZone.SeoulId}.", path, 1);
        }

        if (!values.TryGetValue("source", out var source) || !IsValidSource(source))
        {
            throw new MinuteBarFormatException("metadata 'source' is missing or does not match [a-z0-9-]+.", path, 1);
        }

        return (symbol, date, source);
    }

    private static MinuteBar ParseRow(string line, string symbol, DateOnly date, string? path, int lineNumber)
    {
        var fields = line.Split(',');
        if (fields.Length != 6)
        {
            throw new MinuteBarFormatException($"expected 6 fields, found {fields.Length}.", path, lineNumber);
        }

        if (!TimeRegex().IsMatch(fields[0])
            || !TimeOnly.TryParseExact(fields[0], "HH\\:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time))
        {
            throw new MinuteBarFormatException($"time '{fields[0]}' is not HH:mm.", path, lineNumber);
        }

        var open = ParsePrice(fields[1], "open", path, lineNumber);
        var high = ParsePrice(fields[2], "high", path, lineNumber);
        var low = ParsePrice(fields[3], "low", path, lineNumber);
        var close = ParsePrice(fields[4], "close", path, lineNumber);

        if (!long.TryParse(fields[5], NumberStyles.None, CultureInfo.InvariantCulture, out var volume))
        {
            throw new MinuteBarFormatException($"volume '{fields[5]}' is not a non-negative whole number.", path, lineNumber);
        }

        var problem = DescribeProblem(open, high, low, close, volume);
        if (problem is not null)
        {
            throw new MinuteBarFormatException(problem, path, lineNumber);
        }

        return new MinuteBar(symbol, date, time, open, high, low, close, volume);
    }

    private static decimal ParsePrice(string text, string name, string? path, int lineNumber)
    {
        if (!PriceRegex().IsMatch(text)
            || !decimal.TryParse(text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value))
        {
            throw new MinuteBarFormatException($"{name} '{text}' is not a plain positive number.", path, lineNumber);
        }

        return value;
    }

    private static string? DescribeProblem(decimal open, decimal high, decimal low, decimal close, long volume)
    {
        if (open <= 0m || high <= 0m || low <= 0m || close <= 0m)
        {
            return "prices must be greater than zero.";
        }

        if (low > high || open < low || open > high || close < low || close > high)
        {
            return "prices must satisfy low <= open, close <= high.";
        }

        return volume < 0 ? "volume must not be negative." : null;
    }

    private static string FormatPrice(decimal price) => price.ToString("0.############", CultureInfo.InvariantCulture);

    private static string TrimCarriageReturn(string line) => line.Length > 0 && line[^1] == '\r' ? line[..^1] : line;

    [GeneratedRegex(@"^[0-9][0-9A-Z]{5}$", RegexOptions.CultureInvariant)]
    private static partial Regex SymbolRegex();

    [GeneratedRegex(@"^[a-z0-9][a-z0-9-]*$", RegexOptions.CultureInvariant)]
    private static partial Regex SourceRegex();

    [GeneratedRegex(@"^[0-2][0-9]:[0-5][0-9]$", RegexOptions.CultureInvariant)]
    private static partial Regex TimeRegex();

    [GeneratedRegex(@"^[0-9]+(\.[0-9]+)?$", RegexOptions.CultureInvariant)]
    private static partial Regex PriceRegex();
}
