using Stonk.Core.Interfaces;
using Stonk.Core.MarketData;
using Microsoft.Extensions.Options;
using Stonk.Core.Models;
using Stonk.Core.Risk;
using Stonk.Core.Trading;
using Stonk.Worker;
using Stonk.Worker.Orders;
using Stonk.Worker.Virtual;

namespace Stonk.Tests.TestDoubles;

/// <summary>A broker that answers from memory and writes down what it was asked.</summary>
internal sealed class FakeBroker(TimeProvider time) : IBrokerClient
{
    public decimal Cash { get; set; } = 5_000_000m;

    /// <summary>What the balance reports as the day's realized profit and loss; null = not known.</summary>
    public decimal? RealizedPnL { get; set; } = 0m;

    public decimal UnrealizedPnL { get; set; }

    public int BalanceFailuresToThrow { get; set; }

    public int PriceCalls { get; private set; }

    public int BalanceCalls { get; private set; }

    public List<OrderRequest> Orders { get; } = [];

    /// <summary>The account's holdings as the balance reports them.</summary>
    public List<Position> Positions { get; } = [];

    /// <summary>What placing an order answers. The default accepts it with a new order id.</summary>
    public Func<OrderRequest, OrderResult>? Answer { get; set; }

    public Task<StockQuote> GetCurrentPriceAsync(string symbol, CancellationToken cancellationToken = default)
    {
        PriceCalls++;
        return Task.FromResult(new StockQuote(symbol, 70_000m, time.GetUtcNow()));
    }

    public Task<IReadOnlyList<StockQuote>> GetCurrentPricesAsync(IReadOnlyList<string> symbols, CancellationToken cancellationToken = default)
    {
        PriceCalls++;
        return Task.FromResult<IReadOnlyList<StockQuote>>(symbols.Select(s => new StockQuote(s, 70_000m, time.GetUtcNow())).ToList());
    }

    public Task<AccountBalance> GetAccountBalanceAsync(CancellationToken cancellationToken = default)
    {
        BalanceCalls++;
        if (BalanceFailuresToThrow > 0)
        {
            BalanceFailuresToThrow--;
            throw new InvalidOperationException("stub balance failure");
        }

        return Task.FromResult(new AccountBalance(Cash, Cash, Cash, RealizedPnL, UnrealizedPnL, Positions.ToList(), time.GetUtcNow()));
    }

    public Task<OrderResult> PlaceOrderAsync(OrderRequest request, CancellationToken cancellationToken = default)
    {
        Orders.Add(request);
        return Task.FromResult(Answer?.Invoke(request) ?? Result(request, true, "BROKER-" + Orders.Count, "accepted"));
    }

    public OrderResult Result(OrderRequest request, bool success, string? orderId, string? code, string? message = null) => new(
        success, orderId, request.Symbol, request.Side, request.Type, request.Quantity, request.Price,
        IsDryRun: false, time.GetUtcNow(), message, code);
}

/// <summary>The broker's order book for the tests: what is open, what ended, and the cancels it was asked for.</summary>
internal sealed class FakeOrderManagement(TimeProvider time) : IOrderManagementClient
{
    public Dictionary<string, OrderStatusReport> Orders { get; } = new(StringComparer.Ordinal);

    public List<string> CancelRequests { get; } = [];

    public int OpenListCalls { get; private set; }

    public int ClosedListCalls { get; private set; }

    /// <summary>The trading days the closed-order list was asked for, in order.</summary>
    public List<DateOnly> ClosedListDays { get; } = [];

    public int DetailCalls { get; private set; }

    public int FailuresToThrow { get; set; }

    /// <summary>What a cancel answers. The default takes it and ends the order.</summary>
    public Func<string, OrderCancelResult>? CancelAnswer { get; set; }

