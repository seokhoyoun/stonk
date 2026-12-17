namespace Stonk.Core.Models;

/// <summary>
/// The trading day so far, as of the close of the last completed minute bar.
/// </summary>
/// <param name="Open">The day's opening price.</param>
/// <param name="High">Highest price of the day so far.</param>
/// <param name="Low">Lowest price of the day so far.</param>
/// <param name="Volume">Shares traded today so far.</param>
/// <param name="PreviousClose">
/// The previous trading day's closing price, or <c>null</c> when it is not known
/// (the backtest only knows it when the data folder holds an earlier day for the symbol).
/// </param>
public sealed record SessionSummary(
    decimal Open,
    decimal High,
    decimal Low,
    long Volume,
    decimal? PreviousClose);
