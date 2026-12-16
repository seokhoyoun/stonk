using Microsoft.Extensions.Logging;
using Stonk.Core.Interfaces;
using Stonk.Core.Models;

namespace Stonk.Worker.Journal;

public sealed class LoggingTradeJournal : ITradeJournal
{
    private readonly ILogger<LoggingTradeJournal> _logger;

    public LoggingTradeJournal(ILogger<LoggingTradeJournal> logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public Task RecordSignalAsync(TradeSignal signal, CancellationToken cancellationToken = default)
    {
        _logger.LogInformation(
            "[JOURNAL:SIGNAL] Symbol={Symbol}, Side={Side}, Type={OrderType}, Qty={Quantity}, LimitPrice={LimitPrice}, Reason={Reason}, GeneratedAt={GeneratedAt:O}",
            signal.Symbol,
            signal.Side,
            signal.OrderType,
            signal.Quantity,
            signal.LimitPrice,
            signal.Reason,
            signal.GeneratedAt);

        return Task.CompletedTask;
    }

    public Task RecordOrderAsync(
        OrderRequest request,
        OrderResult result,
        RiskCheckResult? riskCheck = null,
        CancellationToken cancellationToken = default)
    {
        _logger.LogInformation(
            "[JOURNAL:ORDER] Symbol={Symbol}, Side={Side}, Type={Type}, Qty={Quantity}, Price={Price}, Success={Success}, IsDryRun={IsDryRun}, OrderId={OrderId}, RiskAllowed={RiskAllowed}, RiskReason={RiskReason}, Message={Message}",
            request.Symbol,
            request.Side,
            request.Type,
            request.Quantity,
            request.Price,
            result.Success,
            result.IsDryRun,
            result.OrderId,
            riskCheck?.IsAllowed ?? true,
            riskCheck?.RejectionReason,
            result.Message);

        return Task.CompletedTask;
    }
}
