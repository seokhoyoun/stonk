namespace Stonk.Core.Models;

/// <summary>
/// Everything a trading rule may look at when it decides. The live loop and the
/// backtest both build this through <see cref="Strategies.StrategyContextFactory"/>,
/// once per completed minute bar per symbol, so a rule sees the same shape of
/// input in both.
/// </summary>
/// <param name="Symbol">The symbol being evaluated.</param>
/// <param name="AsOf">
/// The instant the last bar in <paramref name="Bars"/> closed (bar start + 1 minute).
/// Nothing in this context is newer than this instant. It is the same value in
/// the live loop and in the backtest; it is not the wall clock.
/// </param>
/// <param name="Bars">
/// Completed minute bars of the current trading day for <paramref name="Symbol"/>,
/// oldest first. Never empty; the last element is the bar that just closed.
/// </param>
/// <param name="Session">The trading day so far, as of <paramref name="AsOf"/>.</param>
/// <param name="Balance">Cash and holdings as of <paramref name="AsOf"/>.</param>
/// <param name="Position">
/// The holding in <paramref name="Symbol"/> (quantity and average purchase price),
/// or <c>null</c> when nothing is held.
/// </param>
public sealed record StrategyContext(
    string Symbol,
    DateTimeOffset AsOf,
    IReadOnlyList<MinuteBar> Bars,
    SessionSummary Session,
    AccountBalance Balance,
    Position? Position)
{
    /// <summary>The bar that just closed.</summary>
    public MinuteBar LastBar => Bars[^1];

    /// <summary>The close of the bar that just closed: the newest price a rule may use.</summary>
    public decimal LastPrice => Bars[^1].Close;

    /// <summary>
    /// Finished daily bars of <see cref="Symbol"/> before today, oldest first, in prices adjusted to this morning
    /// (docs/holding-period.md 4.2, 5.3, 5.6: a bar of day u is multiplied by price factors and known cash-dividend
    /// factors after u up to today, never by a later one). Empty when no daily bars are known. Nothing of today is in it.
    /// </summary>
    public IReadOnlyList<DailyBar> DailyBars { get; init; } = [];

    /// <summary>The symbol's rank in the feed used today (1 is first), or <c>null</c> when it is not in it or no feed is used.</summary>
    public int? Rank { get; init; }

    /// <summary>The trading day the holding in <see cref="Symbol"/> was bought, or <c>null</c> when nothing is held or it is not known.</summary>
    public DateOnly? BoughtOn { get; init; }

    /// <summary>
    /// Trading days since <see cref="BoughtOn"/>: 0 on the day it was bought, 1 on the next trading day
    /// (docs/holding-period.md 1, 보유 일수). <c>null</c> when nothing is held or it cannot be counted.
    /// </summary>
    public int? DaysHeld { get; init; }

    /// <summary>The holding style of the holding in <see cref="Symbol"/>, or <c>null</c> when nothing is held or it is not known.</summary>
    public HoldingStyle? Holding { get; init; }

    /// <summary>
    /// The SHA-256 of the format 3 recipe whose rule bought the holding in <see cref="Symbol"/> (docs/holding-period.md 6.2),
    /// or <c>null</c> when nothing is held or it is not known. The worker's recipe strategy uses it to hand a holding to
    /// the rule that bought it; no rule reads it.
    /// </summary>
    public string? HoldingRecipe { get; init; }

    /// <summary>
    /// The holding's average purchase price additionally adjusted by known cash-dividend factors since <see cref="BoughtOn"/>
    /// (docs/holding-period.md 5.6), for multi-day stop-loss and take-profit checks so ex-dividend drops are not treated
    /// as losses. <c>null</c> when nothing is held.
    /// </summary>
    public decimal? DividendAdjustedAveragePrice { get; init; }

    /// <summary>
    /// True when a feed was used today, so <see cref="Rank"/> <c>null</c> means "not in the feed" rather than "not known"
    /// (docs/holding-period.md 4.3: a rank exit sells nothing when the feed is missing or stale).
    /// </summary>
    public bool RanksKnown { get; init; }

    /// <summary>
    /// The trading day before today, or <c>null</c> when it is not known. A rebalance day is the first trading day of a
    /// month or week (docs/holding-period.md 4.3), told by comparing today with this day.
    /// </summary>
    public DateOnly? PreviousTradingDay { get; init; }
}
