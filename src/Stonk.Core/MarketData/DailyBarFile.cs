using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Stonk.Core.Models;

namespace Stonk.Core.MarketData;

/// <summary>What one daily-bar file holds: one trading day, one row per symbol.</summary>
public sealed record DailyBarFileContent(DateOnly Date, string Source, IReadOnlyList<DailyBar> Bars)
{
    /// <summary>The row of <paramref name="symbol"/>, or <c>null</c>.</summary>
    public DailyBar? Find(string symbol)
    {
        foreach (var bar in Bars)
        {
            if (bar.Symbol == symbol)
            {
                return bar;
            }
        }

        return null;
    }
}

/// <summary>
/// Reads and writes the daily-bar file format, version 1 (docs/daily-bar-format.md): one file per
/// trading day holding the day's bar of every symbol it has, in the prices that really traded that
/// day. A metadata line, a header line, then one row per symbol in ordinal order.
/// The server, the daily archives and the research PC all use this one class.
/// </summary>
public static partial class DailyBarFile
{
    public const string Magic = "#stonk-daily-bars";
    public const string FormatVersion = "v1";
    public const string Header = "symbol,open,high,low,close,volume";
    public const string FileExtension = ".csv";

    /// <summary>The name of the day's daily-bar file inside a day folder (a daily archive's, and the research PC's).</summary>
    public const string DayFolderFileName = "daily.csv";

    /// <summary>Toss Securities' daily candles (<c>interval=1d</c>, <c>adjusted=false</c>), fetched by the server.</summary>
    public const string SourceTossDaily = "toss-daily";

    /// <summary>data.go.kr's stock prices (금융위원회_주식시세정보), written on the research PC.</summary>
    public const string SourceDataGoKr = "data-go-kr";

