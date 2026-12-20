using Stonk.Core.Models;

namespace Stonk.Core.MarketData;

/// <summary>
/// When the regular session of a KRX trading day ends (market time): the one place the server asks for a day's close
/// (issue #85). An ordinary day ends at 15:30; a CSAT day at 16:30 (docs/market-data.md, "장 시간이 다른 날").
/// </summary>
public interface IRegularSessionCloses
{
    /// <summary>The end of the regular session of <paramref name="date"/>: the minute its closing bar is stamped with.</summary>
    TimeOnly CloseOf(DateOnly date);
}

/// <summary>Every day closes at the same time (tests, and a server that knows nothing better).</summary>
public sealed class FixedRegularSessionCloses(TimeOnly close) : IRegularSessionCloses
{
    public static FixedRegularSessionCloses Standard { get; } = new(new TimeOnly(15, 30));

    public TimeOnly CloseOf(DateOnly date) => close;
}

/// <summary>
/// A day's regular-session bar made from its minute bars, by the research tools' rule (docs/daily-bar-format.md,
/// <c>DailyBarSources.FromMinutes</c>): open = the first bar's open, high and low = the highest and lowest, close = the
/// closing bar's close, volume = the sum. Only the bars up to the day's close count.
/// </summary>
public static class RegularSessionBars
{
    /// <summary>
    /// The closing bar: the last bar at or before <paramref name="close"/>, when it is one of the session's last two
    /// minutes (the closing auction of a symbol not traded on NXT lands in the bar before the close, 15:29 on an ordinary
    /// day). <c>null</c> when the bars stop earlier: the bar's close would be an intraday price, not the day's close.
    /// </summary>
    public static MinuteBar? ClosingBar(IReadOnlyList<MinuteBar> bars, TimeOnly close)
    {
        ArgumentNullException.ThrowIfNull(bars);
        MinuteBar? last = null;
        foreach (var bar in bars)
        {
            if (bar.Time <= close && (last is null || bar.Time > last.Time))
            {
                last = bar;
            }
        }

        return last is not null && last.Time >= close.AddMinutes(-1) ? last : null;
    }

    /// <summary>
    /// The day's regular-session bar of <paramref name="symbol"/> from its minute bars, or <c>null</c> when they do not
    /// reach the closing bar (<see cref="ClosingBar"/>).
    /// </summary>
    public static DailyBar? Fold(string symbol, DateOnly date, IReadOnlyList<MinuteBar> bars, TimeOnly close)
    {
        ArgumentNullException.ThrowIfNull(symbol);
        if (ClosingBar(bars, close) is not { } closing)
        {
            return null;
        }

        var session = bars.Where(b => b.Time <= close).OrderBy(b => b.Time).ToList();
        return new DailyBar(
            symbol,
            date,
            session[0].Open,
            session.Max(b => b.High),
            session.Min(b => b.Low),
            closing.Close,
            session.Sum(b => b.Volume));
    }
}
