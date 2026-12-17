using System.Globalization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Stonk.Core.Interfaces;
using Stonk.Core.Models;
using Stonk.Core.Trading;

namespace Stonk.Worker.Orders;

/// <summary>
/// Finds out what became of the orders the broker accepted. "Accepted" is not
/// "filled": the program asks the broker and writes the answer into the order
/// records, which is where positions and the day's realized profit and loss
/// come from.
///
/// One pass (<see cref="PollAsync"/>) does three things, and only when there is
/// a real order that has not ended:
///   1. asks for the account's open orders (one request) and, for an order of
///      ours that is no longer among them, for that order itself;
///   2. cancels what is left of a rule's order that has waited longer than
///      <c>Worker:UnfilledOrderLifetimeSeconds</c>;
///   3. looks for orders whose fate is unknown in the broker's open orders and
///      in the closed orders of the day each was decided on (an order carried
///      over from an earlier day is looked for in that day's list, never only
///      in today's), and settles them: found, or shown not to exist.
///
/// It never places an order. Nothing here can stop the trading loop: a failed
/// query is logged and tried again on the next pass.
/// </summary>
public sealed class OrderMonitor
{
    /// <summary>How close to the time an order was written down a broker order must have been created to be "the same order".</summary>
    private static readonly TimeSpan MatchBefore = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan MatchAfter = TimeSpan.FromSeconds(90);

    /// <summary>
    /// After this long an order that is in neither list does not exist: the API
    /// keeps a clientOrderId for ten minutes, so nothing can still create it.
    /// </summary>
    private static readonly TimeSpan NotCreatedAfter = TimeSpan.FromMinutes(11);

    private static readonly TimeSpan ResolveInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan CancelRetryInterval = TimeSpan.FromSeconds(15);
    private const int PollsBeforeAPartialFillCountsAsEnded = 3;

    private readonly IOrderManagementClient _orders;
    private readonly OrderLedger _ledger;
    private readonly WorkerOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<OrderMonitor> _logger;
    private readonly Dictionary<string, int> _missingFromOpenList = new(StringComparer.Ordinal);
    private readonly HashSet<string> _loggedAmbiguous = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _cancelRetryAt = new(StringComparer.Ordinal);
    private DateTimeOffset _nextResolveAt = DateTimeOffset.MinValue;
    private DateTimeOffset _lastFailureLoggedAt = DateTimeOffset.MinValue;

