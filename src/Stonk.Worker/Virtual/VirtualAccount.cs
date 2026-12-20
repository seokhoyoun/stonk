using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Stonk.Core.MarketData;
using Stonk.Core.Models;
using Stonk.Core.Rules;
using Stonk.Core.Rules.Blocks;
using Stonk.Core.Trading;
using Stonk.Core.Trading.Simulation;
using Stonk.Worker.Recipes;

namespace Stonk.Worker.Virtual;

/// <summary>What the virtual account made of an order that DryRun did not send.</summary>
public sealed record VirtualSubmission(bool Accepted, string? Reason);

/// <summary>One order the virtual account was given, and what became of it.</summary>
/// <param name="SignalTime">Market time from which a bar may fill it (the minute it was decided in).</param>
/// <param name="Outcome"><c>refused</c>, <c>waiting</c>, <c>filled</c> or <c>lapsed</c>.</param>
public sealed record VirtualOrderRecord(
    string ClientOrderId,
    string Symbol,
    OrderSide Side,
    OrderType Type,
    int Quantity,
    decimal Price,
    OrderPurpose Purpose,
    DateTimeOffset DecidedAt,
    TimeOnly SignalTime,
    string Outcome,
    string? Reason);

/// <summary>One virtual fill. The fields mean what the backtest's <c>fills.csv</c> columns mean.</summary>
/// <param name="Time">Start of the bar it filled on.</param>
/// <param name="NetPnL">For a sell: what it realized after all costs. <c>null</c> for a buy.</param>
public sealed record VirtualFillRecord(
    string ClientOrderId,
    string Symbol,
    OrderSide Side,
    OrderType Type,
    SimulatedFillKind Kind,
    TimeOnly Time,
    TimeOnly SignalTime,
    int RequestedQuantity,
    int Quantity,
    decimal ReferencePrice,
    decimal Price,
    decimal Amount,
    decimal Commission,
    decimal Tax,
    decimal SpreadSlippageCost,
    decimal CashAfter,
    decimal? NetPnL);

/// <summary>
/// A position the virtual account still holds. The fields after <paramref name="LastPrice"/> are written for a multi-day
/// holding only (docs/holding-period.md 6.5, H9); a same-day holding is written as before.
/// </summary>
public sealed record VirtualPositionRecord(string Symbol, int Quantity, decimal AveragePrice, decimal? LastPrice)
{
    /// <summary>The trading day it was bought, when known.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateOnly? BoughtOn { get; init; }

    /// <summary>Trading days held (the buy day is 0), counted in the days the virtual account was opened.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? DaysHeld { get; init; }

    /// <summary>The holding style's name in a recipe (<c>days</c>, <c>rebalance</c>, <c>open</c>).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Holding { get; init; }

    /// <summary>The SHA-256 of the format 3 recipe whose rule bought it.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Recipe { get; init; }

    /// <summary>The price the day's profit and loss counts it from: yesterday's close (adjusted), or <c>null</c> for one bought today.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? PreviousClose { get; init; }

    /// <summary>(last price − average price) × quantity.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? UnrealizedPnL { get; init; }

    /// <summary>Trading days in a row up to yesterday with no minute bar (a halt: it cannot be sold); 0 when it traded.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? DaysWithoutBar { get; init; }
}

/// <summary>The multi-day holdings carried over night at the end of a virtual day (docs/holding-period.md 6.1, 6.3, H9).</summary>
/// <param name="Amount">Their value at the last prices.</param>
/// <param name="PercentOfEquity">That value as a percentage of the end equity (평가금액).</param>
public sealed record VirtualOvernightRecord(int Positions, decimal Amount, decimal PercentOfEquity);

/// <summary>A factor day applied to a virtual position carried into a new day (docs/holding-period.md 6.5).</summary>
/// <param name="CashInLieu">Virtual cash paid for the fractions of a share, at the base price.</param>
/// <param name="NetPnL">What the fractions realized: cash minus their part of the cost and of the buy commission.</param>
public sealed record VirtualAdjustmentRecord(
    string Symbol,
    int QuantityBefore,
    int QuantityAfter,
    decimal AveragePriceBefore,
    decimal AveragePriceAfter,
    decimal CashInLieu,
    decimal NetPnL,
    IReadOnlyList<VirtualAdjustmentDay> Days);

/// <summary>One factor day of a <see cref="VirtualAdjustmentRecord"/>.</summary>
public sealed record VirtualAdjustmentDay(DateOnly Date, decimal Factor, decimal PreviousClose, decimal BasePrice);

/// <summary>A cash dividend recognized or paid in the virtual account on a day (docs/holding-period.md 5.6, 6.5).</summary>
public sealed record VirtualDividendRecord(
    string EventKind,
    string Symbol,
    DateOnly ExDate,
    DateOnly PayDate,
    DateOnly RecognizedOn,
    int Quantity,
    decimal DividendPerShare,
    decimal GrossAmount,
    decimal Tax,
    decimal NetAmount,
    bool DisclosedAfterExDate);

/// <summary>Order counts of a virtual day.</summary>
public sealed record VirtualOrderCounts(int Submitted, int Refused, int Filled, int Lapsed);

