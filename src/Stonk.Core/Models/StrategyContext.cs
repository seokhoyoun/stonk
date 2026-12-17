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
}
