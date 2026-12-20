using System.Globalization;
using System.Text;
using Stonk.Core.Models;

namespace Stonk.Core.MarketData;

/// <summary>What one long daily history file holds.</summary>
/// <param name="Adjusted">The broker's adjusted prices (<c>true</c>) or the prices that really traded (<c>false</c>).</param>
/// <param name="Bars">Oldest first, one per day.</param>
public sealed record DailyHistoryFileContent(string Symbol, bool Adjusted, string Source, IReadOnlyList<DailyBar> Bars)
{
    public DateOnly? First => Bars.Count == 0 ? null : Bars[0].Date;

    public DateOnly? Last => Bars.Count == 0 ? null : Bars[^1].Date;
}

/// <summary>
/// One symbol's long daily history (docs/long-history.md L3, docs/market-data.md "긴 일봉"): every day the broker has
/// from the first day asked for, in one file per symbol and price kind. UTF-8 without BOM, LF, the last line ends with a
/// newline (a file is always written whole, so one that does not is a cut one).
/// <code>
/// #stonk-daily-history v1 symbol=005930 adjusted=false tz=Asia/Seoul source=toss-daily
/// date,open,high,low,close,volume
/// 2000-01-04,6000,6110,5660,6110,1483967
/// </code>
/// Days are in increasing order without repeats. Prices are plain positive numbers, <c>low ≤ open, close ≤ high</c>, the
/// volume a whole number. A file per symbol (not per day as <see cref="DailyBarFile"/>) because the server fetches one
/// symbol's whole past at a time; the research PC turns them into day files.
/// </summary>
public static class DailyHistoryFile
{
    public const string Magic = "#stonk-daily-history";
    public const string FormatVersion = "v1";
    public const string Header = "date,open,high,low,close,volume";
    public const string FileExtension = ".csv";

    /// <summary>The folder of the prices that really traded (<c>adjusted=false</c>).</summary>
    public const string RawFolder = "raw";

    /// <summary>The folder of the broker's adjusted prices (<c>adjusted=true</c>).</summary>
    public const string AdjustedFolder = "adjusted";

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public static string FolderOf(bool adjusted) => adjusted ? AdjustedFolder : RawFolder;

    /// <summary>The exact text of a file holding <paramref name="bars"/> (sorted here by day).</summary>
    public static string Format(string symbol, bool adjusted, string source, IEnumerable<DailyBar> bars)
    {
        ArgumentNullException.ThrowIfNull(bars);
        if (!MinuteBarFile.IsValidSymbol(symbol))
        {
            throw new ArgumentException($"'{symbol}' is not a 6-character KRX stock code.", nameof(symbol));
        }

        if (!MinuteBarFile.IsValidSource(source))
        {
            throw new ArgumentException($"source '{source}' must match [a-z0-9-]+.", nameof(source));
        }

        var sorted = bars.ToList();
        sorted.Sort((a, b) => a.Date.CompareTo(b.Date));
        var builder = new StringBuilder();
        builder.Append(Magic).Append(' ').Append(FormatVersion)
            .Append(" symbol=").Append(symbol)
            .Append(" adjusted=").Append(adjusted ? "true" : "false")
            .Append(" tz=").Append(MarketTimeZone.SeoulId)
            .Append(" source=").Append(source)
            .Append('\n')
            .Append(Header).Append('\n');
        DateOnly? previous = null;
        foreach (var bar in sorted)
        {
            ArgumentNullException.ThrowIfNull(bar);
            if (bar.Symbol != symbol)
            {
                throw new ArgumentException($"bar of {bar.Symbol} does not belong in the file of {symbol}.", nameof(bars));
            }

            if (previous == bar.Date)
            {
                throw new ArgumentException($"{bar.Date:yyyy-MM-dd} appears twice.", nameof(bars));
            }

            if (DailyBarFile.DescribeProblem(bar.Open, bar.High, bar.Low, bar.Close, bar.Volume) is { } problem)
            {
                throw new ArgumentException($"bar {bar.Date:yyyy-MM-dd}: {problem}", nameof(bars));
            }

            previous = bar.Date;
            builder.Append(bar.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).Append(',')
                .Append(Price(bar.Open)).Append(',')
                .Append(Price(bar.High)).Append(',')
                .Append(Price(bar.Low)).Append(',')
                .Append(Price(bar.Close)).Append(',')
                .Append(bar.Volume.ToString(CultureInfo.InvariantCulture))
                .Append('\n');
        }

        return builder.ToString();
    }

    public static byte[] ToBytes(string symbol, bool adjusted, string source, IEnumerable<DailyBar> bars) =>
        Utf8NoBom.GetBytes(Format(symbol, adjusted, source, bars));