/// <summary>The assumptions a virtual day ran under, to compare it with a backtest run.</summary>
public sealed record VirtualSettingsRecord(
    decimal CommissionRate,
    decimal SellTaxRate,
    CostRounding Rounding,
    int SpreadTicks,
    int SlippageTicks,
    SaleProceedsUse ProceedsUse,
    TimeOnly? FlattenAt);

/// <summary>A recipe whose rule traded a virtual day (docs/recipes.md).</summary>
/// <param name="Sha256">SHA-256 of the recipe file's bytes, lower-case hex: which file it was, exactly.</param>
/// <param name="FirstBar">Start of the first bar the recipe's rule was asked about that day.</param>
public sealed record VirtualRecipeRecord(
    string Id,
    string Sha256,
    string RuleType,
    IReadOnlyDictionary<string, decimal> Numbers,
    DateOnly ValidFrom,
    DateOnly ValidTo,
    TimeOnly FirstBar);

/// <summary>
/// The day's virtual result, as written to <c>virtual-result-YYYY-MM-DD.json</c>.
/// <see cref="Virtual"/> is always true: nothing in it happened in the real account.
/// </summary>
/// <param name="Recipes">
/// The recipes whose rule traded the day, in the order they took over (more than one only
/// when the file changed during the day). Empty: no recipe was in use. Missing in files
/// written before schema version 2.
/// </param>
/// <param name="RealizedPnL">Net profit or loss of the day's virtual sales after commission and tax (the backtest's definition).</param>
public sealed record VirtualDayResult(
    string Kind,
    int SchemaVersion,
    bool Virtual,
    DateOnly Date,
    IReadOnlyList<VirtualRecipeRecord>? Recipes,
    decimal InitialCash,
    decimal StartEquity,
    decimal EndEquity,
    decimal EndCash,
    decimal RealizedPnL,
    decimal Commission,
    decimal Tax,
    decimal SpreadSlippageCost,
    VirtualOrderCounts Orders,
    IReadOnlyList<VirtualOrderRecord> OrderList,
    IReadOnlyList<VirtualFillRecord> Fills,
    IReadOnlyList<VirtualPositionRecord> PositionsLeft,
    VirtualSettingsRecord Settings)
{
    /// <summary>The multi-day holdings carried over night, or <c>null</c> (left out) when there are none (H9).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public VirtualOvernightRecord? Overnight { get; init; }
}

/// <summary>
/// The virtual account of the live worker: what would have happened to the orders
/// DryRun did not send. It replaces a paper-trading server, which the broker does
/// not have.
///
/// It works only while DryRun is on (<see cref="IsActive"/>). Then the order road
/// (<c>OrderExecutor</c>) hands it every order the DryRun gate kept back, the
/// trading loop hands it every finished minute bar it takes from the broker, and
/// the orders fill with the backtest's own code (<see cref="SimulatedAccount"/>):
/// on the symbol's first bar that starts in or after the minute the order was
/// decided in, at that bar's open moved against the order, with the backtest's
/// commission, tax and ticks; an order not filled by the end of the day lapses.
/// While DryRun is on, the trading rule and RiskGuard see this account (cash,
/// positions, realized profit and loss), and the end-of-day flatten sells its
/// positions.
///
/// It is kept apart from the real account: its own folder and file names
/// (<c>virtual-*</c>), <c>"virtual": true</c> in every file, <c>[VIRTUAL]</c> on
/// every log line. The real order records never hold a virtual fill or position.
/// With DryRun off it is never read: nothing virtual reaches real trading.
/// </summary>
public sealed class VirtualAccount : IRecipeUseLog
{
    public const string StateFileName = "virtual-state.json";
    public const string ResultFilePrefix = "virtual-result-";
    public const string ResultKind = "stonk-virtual-day";
    /// <summary>
    /// 2: the result names the recipes the day was traded by (<see cref="VirtualDayResult.Recipes"/>).
    /// 3: a multi-day position left has its holding fields (<see cref="VirtualPositionRecord"/>), and the day its
    /// overnight exposure (<see cref="VirtualDayResult.Overnight"/>), both only when there is a multi-day holding (H9).
    /// </summary>
    public const int SchemaVersion = 3;

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly object _lock = new();
    private readonly VirtualTradingOptions _options;
    private readonly MarketSessionConfig _session;
    private readonly OrderSubmissionGate _gate;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<VirtualAccount> _logger;
    private readonly TimeZoneInfo _zone;
    private readonly string? _directory;
    private readonly IPriceAdjustmentSource _adjustments;

    private bool _loaded;
    private bool _folderReady;
    private string? _problem;
    private StateFile? _state;
    private SimulatedAccount? _account;

    public VirtualAccount(
        IOptions<VirtualTradingOptions> options,
        IOptions<RiskConfig> riskConfig,
        OrderSubmissionGate gate,
        TimeProvider timeProvider,
        ILogger<VirtualAccount> logger,
        IPriceAdjustmentSource? adjustments = null)
    {
        _adjustments = adjustments ?? FixedPriceAdjustmentSource.None;
        _options = (options ?? throw new ArgumentNullException(nameof(options))).Value;
        _session = (riskConfig ?? throw new ArgumentNullException(nameof(riskConfig))).Value.MarketSession;
        _gate = gate ?? throw new ArgumentNullException(nameof(gate));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _zone = MarketTimeZone.Resolve(_session.TimeZoneId);
        _directory = string.IsNullOrWhiteSpace(_options.RecordsDirectory) ? null : _options.RecordsDirectory;
        _problem = _directory is null ? "no folder is configured for virtual records." : null;
    }

