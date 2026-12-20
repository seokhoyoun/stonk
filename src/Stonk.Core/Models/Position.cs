namespace Stonk.Core.Models;

public sealed record Position(
    string Symbol,
    string Name,
    int Quantity,
    decimal AveragePurchasePrice,
    decimal CurrentPrice,
    decimal EvaluationAmount,
    decimal UnrealizedPnL,
    decimal ProfitRate)
{
    /// <summary>
    /// The trading day the program bought the holding (docs/holding-period.md H5), or <c>null</c> when it is not known:
    /// a broker's balance does not say, and holdings recorded before buy dates were kept do not either.
    /// </summary>
    public DateOnly? BoughtOn { get; init; }

    /// <summary>The holding style the program bought it with, or <c>null</c> when it is not known (a broker's balance).</summary>
    public HoldingStyle? Holding { get; init; }

    /// <summary>The SHA-256 of the format 3 recipe whose rule bought it (<see cref="HoldingInfo.Recipe"/>), or <c>null</c>.</summary>
    public string? Recipe { get; init; }
}
