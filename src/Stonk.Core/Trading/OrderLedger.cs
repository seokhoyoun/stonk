using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Stonk.Core.MarketData;
using Stonk.Core.Models;

namespace Stonk.Core.Trading;

/// <summary>Where an order of this program stands, as far as the program knows.</summary>
public enum LedgerOrderState
{
    /// <summary>Written down, about to be sent. If it is still this after a restart, nobody knows what became of it.</summary>
    Intended = 0,

    /// <summary>Never sent to the broker: DryRun, or refused inside the program after it was written down.</summary>
    NotSent = 1,

    /// <summary>The broker said no and said why. No order exists.</summary>
    Refused = 2,

    /// <summary>The broker accepted it and it has not ended yet. It may be partly filled.</summary>
    Open = 3,

    /// <summary>All of it filled.</summary>
    Filled = 4,

    /// <summary>Cancelled or expired. Part of it may have filled.</summary>
    Canceled = 5,

    /// <summary>The broker rejected it after accepting the request. Part of it may have filled.</summary>
    Rejected = 6,

    /// <summary>Sent, but whether an order exists could not be told.</summary>
    Unknown = 7,

    /// <summary>It was unknown, and the broker's order lists show that no such order exists.</summary>
    NotCreated = 8
}

/// <summary>Why the program made an order.</summary>
public enum OrderPurpose
{
    /// <summary>A trading rule signalled it.</summary>
    Signal = 0,

    /// <summary>The end-of-day flatten sells what the program bought.</summary>
    Flatten = 1
}

/// <summary>One order of this program with everything known about it.</summary>
/// <param name="CostBasisPrice">
/// For a sell: the account's average purchase price of the holding when the sell
/// was decided. It prices the part of a sale the program's own records have no
/// cost for (shares the program did not buy).
/// </param>
/// <param name="FilledAmount">Sum of fill amounts so far (before costs).</param>
public sealed record LedgerOrder(
    string ClientOrderId,
    string Symbol,
    OrderSide Side,
    OrderType Type,
    int Quantity,
    decimal Price,
    OrderPurpose Purpose,
    string? Reason,
    DateTimeOffset DecidedAt,
    bool IsDryRun,
    decimal? CostBasisPrice,
    LedgerOrderState State,
    string? OrderId,
    string? Code,
    string? Message,
    string? BrokerStatus,
    int FilledQuantity,
    decimal FilledAmount,
    decimal Commission,
    decimal Tax,
    DateTimeOffset? FilledAt,
    DateTimeOffset? CancelRequestedAt,
    bool WasEverUnknown)
{
    /// <summary>Nothing more can happen to this order.</summary>
    public bool IsFinal => State is LedgerOrderState.NotSent or LedgerOrderState.Refused or LedgerOrderState.Filled
        or LedgerOrderState.Canceled or LedgerOrderState.Rejected or LedgerOrderState.NotCreated;

    public int RemainingQuantity => Math.Max(0, Quantity - FilledQuantity);

    /// <summary>
    /// The trading day this order was decided on, when that is an earlier day: it
    /// had not ended when the day changed, so it was carried over. <c>null</c> for
    /// an order of the ledger's own day.
    /// </summary>
    public DateOnly? CarriedFrom { get; init; }

    /// <summary>The holding style a buy opens its holding with (<see cref="HoldingStyle.SameDay"/> for every rule today).</summary>
    public HoldingStyle Holding { get; init; }
}

/// <summary>Thrown when an order could not be written down. An order that is not on record is not sent.</summary>
public sealed class OrderLedgerException : IOException
{
    public OrderLedgerException(string message, Exception? inner = null)
        : base(message, inner)
    {
    }
}

/// <summary>
/// The program's own record of its orders, kept on disk so that it survives a
/// restart: what was about to be sent, what the broker answered, what filled.
///
/// One file per trading day, one JSON object per line, only ever appended to
/// and flushed to disk line by line. An order is written down BEFORE it is sent,
/// so after a crash the record says which order's fate is unknown. Reading the
/// day's file back from the top rebuilds everything: the orders, the positions
/// the program bought (and what they cost), and the day's realized profit and
/// loss. A half-written last line (the process died while writing) is dropped.
///
/// The positions carry over to the next day: each day's file starts with the
/// positions the day before ended with. So do the real orders that had not
/// ended (open, outcome unknown, or cut off mid-send): they stay on record, are
/// still followed, and still block orders while their outcome is unknown.
///
/// Without a usable folder the ledger works in memory only and says so in
/// <see cref="Problem"/>; the caller decides what that means (real orders are
/// not sent without a record).
///
/// Each position also keeps the trading day it was bought and its holding style
/// (docs/holding-period.md H5); files written before that have neither, and
/// their positions read back with an unknown buy date and the same-day style.
/// On a new day, a position carried over a factor day (분할·병합·권리락) is
/// adjusted before the day starts, with the table of the
/// <see cref="IPriceAdjustmentSource"/> (quantity ÷ r, average price × r, the
/// fractions paid out in cash at the base price); the day's opening record
/// holds the adjusted positions and says what changed.
///
/// The files hold symbols, quantities, prices and the broker's order ids. They
/// hold no key, no token and no account number.
/// </summary>
public sealed class OrderLedger
{
    public const string FilePrefix = "orders-";
    public const string FileSuffix = ".jsonl";

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly object _gate = new();
    private readonly string? _directory;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<OrderLedger> _logger;
    private readonly IPriceAdjustmentSource _adjustments;