    public OrderMonitor(
        IOrderManagementClient orders,
        OrderLedger ledger,
        IOptions<WorkerOptions> options,
        TimeProvider timeProvider,
        ILogger<OrderMonitor> logger)
    {
        _orders = orders ?? throw new ArgumentNullException(nameof(orders));
        _ledger = ledger ?? throw new ArgumentNullException(nameof(ledger));
        _options = (options ?? throw new ArgumentNullException(nameof(options))).Value;
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>Real orders the broker may still act on, or whose fate is unknown.</summary>
    public bool HasWork => _ledger.Orders.Any(IsWatched);

    private static bool IsWatched(LedgerOrder order) =>
        !order.IsDryRun && order.State is LedgerOrderState.Open or LedgerOrderState.Unknown;

    public async Task PollAsync(DateOnly marketDate, CancellationToken cancellationToken = default)
    {
        var watched = _ledger.Orders.Where(IsWatched).ToList();
        if (watched.Count == 0)
        {
            return;
        }

        try
        {
            var open = await _orders.GetOpenOrdersAsync(cancellationToken).ConfigureAwait(false);
            var openById = open.ToDictionary(o => o.OrderId, StringComparer.Ordinal);

            foreach (var order in watched.Where(o => o.State == LedgerOrderState.Open && o.OrderId is not null))
            {
                await FollowAsync(order, openById, cancellationToken).ConfigureAwait(false);
            }

            await CancelOverdueAsync(cancellationToken).ConfigureAwait(false);

            if (watched.Any(o => o.State == LedgerOrderState.Unknown))
            {
                await ResolveUnknownAsync(marketDate, open, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Said once a minute; the next pass asks again.
            var now = _timeProvider.GetUtcNow();
            if (now - _lastFailureLoggedAt >= TimeSpan.FromMinutes(1))
            {
                _lastFailureLoggedAt = now;
                _logger.LogWarning(
                    "Could not ask the broker about {Count} order(s) that have not ended: {Error} Trying again on the next pass.",
                    watched.Count, ex.Message);
            }
        }
    }

    private async Task FollowAsync(LedgerOrder order, Dictionary<string, OrderStatusReport> openById, CancellationToken cancellationToken)
    {
        if (openById.TryGetValue(order.OrderId!, out var report))
        {
            _missingFromOpenList.Remove(order.ClientOrderId);
        }
        else
        {
            // Not among the open orders: it ended, or the list has not caught up with a new order yet.
            report = await _orders.GetOrderAsync(order.OrderId!, cancellationToken).ConfigureAwait(false);
            if (report.Status == BrokerOrderStatus.Working)
            {
                var missing = _missingFromOpenList.GetValueOrDefault(order.ClientOrderId) + 1;
                _missingFromOpenList[order.ClientOrderId] = missing;

                // "Partly filled" is the status both of a working order and of one that
                // ended partly filled. Gone from the open list several times running, it ended.
                if (report.RawStatus == "PARTIAL_FILLED" && missing >= PollsBeforeAPartialFillCountsAsEnded)
                {
                    report = report with { Status = BrokerOrderStatus.Canceled };
                }
            }
        }

        var changed = report.FilledQuantity != order.FilledQuantity
                      || report.Status != BrokerOrderStatus.Working
                      || !string.Equals(report.RawStatus, order.BrokerStatus, StringComparison.Ordinal);
        if (!changed)
        {
            return;
        }

        var updated = _ledger.RecordStatus(order.ClientOrderId, report);
        if (updated.FilledQuantity != order.FilledQuantity || updated.IsFinal)
        {
            _logger.LogInformation(
                "Order {ClientOrderId} ({Side} {Quantity} {Symbol}): {State}, filled {Filled} of {Quantity2}{Price}.",
                updated.ClientOrderId, updated.Side, updated.Quantity, updated.Symbol, updated.State, updated.FilledQuantity, updated.Quantity,
                updated.FilledQuantity > 0 ? $" at an average of {updated.FilledAmount / updated.FilledQuantity:0.##}" : string.Empty);
        }

        if (updated.IsFinal)
        {
            _missingFromOpenList.Remove(order.ClientOrderId);
        }
    }

    /// <summary>
    /// A rule's order that did not fill in time is cancelled, as the backtest
    /// assumes (an order that does not fill on the bar after its signal lapses).
    /// </summary>
    private async Task CancelOverdueAsync(CancellationToken cancellationToken)
    {
        var lifetime = TimeSpan.FromSeconds(_options.UnfilledOrderLifetimeSeconds);
        if (lifetime <= TimeSpan.Zero)
        {
            return;
        }

        var now = _timeProvider.GetUtcNow();
        foreach (var order in _ledger.Orders)
        {
            if (order.IsDryRun
                || order.State != LedgerOrderState.Open
                || order.OrderId is null
                || order.Purpose != OrderPurpose.Signal
                || order.CancelRequestedAt is not null
                || now - order.DecidedAt < lifetime)
            {
                continue;
            }

            await RequestCancelAsync(order, "it did not fill in time", cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Asks the broker to cancel what is left of an order and notes it on the
    /// order's record. Returns false when the request did not get through (DryRun,
    /// no answer, the order is being processed): it is then tried again later.
    /// </summary>
    public async Task<bool> RequestCancelAsync(LedgerOrder order, string why, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(order);
        if (order.OrderId is null || order.IsFinal)
        {
            return false;
        }

        // A request that did not get through is not repeated on every pass.
        var now = _timeProvider.GetUtcNow();
        if (_cancelRetryAt.TryGetValue(order.ClientOrderId, out var notBefore) && now < notBefore)
        {
            return false;
        }

        _cancelRetryAt[order.ClientOrderId] = now + CancelRetryInterval;
        var result = await _orders.CancelOrderAsync(order.OrderId, cancellationToken).ConfigureAwait(false);
        if (result.Accepted)
        {
            _ledger.RecordCancelRequested(order.ClientOrderId);
            _logger.LogInformation(
                "Asked the broker to cancel order {ClientOrderId} ({Side} {Remaining} of {Quantity} {Symbol} left) because {Why}.",
                order.ClientOrderId, order.Side, order.RemainingQuantity, order.Quantity, order.Symbol, why);
            return true;
        }

        // "already filled / cancelled / rejected": nothing left to cancel; the order's status will say so.
        if (result.Code is "already-filled" or "already-canceled" or "already-rejected" or "already-modified" or "cancel-restricted")
        {
            _ledger.RecordCancelRequested(order.ClientOrderId, result.Code);
            return true;
        }

        _logger.LogWarning(
            "The cancel request for order {ClientOrderId} did not get through ({Code}); trying again on a later pass.",
            order.ClientOrderId, result.Code);
        return false;
    }

    /// <summary>
    /// An order whose answer never came, or that was cut off by a crash: the
    /// broker's order answers carry no clientOrderId, so it is looked for by what
    /// it was (symbol, side, type, quantity, price) and when it was created.
    /// </summary>
    private async Task ResolveUnknownAsync(DateOnly marketDate, IReadOnlyList<OrderStatusReport> open, CancellationToken cancellationToken)
    {
        var now = _timeProvider.GetUtcNow();
        if (now < _nextResolveAt)
        {
            return;
        }

        _nextResolveAt = now + ResolveInterval;
        var unknown = _ledger.Orders.Where(o => !o.IsDryRun && o.State == LedgerOrderState.Unknown).ToList();

        // The closed orders of each day an unknown order was decided on: today, and
        // the day of an order carried over from an earlier day.
        var closedByDay = new Dictionary<DateOnly, IReadOnlyList<OrderStatusReport>>();
        foreach (var day in unknown.Select(o => o.CarriedFrom ?? marketDate).Distinct())
        {
            closedByDay[day] = await _orders.GetClosedOrdersAsync(day, cancellationToken).ConfigureAwait(false);
        }

        foreach (var order in unknown)
        {
            var day = order.CarriedFrom ?? marketDate;
            var all = open.Concat(closedByDay[day]).GroupBy(o => o.OrderId, StringComparer.Ordinal).Select(g => g.First()).ToList();
            var linked = _ledger.Orders.Where(o => o.OrderId is not null).Select(o => o.OrderId!).ToHashSet(StringComparer.Ordinal);
            var candidates = all
                .Where(o => !linked.Contains(o.OrderId)
                            && string.Equals(o.Symbol, order.Symbol, StringComparison.Ordinal)
                            && o.Side == order.Side
                            && o.Type == order.Type
                            && o.Quantity == order.Quantity
                            && (order.Type == OrderType.Market || o.Price == order.Price)
                            && o.OrderedAt >= order.DecidedAt - MatchBefore
                            && o.OrderedAt <= order.DecidedAt + MatchAfter)
                .ToList();

            if (candidates.Count == 1)
            {
                var found = candidates[0];
                _ledger.RecordFound(order.ClientOrderId, found.OrderId);
                _ledger.RecordStatus(order.ClientOrderId, found);
                _logger.LogWarning(
                    "Order {ClientOrderId}, whose outcome was unknown, exists at the broker ({Status}, filled {Filled} of {Quantity}). It is on record again.",
                    order.ClientOrderId, found.RawStatus, found.FilledQuantity, found.Quantity);
            }
            else if (candidates.Count == 0 && now - order.DecidedAt >= NotCreatedAfter)
            {
                _ledger.RecordNotCreated(
                    order.ClientOrderId,
                    string.Create(CultureInfo.InvariantCulture, $"Not among the broker's open orders or its closed orders of {day:yyyy-MM-dd}, the day it was decided on."));
                _logger.LogWarning(
                    "Order {ClientOrderId}, whose outcome was unknown, is not among the broker's orders {Minutes} minutes later: it was never created.",
                    order.ClientOrderId, (int)(now - order.DecidedAt).TotalMinutes);
            }
            else if (candidates.Count > 1 && _loggedAmbiguous.Add(order.ClientOrderId))
            {
                _logger.LogError(
                    "Order {ClientOrderId}, whose outcome is unknown, matches {Count} orders at the broker. It cannot be told which one it is: check the account by hand. No order is sent meanwhile.",
                    order.ClientOrderId, candidates.Count);
            }
        }
    }
}