    /// <summary>Puts an order into the broker's book as it would be after being accepted.</summary>
    public OrderStatusReport Accept(string orderId, OrderRequest request, DateTimeOffset? orderedAt = null) =>
        Orders[orderId] = new OrderStatusReport(
            orderId, request.Symbol, request.Side, request.Type, BrokerOrderStatus.Working, "PENDING",
            request.Quantity, request.Price, 0, 0m, 0m, 0m, orderedAt ?? time.GetUtcNow(), null);

    /// <summary>Fills <paramref name="filled"/> shares of an order in total, at one price.</summary>
    public void Fill(string orderId, int filled, decimal price, decimal commission = 0m, decimal tax = 0m)
    {
        var order = Orders[orderId];
        var done = filled >= order.Quantity;
        Orders[orderId] = order with
        {
            Status = done ? BrokerOrderStatus.Filled : BrokerOrderStatus.Working,
            RawStatus = done ? "FILLED" : "PARTIAL_FILLED",
            FilledQuantity = filled,
            FilledAmount = filled * price,
            Commission = commission,
            Tax = tax,
            FilledAt = time.GetUtcNow()
        };
    }

    public void End(string orderId, BrokerOrderStatus status, string rawStatus) =>
        Orders[orderId] = Orders[orderId] with { Status = status, RawStatus = rawStatus };

    public Task<IReadOnlyList<OrderStatusReport>> GetOpenOrdersAsync(CancellationToken cancellationToken = default)
    {
        OpenListCalls++;
        ThrowIfAsked();
        return Task.FromResult<IReadOnlyList<OrderStatusReport>>(Orders.Values.Where(o => o.Status == BrokerOrderStatus.Working).ToList());
    }

    public Task<IReadOnlyList<OrderStatusReport>> GetClosedOrdersAsync(DateOnly marketDate, CancellationToken cancellationToken = default)
    {
        ClosedListCalls++;
        ClosedListDays.Add(marketDate);
        ThrowIfAsked();

        // Like the broker's list: the ended orders created on that trading day only.
        return Task.FromResult<IReadOnlyList<OrderStatusReport>>(Orders.Values
            .Where(o => o.Status != BrokerOrderStatus.Working
                        && DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(o.OrderedAt, MarketTimeZone.Seoul).DateTime) == marketDate)
            .ToList());
    }

    public Task<OrderStatusReport> GetOrderAsync(string orderId, CancellationToken cancellationToken = default)
    {
        DetailCalls++;
        ThrowIfAsked();
        return Task.FromResult(Orders[orderId]);
    }

    public Task<OrderCancelResult> CancelOrderAsync(string orderId, CancellationToken cancellationToken = default)
    {
        CancelRequests.Add(orderId);
        if (CancelAnswer is not null)
        {
            return Task.FromResult(CancelAnswer(orderId));
        }

        if (Orders.TryGetValue(orderId, out var order) && order.Status == BrokerOrderStatus.Working)
        {
            Orders[orderId] = order with { Status = BrokerOrderStatus.Canceled, RawStatus = "CANCELED" };
        }

        return Task.FromResult(new OrderCancelResult(true));
    }

    private void ThrowIfAsked()
    {
        if (FailuresToThrow > 0)
        {
            FailuresToThrow--;
            throw new InvalidOperationException("stub order query failure");
        }
    }
}

/// <summary>
/// The worker's order path wired as the worker wires it, on fakes: the broker
/// client stands behind the real DryRun gate, RiskGuard and the order records are
/// the real ones.
/// </summary>
internal sealed class OrderPathKit : IDisposable
{
    private readonly string? _root;

