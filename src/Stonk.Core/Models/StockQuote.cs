namespace Stonk.Core.Models;

/// <summary>
/// The latest traded price of one symbol. It holds only what a broker's price
/// query is known to give: the day's open, high, low and volume are not part of
/// it (a rule gets those from completed minute bars).
/// </summary>
/// <param name="Timestamp">When the price was last updated, or when it was fetched if the broker gives no time.</param>
public sealed record StockQuote(
    string Symbol,
    decimal CurrentPrice,
    DateTimeOffset Timestamp);
