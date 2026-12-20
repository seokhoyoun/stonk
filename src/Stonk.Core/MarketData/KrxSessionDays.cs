using Stonk.Core.Models;

namespace Stonk.Core.MarketData;

/// <summary>The regular session of one KRX trading day: the first minute bar starts at <see cref="Open"/>, the closing
/// auction's bar at <see cref="Close"/> (the bar stamped with the close time, as 15:30 on an ordinary day).</summary>
/// <param name="Reason">Why the day differs from 09:00~15:30, or <c>null</c> for an ordinary day.</param>
public sealed record KrxSessionHours(TimeOnly Open, TimeOnly Close, string? Reason)
{
    /// <summary>Whether the session ends after the ordinary 15:30 (a CSAT day): a file cut at 15:30 lacks its close.</summary>
    public bool ClosesLate => Close > KrxSessionDays.StandardClose;

    /// <summary>Whether the day is in the table (its hours are not 09:00~15:30).</summary>
    public bool IsSpecial => Reason is not null;

    /// <summary>
    /// Whether <paramref name="bars"/> (one symbol's file of the day) stop before the day's closing bar although the
    /// day closes late: a file of a CSAT day cut at 15:30 by the old fixed hours. The last bar at or before
    /// <see cref="Close"/> must be one of its last two minutes (the closing auction of a symbol that does not trade on
    /// NXT is in the bar before the close). Always false on a day that closes at 15:30.
    /// </summary>
    public bool LacksLateClose(IEnumerable<MinuteBar> bars)
    {
        ArgumentNullException.ThrowIfNull(bars);
        if (!ClosesLate)
        {
            return false;
        }

        TimeOnly? last = null;
        foreach (var bar in bars)
        {
            if (bar.Time <= Close && (last is null || bar.Time > last))
            {
                last = bar.Time;
            }
        }

        return last is null || last < Close.AddMinutes(-1);
    }
}

/// <summary>
/// The KRX trading days whose regular session is not 09:00~15:30, for the server and the research tools alike
/// (docs/market-data.md, "장 시간이 다른 날"). Each row comes from a KRX notice:
/// <list type="bullet">
/// <item>수능 날 (the national university entrance exam): the stock market opens an hour late at 10:00 and closes an
/// hour late at 16:30.</item>
/// <item>연초 첫 거래일 (the year's first trading day, the opening ceremony): opens at 10:00, closes at 15:30 as usual.</item>
/// </list>
/// A day not in the table is 09:00~15:30, as before. The broker's market calendar is not read here: the research PC
/// works from the archives, days years back must be known too, and on the server that calendar only narrows the
/// configured hours (<see cref="Stonk.Core.Interfaces.IMarketCalendar"/>). The server reads the table through
/// <see cref="Stonk.Core.Models.MarketSessionConfig.HoursOn"/>. A new row goes in when KRX announces the day (usually
/// some weeks before), and reaches the server with the next release.
/// </summary>
public static class KrxSessionDays
{
    public static readonly TimeOnly StandardOpen = new(9, 0);

    public static readonly TimeOnly StandardClose = new(15, 30);

    public static readonly KrxSessionHours Standard = new(StandardOpen, StandardClose, null);

    private const string Csat = "수능 날 (KRX 공지: 정규장 10:00~16:30, 한 시간씩 늦춤)";

    private const string NewYear = "연초 첫 거래일 (KRX 공지: 개장식으로 10:00 개장, 마감 15:30 그대로)";

    private static readonly KrxSessionHours CsatHours = new(new TimeOnly(10, 0), new TimeOnly(16, 30), Csat);

    private static readonly KrxSessionHours NewYearHours = new(new TimeOnly(10, 0), StandardClose, NewYear);

    private static readonly Dictionary<DateOnly, KrxSessionHours> Days = new()
    {
        [new DateOnly(2022, 11, 17)] = CsatHours,
        [new DateOnly(2023, 1, 2)] = NewYearHours,
        [new DateOnly(2023, 11, 16)] = CsatHours,
        [new DateOnly(2024, 1, 2)] = NewYearHours,
        [new DateOnly(2024, 11, 14)] = CsatHours,
        [new DateOnly(2025, 1, 2)] = NewYearHours,
        [new DateOnly(2025, 11, 13)] = CsatHours,
        [new DateOnly(2026, 1, 2)] = NewYearHours,
        [new DateOnly(2026, 11, 19)] = CsatHours,
        [new DateOnly(2027, 1, 4)] = NewYearHours
    };

    /// <summary>Every day of the table, in date order.</summary>
    public static IReadOnlyList<(DateOnly Date, KrxSessionHours Hours)> All { get; } =
        Days.OrderBy(d => d.Key).Select(d => (d.Key, d.Value)).ToList().AsReadOnly();

    /// <summary>The regular session of <paramref name="date"/>: the table's row, or 09:00~15:30.</summary>
    public static KrxSessionHours For(DateOnly date) => Days.GetValueOrDefault(date, Standard);

    /// <summary>
    /// The session hours the server and a backtest use on <paramref name="date"/>: the table's when the configured hours are the
    /// ordinary 09:00~15:30, the configured ones otherwise (someone who set other hours meant them).
    /// </summary>
    public static (TimeOnly Open, TimeOnly Close) ForConfigured(DateOnly date, TimeOnly configuredOpen, TimeOnly configuredClose)
    {
        if (configuredOpen != StandardOpen || configuredClose != StandardClose)
        {
            return (configuredOpen, configuredClose);
        }

        var hours = For(date);
        return (hours.Open, hours.Close);
    }
}
