using System.Globalization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Stonk.Core.MarketData;
using Stonk.Core.Models;
using Stonk.Core.Risk;
using Stonk.Core.Trading;
using Stonk.Worker.Virtual;

namespace Stonk.Worker.Orders;

/// <summary>
/// Closes the program's positions before the market closes, the way the backtest
/// does by default: from <c>Risk:MarketSession:FlattenTime</c> (15:15) on the
/// trading rule is no longer asked, and each pass of the loop
///
///   1. cancels every order of the program that is still open (a sell is refused
///      by the broker while a buy of the same symbol is waiting, and the other
///      way round), and waits until those orders have really ended;
///   2. then sells, at market, what the program itself bought and still holds.
///
/// It sells only what the order records say the program bought. Shares that were
/// in the account before, or that a person bought by hand, are never touched.
///
/// Its orders take the same road as every other order (OrderExecutor): RiskGuard
/// with the kill switch and the limits, the order records, the DryRun gate. A
/// position larger than the single-order limit is sold in several orders.
///
/// While DryRun is on and virtual fills are on, it does the same to the virtual
/// account instead (<see cref="VirtualAccount"/>): the rule's waiting virtual
/// orders are cancelled and the virtual positions are sold with orders marked
/// <see cref="OrderRequest.VirtualOnly"/>, which the order road never sends.
/// Real positions are not looked at then: DryRun could not sell them anyway.
///
/// What is still held when the market closes is reported as an error
/// (<see cref="ReportAfterClose"/>). It stays in the records: the rule sees it the
/// next trading day and that day's flatten sells it.
/// </summary>
public sealed class EndOfDayFlattener
{
    private static readonly TimeSpan RetryAfterSent = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan RetryAfterRefusal = TimeSpan.FromSeconds(60);

    private readonly OrderExecutor _executor;
    private readonly OrderMonitor _monitor;
    private readonly OrderLedger _ledger;
    private readonly RiskConfig _riskConfig;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<EndOfDayFlattener> _logger;
    private readonly TimeZoneInfo _zone;
    private readonly VirtualAccount? _virtual;
    private readonly Dictionary<string, DateTimeOffset> _nextAttempt = new(StringComparer.Ordinal);
    private DateOnly? _startedOn;
    private DateOnly? _reportedOn;

    public EndOfDayFlattener(
        OrderExecutor executor,
        OrderMonitor monitor,
        OrderLedger ledger,
        IOptions<RiskConfig> riskConfig,
        TimeProvider timeProvider,
        ILogger<EndOfDayFlattener> logger,
        VirtualAccount? virtualAccount = null)
    {
        _executor = executor ?? throw new ArgumentNullException(nameof(executor));
        _monitor = monitor ?? throw new ArgumentNullException(nameof(monitor));
        _ledger = ledger ?? throw new ArgumentNullException(nameof(ledger));
        _riskConfig = (riskConfig ?? throw new ArgumentNullException(nameof(riskConfig))).Value;
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _zone = MarketTimeZone.Resolve(_riskConfig.MarketSession.TimeZoneId);
        _virtual = virtualAccount;
    }

    /// <summary>True while DryRun is on and the virtual account is wired: the flatten works on it.</summary>
    public bool IsVirtual => _virtual is { IsActive: true };

