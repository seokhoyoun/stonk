using Stonk.Core.MarketData;
using Stonk.Core.Models;

namespace Stonk.Core.Strategies;

/// <summary>
/// The one place a <see cref="StrategyContext"/> is built. The live loop and the
/// backtest both call this, so a rule gets its input the same way in both.
/// </summary>
public static class StrategyContextFactory
{
    /// <param name="bars">
    /// Completed bars of one trading day for one symbol, oldest first. The caller
    /// must pass only bars that are already complete; the context is stamped with
    /// the close of the last one.
    /// </param>
    public static StrategyContext Create(
        IReadOnlyList<MinuteBar> bars,
        SessionSummary session,
        AccountBalance balance,
        TimeZoneInfo marketTimeZone)
    {
        ArgumentNullException.ThrowIfNull(bars);
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(balance);
        ArgumentNullException.ThrowIfNull(marketTimeZone);
        if (bars.Count == 0)
        {
            throw new ArgumentException("A strategy context needs at least one completed bar.", nameof(bars));
        }

        var last = bars[^1];
        var asOf = MarketTimeZone.ToInstant(marketTimeZone, last.Date, last.Time).AddMinutes(1);
        var position = balance.Positions.FirstOrDefault(
            p => p.Quantity > 0 && string.Equals(p.Symbol, last.Symbol, StringComparison.Ordinal));

        return new StrategyContext(last.Symbol, asOf, bars, session, balance, position);
    }

    /// <summary>The day so far, worked out from the day's completed bars.</summary>
    public static SessionSummary SummarizeBars(IReadOnlyList<MinuteBar> bars, decimal? previousClose)
    {
        ArgumentNullException.ThrowIfNull(bars);
        if (bars.Count == 0)
        {
            throw new ArgumentException("At least one bar is needed.", nameof(bars));
        }

        var high = bars[0].High;
        var low = bars[0].Low;
        long volume = 0;
        foreach (var bar in bars)
        {
            high = Math.Max(high, bar.High);
            low = Math.Min(low, bar.Low);
            volume += bar.Volume;
        }

        return new SessionSummary(bars[0].Open, high, low, volume, previousClose);
    }
}
