using Microsoft.Extensions.Logging;
using Stonk.Core.Interfaces;
using Stonk.Core.Models;

namespace Stonk.Worker.Strategies;

/// <summary>
/// Placeholder intraday strategy that observes quotes without generating trade signals.
/// Replace or supplement with concrete strategy implementations.
/// </summary>
public sealed class NoOpIntradayStrategy : ITradingStrategy
{
    private readonly ILogger<NoOpIntradayStrategy> _logger;

    public NoOpIntradayStrategy(ILogger<NoOpIntradayStrategy> logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public string Name => nameof(NoOpIntradayStrategy);

    public Task<TradeSignal?> EvaluateAsync(
        StockQuote quote,
        AccountBalance balance,
        CancellationToken cancellationToken = default)
    {
        _logger.LogDebug(
            "Strategy {StrategyName} observed {Symbol}: Price={CurrentPrice:N0}, ChangeRate={ChangeRate:F2}%, Volume={Volume:N0}, OrderableCash={OrderableCash:N0}",
            Name,
            quote.Symbol,
            quote.CurrentPrice,
            quote.ChangeRate,
            quote.AccumulatedVolume,
            balance.OrderableCash);

        return Task.FromResult<TradeSignal?>(null);
    }
}
