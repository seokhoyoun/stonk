using Stonk.Core.Interfaces;
using Stonk.Core.Models;

namespace Stonk.Backtest.Baselines;

/// <summary>
/// NOT A TRADING RULE. A baseline for checking the backtest itself: for every
/// watched symbol it buys at the first chance of the day and sells near the
/// close, whatever the price does. Its result is easy to work out by hand, which
/// is the point: it shows what costs alone do to a day's hold.
///
/// It buys on the close of the day's first bar (so the fill is on the second
/// bar, never on the open it has not seen) and sells on the close of the first
/// bar at or after <see cref="ExitFrom"/>.
/// </summary>
public sealed class FrameworkCheckOpenToCloseStrategy : ITradingStrategy
{
    public const string RegistryName = "framework-check-open-to-close";

    private readonly decimal _budgetPerSymbol;

    /// <param name="budgetPerSymbol">Most money to put into one symbol, in won.</param>
    /// <param name="exitFrom">Market time of the first bar on whose close the position is sold.</param>
    public FrameworkCheckOpenToCloseStrategy(decimal budgetPerSymbol, TimeOnly? exitFrom = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(budgetPerSymbol);
        _budgetPerSymbol = budgetPerSymbol;
        ExitFrom = exitFrom ?? new TimeOnly(15, 0);
    }

    public TimeOnly ExitFrom { get; }

    public string Name => RegistryName;

    public Task<TradeSignal?> EvaluateAsync(StrategyContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        TradeSignal? signal = null;

        if (context.Position is { Quantity: > 0 } position)
        {
            if (context.LastBar.Time >= ExitFrom)
            {
                signal = new TradeSignal(
                    context.Symbol, OrderSide.Sell, OrderType.Market, position.Quantity, null,
                    "framework check: sell near the close", context.AsOf);
            }
        }
        else if (context.Bars.Count == 1 && context.LastBar.Time < ExitFrom)
        {
            var quantity = (int)Math.Floor(Math.Min(_budgetPerSymbol, context.Balance.OrderableCash) / context.LastPrice);
            if (quantity > 0)
            {
                signal = new TradeSignal(
                    context.Symbol, OrderSide.Buy, OrderType.Market, quantity, null,
                    "framework check: buy at the first chance of the day", context.AsOf);
            }
        }

        return Task.FromResult(signal);
    }
}