    /// <summary>True only while DryRun is on. With DryRun off nothing here is read or written.</summary>
    public bool IsActive => _gate.IsDryRun;

    /// <summary>Why the virtual account is not kept on disk, or <c>null</c> when it is.</summary>
    public string? Problem
    {
        get
        {
            lock (_lock)
            {
                return _problem;
            }
        }
    }

    public string? RecordsDirectory => _directory;

    /// <summary>The trading day the virtual account is on, or <c>null</c> before its first day.</summary>
    public DateOnly? Day
    {
        get
        {
            lock (_lock)
            {
                EnsureLoaded();
                return _state?.Day;
            }
        }
    }

    public decimal Cash
    {
        get
        {
            lock (_lock)
            {
                EnsureLoaded();
                return _account?.Cash ?? _options.InitialCash;
            }
        }
    }

    public decimal RealizedToday
    {
        get
        {
            lock (_lock)
            {
                EnsureLoaded();
                return _account?.RealizedToday ?? 0m;
            }
        }
    }

    public IReadOnlyList<BookPosition> Positions
    {
        get
        {
            lock (_lock)
            {
                EnsureLoaded();
                return _account?.Positions ?? [];
            }
        }
    }

    public IReadOnlyList<SimulatedOrder> Pending
    {
        get
        {
            lock (_lock)
            {
                EnsureLoaded();
                return _account?.Pending ?? [];
            }
        }
    }

    public IReadOnlyList<VirtualOrderRecord> OrdersToday
    {
        get
        {
            lock (_lock)
            {
                EnsureLoaded();
                return _state?.Orders.ToList() ?? [];
            }
        }
    }

    public IReadOnlyList<VirtualFillRecord> FillsToday
    {
        get
        {
            lock (_lock)
            {
                EnsureLoaded();
                return _state?.Fills.ToList() ?? [];
            }
        }
    }

    /// <summary>
    /// Moves the virtual account to <paramref name="marketDate"/>, a trading day:
    /// an earlier day that was not closed is closed first (its result is written),
    /// then yesterday's sale proceeds become usable and today's realized profit
    /// and loss starts at zero. Calling it again for the same day does nothing.
    /// </summary>
    public void OpenDay(DateOnly marketDate)
    {
        lock (_lock)
        {
            if (!IsActive)
            {
                return;
            }

            EnsureLoaded();
            if (_state is not null && _state.Day >= marketDate)
            {
                return;
            }

            if (_state is not null && !_state.DayClosed)
            {
                CloseDayCore();
            }

            if (_account is null)
            {
                _account = new SimulatedAccount(_options.InitialCash, _options.Costs, _options.Fills, _options.ProceedsUse);
                _logger.LogInformation(
                    "[VIRTUAL] A new virtual account starts with {Cash} won of virtual cash (VirtualTrading:InitialCash). Records: {Folder}.",
                    Money(_options.InitialCash), _directory ?? "(none)");
            }

            _account.StartDay();
            var startEquity = _account.Equity;
            var dividends = ApplyCashDividends(marketDate, _state?.Day);
            var adjusted = AdjustCarriedPositions(marketDate, _state?.Day);
            _state = new StateFile
            {
                Day = marketDate,
                StartEquity = startEquity,
                Adjustments = adjusted.Count == 0 ? null : adjusted,
                Dividends = dividends.Count == 0 ? null : dividends
            };
            Save();

            // A same-day holding carried over is a leftover the flatten sells today; a multi-day one is meant to be carried
            // (docs/holding-period.md 6.1, 6.5).
            var multiDay = MultiDaySymbols(_account);
            var sameDay = _account.Positions.Where(p => !multiDay.Contains(p.Symbol)).ToList();
            if (sameDay.Count > 0)
            {
                _logger.LogWarning(
                    "[VIRTUAL] Virtual positions carried into {Date:yyyy-MM-dd}: [{Positions}]. Today's flatten sells them.",
                    marketDate, Describe(sameDay));
            }

            var carried = _account.Positions.Where(p => multiDay.Contains(p.Symbol)).ToList();
            if (carried.Count > 0)
            {
                _logger.LogInformation(
                    "[VIRTUAL] Multi-day virtual holdings carried into {Date:yyyy-MM-dd}: [{Positions}]. They are kept; the rule that bought them sells them.",
                    marketDate, Describe(carried));
            }
        }
    }

    /// <summary>The symbols of the account's holdings of a multi-day style (docs/holding-period.md 4.1).</summary>
    private static HashSet<string> MultiDaySymbols(SimulatedAccount account) => account.Holdings
        .Where(h => h.Style != HoldingStyle.SameDay)
        .Select(h => h.Symbol)
        .ToHashSet(StringComparer.Ordinal);

