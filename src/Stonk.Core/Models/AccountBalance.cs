namespace Stonk.Core.Models;

public sealed record AccountBalance(
    decimal TotalCash,
    decimal OrderableCash,
    decimal TotalEvaluationAmount,
    decimal RealizedPnL,
    decimal UnrealizedPnL,
    IReadOnlyList<Position> Positions,
    DateTimeOffset RetrievedAt);
