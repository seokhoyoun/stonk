namespace Stonk.Core.Models;

/// <summary>Cash and holdings of the account, as far as the broker reports them.</summary>
/// <param name="TotalCash">Cash in the account.</param>
/// <param name="OrderableCash">Cash a new buy order may use (no margin, nothing already set aside).</param>
/// <param name="TotalEvaluationAmount">Cash plus the market value of the holdings.</param>
/// <param name="RealizedPnL">
/// Profit or loss realized today, after costs, or <c>null</c> when it is not known.
/// A broker that does not report it leaves it <c>null</c>: nothing is made up.
/// </param>
/// <param name="UnrealizedPnL">Profit or loss of the open positions against their purchase prices.</param>
public sealed record AccountBalance(
    decimal TotalCash,
    decimal OrderableCash,
    decimal TotalEvaluationAmount,
    decimal? RealizedPnL,
    decimal UnrealizedPnL,
    IReadOnlyList<Position> Positions,
    DateTimeOffset RetrievedAt)
{
    /// <summary>
    /// The part of <see cref="RealizedPnL"/> + <see cref="UnrealizedPnL"/> that was earned before today: the gains or
    /// losses of multi-day holdings carried into the day, up to yesterday's close (docs/holding-period.md 6.3, H9). 0 with
    /// same-day holdings only, and for a broker's balance. Today's profit and loss for the daily loss limit is
    /// <see cref="RealizedPnL"/> + <see cref="UnrealizedPnL"/> − this.
    /// </summary>
    public decimal PnLBeforeToday { get; init; }

    /// <summary>
    /// Buys sent but not filled yet, or <c>null</c> when there are none or they are not known (a broker's balance).
    /// RiskGuard counts them with the holdings for the limits of multi-day buys (H9).
    /// </summary>
    public IReadOnlyList<PendingBuy>? PendingBuys { get; init; }
}

/// <summary>A buy that has not filled yet: its symbol, the amount set aside for it, and the holding style it opens.</summary>
public sealed record PendingBuy(string Symbol, decimal Amount, HoldingStyle Holding);