    /// <summary>
    /// When and how each virtual position was bought (docs/holding-period.md H5). Virtual accounts saved before H5
    /// read back with unknown buy dates and the same-day style.
    /// </summary>
    public IReadOnlyList<HoldingInfo> Holdings
    {
        get
        {
            lock (_lock)
            {
                EnsureLoaded();
                return _account?.Holdings ?? [];
            }
        }
    }

    /// <summary>The factor days applied to the positions carried into the current day (empty when none).</summary>
    public IReadOnlyList<VirtualAdjustmentRecord> AdjustmentsToday
    {
        get
        {
            lock (_lock)
            {
                EnsureLoaded();
                return _state?.Adjustments?.ToList() ?? [];
            }
        }
    }

    /// <summary>Cash dividend events (recognized or paid) on the current virtual day (empty when none).</summary>
    public IReadOnlyList<VirtualDividendRecord> DividendsToday
    {
        get
        {
            lock (_lock)
            {
                EnsureLoaded();
                return _state?.Dividends?.ToList() ?? [];
            }
        }
    }

    /// <summary>Recognized virtual cash dividends awaiting their payment date.</summary>
    public IReadOnlyList<PendingDividend> PendingDividends
    {
        get
        {
            lock (_lock)
            {
                EnsureLoaded();
                return _account?.PendingDividends ?? [];
            }
        }
    }

    /// <summary>Recognized virtual cash dividends included in equity and awaiting their payment date.</summary>
    public decimal ReceivableDividends
    {
        get
        {
            lock (_lock)
            {
                EnsureLoaded();
                return _account?.ReceivableDividends ?? 0m;
            }
        }
    }

    /// <summary>
    /// Accrues cash dividends on ex-dividend days since <paramref name="since"/> and settles any due payment dates
    /// into virtual cash (docs/holding-period.md 5.6, 6.5). Off by default: when <c>BasePriceEstimateEnabled</c> is
    /// false, <see cref="IPriceAdjustmentSource.Current"/> is empty so nothing accrues.
    /// </summary>
    private List<VirtualDividendRecord> ApplyCashDividends(DateOnly marketDate, DateOnly? since)
    {
        if (_account is null)
        {
            return [];
        }

        CashDividendDayResult result;
        try
        {
            result = _account.ApplyCashDividends(_adjustments.Current.AsOf(marketDate), since);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogError(
                ex,
                "[VIRTUAL] Virtual cash dividends NOT applied for {Date:yyyy-MM-dd}: the price adjustment table could not be used.",
                marketDate);
            return [];
        }

        var records = new List<VirtualDividendRecord>();
        foreach (var div in result.Recognized)
        {
            records.Add(new VirtualDividendRecord(
                "recognized", div.Symbol, div.ExDate, div.PayDate, div.RecognizedOn,
                div.Quantity, div.DividendPerShare, div.GrossAmount, div.Tax, div.NetAmount, div.DisclosedAfterExDate));
            _logger.LogInformation(
                "[VIRTUAL] Virtual cash dividend recognized: {Symbol} ex={ExDate:yyyy-MM-dd} pay={PayDate:yyyy-MM-dd}: {Quantity} shares x {PerShare} = gross {Gross}, tax {Tax}, net {Net}.",
                div.Symbol, div.ExDate, div.PayDate, div.Quantity, Money(div.DividendPerShare),
                Money(div.GrossAmount), Money(div.Tax), Money(div.NetAmount));
        }

        foreach (var div in result.Paid)
        {
            records.Add(new VirtualDividendRecord(
                "paid", div.Symbol, div.ExDate, div.PayDate, div.RecognizedOn,
                div.Quantity, div.DividendPerShare, div.GrossAmount, div.Tax, div.NetAmount, div.DisclosedAfterExDate));
            _logger.LogInformation(
                "[VIRTUAL] Virtual cash dividend paid into virtual cash: {Symbol} ex={ExDate:yyyy-MM-dd}: net {Net}.",
                div.Symbol, div.ExDate, Money(div.NetAmount));
        }

        return records;
    }

    /// <summary>
    /// Positions carried over a factor day (분할·병합·권리락) since <paramref name="since"/>: quantity ÷ r, average price × r,
    /// the fractions of a share paid out in virtual cash at the base price (docs/holding-period.md 6.5).
    /// </summary>
    private List<VirtualAdjustmentRecord> AdjustCarriedPositions(DateOnly marketDate, DateOnly? since)
    {
        if (_account is null || since is not { } from || from >= marketDate || _account.Positions.Count == 0)
        {
            return [];
        }

        IReadOnlyList<PositionAdjustment> changed;
        try
        {
            changed = _account.ApplyPriceAdjustments(_adjustments.Current.AsOf(marketDate), from);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogError(
                ex,
                "[VIRTUAL] Virtual positions NOT adjusted for {Date:yyyy-MM-dd}: the price adjustment table could not be used.",
                marketDate);
            return [];
        }

        var records = new List<VirtualAdjustmentRecord>();
        foreach (var adjustment in changed)
        {
            var days = adjustment.Applied.Select(a => new VirtualAdjustmentDay(a.Date, a.Factor, a.PreviousClose, a.BasePrice)).ToList();
            records.Add(new VirtualAdjustmentRecord(
                adjustment.Symbol,
                adjustment.QuantityBefore,
                adjustment.QuantityAfter,
                adjustment.AveragePriceBefore,
                adjustment.AveragePriceAfter,
                adjustment.CashInLieu,
                adjustment.Net,
                days));
            _logger.LogWarning(
                "[VIRTUAL] Virtual position adjusted for a factor day: {Symbol} {Days}: {Before} shares at {AverageBefore} became {After} shares at {AverageAfter}, " +
                "virtual cash for fractions of a share {Cash} (realized {Net}).",
                adjustment.Symbol,
                string.Join(", ", days.Select(d => $"{d.Date:yyyy-MM-dd} r={d.Factor.ToString(CultureInfo.InvariantCulture)}")),
                adjustment.QuantityBefore,
                Money(adjustment.AveragePriceBefore),
                adjustment.QuantityAfter,
                Money(adjustment.AveragePriceAfter),
                Money(adjustment.CashInLieu),
                Money(adjustment.Net));
        }

        return records;
    }

