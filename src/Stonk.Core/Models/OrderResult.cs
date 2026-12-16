namespace Stonk.Core.Models;

public sealed record OrderResult(
    bool Success,
    string? OrderId,
    string Symbol,
    OrderSide Side,
    OrderType Type,
    int Quantity,
    decimal Price,
    bool IsDryRun,
    DateTimeOffset ExecutedAt,
    string? Message = null,
    string? BrokerReturnCode = null);
