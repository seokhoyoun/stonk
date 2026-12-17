using Stonk.Core.Models;

namespace Stonk.Core.Interfaces;

/// <summary>
/// A trading rule. It is called once per completed minute bar per watched symbol,
/// by the live loop and by the backtest alike, and receives only information
/// that existed at <see cref="StrategyContext.AsOf"/>.
/// See docs/backtest.md for the contract.
/// </summary>
public interface ITradingStrategy
{
    string Name { get; }

    Task<TradeSignal?> EvaluateAsync(
        StrategyContext context,
        CancellationToken cancellationToken = default);
}
