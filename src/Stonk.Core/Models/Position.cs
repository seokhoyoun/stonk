namespace Stonk.Core.Models;

public sealed record Position(
    string Symbol,
    string Name,
    int Quantity,
    decimal AveragePurchasePrice,
    decimal CurrentPrice,
    decimal EvaluationAmount,
    decimal UnrealizedPnL,
    decimal ProfitRate);
