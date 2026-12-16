using Stonk.Core.Models;

namespace Stonk.Core.Interfaces;

public interface IRiskGuard
{
    RiskCheckResult EvaluateOrder(
        OrderRequest request,
        decimal referencePrice,
        decimal dailyRealizedPnL,
        decimal dailyUnrealizedPnL);

    void RecordOrderSubmission(string symbol, OrderSide side);

    bool IsMarketOpen(DateTimeOffset? utcNow = null);

    bool IsNewEntryAllowed(DateTimeOffset? utcNow = null);
}
