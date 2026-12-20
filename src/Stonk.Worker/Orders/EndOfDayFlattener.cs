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
/// Closes the program's same-day positions before the market closes, the way the backtest
/// does by default: from <c>Risk:MarketSession:FlattenTime</c> (15:15) on the
/// trading rule is no longer asked, and each pass of the loop
///
///   1. cancels every order of the program that is still open (a sell is refused
///      by the broker while a buy of the same symbol is waiting, and the other
///      way round), and waits until those orders have really ended;
///   2. then sells, at market, what the program itself bought and still holds,
///      when it was bought same-day.
///
/// It sells only what the order records say the program bought. Shares that were
/// in the account before, or that a person bought by hand, are never touched. A
/// holding a format 3 recipe bought to keep for days (docs/holding-period.md 6.1) is
/// carried over night: the rule that bought it sells it. A holding without a style
/// (recorded before styles were kept) counts as same-day, so it is sold as before.
///
/// <c>positions close-all</c> (docs/holding-period.md 6.2) runs the same passes at any
/// market time and sells every holding of the program, whatever its style
/// (<see cref="RunAsync(AccountBalance, bool, CancellationToken)"/> with <c>closeAll</c>).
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
/// What same-day holding is still held when the market closes is reported as an error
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
    private (DateOnly Day, bool CloseAll)? _startedOn;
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
    public Task RunAsync(AccountBalance balance, CancellationToken cancellationToken = default) =>
        RunAsync(balance, closeAll: false, cancellationToken);

    /// <summary>One pass of the flatten, or of <c>positions close-all</c> when <paramref name="closeAll"/>.</summary>
    /// <param name="balance">The account right now: its holdings cap what is sold and give the price to value a sale at.</param>
    /// <param name="closeAll">Sell every holding of the program, multi-day ones too (docs/holding-period.md 6.2).</param>
    public async Task RunAsync(AccountBalance balance, bool closeAll, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(balance);
        var now = _timeProvider.GetUtcNow();
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, _zone).DateTime);
        if (IsVirtual)
        {
            await RunVirtualAsync(balance, now, today, closeAll, cancellationToken).ConfigureAwait(false);
            return;
        }

        var positions = ToSell(_ledger.Positions, _ledger.Holdings, closeAll);
        if (_startedOn != (today, closeAll))
        {
            _startedOn = (today, closeAll);
            _nextAttempt.Clear();
            if (closeAll)
            {
                _logger.LogWarning(
                    "Close-all started (positions close-all): the trading rule is not asked until every position the program bought is sold. Open orders: {Open}. Positions: [{Positions}].",
                    _ledger.Orders.Count(o => !o.IsDryRun && o.State == LedgerOrderState.Open),
                    Describe(positions));
            }
            else
            {
                _logger.LogInformation(
                    "End-of-day flatten started ({Time:HH\\:mm}): the trading rule is not asked any more today. Open orders: {Open}. Positions the program bought: [{Positions}].",
                    _riskConfig.MarketSession.FlattenTime,
                    _ledger.Orders.Count(o => !o.IsDryRun && o.State == LedgerOrderState.Open),
                    Describe(positions));
            }
        }

        // 1. Cancel what is open. The flatten's own sell orders stay.
        var openOrders = _ledger.Orders.Where(o => !o.IsDryRun && o.State == LedgerOrderState.Open).ToList();
        foreach (var order in openOrders.Where(o => o.Purpose != OrderPurpose.Flatten && o.CancelRequestedAt is null))
        {
            await _monitor.RequestCancelAsync(order, closeAll ? "positions close-all started" : "the end-of-day flatten started", cancellationToken).ConfigureAwait(false);
        }

        // 2. Sell what the program bought, once nothing else is open for the symbol.
        foreach (var position in positions)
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
                Reason: closeAll ? "Close all (positions close-all)" : "End-of-day flatten");

            var outcome = await _executor.SubmitAsync(request, OrderPurpose.Flatten, held.CurrentPrice, balance, cancellationToken).ConfigureAwait(false);
            var sent = outcome.Record?.State == LedgerOrderState.Open;
            _nextAttempt[position.Symbol] = now + (sent ? RetryAfterSent : RetryAfterRefusal);
            if (!sent)
            {
                _logger.LogWarning(
                    "{What} could not sell {Quantity} {Symbol}: {Reason} Trying again in {Seconds}s.",
                    closeAll ? "Close-all" : "End-of-day flatten", quantity, position.Symbol, outcome.Result.Message, (int)RetryAfterRefusal.TotalSeconds);
            }
        }
    }

    /// <summary>
    /// Whether <c>positions close-all</c> has nothing left to do: no position of the program and no order of it open
    /// (the virtual account's while DryRun's virtual fills are on, else the order records').
    /// </summary>
    public bool NothingLeftToClose()
    {
        if (IsVirtual)
        {
            return _virtual!.Positions.Count == 0 && _virtual.Pending.Count == 0;
        }

        return _ledger.Positions.Count == 0 && !_ledger.Orders.Any(o => !o.IsDryRun && o.State == LedgerOrderState.Open);
    }

    /// <summary>The flatten of the virtual account: the same steps, on virtual orders and positions.</summary>
    private async Task RunVirtualAsync(AccountBalance balance, DateTimeOffset now, DateOnly today, bool closeAll, CancellationToken cancellationToken)
    {
        var virtualAccount = _virtual!;
        var positions = ToSell(virtualAccount.Positions, virtualAccount.Holdings, closeAll);
        if (_startedOn != (today, closeAll))
        {
            _startedOn = (today, closeAll);
            _nextAttempt.Clear();
            if (closeAll)
            {
                _logger.LogWarning(
                    "[VIRTUAL] Close-all started (positions close-all): the trading rule is not asked until every virtual position is sold. Waiting virtual orders: {Pending}. Virtual positions: [{Positions}].",
                    virtualAccount.Pending.Count(o => !o.IsFlatten),
                    Describe(positions));
            }
            else
            {
                _logger.LogInformation(
                    "[VIRTUAL] End-of-day flatten started ({Time:HH\\:mm}): the trading rule is not asked any more today. Waiting virtual orders: {Pending}. Virtual positions: [{Positions}].",
                    _riskConfig.MarketSession.FlattenTime,
                    virtualAccount.Pending.Count(o => !o.IsFlatten),
                    Describe(positions));
            }
        }

        // 1. The rule's waiting virtual orders are cancelled (the backtest does the same).
        virtualAccount.CancelPendingForFlatten();

        // 2. Sell the virtual positions, under the single-order limit, on the one road.
        var pending = virtualAccount.Pending;
        foreach (var position in positions)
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
                Reason: closeAll ? "Close all (positions close-all, virtual)" : "End-of-day flatten (virtual)")
            {
                VirtualOnly = true
            };

            var outcome = await _executor.SubmitAsync(request, OrderPurpose.Flatten, held.CurrentPrice, balance, cancellationToken).ConfigureAwait(false);
            var accepted = outcome.Virtual?.Accepted == true;
            _nextAttempt[position.Symbol] = now + (accepted ? RetryAfterSent : RetryAfterRefusal);
            if (!accepted)
            {
                _logger.LogWarning(
                    "[VIRTUAL] {What} could not sell {Quantity} {Symbol} virtually: {Reason} Trying again in {Seconds}s.",
                    closeAll ? "Close-all" : "End-of-day flatten", quantity, position.Symbol, outcome.Virtual?.Reason ?? outcome.Result.Message, (int)RetryAfterRefusal.TotalSeconds);
            }
        }
    }

    /// <summary>
    /// After the close, once per day: says what the program still holds of the same-day style (an error: the flatten
    /// should have sold it), and how many multi-day holdings it carries over night (normal, docs/holding-period.md 6.1).
    /// Returns the same-day positions left (empty when everything was sold or nothing was held).
    /// </summary>
    public IReadOnlyList<BookPosition> ReportAfterClose(DateOnly marketDate)
    {
        if (_reportedOn == marketDate)
        {
            return [];
        }

        _reportedOn = marketDate;
        var all = _ledger.Positions;
        var left = ToSell(all, _ledger.Holdings, closeAll: false);
        if (left.Count > 0)
        {
            _logger.LogError(
                "POSITIONS LEFT OVERNIGHT on {Date:yyyy-MM-dd}: [{Positions}]. The end-of-day flatten did not sell them (see the warnings before this line). " +
                "They stay in the program's order records: the trading rule sees them on the next trading day, and that day's flatten sells them. Check the account.",
                marketDate, Describe(left));
        }

        var carried = all.Where(p => !left.Contains(p)).ToList();
        if (carried.Count > 0)
        {
            _logger.LogInformation(
                "Holding overnight: {Count} position(s) of a multi-day style: [{Positions}]. They are kept on purpose (docs/holding-period.md 6.1).",
                carried.Count, Describe(carried));
        }

        return left;
    }

    /// <summary>The positions a pass sells: all of them for close-all, else the same-day ones (a holding without a style counts as same-day).</summary>
    private static List<BookPosition> ToSell(IReadOnlyList<BookPosition> positions, IReadOnlyList<HoldingInfo> holdings, bool closeAll)
    {
        if (closeAll)
        {
            return positions.ToList();
        }

        var multiDay = holdings.Where(h => h.Style != HoldingStyle.SameDay).Select(h => h.Symbol).ToHashSet(StringComparer.Ordinal);
        return positions.Where(p => !multiDay.Contains(p.Symbol)).ToList();
    }

    private static string Describe(IReadOnlyList<BookPosition> positions) =>
        positions.Count == 0 ? "none" : string.Join(", ", positions.Select(p => $"{p.Symbol} x{p.Quantity}"));
}