    /// <summary>Writes the file whole under a temporary name first, so a reader never sees half of it.</summary>
    public static void Write(string path, string symbol, bool adjusted, string source, IEnumerable<DailyBar> bars)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var bytes = ToBytes(symbol, adjusted, source, bars);
        var directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
        Directory.CreateDirectory(directory);
        var temporary = Path.Combine(directory, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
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

    public static DailyHistoryFileContent Read(string path) => Parse(File.ReadAllText(path, Utf8NoBom), path);

    public static DailyHistoryFileContent Parse(string text, string? path = null)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length == 0 || text[^1] != '\n')
        {
            throw Error("the file does not end with a newline (cut short?).", path, null);
        }

        var lines = text[..^1].Split('\n');
        var (symbol, adjusted, source) = ParseMetadata(Trim(lines[0]), path);
        if (lines.Length < 2 || Trim(lines[1]) != Header)
        {
            throw Error($"second line must be exactly '{Header}'.", path, 2);
        }

        var bars = new List<DailyBar>(lines.Length - 2);
        DateOnly? previous = null;
        for (var i = 2; i < lines.Length; i++)
        {
            var fields = Trim(lines[i]).Split(',');
            if (fields.Length != 6)
            {
                throw Error($"expected 6 fields, found {fields.Length}.", path, i + 1);
            }

            if (!DateOnly.TryParseExact(fields[0], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            {
                throw Error($"date '{fields[0]}' is not YYYY-MM-DD.", path, i + 1);
            }

            if (previous is not null && date <= previous)
            {
                throw Error($"{fields[0]} is not after the previous row; days must increase without repeats.", path, i + 1);
            }

            var open = ParsePrice(fields[1], "open", path, i + 1);
            var high = ParsePrice(fields[2], "high", path, i + 1);
            var low = ParsePrice(fields[3], "low", path, i + 1);
            var close = ParsePrice(fields[4], "close", path, i + 1);
            if (!long.TryParse(fields[5], NumberStyles.None, CultureInfo.InvariantCulture, out var volume))
            {
                throw Error($"volume '{fields[5]}' is not a non-negative whole number.", path, i + 1);
            }

            if (DailyBarFile.DescribeProblem(open, high, low, close, volume) is { } problem)
            {
                throw Error(problem, path, i + 1);
            }

            previous = date;
            bars.Add(new DailyBar(symbol, date, open, high, low, close, volume));
        }

        return new DailyHistoryFileContent(symbol, adjusted, source, bars.AsReadOnly());
    }

    private static (string Symbol, bool Adjusted, string Source) ParseMetadata(string line, string? path)
    {
        var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2 || parts[0] != Magic)
        {
            throw Error($"first line must start with '{Magic} {FormatVersion}'.", path, 1);
        }

        if (parts[1] != FormatVersion)
        {
            throw Error($"format version '{parts[1]}' is not supported (this reader understands {FormatVersion}).", path, 1);
        }

        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var part in parts.Skip(2))
        {
            var equals = part.IndexOf('=');
            if (equals <= 0 || !values.TryAdd(part[..equals], part[(equals + 1)..]))
            {
                throw Error($"metadata item '{part}' is not key=value or appears twice.", path, 1);
            }
        }

        if (!values.TryGetValue("symbol", out var symbol) || !MinuteBarFile.IsValidSymbol(symbol))
        {
            throw Error("metadata 'symbol' is missing or not a 6-character KRX stock code.", path, 1);
        }

        if (!values.TryGetValue("adjusted", out var adjusted) || adjusted is not ("true" or "false"))
        {
            throw Error("metadata 'adjusted' must be true or false.", path, 1);
        }

        if (!values.TryGetValue("tz", out var zone) || zone != MarketTimeZone.SeoulId)
        {
            throw Error($"metadata 'tz' must be {MarketTimeZone.SeoulId}.", path, 1);
        }

        if (!values.TryGetValue("source", out var source) || !MinuteBarFile.IsValidSource(source))
        {
            throw Error("metadata 'source' is missing or does not match [a-z0-9-]+.", path, 1);
        }

        return (symbol, adjusted == "true", source);
    }

    private static decimal ParsePrice(string text, string name, string? path, int lineNumber)
    {
        if (text.Length == 0 || text.Any(c => c is not (>= '0' and <= '9' or '.'))
            || !decimal.TryParse(text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value))
        {
            throw Error($"{name} '{text}' is not a plain positive number.", path, lineNumber);
        }

        return value;
    }

    private static FormatException Error(string message, string? path, int? line) =>
        new($"{path ?? "daily-history file"}{(line is null ? string.Empty : $" line {line}")}: {message}");

    private static string Price(decimal price) => price.ToString("0.############", CultureInfo.InvariantCulture);

    private static string Trim(string line) => line.Length > 0 && line[^1] == '\r' ? line[..^1] : line;
}
