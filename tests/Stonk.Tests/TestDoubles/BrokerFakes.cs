using Stonk.Core.Interfaces;
using Stonk.Core.MarketData;
using Stonk.Core.Models;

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

        return Task.FromResult(new AccountBalance(Cash, Cash, Cash, RealizedPnL, UnrealizedPnL, [], time.GetUtcNow()));
    }

    public Task<OrderResult> PlaceOrderAsync(OrderRequest request, CancellationToken cancellationToken = default)
    {
        Orders.Add(request);
        return Task.FromResult(new OrderResult(
            true, "TEST-1", request.Symbol, request.Side, request.Type, request.Quantity, request.Price,
            IsDryRun: false, time.GetUtcNow()));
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

        return Task.FromResult(Bars.TryGetValue((symbol, date), out var bars) ? bars : []);
    }
}

/// <summary>An exchange calendar from a table. Days not in the table have the default status.</summary>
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