    private readonly Dictionary<string, Entry> _orders = new(StringComparer.Ordinal);
    private readonly List<Entry> _ordered = [];
    private PositionBook _book = new();
    private DateOnly? _day;
    private decimal _realizedToday;
    private bool _costBasisMissing;
    private IReadOnlyList<string> _adjustedToday = [];
    private bool _folderReady;
    private string? _problem;

    /// <param name="directory">Where the files go. Its parent must exist; the ledger creates this folder only.</param>
    /// <param name="adjustments">The price adjustment table for factor days; none means no position is ever adjusted.</param>
    public OrderLedger(string? directory, TimeProvider timeProvider, ILogger<OrderLedger> logger, IPriceAdjustmentSource? adjustments = null)
    {
        _directory = string.IsNullOrWhiteSpace(directory) ? null : directory;
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _adjustments = adjustments ?? FixedPriceAdjustmentSource.None;
        _problem = _directory is null ? "no folder is configured for order records." : null;
    }

    /// <summary>Why records are not being kept on disk, or <c>null</c> when they are.</summary>
    public string? Problem
    {
        get
        {
            lock (_gate)
            {
                return _problem;
            }
        }
    }

    /// <summary>True when every record so far is on disk.</summary>
    public bool IsPersistent => Problem is null;

    /// <summary>The trading day the ledger is on, once <see cref="OpenDay"/> was called.</summary>
    public DateOnly? Day
    {
        get
        {
            lock (_gate)
            {
                return _day;
            }
        }
    }

    /// <summary>The day's orders, oldest first.</summary>
    public IReadOnlyList<LedgerOrder> Orders
    {
        get
        {
            lock (_gate)
            {
                return _ordered.Select(e => e.Snapshot()).ToList();
            }
        }
    }

    /// <summary>What the program has bought and not sold, at moving-average cost. Carries over from earlier days.</summary>
    public IReadOnlyList<BookPosition> Positions
    {
        get
        {
            lock (_gate)
            {
                return _book.Positions;
            }
        }
    }

    /// <summary>
    /// The symbols whose carried position was adjusted for a factor day when today was opened (docs/holding-period.md
    /// 6.5): split, consolidation or rights day. With real orders on, the broker's quantity of these is compared with
    /// the records before a buy (the records' quantity is what the flatten sells).
    /// </summary>
    public IReadOnlyList<string> AdjustedToday
    {
        get
        {
            lock (_gate)
            {
                return _adjustedToday;
            }
        }
    }

    /// <summary>When and how each position the program bought was bought, ordered by symbol.</summary>
    public IReadOnlyList<HoldingInfo> Holdings
    {
        get
        {
            lock (_gate)
            {
                return _book.Holdings;
            }
        }
    }

    /// <summary>
    /// Net profit or loss the program's own fills realized today (the backtest's
    /// definition: sale amount minus the sold shares' cost and buy commission,
    /// minus sell commission and tax), or <c>null</c> when it cannot be told:
    /// an order whose fate is unknown, or a sale of shares with no known cost.
    /// Trades made outside this program are not in it.
    /// </summary>
    public decimal? RealizedPnLToday
    {
        get
        {
            lock (_gate)
            {
                return _costBasisMissing || _ordered.Any(e => !e.IsDryRun && e.State is LedgerOrderState.Unknown or LedgerOrderState.Intended)
                    ? null
                    : _realizedToday;
            }
        }
    }

    /// <summary>Whether some real order's fate is unknown right now.</summary>
    public bool HasUnresolvedOrders
    {
        get
        {
            lock (_gate)
            {
                return _ordered.Any(e => !e.IsDryRun && e.State is LedgerOrderState.Unknown or LedgerOrderState.Intended);
            }
        }
    }

    /// <summary>Whether some order's fate was unknown at any time today, resolved since or not.</summary>
    public bool HadUnknownOutcomeToday
    {
        get
        {
            lock (_gate)
            {
                // An earlier day's order blocks while it is unresolved (HasUnresolvedOrders), not for the whole new day.
                return _ordered.Any(e => e.WasEverUnknown && e.CarriedFrom is null);
            }
        }
    }

