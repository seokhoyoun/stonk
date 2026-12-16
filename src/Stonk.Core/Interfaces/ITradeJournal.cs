using Stonk.Core.Models;

namespace Stonk.Core.Interfaces;

public interface ITradeJournal
{
    Task RecordSignalAsync(TradeSignal signal, CancellationToken cancellationToken = default);

    Task RecordOrderAsync(
        OrderRequest request,
        OrderResult result,
        RiskCheckResult? riskCheck = null,
        CancellationToken cancellationToken = default);
}
