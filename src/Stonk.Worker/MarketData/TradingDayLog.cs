using System.Globalization;
using Microsoft.Extensions.Logging;
using Stonk.Core.Interfaces;
using Stonk.Core.MarketData;

namespace Stonk.Worker.MarketData;

/// <summary>
/// Keeps one <see cref="TradingDayRecord"/> per trading day under
/// <c>state/days/&lt;date&gt;.json</c>: the symbols the worker watched that day and the
/// session the exchange calendar reported. The daily archive carries it to the
/// research machine, where the backtest uses it as that day's watchlist
/// (docs/data-sync.md). Disk only, a write only when something changed; a failure
/// ends in one log line.
/// </summary>
public sealed class TradingDayLog
{
    public const string FolderName = "days";

    private readonly MarketDataStorage _storage;
    private readonly ILogger<TradingDayLog> _logger;
    private TradingDayRecord? _current;
    private string? _loggedProblem;

    public TradingDayLog(MarketDataStorage storage, ILogger<TradingDayLog> logger)
    {
        _storage = storage ?? throw new ArgumentNullException(nameof(storage));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public string Directory => Path.Combine(_storage.StateDirectory, FolderName);

    public string GetPath(DateOnly date) =>
        Path.Combine(Directory, date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".json");

    /// <summary>
    /// Notes what the worker watches right now during the session of <paramref name="day"/>:
    /// <paramref name="symbols"/> is the trading list (the record's <c>watchlist</c>, which the
    /// backtest uses), <paramref name="recorded"/> the recording list (the record's <c>recorded</c>).
    /// The first list of the day is the day's list; later differences are added as changes.
    /// </summary>
    public void Observe(
        TradingDay day,
        IReadOnlyList<string> symbols,
        string origin,
        string timeZoneId,
        DateTimeOffset now,
        IReadOnlyList<string>? recorded = null)
    {
        ArgumentNullException.ThrowIfNull(day);
        ArgumentNullException.ThrowIfNull(symbols);
        try
        {
            var existing = _current is { } c && c.Date == day.Date ? c : TryRead(day.Date);
            var session = ToSession(day, timeZoneId);

            var next = (existing ?? TradingDayRecord.Create(day.Date, session, null)) with
            {
                Session = Better(existing?.Session, session),
                Watchlist = Note(existing?.Watchlist, symbols, origin, now)
            };
            if (recorded is not null)
            {
                next = next with { Recorded = Note(existing?.Recorded, recorded, origin, now) };
            }

            if (existing is null || !SameContent(existing, next))
            {
                TradingDayRecordFile.Write(GetPath(day.Date), next);
            }

            _current = next;
            _loggedProblem = null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or ArgumentException)
        {
            var problem = ex.Message;
            if (problem != _loggedProblem)
            {
                _logger.LogWarning(
                    "The watchlist of {Date:yyyy-MM-dd} could not be recorded: {Error} The trading loop is not affected.",
                    day.Date, problem);
                _loggedProblem = problem;
            }
        }
    }

    /// <summary>The first list of the day, or the list so far with a change added when it differs.</summary>
    private static TradingDayWatchlist Note(TradingDayWatchlist? list, IReadOnlyList<string> symbols, string origin, DateTimeOffset now)
    {
        var valid = symbols.Where(MinuteBarFile.IsValidSymbol).Distinct(StringComparer.Ordinal).ToList();
        if (list is null)
        {
            return new TradingDayWatchlist(valid, origin, now, []);
        }

        var latest = list.Changes.Count > 0 ? list.Changes[^1].Symbols : list.Symbols;
        return latest.SequenceEqual(valid, StringComparer.Ordinal)
            ? list
            : list with { Changes = [.. list.Changes, new TradingDayWatchlistChange(now, valid, origin)] };
    }

    /// <summary>
    /// The record of <paramref name="date"/> for an archive: the one written during the
    /// session when there is one (its session filled in from <paramref name="calendarDay"/>
    /// when it lacked it), otherwise one without a watchlist.
    /// </summary>
    public TradingDayRecord ForArchive(DateOnly date, TradingDay calendarDay, string timeZoneId)
    {
        TradingDayRecord? recorded = null;
        try
        {
            recorded = TryRead(date);
        }
        catch (FormatException ex)
        {
            _logger.LogWarning("The recorded watchlist of {Date:yyyy-MM-dd} is unreadable and is left out of the archive: {Error}", date, ex.Message);
        }

        var session = ToSession(calendarDay, timeZoneId);
        return recorded is null
            ? TradingDayRecord.Create(date, session, null)
            : recorded with { Session = Better(recorded.Session, session) };
    }

    /// <summary>The file's last write time, or <c>null</c> when there is none (for the archive's fingerprint).</summary>
    public DateTime? LastWriteUtc(DateOnly date)
    {
        var path = GetPath(date);
        return File.Exists(path) ? File.GetLastWriteTimeUtc(path) : null;
    }

    /// <summary>
    /// The end of the regular session the exchange calendar reported for <paramref name="date"/> when the worker saw
    /// the day open, or <c>null</c> when it was not recorded (or the record cannot be read). Never throws.
    /// </summary>
    public TimeOnly? RecordedRegularClose(DateOnly date)
    {
        try
        {
            var record = _current is { } c && c.Date == date ? c : TryRead(date);
            return record?.Session is { Status: TradingDaySession.StatusOpen, RegularClose: { } close }
                   && TimeOnly.TryParseExact(close, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)
                ? time
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or ArgumentException)
        {
            return null;
        }
    }

    private TradingDayRecord? TryRead(DateOnly date) => TradingDayRecordFile.TryRead(GetPath(date), date);

    private static TradingDaySession ToSession(TradingDay day, string timeZoneId) => day.Status switch
    {
        TradingDayStatus.Open => new TradingDaySession(
            TradingDaySession.StatusOpen, Hhmm(day.RegularOpen), Hhmm(day.RegularClose), day.PreviousBusinessDay, timeZoneId),
        TradingDayStatus.Closed => new TradingDaySession(TradingDaySession.StatusClosed, null, null, day.PreviousBusinessDay, timeZoneId),
        _ => TradingDaySession.Unknown(timeZoneId)
    };

    // What the calendar knows later never erases what was recorded during the day.
    private static TradingDaySession Better(TradingDaySession? recorded, TradingDaySession now)
    {
        if (recorded is null || recorded.Status == TradingDaySession.StatusUnknown)
        {
            return now;
        }

        if (now.Status != recorded.Status)
        {
            return recorded;
        }

        return recorded with
        {
            RegularOpen = recorded.RegularOpen ?? now.RegularOpen,
            RegularClose = recorded.RegularClose ?? now.RegularClose,
            PreviousBusinessDay = recorded.PreviousBusinessDay ?? now.PreviousBusinessDay
        };
    }

    private static bool SameContent(TradingDayRecord a, TradingDayRecord b) =>
        TradingDayRecordFile.Serialize(a).AsSpan().SequenceEqual(TradingDayRecordFile.Serialize(b));

    private static string? Hhmm(TimeOnly? time) => time?.ToString("HH\\:mm", CultureInfo.InvariantCulture);
}
