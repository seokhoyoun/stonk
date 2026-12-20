using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Stonk.Core.Interfaces;
using Stonk.Core.Models;
using Stonk.Core.Risk;
using Stonk.Core.Trading;
using Stonk.Worker.Virtual;

namespace Stonk.Worker.Orders;

/// <summary>What became of an order the program wanted to send.</summary>
/// <param name="Risk">The check that stopped it, or the allowed check when it went on to the broker.</param>
/// <param name="Result">The broker's (or the DryRun gate's) answer, or the local refusal.</param>
/// <param name="Record">The order's record, when it got as far as being written down.</param>
public sealed record OrderOutcome(RiskCheckResult Risk, OrderResult Result, LedgerOrder? Record)
{
    /// <summary>The order was handed to the broker client (which, in DryRun, did not send it).</summary>
    public bool ReachedBroker => Risk.IsAllowed;

    /// <summary>
    /// What the virtual account made of it, when DryRun kept it back and virtual
    /// fills are on; otherwise <c>null</c>. Nothing virtual is ever real.
    /// </summary>
    public VirtualSubmission? Virtual { get; init; }
}

/// <summary>
/// The one road every order of this program takes, whoever asked for it (a
/// trading rule, the end-of-day flatten):
///
///   1. RiskGuard: kill switch, trading day and hours, limits.
///   2. The order records: with real orders on, nothing is sent that cannot be
///      written down; nothing while some order's fate is unknown; no buy for
///      the rest of a day on which that happened; no buy while the day's
///      realized profit and loss is unknown; no order whose identifier is
///      already on record.
///   3. The order is written down, then handed to the broker client. In front
///      of the broker adapter stands the DryRun gate (DryRunBrokerClient).
///   4. The answer is written down and journaled.
///   5. Only while DryRun is on: an order the DryRun gate kept back goes to the
///      virtual account, which fills it against the real minute bars with the
///      backtest's rules (<see cref="VirtualAccount"/>). Nothing there is sent.
///
/// There is no other call to <see cref="IBrokerClient.PlaceOrderAsync"/> in the worker.
/// </summary>
public sealed class OrderExecutor
{
    /// <summary>Code of the broker adapter's "the outcome could not be told" answer.</summary>
    public const string UnknownOutcomeCode = "unknown-outcome";

    public const string RecordsUnavailableCode = "order-records-unavailable";
    public const string UnresolvedOrderCode = "unresolved-order";
    public const string UnknownOutcomeTodayCode = "unknown-outcome-today";
    public const string RealizedPnLUnknownCode = "realized-pnl-unknown";
    public const string DuplicateOrderCode = "duplicate-order";
    public const string VirtualOnlyCode = "virtual-only";

    // Answers of the broker adapter that mean "never left this program".
    private static readonly HashSet<string> NeverSentCodes = new(StringComparer.Ordinal)
    {
        "invalid-order", "account-not-selected", "dryrun-blocked", DryRunBrokerClient.DryRunReturnCode
    };

    private readonly IBrokerClient _broker;
    private readonly IRiskGuard _riskGuard;
    private readonly OrderLedger _ledger;
    private readonly OrderSubmissionGate _gate;
    private readonly ITradeJournal _journal;
    private readonly RiskConfig _riskConfig;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<OrderExecutor> _logger;
    private readonly VirtualAccount? _virtual;
    private string? _lastLoggedRefusal;

    public OrderExecutor(
        IBrokerClient broker,
        IRiskGuard riskGuard,
        OrderLedger ledger,
        OrderSubmissionGate gate,
        ITradeJournal journal,
        IOptions<RiskConfig> riskConfig,
        TimeProvider timeProvider,
        ILogger<OrderExecutor> logger,
        VirtualAccount? virtualAccount = null)
    {
        _broker = broker ?? throw new ArgumentNullException(nameof(broker));
        _riskGuard = riskGuard ?? throw new ArgumentNullException(nameof(riskGuard));
        _ledger = ledger ?? throw new ArgumentNullException(nameof(ledger));
        _gate = gate ?? throw new ArgumentNullException(nameof(gate));
        _journal = journal ?? throw new ArgumentNullException(nameof(journal));
        _riskConfig = (riskConfig ?? throw new ArgumentNullException(nameof(riskConfig))).Value;
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _virtual = virtualAccount;
    }