    public OrderPathKit(
        TimeProvider time,
        OrderSubmissionGate? gate = null,
        RiskConfig? riskConfig = null,
        WorkerOptions? workerOptions = null,
        IMarketCalendar? calendar = null,
        bool persistent = true,
        string? folder = null,
        VirtualTradingOptions? virtualTrading = null)
    {
        Time = time;
        Gate = gate ?? OrderSubmissionGate.DryRun;
        RiskConfig = riskConfig ?? new RiskConfig();
        WorkerOptions = workerOptions ?? new WorkerOptions();
        Calendar = calendar ?? new FakeCalendar();
        if (folder is null && persistent)
        {
            _root = Path.Combine(Path.GetTempPath(), $"stonk-order-path-tests-{Guid.NewGuid():N}");
            Directory.CreateDirectory(_root);
            folder = Path.Combine(_root, "orders");
        }

        Folder = folder;
        Broker = new FakeBroker(time);
        Management = new FakeOrderManagement(time);
        Journal = new RecordingJournal();
        RiskGuard = new RiskGuard(RiskConfig, time, Calendar);
        Ledger = new OrderLedger(persistent ? folder : null, time, Logs.For<OrderLedger>());
        Ledger.OpenDay(DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(time.GetUtcNow(), MarketTimeZone.Seoul).DateTime));

        // The virtual account, when a test asks for it (the worker always wires it; it acts only in DryRun).
        if (virtualTrading is not null)
        {
            Virtual = new VirtualAccount(Options.Create(virtualTrading), Options.Create(RiskConfig), Gate, time, Logs.For<VirtualAccount>());
        }

        // As in the worker: every order and every cancel goes through the DryRun gate first.
        GatedBroker = new DryRunBrokerClient(Broker, Gate, Logs.For<DryRunBrokerClient>(), time);
        GatedManagement = new DryRunOrderManagementClient(Management, Gate, Logs.For<DryRunOrderManagementClient>());
        Executor = new OrderExecutor(GatedBroker, RiskGuard, Ledger, Gate, Journal, Options.Create(RiskConfig), time, Logs.For<OrderExecutor>(), Virtual);
        Monitor = new OrderMonitor(GatedManagement, Ledger, Options.Create(WorkerOptions), time, Logs.For<OrderMonitor>());
        Flattener = new EndOfDayFlattener(Executor, Monitor, Ledger, Options.Create(RiskConfig), time, Logs.For<EndOfDayFlattener>(), Virtual);
    }

    public TimeProvider Time { get; }

    public OrderSubmissionGate Gate { get; }

    public RiskConfig RiskConfig { get; }

    public WorkerOptions WorkerOptions { get; }

    public IMarketCalendar Calendar { get; }

    public string? Folder { get; }

    public FakeBroker Broker { get; }

    public FakeOrderManagement Management { get; }

    public IBrokerClient GatedBroker { get; }

    public IOrderManagementClient GatedManagement { get; }

    public RecordingJournal Journal { get; }

    public RiskGuard RiskGuard { get; }

    public OrderLedger Ledger { get; }

    public OrderExecutor Executor { get; }

    public OrderMonitor Monitor { get; }

    public EndOfDayFlattener Flattener { get; }

    /// <summary>The virtual account, or <c>null</c> when the test did not ask for one.</summary>
    public VirtualAccount? Virtual { get; }

    public LogCollector Logs { get; } = new();

    public AccountBalance Balance => new(Broker.Cash, Broker.Cash, Broker.Cash, Ledger.RealizedPnLToday, Broker.UnrealizedPnL, Broker.Positions.ToList(), Time.GetUtcNow());

    public void Dispose()
    {
        if (_root is not null && Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }
}

/// <summary>
/// A minute-bar source on the test clock. "Recent bars" are the day's scripted (or
/// generated) bars whose minute ended at least <see cref="VisibleAfter"/> ago, the
/// way a broker shows a finished candle a moment after the minute ends.
/// </summary>
internal sealed class FakeBarClient(TimeProvider time) : IMinuteBarClient
{
    private static readonly TimeOnly Open = new(9, 0);

    /// <summary>Scripted bars of the current day, per symbol. A symbol without a script gets generated bars.</summary>
    public Dictionary<string, List<MinuteBar>> Today { get; } = [];

    /// <summary>Whole days, for the after-close fetch and the backfill.</summary>
    public Dictionary<(string Symbol, DateOnly Date), IReadOnlyList<MinuteBar>> Bars { get; } = [];

    public TimeSpan VisibleAfter { get; set; } = TimeSpan.Zero;