    public LedgerOrder? Find(string clientOrderId)
    {
        lock (_gate)
        {
            return _orders.TryGetValue(clientOrderId, out var entry) ? entry.Snapshot() : null;
        }
    }

    /// <summary>
    /// Moves the ledger to <paramref name="marketDate"/>: reads that day's file
    /// when there is one (a restart), or starts it with the positions the last
    /// recorded day ended with and that day's real orders that had not ended.
    /// Calling it again for the same day does nothing.
    /// </summary>
    public void OpenDay(DateOnly marketDate)
    {
        lock (_gate)
        {
            if (_day == marketDate)
            {
                return;
            }

            var carried = _day is null ? null : _book.Positions;
            var carriedHoldings = _day is null ? null : _book.Holdings;
            var carriedSince = _day;
            var carriedOrders = _day is null ? null : UnfinishedOrders(_ordered, _day.Value);
            var fromDisk = carriedOrders is null;
            _orders.Clear();
            _ordered.Clear();
            _realizedToday = 0m;
            _costBasisMissing = false;
            _adjustedToday = [];
            _day = marketDate;

            if (!PrepareFolder())
            {
                _book = new PositionBook(carried ?? [], carriedHoldings);
                var adjustedInMemory = AdjustCarriedPositions(marketDate, carriedSince);
                _realizedToday += adjustedInMemory.Sum(a => a.Net);
                _adjustedToday = adjustedInMemory.Select(a => a.Symbol).ToList();

                foreach (var order in carriedOrders ?? [])
                {
                    Apply(order);
                }

                ReportCarriedOrders(marketDate);
                return;
            }

            try
            {
                var path = PathFor(marketDate);
                if (File.Exists(path))
                {
                    _book = new PositionBook();
                    Replay(path, apply: true);
                    MarkInterruptedOrders();
                    return;
                }

                // A new day: start from what the last recorded day ended with.
                if (carried is null || carriedOrders is null)
                {
                    (carried, carriedHoldings, carriedOrders, carriedSince) = ClosingStateOfTheLastRecordedDay(marketDate);
                }

                // A factor day since the last recorded day: the positions are adjusted before the day is opened.
                _book = new PositionBook(carried, carriedHoldings);
                var adjusted = AdjustCarriedPositions(marketDate, carriedSince);
                var opening = new Event
                {
                    Type = EventType.Opening,
                    At = _timeProvider.GetUtcNow(),
                    Positions = ToDtos(_book),
                    Adjustments = adjusted.Count == 0 ? null : adjusted
                };
                Append(opening);
                Apply(opening);

                foreach (var order in carriedOrders)
                {
                    Append(order);
                    Apply(order);
                }

                if (fromDisk)
                {
                    // Read back from a file: one still "Intended" there was cut off mid-send.
                    MarkInterruptedOrders();
                }

                ReportCarriedOrders(marketDate);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                Fail($"the order records of {marketDate:yyyy-MM-dd} could not be read or started ({ex.GetType().Name}: {ex.Message})");
            }
        }
    }