    /// <summary>A day's regular-session (09:00~15:30) minute bars folded into one daily bar, for a day data.go.kr does not have yet.</summary>
    public const string SourceMinuteBars = "minute-bars";

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public static DailyBarFileContent Read(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream, Utf8NoBom, detectEncodingFromByteOrderMarks: true);
        return Parse(reader.ReadToEnd(), path);
    }

    /// <summary>The file at <paramref name="path"/>, or <c>null</c> when there is none.</summary>
    public static DailyBarFileContent? TryRead(string path) => File.Exists(path) ? Read(path) : null;

    /// <summary>
    /// Parses a whole file. Unlike a minute-bar file, a daily-bar file is only ever written whole,
    /// so a last line without a line break is an error, not a write that was cut off.
    /// </summary>
    /// <exception cref="FormatException">The text is not a valid daily-bar file.</exception>
    public static DailyBarFileContent Parse(string text, string? path = null)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length == 0 || text[^1] != '\n')
        {
            throw Error("the file must end with a line break (a daily-bar file is only written whole).", path, null);
        }

        var lines = text.Split('\n');
        var count = lines.Length - 1;
        if (count < 2)
        {
            throw Error("the file must start with a metadata line and a header line.", path, null);
        }

        var (date, source) = ParseMetadata(Trim(lines[0]), path);
        if (Trim(lines[1]) != Header)
        {
            throw Error($"header must be exactly '{Header}'.", path, 2);
        }

        var bars = new List<DailyBar>(count - 2);
        string? previous = null;
        for (var i = 2; i < count; i++)
        {
            var line = Trim(lines[i]);
            if (line.Length == 0)
            {
                throw Error("empty lines are not allowed.", path, i + 1);
            }

            var bar = ParseRow(line, date, path, i + 1);
            if (previous is not null && string.CompareOrdinal(bar.Symbol, previous) <= 0)
            {
                throw Error($"symbol {bar.Symbol} is not after the previous row ({previous}); rows must be in ordinal order without repeats.", path, i + 1);
            }

            previous = bar.Symbol;
            bars.Add(bar);
        }

        return new DailyBarFileContent(date, source, bars.AsReadOnly());
    }

    /// <summary>The exact text of a file holding <paramref name="bars"/> (sorted here by symbol).</summary>
    public static string Format(DateOnly date, string source, IEnumerable<DailyBar> bars)
    {
        ArgumentNullException.ThrowIfNull(bars);
        if (!MinuteBarFile.IsValidSource(source))
        {
            throw new ArgumentException($"source '{source}' must match [a-z0-9-]+.", nameof(source));
        }

        var sorted = bars.ToList();
        sorted.Sort((a, b) => string.CompareOrdinal(a.Symbol, b.Symbol));
        var builder = new StringBuilder();
        builder.Append(Magic).Append(' ').Append(FormatVersion)
            .Append(" date=").Append(date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))
            .Append(" tz=").Append(MarketTimeZone.SeoulId)
            .Append(" source=").Append(source)
            .Append('\n')
            .Append(Header).Append('\n');

        string? previous = null;
        foreach (var bar in sorted)
        {
            ArgumentNullException.ThrowIfNull(bar);
            if (!MinuteBarFile.IsValidSymbol(bar.Symbol))
            {
                throw new ArgumentException($"'{bar.Symbol}' is not a 6-character KRX stock code.", nameof(bars));
            }

            if (bar.Date != date)
            {
                throw new ArgumentException($"bar {bar.Symbol} {bar.Date:yyyy-MM-dd} does not belong in the file for {date:yyyy-MM-dd}.", nameof(bars));
            }

            if (previous == bar.Symbol)
            {
                throw new ArgumentException($"{bar.Symbol} appears twice.", nameof(bars));
            }

            if (DescribeProblem(bar.Open, bar.High, bar.Low, bar.Close, bar.Volume) is { } problem)
            {
                throw new ArgumentException($"bar {bar.Symbol}: {problem}", nameof(bars));
            }

            previous = bar.Symbol;
            builder.Append(bar.Symbol).Append(',')
                .Append(Price(bar.Open)).Append(',')
                .Append(Price(bar.High)).Append(',')
                .Append(Price(bar.Low)).Append(',')
                .Append(Price(bar.Close)).Append(',')
                .Append(bar.Volume.ToString(CultureInfo.InvariantCulture))
                .Append('\n');
        }

        return builder.ToString();
    }

    public static byte[] ToBytes(DateOnly date, string source, IEnumerable<DailyBar> bars) =>
        Utf8NoBom.GetBytes(Format(date, source, bars));

    /// <summary>Writes the file whole under a temporary name first, so a reader never sees half of it.</summary>
    public static void Write(string path, DateOnly date, string source, IEnumerable<DailyBar> bars)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var bytes = ToBytes(date, source, bars);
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

    private static (DateOnly Date, string Source) ParseMetadata(string line, string? path)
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

        if (!values.TryGetValue("date", out var dateText)
            || !DateOnly.TryParseExact(dateText, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
        {
            throw Error("metadata 'date' is missing or not YYYY-MM-DD.", path, 1);
        }

        if (!values.TryGetValue("tz", out var zone) || zone != MarketTimeZone.SeoulId)
        {
            throw Error($"metadata 'tz' must be {MarketTimeZone.SeoulId}.", path, 1);
        }

        if (!values.TryGetValue("source", out var source) || !MinuteBarFile.IsValidSource(source))
        {
            throw Error("metadata 'source' is missing or does not match [a-z0-9-]+.", path, 1);
        }

        return (date, source);
    }

    private static DailyBar ParseRow(string line, DateOnly date, string? path, int lineNumber)
    {
        var fields = line.Split(',');
        if (fields.Length != 6)
        {
            throw Error($"expected 6 fields, found {fields.Length}.", path, lineNumber);
        }

        if (!MinuteBarFile.IsValidSymbol(fields[0]))
        {
            throw Error($"'{fields[0]}' is not a 6-character KRX stock code.", path, lineNumber);
        }

        var open = ParsePrice(fields[1], "open", path, lineNumber);
        var high = ParsePrice(fields[2], "high", path, lineNumber);
        var low = ParsePrice(fields[3], "low", path, lineNumber);
        var close = ParsePrice(fields[4], "close", path, lineNumber);
        if (!long.TryParse(fields[5], NumberStyles.None, CultureInfo.InvariantCulture, out var volume))
        {
            throw Error($"volume '{fields[5]}' is not a non-negative whole number.", path, lineNumber);
        }

        if (DescribeProblem(open, high, low, close, volume) is { } problem)
        {
            throw Error(problem, path, lineNumber);
        }

        return new DailyBar(fields[0], date, open, high, low, close, volume);
    }

    private static decimal ParsePrice(string text, string name, string? path, int lineNumber)
    {
        if (!PriceRegex().IsMatch(text)
            || !decimal.TryParse(text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value))
        {
            throw Error($"{name} '{text}' is not a plain positive number.", path, lineNumber);
        }

        return value;
    }

    /// <summary>What is wrong with a bar's numbers, or <c>null</c>.</summary>
    public static string? DescribeProblem(decimal open, decimal high, decimal low, decimal close, long volume)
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

    private static FormatException Error(string message, string? path, int? line) =>
        new($"{path ?? "daily-bar file"}{(line is null ? string.Empty : $" line {line}")}: {message}");

    private static string Price(decimal price) => price.ToString("0.############", CultureInfo.InvariantCulture);

    private static string Trim(string line) => line.Length > 0 && line[^1] == '\r' ? line[..^1] : line;

    [GeneratedRegex(@"^[0-9]+(\.[0-9]+)?$", RegexOptions.CultureInvariant)]
    private static partial Regex PriceRegex();
}