    /// <summary>The virtual account as the trading rule and RiskGuard see it while DryRun is on.</summary>
    public AccountBalance Balance()
    {
        lock (_lock)
        {
            RequireActive();
            EnsureLoaded();
            var now = _timeProvider.GetUtcNow();
            return _account?.BuildBalance(now)
                   ?? new AccountBalance(_options.InitialCash, _options.InitialCash, _options.InitialCash, 0m, 0m, [], now);
        }
    }

    /// <summary>
    /// Finished minute bars the loop took from the broker (each one once; after a
    /// restart the day's bars come again and only fill orders decided before them).
    /// Waiting orders fill on them, then they become the symbols' last prices.
    /// </summary>
    public void OnBars(IEnumerable<MinuteBar> bars)
    {
        ArgumentNullException.ThrowIfNull(bars);
        lock (_lock)
        {
            if (!IsActive)
            {
                return;
            }

            EnsureLoaded();
            if (_state is null || _account is null || _state.DayClosed)
            {
                return;
            }

            var changed = false;
            foreach (var minute in bars.Where(b => b.Date == _state.Day).GroupBy(b => b.Time).OrderBy(g => g.Key))
            {
                var current = new Dictionary<string, MinuteBar>(StringComparer.Ordinal);
                foreach (var bar in minute)
                {
                    current[bar.Symbol] = bar;
                }

                var outcomes = _account.FillOn(_state.Day, minute.Key, current);
                changed |= outcomes.Count > 0;
                Record(outcomes);
                foreach (var bar in current.Values)
                {
                    changed |= _account.QuantityOf(bar.Symbol) > 0;
                    _account.MarkBar(bar);
                }
            }

            if (changed)
            {
                Save();
            }
        }
    }

    /// <summary>
    /// An order DryRun did not send. It waits for the bar of its symbol that starts
    /// in the minute it was decided in (the bar after the one the rule decided on),
    /// or is refused the way a broker refuses a cash account's order.
    /// </summary>
    public VirtualSubmission Submit(OrderRequest request, OrderPurpose purpose, DateTimeOffset decidedAt)
    {
        ArgumentNullException.ThrowIfNull(request);
        lock (_lock)
        {
            RequireActive();
            EnsureLoaded();
            var local = TimeZoneInfo.ConvertTime(decidedAt, _zone).DateTime;
            var date = DateOnly.FromDateTime(local);
            var signalTime = new TimeOnly(local.Hour, local.Minute);
            var id = request.ClientOrderId ?? string.Empty;

            string? refusal;
            if (_state is null || _account is null || _state.Day != date || _state.DayClosed)
            {
                refusal = $"The virtual account is not open for {date:yyyy-MM-dd}.";
            }
            else
            {
                refusal = _account.Submit(
                    request, date, signalTime, out _, isFlatten: purpose == OrderPurpose.Flatten,
                    holding: request.Side == OrderSide.Buy ? request.Holding : HoldingStyle.SameDay,
                    recipe: request.Side == OrderSide.Buy ? request.Recipe : null);
            }

            if (_state is not null && _state.Day == date)
            {
                _state.Orders.Add(new VirtualOrderRecord(
                    id, request.Symbol, request.Side, request.Type, request.Quantity, request.Price, purpose, decidedAt, signalTime,
                    refusal is null ? "waiting" : "refused", refusal));
                Save();
            }

            if (refusal is null)
            {
                _logger.LogInformation(
                    "[VIRTUAL] Order {ClientOrderId} waits for a virtual fill on the {Symbol} bar of {Minute:HH\\:mm}: {Side} {Type} x{Quantity}.",
                    id, request.Symbol, signalTime, request.Side, request.Type, request.Quantity);
            }
            else
            {
                _logger.LogWarning("[VIRTUAL] Order {ClientOrderId} refused by the virtual account: {Reason}", id, refusal);
            }

            return new VirtualSubmission(refusal is null, refusal);
        }
    }

    /// <summary>The end-of-day flatten starts: the rule's waiting orders are cancelled (the flatten's own sells stay).</summary>
    public void CancelPendingForFlatten()
    {
        lock (_lock)
        {
            if (!IsActive)
            {
                return;
            }

            EnsureLoaded();
            if (_state is null || _account is null || _state.DayClosed)
            {
                return;
            }

            var now = TimeZoneInfo.ConvertTime(_timeProvider.GetUtcNow(), _zone).DateTime;
            var cancelled = _account.CancelPending(_state.Day, new TimeOnly(now.Hour, now.Minute), "Cancelled by the end-of-day flatten.", includeFlatten: false);
            if (cancelled.Count > 0)
            {
                Record(cancelled);
                Save();
            }
        }
    }

