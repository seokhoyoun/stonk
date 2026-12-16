using Stonk.Core.Models;

namespace Stonk.Core.Interfaces;

public interface ITradingStrategy
{
    string Name { get; }

    Task<TradeSignal?> EvaluateAsync(
        StockQuote quote,
        AccountBalance balance,
        CancellationToken cancellationToken = default);
}