    /// <summary>Whether the flatten time of the day has come (and flattening is on).</summary>
    public bool IsFlattenTime(DateTimeOffset now) =>
        _riskConfig.MarketSession.EffectiveFlattenTime is { } flattenAt
        && TimeOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, _zone).DateTime) >= flattenAt;

    /// <summary>One pass. Call it on every pass of the loop from the flatten time until the close.</summary>
    /// <param name="balance">The account right now: its holdings cap what is sold and give the price to value a sale at.</param>
    public async Task RunAsync(AccountBalance balance, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(balance);
        var now = _timeProvider.GetUtcNow();
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, _zone).DateTime);
        if (IsVirtual)
        {
            await RunVirtualAsync(balance, now, today, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (_startedOn != today)
        {
            _startedOn = today;
            _nextAttempt.Clear();
            _logger.LogInformation(
                "End-of-day flatten started ({Time:HH\\:mm}): the trading rule is not asked any more today. Open orders: {Open}. Positions the program bought: [{Positions}].",
                _riskConfig.MarketSession.FlattenTime,
                _ledger.Orders.Count(o => !o.IsDryRun && o.State == LedgerOrderState.Open),
                Describe(_ledger.Positions));
        }

        // 1. Cancel what is open. The flatten's own sell orders stay.
        var openOrders = _ledger.Orders.Where(o => !o.IsDryRun && o.State == LedgerOrderState.Open).ToList();
        foreach (var order in openOrders.Where(o => o.Purpose != OrderPurpose.Flatten && o.CancelRequestedAt is null))
        {
            await _monitor.RequestCancelAsync(order, "the end-of-day flatten started", cancellationToken).ConfigureAwait(false);
        }

        // 2. Sell what the program bought, once nothing else is open for the symbol.
        foreach (var position in _ledger.Positions)
        {
            var symbolOrders = openOrders.Where(o => string.Equals(o.Symbol, position.Symbol, StringComparison.Ordinal)).ToList();
            if (symbolOrders.Any(o => o.Purpose != OrderPurpose.Flatten))
            {
                continue; // still being cancelled: the next pass looks again
            }

            if (_nextAttempt.TryGetValue(position.Symbol, out var notBefore) && now < notBefore)
            {
                continue;
            }

            var held = balance.Positions.FirstOrDefault(p => string.Equals(p.Symbol, position.Symbol, StringComparison.Ordinal));
            var alreadySelling = symbolOrders.Sum(o => o.RemainingQuantity);
            var toSell = Math.Min(position.Quantity, held?.Quantity ?? 0) - alreadySelling;
            if (toSell <= 0 || held is null || held.CurrentPrice <= 0m)
            {
                continue;
            }

            // Not more in one order than the single-order limit allows.
            var quantity = Math.Min(toSell, SellSplitter.MaxQuantityUnderCap(held.CurrentPrice, _riskConfig.MaxSingleOrderAmount));

            var sequence = _ledger.Orders.Count(o => o.Purpose == OrderPurpose.Flatten && string.Equals(o.Symbol, position.Symbol, StringComparison.Ordinal)) + 1;
            var request = new OrderRequest(
                position.Symbol,
                OrderSide.Sell,
                OrderType.Market,
                quantity,
                Price: 0m,
                ClientOrderId: string.Create(CultureInfo.InvariantCulture, $"stonk-{now.UtcDateTime:yyyyMMddHHmm}-{position.Symbol}-F{sequence}"),
                Reason: "End-of-day flatten");

            var outcome = await _executor.SubmitAsync(request, OrderPurpose.Flatten, held.CurrentPrice, balance, cancellationToken).ConfigureAwait(false);
            var sent = outcome.Record?.State == LedgerOrderState.Open;
            _nextAttempt[position.Symbol] = now + (sent ? RetryAfterSent : RetryAfterRefusal);
            if (!sent)
            {
                _logger.LogWarning(
                    "End-of-day flatten could not sell {Quantity} {Symbol}: {Reason} Trying again in {Seconds}s.",
                    quantity, position.Symbol, outcome.Result.Message, (int)RetryAfterRefusal.TotalSeconds);
            }
        }
    }

    /// <summary>The flatten of the virtual account: the same steps, on virtual orders and positions.</summary>
    private async Task RunVirtualAsync(AccountBalance balance, DateTimeOffset now, DateOnly today, CancellationToken cancellationToken)
    {
        var virtualAccount = _virtual!;
        if (_startedOn != today)
        {
            _startedOn = today;
            _nextAttempt.Clear();
            _logger.LogInformation(
                "[VIRTUAL] End-of-day flatten started ({Time:HH\\:mm}): the trading rule is not asked any more today. Waiting virtual orders: {Pending}. Virtual positions: [{Positions}].",
                _riskConfig.MarketSession.FlattenTime,
                virtualAccount.Pending.Count(o => !o.IsFlatten),
                Describe(virtualAccount.Positions));
        }

        // 1. The rule's waiting virtual orders are cancelled (the backtest does the same).
        virtualAccount.CancelPendingForFlatten();

        // 2. Sell the virtual positions, under the single-order limit, on the one road.
        var pending = virtualAccount.Pending;
        foreach (var position in virtualAccount.Positions)
        {
            if (_nextAttempt.TryGetValue(position.Symbol, out var notBefore) && now < notBefore)
            {
                continue;
            }

            var held = balance.Positions.FirstOrDefault(p => string.Equals(p.Symbol, position.Symbol, StringComparison.Ordinal));
            var alreadySelling = pending
                .Where(o => o.Request.Side == OrderSide.Sell && string.Equals(o.Request.Symbol, position.Symbol, StringComparison.Ordinal))
                .Sum(o => o.Request.Quantity);
            var toSell = position.Quantity - alreadySelling;
            if (toSell <= 0 || held is null || held.CurrentPrice <= 0m)
            {
                continue;
            }

            var quantity = Math.Min(toSell, SellSplitter.MaxQuantityUnderCap(held.CurrentPrice, _riskConfig.MaxSingleOrderAmount));
            var sequence = _ledger.Orders.Count(o => o.Purpose == OrderPurpose.Flatten && string.Equals(o.Symbol, position.Symbol, StringComparison.Ordinal)) + 1;
            var request = new OrderRequest(
                position.Symbol,
                OrderSide.Sell,
                OrderType.Market,
                quantity,
                Price: 0m,
                ClientOrderId: string.Create(CultureInfo.InvariantCulture, $"stonk-{now.UtcDateTime:yyyyMMddHHmm}-{position.Symbol}-F{sequence}"),
                Reason: "End-of-day flatten (virtual)")
            {
                VirtualOnly = true
            };

            var outcome = await _executor.SubmitAsync(request, OrderPurpose.Flatten, held.CurrentPrice, balance, cancellationToken).ConfigureAwait(false);
            var accepted = outcome.Virtual?.Accepted == true;
            _nextAttempt[position.Symbol] = now + (accepted ? RetryAfterSent : RetryAfterRefusal);
            if (!accepted)
            {
                _logger.LogWarning(
                    "[VIRTUAL] End-of-day flatten could not sell {Quantity} {Symbol} virtually: {Reason} Trying again in {Seconds}s.",
                    quantity, position.Symbol, outcome.Virtual?.Reason ?? outcome.Result.Message, (int)RetryAfterRefusal.TotalSeconds);
            }
        }
    }

    /// <summary>
    /// After the close, once per day: says what the program still holds. Returns
    /// the positions left (empty when everything was sold or nothing was held).
    /// </summary>
    public IReadOnlyList<BookPosition> ReportAfterClose(DateOnly marketDate)
    {
        if (_reportedOn == marketDate)
        {
            return [];
        }

        _reportedOn = marketDate;
        var left = _ledger.Positions;
        if (left.Count > 0)
        {
            _logger.LogError(
                "POSITIONS LEFT OVERNIGHT on {Date:yyyy-MM-dd}: [{Positions}]. The end-of-day flatten did not sell them (see the warnings before this line). " +
                "They stay in the program's order records: the trading rule sees them on the next trading day, and that day's flatten sells them. Check the account.",
                marketDate, Describe(left));
        }

        return left;
    }

    private static string Describe(IReadOnlyList<BookPosition> positions) =>
        positions.Count == 0 ? "none" : string.Join(", ", positions.Select(p => $"{p.Symbol} x{p.Quantity}"));
}