    /// <summary>
    /// Once the day is over (an earlier day, or today after the close): orders that
    /// did not fill lapse, what is still held is sold at its last close when the
    /// flatten is on (as the backtest does), and the day's result is logged and
    /// written. Returns the result, or <c>null</c> when there was nothing to close.
    /// </summary>
    public VirtualDayResult? CloseDayIfOver()
    {
        lock (_lock)
        {
            if (!IsActive)
            {
                return null;
            }

            EnsureLoaded();
            if (_state is null || _state.DayClosed)
            {
                return null;
            }

            var local = TimeZoneInfo.ConvertTime(_timeProvider.GetUtcNow(), _zone).DateTime;
            var today = DateOnly.FromDateTime(local);
            var over = _state.Day < today || (_state.Day == today && TimeOnly.FromDateTime(local) > _session.HoursOn(today).Close);
            return over ? CloseDayCore() : null;
        }
    }

    /// <inheritdoc />
    public bool RecipeInUse(DateOnly marketDate, Recipe recipe, TimeOnly barTime)
    {
        ArgumentNullException.ThrowIfNull(recipe);
        lock (_lock)
        {
            if (!IsActive)
            {
                return true; // nothing virtual is kept with DryRun off; nothing to tell
            }

            EnsureLoaded();
            if (_state is null || _state.DayClosed || _state.Day != marketDate)
            {
                return _state is not null && _state.Day > marketDate;
            }

            if (_state.Recipes.Any(r => r.Sha256 == recipe.Sha256))
            {
                return true;
            }

            _state.Recipes.Add(new VirtualRecipeRecord(
                recipe.Id, recipe.Sha256, recipe.RuleType, recipe.Numbers, recipe.ValidFrom, recipe.ValidTo, barTime));
            Save();
            _logger.LogInformation(
                "[VIRTUAL] Virtual day {Date:yyyy-MM-dd} is traded by recipe {Id} (sha256={Sha}) from the bar of {Time:HH:mm}; the day's virtual result names it.",
                marketDate, recipe.Id, recipe.Sha256[..12], barTime);
            return true;
        }
    }

    /// <summary>Path of the result file of <paramref name="marketDate"/>, or <c>null</c> without a records folder.</summary>
    public string? ResultPath(DateOnly marketDate) =>
        _directory is null ? null : Path.Combine(_directory, $"{ResultFilePrefix}{marketDate:yyyy-MM-dd}.json");

    /// <summary>Reads a result file written by this class.</summary>
    public static VirtualDayResult ReadResult(string path) =>
        JsonSerializer.Deserialize<VirtualDayResult>(File.ReadAllText(path, Utf8NoBom), JsonOptions)
        ?? throw new JsonException($"'{path}' holds no virtual day result.");

    private VirtualDayResult CloseDayCore()
    {
        var state = _state!;
        var account = _account!;
        // Only the same-day holdings are sold at the last close; a multi-day one is carried (docs/holding-period.md 6.1).
        // With nothing but same-day holdings this is the flatten it always was.
        Record(account.CloseDay(state.Day, _session.HoursOn(state.Day).Close, _session.FlattenBeforeClose, sameDayOnly: true));
        state.DayClosed = true;

        var multiDay = MultiDaySymbols(account);
        VirtualOvernightRecord? overnightRecord = null;
        if (multiDay.Count > 0)
        {
            var overnight = account.Positions.Where(p => multiDay.Contains(p.Symbol)).ToList();
            var exposure = overnight.Sum(p => (account.LastPriceOf(p.Symbol) ?? p.AveragePrice) * p.Quantity);
            overnightRecord = new VirtualOvernightRecord(
                overnight.Count, exposure, account.Equity == 0m ? 0m : decimal.Round(exposure / account.Equity * 100m, 2));
            _logger.LogInformation(
                "[VIRTUAL] Holding overnight: {Count} position(s), exposure={Exposure}% of equity ({Amount} won): [{Positions}]. Multi-day holdings are kept (docs/holding-period.md 6.1).",
                overnight.Count,
                account.Equity == 0m ? "0" : (exposure / account.Equity * 100m).ToString("0.#", CultureInfo.InvariantCulture),
                Money(exposure),
                Describe(overnight));
        }

        var orders = state.Orders;
        var fills = state.Fills;
        var result = new VirtualDayResult(
            Kind: ResultKind,
            SchemaVersion: SchemaVersion,
            Virtual: true,
            Date: state.Day,
            Recipes: state.Recipes.ToList(),
            InitialCash: account.InitialCash,
            StartEquity: state.StartEquity,
            EndEquity: account.Equity,
            EndCash: account.Cash + account.UnsettledProceeds,
            RealizedPnL: account.RealizedToday,
            Commission: fills.Sum(f => f.Commission),
            Tax: fills.Sum(f => f.Tax),
            SpreadSlippageCost: fills.Sum(f => f.SpreadSlippageCost),
            Orders: new VirtualOrderCounts(
                Submitted: orders.Count,
                Refused: orders.Count(o => o.Outcome == "refused"),
                Filled: orders.Count(o => o.Outcome == "filled"),
                Lapsed: orders.Count(o => o.Outcome == "lapsed")),
            OrderList: orders.ToList(),
            Fills: fills.ToList(),
            PositionsLeft: PositionRecords(account),
            Settings: new VirtualSettingsRecord(
                _options.Costs.CommissionRate,
                _options.Costs.SellTaxRate,
                _options.Costs.Rounding,
                _options.Fills.SpreadTicks,
                _options.Fills.SlippageTicks,
                _options.ProceedsUse,
                _session.EffectiveFlattenTime))
        {
            Overnight = overnightRecord
        };

        Save();
        var path = WriteResult(result);

        _logger.LogInformation(
            "[VIRTUAL] Virtual result {Date:yyyy-MM-dd} (not real trades): orders={Orders} (refused {Refused}, filled {Filled}, lapsed {Lapsed}), fills={Fills}, " +
            "realized net of costs={Realized}, commission={Commission}, tax={Tax}, end cash={Cash}, positions left=[{Positions}], file={File}",
            result.Date,
            result.Orders.Submitted,
            result.Orders.Refused,
            result.Orders.Filled,
            result.Orders.Lapsed,
            result.Fills.Count,
            Money(result.RealizedPnL),
            Money(result.Commission),
            Money(result.Tax),
            Money(result.EndCash),
            Describe(account.Positions),
            path ?? "(not written)");
        return result;
    }