    /// <summary>
    /// A rule's order. A sell worth more than the single-order limit is sent as
    /// several orders under the limit (<see cref="SellSplitter"/>), each one on
    /// this same road; a buy keeps the limit. When a part is not sent (refused,
    /// outcome unknown), the parts after it are not tried.
    /// </summary>
    public async Task<IReadOnlyList<OrderOutcome>> SubmitSplitAsync(
        OrderRequest request,
        OrderPurpose purpose,
        decimal referencePrice,
        AccountBalance balance,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var parts = SellSplitter.Split(request, referencePrice, _riskConfig.MaxSingleOrderAmount);
        if (parts.Count > 1)
        {
            _logger.LogInformation(
                "Sell {ClientOrderId} ({Quantity} {Symbol}) is over the single-order limit; it is sent as {Parts} orders under it.",
                request.ClientOrderId, request.Quantity, request.Symbol, parts.Count);
        }

        var outcomes = new List<OrderOutcome>(parts.Count);
        foreach (var part in parts)
        {
            var outcome = await SubmitAsync(part, purpose, referencePrice, balance, cancellationToken).ConfigureAwait(false);
            outcomes.Add(outcome);
            if (outcome.Record?.State is not (LedgerOrderState.Open or LedgerOrderState.NotSent))
            {
                break;
            }
        }

        return outcomes;
    }

    /// <param name="referencePrice">The price RiskGuard values a market order at.</param>
    /// <param name="balance">The account as it was when the order was decided.</param>
    public async Task<OrderOutcome> SubmitAsync(
        OrderRequest request,
        OrderPurpose purpose,
        decimal referencePrice,
        AccountBalance balance,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(balance);

        // 0. An order for a virtual position never becomes a real order.
        if (request.VirtualOnly && !(_gate.IsDryRun && _virtual is { IsActive: true }))
        {
            _logger.LogError(
                "Order {ClientOrderId} sells a virtual position, but DryRun is off: it is refused and nothing is sent.",
                request.ClientOrderId);
            return await RefuseAsync(
                request,
                RiskCheckResult.Reject("The order is for a virtual position and DryRun is off; a virtual position is never sold with a real order."),
                VirtualOnlyCode,
                cancellationToken).ConfigureAwait(false);
        }

        // 1. RiskGuard, exactly as the backtest calls it.
        var risk = _riskGuard.EvaluateOrder(request, referencePrice, balance.RealizedPnL ?? 0m, balance.UnrealizedPnL);
        if (!risk.IsAllowed)
        {
            _logger.LogWarning(
                "Order rejected by RiskGuard for {Symbol} ({Side} x {Quantity}): {Reason}",
                request.Symbol, request.Side, request.Quantity, risk.RejectionReason);
            return await RefuseAsync(request, risk, null, cancellationToken).ConfigureAwait(false);
        }

        // 2. What the order records say.
        if (string.IsNullOrWhiteSpace(request.ClientOrderId))
        {
            return await RefuseAsync(request, RiskCheckResult.Reject("The order has no identifier, so it cannot be recorded or repeated safely."), "invalid-order", cancellationToken).ConfigureAwait(false);
        }

        if (_ledger.Find(request.ClientOrderId) is { } known)
        {
            return await RefuseAsync(
                request,
                RiskCheckResult.Reject($"Order {request.ClientOrderId} is already on record ({known.State}); it is not sent again."),
                DuplicateOrderCode,
                cancellationToken).ConfigureAwait(false);
        }

        if (!_gate.IsDryRun && RealOrderBlock(request, balance) is { } block)
        {
            if (_lastLoggedRefusal != block.Code)
            {
                _lastLoggedRefusal = block.Code;
                _logger.LogError("ORDERS ARE REFUSED: {Reason}", block.Reason);
            }

            return await RefuseAsync(request, RiskCheckResult.Reject(block.Reason), block.Code, cancellationToken).ConfigureAwait(false);
        }

        // 3. Written down first, then sent.
        var costBasis = request.Side == OrderSide.Sell
            ? balance.Positions.FirstOrDefault(p => string.Equals(p.Symbol, request.Symbol, StringComparison.Ordinal))?.AveragePurchasePrice
            : null;
        LedgerOrder record;
        try
        {
            record = _ledger.RecordIntent(request, purpose, _timeProvider.GetUtcNow(), _gate.IsDryRun, costBasis, request.Holding);
        }
        catch (OrderLedgerException ex)
        {
            return await RefuseAsync(request, RiskCheckResult.Reject(ex.Message), RecordsUnavailableCode, cancellationToken).ConfigureAwait(false);
        }

        OrderResult result;
        try
        {
            result = await _broker.PlaceOrderAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw; // stays "Intended" on record: the next start marks it unknown
        }
        catch (Exception ex)
        {
            // The broker client is not supposed to throw. If it does, nothing is known about the order.
            _logger.LogError(ex, "Placing order {ClientOrderId} failed in an unexpected way; its outcome is treated as unknown.", request.ClientOrderId);
            result = Local(request, false, UnknownOutcomeCode, $"Unexpected failure while sending ({ex.GetType().Name}).");
        }

        // 4. The answer.
        var state = result.IsDryRun || (result.BrokerReturnCode is { } code && NeverSentCodes.Contains(code))
            ? LedgerOrderState.NotSent
            : result.Success
                ? LedgerOrderState.Open
                : result.BrokerReturnCode == UnknownOutcomeCode
                    ? LedgerOrderState.Unknown
                    : LedgerOrderState.Refused;
        record = _ledger.RecordResult(request.ClientOrderId, state, result.OrderId, result.BrokerReturnCode, result.Message);
        if (state == LedgerOrderState.Unknown)
        {
            _logger.LogError(
                "No order is sent until the outcome of {ClientOrderId} is known. It is looked up in the broker's order lists; after that, sells are allowed again and buys stay blocked for the rest of today.",
                request.ClientOrderId);
        }

        _riskGuard.RecordOrderSubmission(request.Symbol, request.Side);
        await _journal.RecordOrderAsync(request, result, risk, cancellationToken).ConfigureAwait(false);

        // 5. Kept back by DryRun: filled virtually, if at all.
        VirtualSubmission? virtualSubmission = null;
        if (state == LedgerOrderState.NotSent
            && result.IsDryRun
            && result.BrokerReturnCode == DryRunBrokerClient.DryRunReturnCode
            && _gate.IsDryRun
            && _virtual is { IsActive: true })
        {
            virtualSubmission = _virtual.Submit(request, purpose, record.DecidedAt);
        }

        return new OrderOutcome(risk, result, record) { Virtual = virtualSubmission };
    }

