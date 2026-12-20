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
    /// <param name="day">
    /// The day's daily bars, feed rank, trading-day count and buy dates (docs/holding-period.md H5), or <c>null</c> for
    /// none: the context then has no daily bars and no rank, and the buy date only when the balance carries it.
    /// </param>
    public static StrategyContext Create(
        IReadOnlyList<MinuteBar> bars,
        SessionSummary session,
        AccountBalance balance,
        TimeZoneInfo marketTimeZone,
        IStrategyDayData? day = null)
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

        var context = new StrategyContext(last.Symbol, asOf, bars, session, balance, position);
        if (day is null && position?.BoughtOn is null)
        {
            return position is null ? context : context with { DividendAdjustedAveragePrice = position.AveragePurchasePrice, HoldingRecipe = position.Recipe };
        }

        if (day is not null && day.Day != last.Date)
        {
            throw new ArgumentException($"The day data is for {day.Day:yyyy-MM-dd} but the bars are of {last.Date:yyyy-MM-dd}.", nameof(day));
        }

        // The balance says when it was bought (the simulated account); a broker's does not, the order records do.
        var holding = position is null
            ? null
            : position.BoughtOn is not null || position.Holding is not null
                ? new HoldingInfo(last.Symbol, position.BoughtOn, position.Holding ?? HoldingStyle.SameDay, position.Recipe)
                : day?.Holding(last.Symbol);
        var boughtOn = holding?.BoughtOn;
        decimal? dividendAdjustedAverage = position is null
            ? null
            : boughtOn is { } bought && day is not null
                ? position.AveragePurchasePrice * day.CumulativeDividendFactor(last.Symbol, bought)
                : position.AveragePurchasePrice;
        return context with
        {
            DailyBars = day is null ? [] : new LazyDailyBars(day, last.Symbol),
            Rank = day?.Rank(last.Symbol),
            BoughtOn = boughtOn,
            DaysHeld = boughtOn is { } b && day is not null ? day.TradingDaysSince(b) : null,
            Holding = holding?.Style,
            HoldingRecipe = holding?.Recipe,
            DividendAdjustedAveragePrice = dividendAdjustedAverage,
            RanksKnown = day?.RanksKnown ?? false,
            PreviousTradingDay = day?.PreviousTradingDay
        };
    }

    /// <summary>The day so far, worked out from the day's completed bars.</summary>
    public static SessionSummary SummarizeBars(IReadOnlyList<MinuteBar> bars, decimal? previousClose) =>
        Summarize(bars, PreviousCloseAnswer.Unchecked(previousClose));

    /// <summary>
    /// The day so far, with the previous close the ±30% guard leaves once the day's open is known
    /// (<see cref="PreviousCloseAnswer.ForOpen"/>, docs/holding-period.md 5.4).
    /// </summary>
    public static SessionSummary Summarize(IReadOnlyList<MinuteBar> bars, PreviousCloseAnswer previousCloseAnswer)
    {
        ArgumentNullException.ThrowIfNull(previousCloseAnswer);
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

        var (value, basis) = previousCloseAnswer.ForOpen(bars[0].Open);
        return new SessionSummary(bars[0].Open, high, low, volume, value) { PreviousCloseBasis = basis };
    }
}

/// <summary>A symbol's daily bars, read from the day data only when a rule first looks at them.</summary>
internal sealed class LazyDailyBars(IStrategyDayData day, string symbol) : IReadOnlyList<DailyBar>
{
    private IReadOnlyList<DailyBar>? _bars;

    private IReadOnlyList<DailyBar> Bars => _bars ??= day.DailyBars(symbol);

    public DailyBar this[int index] => Bars[index];

    public int Count => Bars.Count;

    public IEnumerator<DailyBar> GetEnumerator() => Bars.GetEnumerator();

    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
}