    /// <summary>
    /// Writes an order down before it is sent. Throws <see cref="OrderLedgerException"/>
    /// when records are kept on disk and this one could not be written: the caller
    /// must then not send the order.
    /// </summary>
    public LedgerOrder RecordIntent(
        OrderRequest request,
        OrderPurpose purpose,
        DateTimeOffset decidedAt,
        bool isDryRun,
        decimal? costBasisPrice = null,
        HoldingStyle holding = HoldingStyle.SameDay)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.ClientOrderId);

        lock (_gate)
        {
            RequireDay();
            if (_orders.ContainsKey(request.ClientOrderId))
            {
                throw new InvalidOperationException($"Order {request.ClientOrderId} is already on record.");
            }

            var recorded = new Event
            {
                Type = EventType.Intent,
                At = _timeProvider.GetUtcNow(),
                Id = request.ClientOrderId,
                Symbol = request.Symbol,
                Side = request.Side,
                OrderType = request.Type,
                Quantity = request.Quantity,
                Price = request.Price,
                Purpose = purpose,
                Reason = request.Reason,
                DryRun = isDryRun,
                CostBasisPrice = costBasisPrice,
                DecidedAt = decidedAt,
                Holding = HoldingField(holding)
            };

            if (_problem is null)
            {
                try
                {
                    Append(recorded);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Fail($"an order could not be written down ({ex.GetType().Name}: {ex.Message})");
                    throw new OrderLedgerException("The order could not be written to the order records, so it is not sent.", ex);
                }
            }

            Apply(recorded);
            return _orders[request.ClientOrderId].Snapshot();
        }
    }

    /// <summary>Records what sending the order came to.</summary>
    public LedgerOrder RecordResult(string clientOrderId, LedgerOrderState state, string? orderId, string? code, string? message) =>
        Record(new Event
        {
            Type = EventType.Result,
            At = _timeProvider.GetUtcNow(),
            Id = clientOrderId,
            State = state,
            OrderId = orderId,
            Code = code,
            Message = Shorten(message)
        });

    /// <summary>Records what the broker reports about the order, and books any new fill.</summary>
    public LedgerOrder RecordStatus(string clientOrderId, OrderStatusReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        return Record(new Event
        {
            Type = EventType.Status,
            At = _timeProvider.GetUtcNow(),
            Id = clientOrderId,
            State = report.Status switch
            {
                BrokerOrderStatus.Filled => LedgerOrderState.Filled,
                BrokerOrderStatus.Canceled => LedgerOrderState.Canceled,
                BrokerOrderStatus.Rejected => LedgerOrderState.Rejected,
                _ => LedgerOrderState.Open
            },
            OrderId = report.OrderId,
            BrokerStatus = report.RawStatus,
            FilledQuantity = report.FilledQuantity,
            FilledAmount = report.FilledAmount,
            Commission = report.Commission,
            Tax = report.Tax,
            FilledAt = report.FilledAt
        });
    }

    /// <summary>Records that a cancel was asked for (and the broker's code when it refused the request).</summary>
    public LedgerOrder RecordCancelRequested(string clientOrderId, string? code = null) =>
        Record(new Event { Type = EventType.Cancel, At = _timeProvider.GetUtcNow(), Id = clientOrderId, Code = code });

    /// <summary>An order whose fate was unknown turned out to exist at the broker under <paramref name="orderId"/>.</summary>
    public LedgerOrder RecordFound(string clientOrderId, string orderId) =>
        Record(new Event
        {
            Type = EventType.Resolved,
            At = _timeProvider.GetUtcNow(),
            Id = clientOrderId,
            State = LedgerOrderState.Open,
            OrderId = orderId
        });

    /// <summary>An order whose fate was unknown turned out not to exist at the broker.</summary>
    public LedgerOrder RecordNotCreated(string clientOrderId, string? message = null) =>
        Record(new Event
        {
            Type = EventType.Resolved,
            At = _timeProvider.GetUtcNow(),
            Id = clientOrderId,
            State = LedgerOrderState.NotCreated,
            Message = Shorten(message)
        });

    private LedgerOrder Record(Event recorded)
    {
        lock (_gate)
        {
            RequireDay();
            if (recorded.Id is null || !_orders.TryGetValue(recorded.Id, out var entry))
            {
                throw new InvalidOperationException($"Order {recorded.Id} is not on record.");
            }

            if (_problem is null)
            {
                try
                {
                    Append(recorded);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // The fact is kept in memory; the file is behind from here on.
                    Fail($"an order update could not be written down ({ex.GetType().Name}: {ex.Message})");
                }
            }

            Apply(recorded);
            return entry.Snapshot();
        }
    }

    // ---- applying events (the same code when recording and when reading a file back)

    private void Apply(Event e)
    {
        switch (e.Type)
        {
            case EventType.Opening:
                _book = new PositionBook(
                    (e.Positions ?? []).Select(p => new BookPosition(p.Symbol, p.Quantity, p.Cost, p.BuyCommission)),
                    (e.Positions ?? []).Select(p => new HoldingInfo(p.Symbol, p.BoughtOn, p.Holding ?? HoldingStyle.SameDay)));

                // The positions above are already adjusted for the factor days; the fractions paid out are realized today.
                _realizedToday = (e.Adjustments ?? []).Sum(a => a.Net);
                _adjustedToday = (e.Adjustments ?? []).Select(a => a.Symbol).ToList();
                return;

            case EventType.Intent:
                if (e.Id is null || _orders.ContainsKey(e.Id))
                {
                    return;
                }

                var created = new Entry
                {
                    ClientOrderId = e.Id,
                    Symbol = e.Symbol ?? string.Empty,
                    Side = e.Side ?? OrderSide.Buy,
                    Type = e.OrderType ?? OrderType.Market,
                    Quantity = e.Quantity ?? 0,
                    Price = e.Price ?? 0m,
                    Purpose = e.Purpose ?? OrderPurpose.Signal,
                    Reason = e.Reason,
                    DecidedAt = e.DecidedAt ?? e.At,
                    IsDryRun = e.DryRun ?? false,
                    CostBasisPrice = e.CostBasisPrice,
                    Holding = e.Holding ?? HoldingStyle.SameDay
                };
                _orders[e.Id] = created;
                _ordered.Add(created);
                return;

            case EventType.Carried:
                // An earlier day's order, as it stood: its fills so far are already in the carried positions.
                if (e.Id is null || _orders.ContainsKey(e.Id))
                {
                    return;
                }

                var carried = new Entry
                {
                    ClientOrderId = e.Id,
                    Symbol = e.Symbol ?? string.Empty,
                    Side = e.Side ?? OrderSide.Buy,
                    Type = e.OrderType ?? OrderType.Market,
                    Quantity = e.Quantity ?? 0,
                    Price = e.Price ?? 0m,
                    Purpose = e.Purpose ?? OrderPurpose.Signal,
                    Reason = e.Reason,
                    DecidedAt = e.DecidedAt ?? e.At,
                    IsDryRun = false,
                    CostBasisPrice = e.CostBasisPrice,
                    State = e.State ?? LedgerOrderState.Unknown,
                    OrderId = e.OrderId,
                    Code = e.Code,
                    Message = e.Message,
                    BrokerStatus = e.BrokerStatus,
                    FilledQuantity = e.FilledQuantity ?? 0,
                    FilledAmount = e.FilledAmount ?? 0m,
                    Commission = e.Commission ?? 0m,
                    Tax = e.Tax ?? 0m,
                    FilledAt = e.FilledAt,
                    CancelRequestedAt = e.CancelRequestedAt,
                    WasEverUnknown = e.State == LedgerOrderState.Unknown,
                    CarriedFrom = e.FromDay,
                    Holding = e.Holding ?? HoldingStyle.SameDay
                };
                _orders[e.Id] = carried;
                _ordered.Add(carried);
                return;
        }

        if (e.Id is null || !_orders.TryGetValue(e.Id, out var entry))
        {
            return;
        }

        switch (e.Type)
        {
            case EventType.Result:
            case EventType.Resolved:
                entry.State = e.State ?? entry.State;
                entry.OrderId = e.OrderId ?? entry.OrderId;
                entry.Code = e.Code ?? entry.Code;
                entry.Message = e.Message ?? entry.Message;
                entry.WasEverUnknown |= entry.State == LedgerOrderState.Unknown;
                break;

            case EventType.Cancel:
                entry.CancelRequestedAt = e.At;
                entry.Code = e.Code ?? entry.Code;
                break;

            case EventType.Status:
                ApplyStatus(entry, e);
                break;
        }
    }

    private void ApplyStatus(Entry entry, Event e)
    {
        entry.OrderId = e.OrderId ?? entry.OrderId;
        entry.BrokerStatus = e.BrokerStatus ?? entry.BrokerStatus;

        var filled = e.FilledQuantity ?? 0;
        if (filled < entry.FilledQuantity)
        {
            return; // an older report than the one on record: fills never go down
        }

        var quantity = filled - entry.FilledQuantity;
        if (quantity > 0)
        {
            var amount = (e.FilledAmount ?? 0m) - entry.FilledAmount;
            var commission = (e.Commission ?? 0m) - entry.Commission;
            var tax = (e.Tax ?? 0m) - entry.Tax;
            BookFill(entry, quantity, amount, commission, tax);
        }

        entry.FilledQuantity = filled;
        entry.FilledAmount = e.FilledAmount ?? entry.FilledAmount;
        entry.Commission = e.Commission ?? entry.Commission;
        entry.Tax = e.Tax ?? entry.Tax;
        entry.FilledAt = e.FilledAt ?? entry.FilledAt;

        // A final state stays final: a late "still working" report does not reopen it.
        if (!entry.Snapshot().IsFinal || e.State is LedgerOrderState.Filled)
        {
            entry.State = e.State ?? entry.State;
        }
    }

    private void BookFill(Entry entry, int quantity, decimal amount, decimal commission, decimal tax)
    {
        if (entry.Side == OrderSide.Buy)
        {
            // The day of the ledger is the day the shares filled (a carried order fills on the day it is carried to).
            _book.ApplyBuy(entry.Symbol, quantity, amount, commission, _day, entry.Holding);
            return;
        }

        // Shares the program bought come out of its own book, at its own cost.
        var own = Math.Min(quantity, _book.QuantityOf(entry.Symbol));
        if (own > 0)
        {
            var part = (decimal)own / quantity;
            _realizedToday += _book.ApplySell(entry.Symbol, own, amount * part, commission * part, tax * part).Net;
        }

        // Shares it did not buy have no cost on record: use the account's average
        // purchase price noted when the sell was decided, or admit the day's
        // realized profit and loss is not known.
        var foreign = quantity - own;
        if (foreign > 0)
        {
            if (entry.CostBasisPrice is { } basis && basis > 0m)
            {
                var part = (decimal)foreign / quantity;
                _realizedToday += amount * part - basis * foreign - commission * part - tax * part;
            }
            else
            {
                _costBasisMissing = true;
            }
        }
    }

    /// <summary>After a restart: an order that was written down but has no answer on record was cut off mid-send.</summary>
    private void MarkInterruptedOrders()
    {
        foreach (var entry in _ordered.Where(e => e.State == LedgerOrderState.Intended).ToList())
        {
            var recorded = new Event
            {
                Type = EventType.Result,
                At = _timeProvider.GetUtcNow(),
                Id = entry.ClientOrderId,
                State = entry.IsDryRun ? LedgerOrderState.NotSent : LedgerOrderState.Unknown,
                Code = "interrupted",
                Message = "The program stopped between writing this order down and recording the broker's answer."
            };
            Append(recorded);
            Apply(recorded);
            if (!entry.IsDryRun)
            {
                _logger.LogError(
                    "ORDER OUTCOME UNKNOWN after a restart: {ClientOrderId} ({Side} {Quantity} {Symbol}) was written down but has no answer on record.",
                    entry.ClientOrderId, entry.Side, entry.Quantity, entry.Symbol);
            }
        }
    }

    /// <summary>The real orders of <paramref name="day"/> that had not ended, as "carried" records for the next day.</summary>
    private List<Event> UnfinishedOrders(IEnumerable<Entry> orders, DateOnly day) =>
        orders
            .Where(e => !e.IsDryRun && e.State is LedgerOrderState.Open or LedgerOrderState.Unknown or LedgerOrderState.Intended)
            .Select(e => new Event
            {
                Type = EventType.Carried,
                At = _timeProvider.GetUtcNow(),
                Id = e.ClientOrderId,
                FromDay = e.CarriedFrom ?? day,
                Symbol = e.Symbol,
                Side = e.Side,
                OrderType = e.Type,
                Quantity = e.Quantity,
                Price = e.Price,
                Purpose = e.Purpose,
                Reason = e.Reason,
                CostBasisPrice = e.CostBasisPrice,
                DecidedAt = e.DecidedAt,
                State = e.State,
                OrderId = e.OrderId,
                Code = e.Code,
                Message = e.Message,
                BrokerStatus = e.BrokerStatus,
                FilledQuantity = e.FilledQuantity,
                FilledAmount = e.FilledAmount,
                Commission = e.Commission,
                Tax = e.Tax,
                FilledAt = e.FilledAt,
                CancelRequestedAt = e.CancelRequestedAt,
                Holding = HoldingField(e.Holding)
            })
            .ToList();

    /// <summary>
    /// Adjusts the book's positions for the factor days after <paramref name="since"/> up to the morning of
    /// <paramref name="marketDate"/>, and returns what changed (kept in the day's opening record). A table that cannot be
    /// read leaves the positions as they are, and says so.
    /// </summary>
    private List<AdjustmentDto> AdjustCarriedPositions(DateOnly marketDate, DateOnly? since)
    {
        if (since is null || since >= marketDate || _book.Positions.Count == 0)
        {
            return [];
        }

        IReadOnlyList<PositionAdjustment> changed;
        try
        {
            changed = _book.ApplyAdjustments(_adjustments.Current.AsOf(marketDate), since.Value);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogError(
                ex,
                "POSITIONS NOT ADJUSTED for {Date:yyyy-MM-dd}: the price adjustment table could not be used. A position carried over a split or rights day keeps its old quantity and average price.",
                marketDate);
            return [];
        }

        var records = new List<AdjustmentDto>();
        foreach (var adjustment in changed)
        {
            _logger.LogWarning(
                "POSITION ADJUSTED for a factor day: {Symbol} {Days}: {Before} shares at {AverageBefore:0.##} became {After} shares at {AverageAfter:0.##}, " +
                "cash for fractions of a share {Cash:0.##} (realized {Net:0.##}). Check the broker's balance shows the same quantity.",
                adjustment.Symbol,
                string.Join(", ", adjustment.Applied.Select(a => $"{a.Date:yyyy-MM-dd} r={a.Factor.ToString(CultureInfo.InvariantCulture)}")),
                adjustment.QuantityBefore,
                adjustment.AveragePriceBefore,
                adjustment.QuantityAfter,
                adjustment.AveragePriceAfter,
                adjustment.CashInLieu,
                adjustment.Net);
            records.Add(new AdjustmentDto(
                adjustment.Symbol,
                adjustment.QuantityBefore,
                adjustment.QuantityAfter,
                adjustment.AveragePriceBefore,
                adjustment.AveragePriceAfter,
                adjustment.CashInLieu,
                adjustment.Net,
                adjustment.Applied.Select(a => new AdjustmentDayDto(a.Date, a.Factor, a.PreviousClose, a.BasePrice)).ToList()));
        }

        return records;
    }

    private static List<PositionDto> ToDtos(PositionBook book)
    {
        var holdings = book.Holdings.ToDictionary(h => h.Symbol, StringComparer.Ordinal);
        return book.Positions
            .Select(p =>
            {
                holdings.TryGetValue(p.Symbol, out var holding);
                return new PositionDto(p.Symbol, p.Quantity, p.Cost, p.BuyCommission, holding?.BoughtOn, HoldingField(holding?.Style ?? HoldingStyle.SameDay));
            })
            .ToList();
    }

    /// <summary>The same-day style is left out of the files: it is what a missing field means.</summary>
    private static HoldingStyle? HoldingField(HoldingStyle? style) => style is null or HoldingStyle.SameDay ? null : style;

    private void ReportCarriedOrders(DateOnly marketDate)
    {
        var carried = _ordered.Where(e => e.CarriedFrom is not null).ToList();
        if (carried.Count == 0)
        {
            return;
        }

        _logger.LogError(
            "ORDERS CARRIED OVER to {Date:yyyy-MM-dd}: {Count} real order(s) of an earlier day had not ended: [{Orders}]. " +
            "They stay on record and are followed until they end; no order is sent while one's outcome is unknown. Check the account.",
            marketDate,
            carried.Count,
            string.Join(", ", carried.Select(e =>
                $"{e.ClientOrderId} ({e.CarriedFrom:yyyy-MM-dd}, {e.Side} {e.Quantity} {e.Symbol}, {e.State}, filled {e.FilledQuantity})")));
    }

    // ---- files

    private bool PrepareFolder()
    {
        if (_directory is null)
        {
            return false;
        }

        if (_folderReady)
        {
            return _problem is null;
        }

        try
        {
            var full = Path.GetFullPath(_directory);
            var parent = Path.GetDirectoryName(full);
            if (parent is null || !Directory.Exists(parent))
            {
                _problem = $"the parent folder of '{_directory}' does not exist.";
                return false;
            }

            if (!Directory.Exists(full))
            {
                if (OperatingSystem.IsWindows())
                {
                    Directory.CreateDirectory(full);
                }
                else
                {
                    Directory.CreateDirectory(full, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                }
            }

            var probe = Path.Combine(full, $".write-test-{Guid.NewGuid():N}");
            File.WriteAllText(probe, string.Empty);
            File.Delete(probe);
            _folderReady = true;
            _problem = null;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            _problem = $"the folder '{_directory}' cannot be written ({ex.GetType().Name}).";
            return false;
        }
    }

    private string PathFor(DateOnly date) => Path.Combine(_directory!, $"{FilePrefix}{date:yyyy-MM-dd}{FileSuffix}");

    private (IReadOnlyList<BookPosition> Positions, IReadOnlyList<HoldingInfo> Holdings, List<Event> Orders, DateOnly? Day) ClosingStateOfTheLastRecordedDay(DateOnly before)
    {
        var last = Directory
            .EnumerateFiles(_directory!, FilePrefix + "*" + FileSuffix)
            .Select(path => (Path: path, Name: Path.GetFileName(path)))
            .Select(f => (f.Path, Date: DateOnly.TryParseExact(
                f.Name[FilePrefix.Length..^FileSuffix.Length], "yyyy-MM-dd", out var date) ? date : (DateOnly?)null))
            .Where(f => f.Date is not null && f.Date < before)
            .OrderBy(f => f.Date)
            .LastOrDefault();
        if (last.Path is null)
        {
            return ([], [], [], null);
        }

        // Read that day into a scratch ledger: its closing positions and its orders that had not ended are wanted.
        var scratch = new OrderLedger(_directory, _timeProvider, _logger) { _day = last.Date, _folderReady = true, _problem = null };
        scratch.Replay(last.Path, apply: true);
        return (scratch._book.Positions, scratch._book.Holdings, UnfinishedOrders(scratch._ordered, last.Date!.Value), last.Date);
    }

    /// <summary>Reads a day's file from the top. A half-written last line is cut off the file.</summary>
    private void Replay(string path, bool apply)
    {
        var bytes = File.ReadAllBytes(path);
        var offset = 0;
        var lineNumber = 0;
        while (offset < bytes.Length)
        {
            var end = Array.IndexOf(bytes, (byte)'\n', offset);
            if (end < 0)
            {
                // No newline: the process died while writing this line.
                _logger.LogWarning(
                    "The order records file {File} ended with a half-written line; it was dropped.", Path.GetFileName(path));
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.None);
                stream.SetLength(offset);
                stream.Flush(flushToDisk: true);
                return;
            }

            lineNumber++;
            var line = Utf8NoBom.GetString(bytes, offset, end - offset).Trim();
            offset = end + 1;
            if (line.Length == 0)
            {
                continue;
            }

            Event? recorded;
            try
            {
                recorded = JsonSerializer.Deserialize<Event>(line, JsonOptions);
            }
            catch (JsonException ex)
            {
                throw new JsonException($"line {lineNumber} of {Path.GetFileName(path)} is not a valid record", ex);
            }

            if (recorded is not null && apply)
            {
                Apply(recorded);
            }
        }
    }

    private void Append(Event recorded)
    {
        var path = PathFor(_day!.Value);
        var options = new FileStreamOptions { Mode = FileMode.Append, Access = FileAccess.Write, Share = FileShare.Read };
        if (!OperatingSystem.IsWindows() && !File.Exists(path))
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        using var stream = new FileStream(path, options);
        var bytes = Utf8NoBom.GetBytes(JsonSerializer.Serialize(recorded, JsonOptions) + "\n");
        stream.Write(bytes, 0, bytes.Length);
        stream.Flush(flushToDisk: true);
    }

    private void Fail(string problem)
    {
        _problem = problem;
        _logger.LogError(
            "ORDER RECORDS ARE NOT BEING KEPT: {Problem} Real orders are not sent without a record.", problem);
    }

    private void RequireDay()
    {
        if (_day is null)
        {
            throw new InvalidOperationException("OpenDay has not been called.");
        }
    }

    private static string? Shorten(string? text) => text is { Length: > 300 } ? text[..300] : text;

    private enum EventType
    {
        Opening,
        Intent,
        Result,
        Status,
        Cancel,
        Resolved,
        Carried
    }

    /// <param name="BoughtOn">Missing in files written before buy dates were kept: unknown.</param>
    /// <param name="Holding">Missing for the same-day style, and in files written before it was kept.</param>
    private sealed record PositionDto(
        string Symbol,
        int Quantity,
        decimal Cost,
        decimal BuyCommission,
        DateOnly? BoughtOn = null,
        HoldingStyle? Holding = null);

    private sealed record AdjustmentDto(
        string Symbol,
        int QuantityBefore,
        int QuantityAfter,
        decimal AveragePriceBefore,
        decimal AveragePriceAfter,
        decimal CashInLieu,
        decimal Net,
        List<AdjustmentDayDto> Days);

    private sealed record AdjustmentDayDto(DateOnly Date, decimal Factor, decimal PreviousClose, decimal BasePrice);

    private sealed class Event
    {
        public EventType Type { get; set; }

        public DateTimeOffset At { get; set; }

        public string? Id { get; set; }

        public List<PositionDto>? Positions { get; set; }

        public string? Symbol { get; set; }

        public OrderSide? Side { get; set; }

        public OrderType? OrderType { get; set; }

        public int? Quantity { get; set; }

        public decimal? Price { get; set; }

        public OrderPurpose? Purpose { get; set; }

        public string? Reason { get; set; }

        public bool? DryRun { get; set; }

        public decimal? CostBasisPrice { get; set; }

        public DateTimeOffset? DecidedAt { get; set; }

        public LedgerOrderState? State { get; set; }

        public string? OrderId { get; set; }

        public string? Code { get; set; }

        public string? Message { get; set; }

        public string? BrokerStatus { get; set; }

        public int? FilledQuantity { get; set; }

        public decimal? FilledAmount { get; set; }

        public decimal? Commission { get; set; }

        public decimal? Tax { get; set; }

        public DateTimeOffset? FilledAt { get; set; }

        /// <summary>A carried order: the day it was decided on.</summary>
        public DateOnly? FromDay { get; set; }

        /// <summary>A carried order: when a cancel was asked for, if it was.</summary>
        public DateTimeOffset? CancelRequestedAt { get; set; }

        /// <summary>A buy's holding style; missing means same-day.</summary>
        public HoldingStyle? Holding { get; set; }

        /// <summary>
        /// An opening record: what the factor days since the last recorded day did to the positions (missing when
        /// nothing changed, and in files written before H5). A reader that does not know it still reads the positions.
        /// </summary>
        public List<AdjustmentDto>? Adjustments { get; set; }
    }

    private sealed class Entry
    {
        public string ClientOrderId = string.Empty;
        public string Symbol = string.Empty;
        public OrderSide Side;
        public OrderType Type;
        public int Quantity;
        public decimal Price;
        public OrderPurpose Purpose;
        public string? Reason;
        public DateTimeOffset DecidedAt;
        public bool IsDryRun;
        public decimal? CostBasisPrice;
        public LedgerOrderState State = LedgerOrderState.Intended;
        public string? OrderId;
        public string? Code;
        public string? Message;
        public string? BrokerStatus;
        public int FilledQuantity;
        public decimal FilledAmount;
        public decimal Commission;
        public decimal Tax;
        public DateTimeOffset? FilledAt;
        public DateTimeOffset? CancelRequestedAt;
        public bool WasEverUnknown;
        public DateOnly? CarriedFrom;
        public HoldingStyle Holding;

        public LedgerOrder Snapshot() => new(
            ClientOrderId, Symbol, Side, Type, Quantity, Price, Purpose, Reason, DecidedAt, IsDryRun, CostBasisPrice,
            State, OrderId, Code, Message, BrokerStatus, FilledQuantity, FilledAmount, Commission, Tax, FilledAt,
            CancelRequestedAt, WasEverUnknown)
        {
            CarriedFrom = CarriedFrom,
            Holding = Holding
        };
    }
}
