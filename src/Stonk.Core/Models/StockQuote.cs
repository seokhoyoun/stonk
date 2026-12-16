namespace Stonk.Core.Models;

public sealed record StockQuote(
    string Symbol,
    decimal CurrentPrice,
    decimal OpenPrice,
    decimal HighPrice,
    decimal LowPrice,
    decimal PreviousClosePrice,
    decimal ChangeRate,
    long AccumulatedVolume,
    DateTimeOffset Timestamp,
    string? Name = null);