    /// <summary>Per symbol: how long after the minute's end its bar shows up.</summary>
    public Dictionary<string, TimeSpan> VisibleAfterFor { get; } = [];

    /// <summary>Symbols whose "recent bars" query throws.</summary>
    public HashSet<string> FailRecentFor { get; } = [];

    public int FailuresToThrow { get; set; }

    public Func<string, DateOnly, bool>? FailWhen { get; set; }

    /// <summary>An exception to throw for a whole-day query, or <c>null</c> to answer it.</summary>
    public Func<string, DateOnly, Exception?>? ThrowFor { get; set; }

    public DateOnly? EarliestAvailableDate { get; set; }

    public List<(string Symbol, int Count, DateTimeOffset At)> RecentRequests { get; } = [];

    public List<(string Symbol, DateOnly Date)> Requests { get; } = [];

    public static MinuteBar Generated(string symbol, DateOnly date, TimeOnly minute)
    {
        var index = (int)(minute - Open).TotalMinutes;
        var price = 70_000m + index * 100m;
        return new MinuteBar(symbol, date, minute, price, price + 50m, price - 50m, price, 100 + index);
    }

    public Task<IReadOnlyList<MinuteBar>> GetRecentMinuteBarsAsync(string symbol, int count, CancellationToken cancellationToken = default)
    {
        var now = time.GetUtcNow();
        RecentRequests.Add((symbol, count, now));
        if (FailRecentFor.Contains(symbol))
        {
            throw new InvalidOperationException("stub candle failure");
        }

        var local = TimeZoneInfo.ConvertTime(now, MarketTimeZone.Seoul);
        var date = DateOnly.FromDateTime(local.DateTime);
        var delay = VisibleAfterFor.TryGetValue(symbol, out var own) ? own : VisibleAfter;

        IEnumerable<MinuteBar> day;
        if (Today.TryGetValue(symbol, out var scripted))
        {
            day = scripted;
        }
        else
        {
            var minutes = Math.Max(0, (int)Math.Floor((TimeOnly.FromDateTime(local.DateTime) - Open).TotalMinutes));
            day = Enumerable.Range(0, Math.Min(minutes, 391)).Select(i => Generated(symbol, date, Open.AddMinutes(i)));
        }

        var visible = day
            .Where(b => MarketTimeZone.ToInstant(MarketTimeZone.Seoul, b.Date, b.Time).AddMinutes(1) + delay <= now)
            .OrderBy(b => b.Time)
            .TakeLast(count)
            .ToList();
        return Task.FromResult<IReadOnlyList<MinuteBar>>(visible);
    }

    public Task<IReadOnlyList<MinuteBar>> GetMinuteBarsAsync(string symbol, DateOnly date, CancellationToken cancellationToken = default)
    {
        Requests.Add((symbol, date));
        if (FailuresToThrow > 0 || FailWhen?.Invoke(symbol, date) == true)
        {
            FailuresToThrow = Math.Max(0, FailuresToThrow - 1);
            throw new InvalidOperationException("Toss candle query failed: HTTP 500 unknown (stub failure).");
        }

        if (ThrowFor?.Invoke(symbol, date) is { } exception)
        {
            throw exception;
        }

        return Task.FromResult(Bars.TryGetValue((symbol, date), out var bars) ? bars : []);
    }
}

/// <summary>An exchange calendar from a table. Days not in the table have the default status.</summary>
/// <summary>Daily bars made up per symbol; every question is noted with the time it was asked.</summary>
internal sealed class FakeDailyBarClient(TimeProvider time) : IDailyBarClient
{
    public List<(string Symbol, DateOnly Through, int Count, DateTimeOffset At)> Requests { get; } = [];

    /// <summary>An exception to throw for a symbol, or <c>null</c> to answer.</summary>
    public Func<string, Exception?>? ThrowFor { get; set; }

