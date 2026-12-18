using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Stonk.Core.MarketData;

/// <summary>
/// What the server knew about one trading day besides its bars (docs/data-sync.md):
/// the session the exchange calendar reported and the symbols the worker watched.
/// Written by the worker during the session, carried in the daily archive as
/// <c>bars/&lt;date&gt;/day.json</c>, and read by the backtest for the per-day watchlist.
/// </summary>
/// <param name="Session">The session as the exchange calendar reported it.</param>
/// <param name="Watchlist">
/// The symbols the worker's trading loop watched (the trading list), or <c>null</c> when it
/// was not running that day. The backtest uses this as the day's watchlist.
/// </param>
public sealed record TradingDayRecord(
    string Format,
    int Version,
    DateOnly Date,
    TradingDaySession Session,
    TradingDayWatchlist? Watchlist)
{
    /// <summary>
    /// The symbols the worker recorded that day (the recording list, docs/market-data.md),
    /// in the same shape as <see cref="Watchlist"/>. It always holds the trading list.
    /// <c>null</c> in records written before it existed, and when the worker was not running.
    /// Added without a version change: it is optional, readers that do not know it skip it,
    /// and it never changes what <see cref="Watchlist"/> means.
    /// </summary>
    public TradingDayWatchlist? Recorded { get; init; }

    public const string FormatName = "stonk-trading-day";
    public const int FormatVersion = 1;

    /// <summary>The record's file name inside a day folder.</summary>
    public const string FileName = "day.json";

    public static TradingDayRecord Create(DateOnly date, TradingDaySession session, TradingDayWatchlist? watchlist) =>
        new(FormatName, FormatVersion, date, session, watchlist);
}

/// <summary>The regular session of one day as the exchange calendar reported it.</summary>
/// <param name="Status"><c>open</c>, <c>closed</c> or <c>unknown</c> (the calendar was not asked or did not answer).</param>
/// <param name="RegularOpen">Start of the regular session, <c>HH:mm</c> market time, when known.</param>
/// <param name="RegularClose">End of the regular session, <c>HH:mm</c> market time, when known.</param>
/// <param name="PreviousBusinessDay">The trading day before this one, when the calendar said so.</param>
public sealed record TradingDaySession(
    string Status,
    string? RegularOpen,
    string? RegularClose,
    DateOnly? PreviousBusinessDay,
    string TimeZone)
{
    public const string StatusOpen = "open";
    public const string StatusClosed = "closed";
    public const string StatusUnknown = "unknown";

    public static TradingDaySession Unknown(string timeZone) => new(StatusUnknown, null, null, null, timeZone);
}

/// <summary>The symbols the worker watched on one day.</summary>
/// <param name="Symbols">The list watched when the worker first saw the session that day (normally the open).</param>
/// <param name="Origin">Where the list came from: <c>feed YYYY-MM-DD</c> or <c>watch-symbols</c>.</param>
/// <param name="FirstSeenAt">When the worker first recorded the list that day.</param>
/// <param name="Changes">Later changes during the day, oldest first.</param>
public sealed record TradingDayWatchlist(
    IReadOnlyList<string> Symbols,
    string Origin,
    DateTimeOffset FirstSeenAt,
    IReadOnlyList<TradingDayWatchlistChange> Changes);

/// <summary>A change of the watched symbols during the day.</summary>
public sealed record TradingDayWatchlistChange(DateTimeOffset At, IReadOnlyList<string> Symbols, string Origin);

/// <summary>Reads and writes <see cref="TradingDayRecord"/> files with validation.</summary>
public static class TradingDayRecordFile
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never
    };

    private static readonly HashSet<string> Statuses = new(StringComparer.Ordinal)
    {
        TradingDaySession.StatusOpen, TradingDaySession.StatusClosed, TradingDaySession.StatusUnknown
    };

    public static byte[] Serialize(TradingDayRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        Validate(record, record.Date, "record");
        return Utf8NoBom.GetBytes(JsonSerializer.Serialize(record, JsonOptions) + "\n");
    }

    /// <summary>Parses and checks a record that belongs to <paramref name="expectedDate"/>.</summary>
    /// <exception cref="FormatException">The bytes are not a valid record for that date.</exception>
    public static TradingDayRecord Parse(byte[] bytes, DateOnly expectedDate, string where)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        TradingDayRecord? record;
        try
        {
            record = JsonSerializer.Deserialize<TradingDayRecord>(Utf8NoBom.GetString(bytes), JsonOptions);
        }
        catch (JsonException ex)
        {
            throw new FormatException($"'{where}' is not valid JSON: {ex.Message}", ex);
        }

        if (record is null)
        {
            throw new FormatException($"'{where}' is empty.");
        }

        Validate(record, expectedDate, where);
        return record;
    }

    /// <summary>Writes the record under a temporary name and renames it into place.</summary>
    public static void Write(string path, TradingDayRecord record)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var bytes = Serialize(record);
        var directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
        Directory.CreateDirectory(directory);
        var temporary = Path.Combine(directory, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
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

    /// <summary>The record at <paramref name="path"/>, or <c>null</c> when there is no file.</summary>
    /// <exception cref="FormatException">The file exists but is not a valid record for the date.</exception>
    public static TradingDayRecord? TryRead(string path, DateOnly expectedDate) =>
        File.Exists(path) ? Parse(File.ReadAllBytes(path), expectedDate, path) : null;

    private static void Validate(TradingDayRecord record, DateOnly expectedDate, string where)
    {
        if (record.Format != TradingDayRecord.FormatName)
        {
            throw new FormatException($"'{where}' is not a {TradingDayRecord.FormatName} file.");
        }

        if (record.Version != TradingDayRecord.FormatVersion)
        {
            throw new FormatException(
                $"'{where}' has version {record.Version}; this reader understands version {TradingDayRecord.FormatVersion}.");
        }

        if (record.Date != expectedDate)
        {
            throw new FormatException(
                $"'{where}' is for {record.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}, but its place says {expectedDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}.");
        }

        if (record.Session is null || record.Session.Status is null || !Statuses.Contains(record.Session.Status))
        {
            throw new FormatException($"'{where}' has no valid session status.");
        }

        if (!IsTimeOrNull(record.Session.RegularOpen) || !IsTimeOrNull(record.Session.RegularClose))
        {
            throw new FormatException($"'{where}' has a session time that is not HH:mm.");
        }

        CheckList(record.Watchlist, "watchlist", where);
        CheckList(record.Recorded, "recorded list", where);
    }

    private static void CheckList(TradingDayWatchlist? list, string what, string where)
    {
        if (list is null)
        {
            return;
        }

        CheckSymbols(list.Symbols, where);
        if (list.Changes is null)
        {
            throw new FormatException($"'{where}' has a {what} without a list of changes.");
        }

        foreach (var change in list.Changes)
        {
            CheckSymbols(change?.Symbols, where);
        }
    }

    private static void CheckSymbols(IReadOnlyList<string>? symbols, string where)
    {
        if (symbols is null)
        {
            throw new FormatException($"'{where}' has a watchlist without symbols.");
        }

        var invalid = symbols.FirstOrDefault(s => !MinuteBarFile.IsValidSymbol(s));
        if (invalid is not null)
        {
            throw new FormatException($"'{where}' lists '{invalid}', which is not a 6-character KRX stock code.");
        }
    }

    private static bool IsTimeOrNull(string? text) =>
        text is null || TimeOnly.TryParseExact(text, "HH\\:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out _);
}
