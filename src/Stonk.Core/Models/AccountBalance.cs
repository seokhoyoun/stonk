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
    DateTimeOffset RetrievedAt);