/// <summary>
/// A folder of daily-bar files, one per trading day: <c>&lt;root&gt;/YYYY-MM-DD.csv</c>
/// (the server's <c>market-data/daily/</c>, the research PC's <c>derived/daily/</c>).
/// Every file of one folder has the same source.
/// </summary>
public sealed class DailyBarStore
{
    private const string DateFormat = "yyyy-MM-dd";

    public DailyBarStore(string rootDirectory, string source)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);
        if (!MinuteBarFile.IsValidSource(source))
        {
            throw new ArgumentException($"source '{source}' must match [a-z0-9-]+.", nameof(source));
        }

        RootDirectory = rootDirectory;
        Source = source;
    }

    public string RootDirectory { get; }

    public string Source { get; }

    public string GetPath(DateOnly date) =>
        Path.Combine(RootDirectory, date.ToString(DateFormat, CultureInfo.InvariantCulture) + DailyBarFile.FileExtension);

    /// <summary>The days that have a file, oldest first. Other files are ignored.</summary>
    public IReadOnlyList<DateOnly> ListDates()
    {
        if (!Directory.Exists(RootDirectory))
        {
            return [];
        }

        var dates = new List<DateOnly>();
        foreach (var file in Directory.EnumerateFiles(RootDirectory, "*" + DailyBarFile.FileExtension))
        {
            if (DateOnly.TryParseExact(Path.GetFileNameWithoutExtension(file), DateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            {
                dates.Add(date);
            }
        }

        dates.Sort();
        return dates.AsReadOnly();
    }

    /// <summary>The day's file, or <c>null</c>. The date and source inside must match the place and the folder.</summary>
    /// <exception cref="FormatException">The file is damaged, or not what its place says.</exception>
    public DailyBarFileContent? TryRead(DateOnly date)
    {
        var path = GetPath(date);
        var content = DailyBarFile.TryRead(path);
        if (content is not null && (content.Date != date || content.Source != Source))
        {
            throw new FormatException(
                $"{path}: the file says date={content.Date:yyyy-MM-dd} source={content.Source}, but its place says {date:yyyy-MM-dd} {Source}.");
        }

        return content;
    }

    /// <summary>Replaces the whole day.</summary>
    public void Write(DateOnly date, IEnumerable<DailyBar> bars) => DailyBarFile.Write(GetPath(date), date, Source, bars);

    /// <summary>
    /// Puts <paramref name="bars"/> into their days' files: a symbol's row of a day is replaced, the other
    /// symbols' rows stay. A file that cannot be read is replaced by the new rows alone. Returns the days written.
    /// </summary>
    public IReadOnlyList<DateOnly> Merge(IEnumerable<DailyBar> bars)
    {
        ArgumentNullException.ThrowIfNull(bars);
        var written = new List<DateOnly>();
        foreach (var day in bars.GroupBy(b => b.Date).OrderBy(g => g.Key))
        {
            Dictionary<string, DailyBar> rows;
            try
            {
                rows = (TryRead(day.Key)?.Bars ?? []).ToDictionary(b => b.Symbol, StringComparer.Ordinal);
            }
            catch (Exception ex) when (ex is FormatException or IOException)
            {
                rows = new Dictionary<string, DailyBar>(StringComparer.Ordinal);
            }

            var changed = false;
            foreach (var bar in day)
            {
                if (!rows.TryGetValue(bar.Symbol, out var old) || old != bar)
                {
                    rows[bar.Symbol] = bar;
                    changed = true;
                }
            }

            if (changed || !File.Exists(GetPath(day.Key)))
            {
                Write(day.Key, rows.Values);
                written.Add(day.Key);
            }
        }

        return written;
    }

    /// <summary>Deletes the files of days before <paramref name="oldestKept"/>. Returns how many.</summary>
    public int DeleteBefore(DateOnly oldestKept)
    {
        var deleted = 0;
        foreach (var date in ListDates())
        {
            if (date >= oldestKept)
            {
                break;
            }

            File.Delete(GetPath(date));
            deleted++;
        }

        return deleted;
    }
}
