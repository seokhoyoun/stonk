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

    /// <summary>
    /// For a multi-day holding carried into today: yesterday's close, adjusted to this morning's basis (a factor day
    /// changes it as it changes the quantity). The daily loss limit counts the holding from this (docs/holding-period.md
    /// 6.3, H9). <c>null</c> for a holding bought today, a same-day holding, and a broker's balance.
    /// </summary>
    public decimal? PreviousClose { get; init; }

    /// <summary>
    /// For a multi-day holding: trading days held, the buy day being 0, counted in the days the account was opened.
    /// <c>null</c> when not known (a same-day holding, a broker's balance).
    /// </summary>
    public int? DaysHeld { get; init; }

    /// <summary>
    /// For a multi-day holding carried into today: how many trading days in a row up to yesterday it had no minute bar
    /// (a trading halt: nothing can be sold). 0 when it traded yesterday; <c>null</c> when not known.
    /// </summary>
    public int? DaysWithoutBar { get; init; }
}
