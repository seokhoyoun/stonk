using Stonk.Core.Interfaces;
using Stonk.Core.Models;

namespace Stonk.Backtest.Baselines;

/// <summary>
/// NOT A TRADING RULE. A baseline for checking the backtest itself: it never
/// signals, so a correct run shows no fills, no costs and a return of exactly zero.
/// </summary>
public sealed class FrameworkCheckDoNothingStrategy : ITradingStrategy
{
    public const string RegistryName = "framework-check-do-nothing";

    public string Name => RegistryName;

    public Task<TradeSignal?> EvaluateAsync(StrategyContext context, CancellationToken cancellationToken = default) =>
        Task.FromResult<TradeSignal?>(null);
}