    /// <summary>The positions left, with the holding fields of the multi-day ones (H9).</summary>
    private static List<VirtualPositionRecord> PositionRecords(SimulatedAccount account)
    {
        var balance = account.BuildBalance(DateTimeOffset.MinValue).Positions.ToDictionary(p => p.Symbol, StringComparer.Ordinal);
        return account.Positions.Select(p =>
        {
            var record = new VirtualPositionRecord(p.Symbol, p.Quantity, p.AveragePrice, account.LastPriceOf(p.Symbol));
            if (!balance.TryGetValue(p.Symbol, out var position) || position.Holding is not { } style || style == HoldingStyle.SameDay)
            {
                return record;
            }

            return record with
            {
                BoughtOn = position.BoughtOn,
                DaysHeld = position.DaysHeld,
                Holding = HoldingCatalog.NameOf(style),
                Recipe = position.Recipe,
                PreviousClose = position.PreviousClose,
                UnrealizedPnL = position.UnrealizedPnL,
                DaysWithoutBar = position.DaysWithoutBar
            };
        }).ToList();
    }

    private void Record(IEnumerable<SimulatedOutcome> outcomes)
    {
        var state = _state!;
        foreach (var outcome in outcomes)
        {
            var request = outcome.Order.Request;
            var id = request.ClientOrderId ?? $"virtual-close-{request.Symbol}";
            var index = state.Orders.FindIndex(o => o.ClientOrderId == id && o.Outcome == "waiting");
            if (outcome is SimulatedFill fill)
            {
                state.Fills.Add(new VirtualFillRecord(
                    id, request.Symbol, request.Side, request.Type, fill.Kind, fill.Time, fill.Order.SignalTime,
                    request.Quantity, fill.Quantity, fill.ReferencePrice, fill.Price, fill.Amount, fill.Commission, fill.Tax,
                    fill.SpreadSlippageCost, fill.CashAfter, fill.Sale?.Net));
                if (index >= 0)
                {
                    state.Orders[index] = state.Orders[index] with { Outcome = "filled" };
                }

                _logger.LogInformation(
                    "[VIRTUAL] Filled {ClientOrderId}: {Side} {Symbol} x{Quantity} at {Price} on the {Time:HH\\:mm} bar, commission {Commission}, tax {Tax}{Net}.",
                    id, request.Side, request.Symbol, fill.Quantity, Money(fill.Price), fill.Time, Money(fill.Commission), Money(fill.Tax),
                    fill.Sale is { } sale ? $", realized net {Money(sale.Net)}" : string.Empty);
            }
            else if (outcome is SimulatedLapse lapse)
            {
                if (index >= 0)
                {
                    state.Orders[index] = state.Orders[index] with { Outcome = "lapsed", Reason = lapse.Reason };
                }

                _logger.LogInformation("[VIRTUAL] Order {ClientOrderId} ended without a fill: {Reason}", id, lapse.Reason);
            }
        }
    }

    private void RequireActive()
    {
        if (!IsActive)
        {
            throw new InvalidOperationException("The virtual account is used only while DryRun is on.");
        }
    }