    public static DailyBar Generated(string symbol, DateOnly date)
    {
        var price = 10_000m + date.DayNumber % 100 * 10m + int.Parse(symbol[3..], System.Globalization.CultureInfo.InvariantCulture) % 7;
        return new DailyBar(symbol, date, price, price + 50m, price - 50m, price + 10m, 1_000 + date.DayNumber % 10);
    }

    public Task<IReadOnlyList<DailyBar>> GetDailyBarsAsync(string symbol, DateOnly through, int count, CancellationToken cancellationToken = default)
    {
        Requests.Add((symbol, through, count, time.GetUtcNow()));
        if (ThrowFor?.Invoke(symbol) is { } error)
        {
            throw error;
        }

        var bars = new List<DailyBar>();
        for (var date = through; bars.Count < count; date = date.AddDays(-1))
        {
            if (date.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday))
            {
                bars.Add(Generated(symbol, date));
            }
        }

        bars.Reverse();
        return Task.FromResult<IReadOnlyList<DailyBar>>(bars);
    }
}

/// <summary>Price limits made up per symbol; every call is recorded with the time it was made.</summary>
internal sealed class FakePriceLimitClient(TimeProvider time) : IPriceLimitClient
{
    public List<(string Symbol, DateTimeOffset At)> Requests { get; } = [];

    /// <summary>Per-symbol limits. Symbols absent here use a default 70,000 base (91,000 / 49,000).</summary>
    public Dictionary<string, (decimal? Upper, decimal? Lower)> Limits { get; } = new(StringComparer.Ordinal);

    /// <summary>An exception to throw for a symbol, or <c>null</c> to answer.</summary>
    public Func<string, Exception?>? ThrowFor { get; set; }

    public Task<PriceLimit> GetPriceLimitAsync(string symbol, CancellationToken cancellationToken = default)
    {
        Requests.Add((symbol, time.GetUtcNow()));
        if (ThrowFor?.Invoke(symbol) is { } error)
        {
            throw error;
        }

        var (upper, lower) = Limits.TryGetValue(symbol, out var pair) ? pair : (91_000m, 49_000m);
        return Task.FromResult(new PriceLimit(symbol, time.GetUtcNow(), upper, lower, "KRW"));
    }
}

internal sealed class FakeCalendar : IMarketCalendar
{
    public TradingDayStatus Default { get; set; } = TradingDayStatus.Open;

    public Dictionary<DateOnly, TradingDay> Days { get; } = [];

    public List<DateOnly> Refreshes { get; } = [];

    public TradingDay GetDay(DateOnly marketDate) =>
        Days.TryGetValue(marketDate, out var day)
            ? day
            : Default == TradingDayStatus.Open
                ? new TradingDay(marketDate, TradingDayStatus.Open, new TimeOnly(9, 0), new TimeOnly(15, 30))
                : new TradingDay(marketDate, Default);

    public Task RefreshAsync(DateOnly marketDate, CancellationToken cancellationToken = default)
    {
        Refreshes.Add(marketDate);
        return Task.CompletedTask;
    }
}

internal sealed class FakeBrokerInfo(bool hasCredentials = true) : IBrokerInfo
{
    public string Name => "Toss";

    public string Mode => "LIVE";

    public bool HasCredentials { get; set; } = hasCredentials;
}

internal sealed class RecordingJournal : ITradeJournal
{
    public List<TradeSignal> Signals { get; } = [];

    public List<(OrderRequest Request, OrderResult Result, RiskCheckResult? RiskCheck)> Orders { get; } = [];

    public Task RecordSignalAsync(TradeSignal signal, CancellationToken cancellationToken = default)
    {
        Signals.Add(signal);
        return Task.CompletedTask;
    }

    public Task RecordOrderAsync(
        OrderRequest request,
        OrderResult result,
        RiskCheckResult? riskCheck = null,
        CancellationToken cancellationToken = default)
    {
        Orders.Add((request, result, riskCheck));
        return Task.CompletedTask;
    }
}

internal sealed class ListSink : IMinuteBarSink
{
    public List<MinuteBar> Bars { get; } = [];

    public void Offer(MinuteBar bar) => Bars.Add(bar);
}
