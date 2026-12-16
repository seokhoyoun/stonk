namespace Stonk.Core.Models;

public sealed record MarketTick(
    string Symbol,
    decimal Price,
    long ExecutionVolume,
    long AccumulatedVolume,
    decimal ChangeRate,
    string ExecutionTimeKst,
    DateTimeOffset ReceivedAt);