    private void EnsureLoaded()
    {
        if (_loaded || !IsActive)
        {
            return; // with DryRun off the virtual records are not even read
        }

        _loaded = true;
        if (!PrepareFolder())
        {
            return;
        }

        var path = Path.Combine(_directory!, StateFileName);
        if (!File.Exists(path))
        {
            return;
        }

        try
        {
            var file = JsonSerializer.Deserialize<StateFile>(File.ReadAllText(path, Utf8NoBom), JsonOptions)
                       ?? throw new JsonException("empty file");
            if (!file.Virtual || file.Account is null)
            {
                throw new JsonException("not a virtual account file");
            }

            _state = file;
            _account = new SimulatedAccount(file.Account, _options.Costs, _options.Fills, _options.ProceedsUse);
            if (_account.InitialCash != _options.InitialCash)
            {
                _logger.LogWarning(
                    "[VIRTUAL] VirtualTrading:InitialCash is {Configured} but the virtual account on record started with {Recorded}. The account on record is kept; " +
                    "move {Folder} away to start over with the configured amount.",
                    Money(_options.InitialCash), Money(_account.InitialCash), _directory);
            }

            _logger.LogInformation(
                "[VIRTUAL] Virtual account read back: day {Date:yyyy-MM-dd}, cash {Cash}, realized today {Realized}, positions [{Positions}], waiting orders {Pending}.",
                file.Day, Money(_account.Cash), Money(_account.RealizedToday), Describe(_account.Positions), _account.Pending.Count);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            // The file is left as it is for a person to look at; the account runs in memory.
            _problem = $"the virtual account in '{path}' could not be read ({ex.GetType().Name}: {ex.Message}). It is not overwritten.";
            _logger.LogError("[VIRTUAL] {Problem} A new virtual account is kept in memory only until this is fixed.", _problem);
        }
    }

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

        _folderReady = true;
        try
        {
            var full = Path.GetFullPath(_directory);
            var parent = Path.GetDirectoryName(full);
            if (parent is null || !Directory.Exists(parent))
            {
                _problem = $"the parent folder of '{_directory}' does not exist.";
            }
            else if (!Directory.Exists(full))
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
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            _problem = $"the folder '{_directory}' could not be used ({ex.GetType().Name}: {ex.Message}).";
        }

        if (_problem is not null)
        {
            _logger.LogWarning("[VIRTUAL] Virtual records are NOT kept on disk: {Problem} The virtual account is forgotten at a restart.", _problem);
        }

        return _problem is null;
    }

    private void Save()
    {
        if (_problem is not null || _directory is null || _state is null || _account is null)
        {
            return;
        }

        _state.Account = _account.ToState();
        try
        {
            WriteAtomically(Path.Combine(_directory, StateFileName), JsonSerializer.Serialize(_state, JsonOptions));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _problem = $"the virtual account could not be written ({ex.GetType().Name}: {ex.Message}).";
            _logger.LogError("[VIRTUAL] {Problem} It is kept in memory only from now on.", _problem);
        }
    }

    private string? WriteResult(VirtualDayResult result)
    {
        var path = ResultPath(result.Date);
        if (_problem is not null || path is null)
        {
            return null;
        }

        try
        {
            WriteAtomically(path, JsonSerializer.Serialize(result, JsonOptions));
            return path;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogError("[VIRTUAL] The virtual result of {Date:yyyy-MM-dd} could not be written: {Error}", result.Date, ex.Message);
            return null;
        }
    }

    /// <summary>Waits between attempts to rename the file into place; their sum bounds the retry (about a third of a second).</summary>
    internal static readonly TimeSpan[] MoveRetryDelays =
    [
        TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(40), TimeSpan.FromMilliseconds(80), TimeSpan.FromMilliseconds(160)
    ];

    internal static void WriteAtomically(string path, string content)
    {
        var temporary = path + ".tmp";
        using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            var bytes = Utf8NoBom.GetBytes(content);
            stream.Write(bytes);
            stream.Flush(flushToDisk: true);
        }

        // On Windows another process (a virus scanner, an indexer, an editor) may hold the
        // file for a moment, and the rename then fails. Try again a few times before giving up.
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                File.Move(temporary, path, overwrite: true);
                return;
            }
            catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && attempt < MoveRetryDelays.Length)
            {
                Thread.Sleep(MoveRetryDelays[attempt]);
            }
        }
    }

    private static string Money(decimal value) => value.ToString("0.##", CultureInfo.InvariantCulture);

    private static string Describe(IReadOnlyList<BookPosition> positions) =>
        positions.Count == 0 ? "none" : string.Join(", ", positions.Select(p => $"{p.Symbol} x{p.Quantity}"));

    private sealed class StateFile
    {
        public string Kind { get; set; } = "stonk-virtual-account";

        public int SchemaVersion { get; set; } = VirtualAccount.SchemaVersion;

        /// <summary>Always true: this file never describes the real account.</summary>
        public bool Virtual { get; set; } = true;

        public DateOnly Day { get; set; }

        public bool DayClosed { get; set; }

        public decimal StartEquity { get; set; }

        public SimulatedAccountState? Account { get; set; }

        public List<VirtualOrderRecord> Orders { get; set; } = [];

        public List<VirtualFillRecord> Fills { get; set; } = [];

        /// <summary>The recipes whose rule traded the day (absent in files from before schema version 2).</summary>
        public List<VirtualRecipeRecord> Recipes { get; set; } = [];

        /// <summary>Factor days applied when the day was opened. Missing in files written before H5.</summary>
        public List<VirtualAdjustmentRecord>? Adjustments { get; set; }

        /// <summary>Cash dividend events applied when the day was opened. Missing in files written before H6.</summary>
        public List<VirtualDividendRecord>? Dividends { get; set; }
    }
}
