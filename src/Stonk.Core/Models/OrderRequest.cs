namespace Stonk.Core.Models;

public sealed record OrderRequest(
    string Symbol,
    OrderSide Side,
    OrderType Type,
    int Quantity,
    decimal Price = 0m,
    string? ClientOrderId = null,
    string? Reason = null);
