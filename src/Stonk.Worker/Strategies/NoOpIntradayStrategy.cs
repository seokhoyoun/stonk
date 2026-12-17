using Microsoft.Extensions.Logging;
using Stonk.Core.Interfaces;
using Stonk.Core.Models;

namespace Stonk.Worker.Strategies;

/// <summary>
/// Placeholder intraday strategy that observes completed minute bars without generating trade signals.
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
        StrategyContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        _logger.LogDebug(
            "Strategy {StrategyName} observed {Symbol} bar {BarTime}: Close={Close:N0}, BarVolume={BarVolume:N0}, DayVolume={DayVolume:N0}, Bars={BarCount}, OrderableCash={OrderableCash:N0}",
            Name,
            context.Symbol,
            context.LastBar.Time,
            context.LastPrice,
            context.LastBar.Volume,
            context.Session.Volume,
            context.Bars.Count,
            context.Balance.OrderableCash);

        return Task.FromResult<TradeSignal?>(null);
    }
}