    /// <summary>Why a real order must not be sent right now, or <c>null</c>.</summary>
    private (string Code, string Reason)? RealOrderBlock(OrderRequest request, AccountBalance balance)
    {
        if (!_ledger.IsPersistent)
        {
            return (RecordsUnavailableCode,
                $"Order records cannot be kept ({_ledger.Problem}) A real order that is not on record is not sent.");
        }

        if (_ledger.HasUnresolvedOrders)
        {
            return (UnresolvedOrderCode,
                "The outcome of an earlier order is unknown. No order is sent until it is found in the broker's order lists or shown not to exist.");
        }

        if (request.Side != OrderSide.Buy)
        {
            return null; // what follows stops new buys only: a position must stay closable
        }

        if (_ledger.HadUnknownOutcomeToday)
        {
            return (UnknownOutcomeTodayCode,
                "An order's outcome was unknown earlier today. New buys are blocked for the rest of the day; sells are not.");
        }

        if (balance.RealizedPnL is null)
        {
            return (RealizedPnLUnknownCode,
                "Realized profit and loss of the day is not known, so the daily loss limit cannot be enforced. New buys are blocked; sells are not.");
        }

        return null;
    }

    private async Task<OrderOutcome> RefuseAsync(OrderRequest request, RiskCheckResult risk, string? code, CancellationToken cancellationToken)
    {
        var result = Local(request, false, code, risk.RejectionReason);
        await _journal.RecordOrderAsync(request, result, risk, cancellationToken).ConfigureAwait(false);
        return new OrderOutcome(risk, result, null);
    }

    private OrderResult Local(OrderRequest request, bool success, string? code, string? message) => new(
        Success: success,
        OrderId: null,
        Symbol: request.Symbol,
        Side: request.Side,
        Type: request.Type,
        Quantity: request.Quantity,
        Price: request.Price,
        IsDryRun: _gate.IsDryRun,
        ExecutedAt: _timeProvider.GetUtcNow(),
        Message: message,
        BrokerReturnCode: code);
}
