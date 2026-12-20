using System.Globalization;
using Stonk.Core.MarketData;
using Stonk.Core.Models;

namespace Stonk.Core.Trading.Simulation;

/// <summary>How a simulated order came to fill.</summary>
public enum SimulatedFillKind
{
    /// <summary>An order filled on the bar after its decision.</summary>
    Signal = 0,

    /// <summary>An end-of-day sell, filled on the bar after the flatten time.</summary>
    Flatten = 1,

    /// <summary>
    /// An end-of-day sell when the symbol had no later bar that day: filled at the
    /// day's last close, moved against the order by the configured ticks.
    /// </summary>
    FlattenAtLastClose = 2
}

/// <summary>Why a simulated order ended without a fill.</summary>
public enum SimulatedLapseKind
{
    /// <summary>Never filled: limit not traded through, no later bar, or cancelled by the flatten.</summary>
    Expired = 0,

    /// <summary>Its bar came, but the account could not pay for one share at the fill price.</summary>
    Unfillable = 1
}

/// <summary>An order waiting in a <see cref="SimulatedAccount"/> for its fill bar.</summary>
/// <param name="Date">Trading day of the order. It can fill on that day only.</param>
/// <param name="SignalTime">
/// Market time from which a bar may fill it: the close of the bar it was decided on.
/// A bar that started before this never fills it.
/// </param>
/// <param name="ReservedCash">Cash set aside for a buy until it fills or lapses.</param>
public sealed record SimulatedOrder(
    long Sequence,
    OrderRequest Request,
    DateOnly Date,
    TimeOnly SignalTime,
    decimal ReservedCash,
    bool IsFlatten)
{
    /// <summary>A buy's holding style: the holding it opens gets it (<see cref="HoldingStyle.SameDay"/> for every rule today).</summary>
    public HoldingStyle Holding { get; init; }

    /// <summary>A format 3 recipe's buy: that recipe's SHA-256, which the holding it opens keeps (docs/holding-period.md 6.2).</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Recipe { get; init; }
}

/// <summary>Something that happened to a <see cref="SimulatedOrder"/>.</summary>
/// <param name="Time">Start of the bar it happened on (or the time it was cancelled).</param>
public abstract record SimulatedOutcome(SimulatedOrder Order, DateOnly Date, TimeOnly Time);

/// <summary>One simulated execution.</summary>
/// <param name="ReferencePrice">The open of the fill bar (or the last close for <see cref="SimulatedFillKind.FlattenAtLastClose"/>).</param>
/// <param name="SpreadSlippageCost">|Price - reference| x Quantity for orders that crossed at the open; zero for a limit filled at its limit.</param>
/// <param name="CashAfter">Cash usable today after the fill.</param>
/// <param name="Sale">For a sell: what it realized. <c>null</c> for a buy.</param>
public sealed record SimulatedFill(
    SimulatedOrder Order,
    DateOnly Date,
    TimeOnly Time,
    SimulatedFillKind Kind,
    int Quantity,
    decimal ReferencePrice,
    decimal Price,
    decimal Amount,
    decimal Commission,
    decimal Tax,
    decimal SpreadSlippageCost,
    decimal CashAfter,
    long BarVolume,
    PositionSale? Sale) : SimulatedOutcome(Order, Date, Time);

/// <summary>A simulated order that ended without a fill.</summary>
public sealed record SimulatedLapse(
    SimulatedOrder Order,
    DateOnly Date,
    TimeOnly Time,
    SimulatedLapseKind Kind,
    string Reason) : SimulatedOutcome(Order, Date, Time);

/// <summary>A cash dividend earned by holding shares into an ex-dividend day, waiting for its pay date (docs/holding-period.md 5.6).</summary>
/// <param name="Symbol">6-character KRX stock code.</param>
/// <param name="ExDate">The ex-dividend trading day.</param>
/// <param name="PayDate">The calendar date the net cash becomes usable (stated pay date, or <c>ExDate + 30 days</c>; never before <paramref name="RecognizedOn"/>).</param>
/// <param name="RecognizedOn">First morning the dividend is known without look-ahead (<c>ExDate</c>, or <c>DisclosedDate + 1 day</c> when disclosed after ex-date).</param>
/// <param name="Quantity">Eligible shares held into the ex-dividend day.</param>
/// <param name="DividendPerShare">Gross cash dividend per share in won.</param>
/// <param name="GrossAmount"><c>Quantity × DividendPerShare</c>.</param>
/// <param name="Tax">Withholding tax (default 15.4%).</param>
/// <param name="NetAmount"><c>GrossAmount − Tax</c>: added to equity from <paramref name="RecognizedOn"/> and to cash from <paramref name="PayDate"/>.</param>
/// <param name="DisclosedAfterExDate">True when the dividend was first disclosed after <paramref name="ExDate"/> (깜깜이 배당).</param>
public sealed record PendingDividend(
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

/// <summary>What <see cref="SimulatedAccount.ApplyCashDividends"/> recorded on one trading morning.</summary>
/// <param name="Accrued">Dividends whose ex-dividend date fell in the interval (some may not be recognized yet if disclosed after ex-date).</param>
/// <param name="Recognized">Dividends that became visible in equity on this morning.</param>
/// <param name="Paid">Dividends whose payment date arrived on or before this morning and moved into spendable cash.</param>
public sealed record CashDividendDayResult(
    IReadOnlyList<PendingDividend> Accrued,
    IReadOnlyList<PendingDividend> Recognized,
    IReadOnlyList<PendingDividend> Paid);

/// <summary>Everything a <see cref="SimulatedAccount"/> holds, to save it and load it back.</summary>
public sealed record SimulatedAccountState
{
    public decimal InitialCash { get; init; }

    public decimal Cash { get; init; }

    public decimal UnsettledProceeds { get; init; }

    public decimal RealizedToday { get; init; }

    public decimal MinimumCash { get; init; }

    public long Sequence { get; init; }

    public List<BookPosition> Positions { get; init; } = [];

    /// <summary>When and how each position was bought. Missing in files written before H5: unknown buy dates, same-day.</summary>
    public List<HoldingInfo> Holdings { get; init; } = [];

    public List<SimulatedOrder> Pending { get; init; } = [];

    public Dictionary<string, decimal> LastPrices { get; init; } = [];

    public Dictionary<string, TimeOnly> LastBarTimesToday { get; init; } = [];

    /// <summary>The last trading day cash dividends were evaluated on (H6). Missing in files written before H6.</summary>
    public DateOnly? DividendDay { get; init; }

    /// <summary>Cash dividends earned on ex-dividend days and not yet paid into cash (H6). Missing in files written before H6.</summary>
    public List<PendingDividend> PendingDividends { get; init; } = [];

    /// <summary>
    /// The multi-day holdings carried into the current day, by symbol (H9). Left out when there are none, so an account
    /// with same-day holdings only is saved as before H9.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, CarriedHolding>? Carried { get; init; }

    /// <summary>What today's sales of carried multi-day shares realized before today (H9). Left out when 0.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public decimal RealizedBeforeToday { get; init; }
}

/// <summary>
/// A multi-day holding carried into the current day (docs/holding-period.md 6.3, 6.5, H9).
/// </summary>
/// <param name="PreviousClose">Its last price when the day was opened (yesterday's close), adjusted for a factor day.</param>
/// <param name="ReferenceCost">
/// What the shares held count from for today's profit and loss: the carried shares at <paramref name="PreviousClose"/>,
/// plus what today's buys cost, less the sold shares' proportional part (as <see cref="BookPosition.Cost"/> is kept).
/// </param>
/// <param name="DaysHeld">Trading days held (the buy day is 0), counted in the days the account was opened.</param>
/// <param name="DaysWithoutBar">Trading days in a row up to yesterday on which it had no minute bar (a halt), 0 when it traded.</param>
/// <param name="ReferenceCommission">
/// The buy commission of today's buys of it, less the sold shares' part: a buy commission paid before today is not
/// today's loss when the shares are sold.
/// </param>
public sealed record CarriedHolding(decimal PreviousClose, decimal ReferenceCost, int DaysHeld, int DaysWithoutBar, decimal ReferenceCommission = 0m);

/// <summary>
/// A cash account that fills orders against minute bars. The backtest engine and
/// the live worker's virtual fills (DryRun) both use this one class, so an order
/// fills at the same price, with the same costs, in both:
///
///   - an order fills on the first bar of its symbol that starts at or after the
///     close of the bar it was decided on, at that bar's open moved against the
///     order by the configured ticks (a limit order: see <see cref="FillPrice"/>);
///   - commission on buys and sells, tax on sells, rounded per order (<see cref="CostModel"/>);
///   - never more cash than there is (a gap up shrinks a buy), never a share that
///     is not held, no margin, no short selling;
///   - an order that has not filled by the end of its day lapses.
///
/// Positions and realized profit and loss are kept by <see cref="PositionBook"/>,
/// the class the live order records use too. It is not thread-safe.
/// </summary>
public sealed class SimulatedAccount
{
    private readonly CostModel _costs;
    private readonly FillSettings _fills;
    private readonly SaleProceedsUse _proceedsUse;
    private readonly PositionBook _book;
    private readonly List<SimulatedOrder> _pending;
    private readonly List<PendingDividend> _pendingDividends;
    private readonly Dictionary<string, decimal> _lastPrice;
    private readonly Dictionary<string, TimeOnly> _lastBarTimeToday;

    private decimal _cash;
    private decimal _unsettledProceeds;
    private decimal _realizedToday;
    private decimal _minimumCash;
    private long _sequence;
    private DateOnly? _dividendDay;

    // The multi-day holdings carried into the day, and what today's sales of carried shares realized before today (H9).
    private readonly Dictionary<string, CarriedHolding> _carried;
    private decimal _realizedBeforeToday;

    public SimulatedAccount(decimal initialCash, CostSettings costs, FillSettings fills, SaleProceedsUse proceedsUse)
        : this(new SimulatedAccountState { InitialCash = initialCash, Cash = initialCash, MinimumCash = initialCash }, costs, fills, proceedsUse)
    {
    }

    /// <summary>An account as it was saved by <see cref="ToState"/>.</summary>
    public SimulatedAccount(SimulatedAccountState state, CostSettings costs, FillSettings fills, SaleProceedsUse proceedsUse)
    {
        ArgumentNullException.ThrowIfNull(state);
        _costs = new CostModel(costs ?? throw new ArgumentNullException(nameof(costs)));
        _fills = fills ?? throw new ArgumentNullException(nameof(fills));
        _proceedsUse = proceedsUse;

        InitialCash = state.InitialCash;
        _cash = state.Cash;
        _unsettledProceeds = state.UnsettledProceeds;
        _realizedToday = state.RealizedToday;
        _minimumCash = state.MinimumCash;
        _sequence = state.Sequence;
        _dividendDay = state.DividendDay;
        _book = new PositionBook(state.Positions ?? [], state.Holdings);
        _pending = [.. state.Pending ?? []];
        _pendingDividends = [.. state.PendingDividends ?? []];
        _lastPrice = new Dictionary<string, decimal>(state.LastPrices ?? [], StringComparer.Ordinal);
        _lastBarTimeToday = new Dictionary<string, TimeOnly>(state.LastBarTimesToday ?? [], StringComparer.Ordinal);
        _carried = new Dictionary<string, CarriedHolding>(state.Carried ?? [], StringComparer.Ordinal);
        _realizedBeforeToday = state.RealizedBeforeToday;
    }

    public decimal InitialCash { get; }

    /// <summary>Cash usable now (sale proceeds held back under <see cref="SaleProceedsUse.NextTradingDay"/> are not in it).</summary>
    public decimal Cash => _cash;

    /// <summary>Proceeds of today's sales that may be used from the next trading day.</summary>
    public decimal UnsettledProceeds => _unsettledProceeds;

    /// <summary>Net profit or loss realized since <see cref="StartDay"/>, after costs.</summary>
    public decimal RealizedToday => _realizedToday;

    /// <summary>The lowest cash ever seen after a buy.</summary>
    public decimal MinimumCash => _minimumCash;

    public CostModel Costs => _costs;

    public IReadOnlyList<BookPosition> Positions => _book.Positions;

    /// <summary>When and how each position was bought, ordered by symbol.</summary>
    public IReadOnlyList<HoldingInfo> Holdings => _book.Holdings;

    public IReadOnlyList<SimulatedOrder> Pending => _pending.ToList();

    /// <summary>Recognized cash dividends earned on ex-dividend days and waiting for their payment date.</summary>
    public IReadOnlyList<PendingDividend> PendingDividends =>
        _dividendDay is { } day
            ? _pendingDividends.Where(d => d.RecognizedOn <= day).ToList()
            : [];

    /// <summary>Total net cash dividends recognized in equity but not yet paid into spendable cash.</summary>
    public decimal ReceivableDividends =>
        _dividendDay is { } day
            ? _pendingDividends.Where(d => d.RecognizedOn <= day).Sum(d => d.NetAmount)
            : 0m;

    public int QuantityOf(string symbol) => _book.QuantityOf(symbol);

    public decimal? LastPriceOf(string symbol) => _lastPrice.TryGetValue(symbol, out var price) ? price : null;

    /// <summary>Cash not already set aside for buy orders that have not filled yet.</summary>
    public decimal OrderableCash => Math.Max(0m, _cash - _pending.Sum(p => p.ReservedCash));

    /// <summary>Cash plus recognized dividend receivables plus the holdings at their last known price.</summary>
    public decimal Equity =>
        _cash + _unsettledProceeds + ReceivableDividends
        + _book.Positions.Sum(p => p.Quantity * _lastPrice.GetValueOrDefault(p.Symbol, p.AveragePrice));

    public SimulatedAccountState ToState() => new()
    {
        InitialCash = InitialCash,
        Cash = _cash,
        UnsettledProceeds = _unsettledProceeds,
        RealizedToday = _realizedToday,
        MinimumCash = _minimumCash,
        Sequence = _sequence,
        Positions = [.. _book.Positions],
        Holdings = [.. _book.Holdings],
        Pending = [.. _pending],
        LastPrices = new Dictionary<string, decimal>(_lastPrice, StringComparer.Ordinal),
        LastBarTimesToday = new Dictionary<string, TimeOnly>(_lastBarTimeToday, StringComparer.Ordinal),
        DividendDay = _dividendDay,
        PendingDividends = [.. _pendingDividends],
        Carried = _carried.Count == 0 ? null : new Dictionary<string, CarriedHolding>(_carried, StringComparer.Ordinal),
        RealizedBeforeToday = _realizedBeforeToday
    };

    /// <summary>The multi-day holdings carried into the current day, by symbol (H9). Empty with same-day holdings only.</summary>
    public IReadOnlyDictionary<string, CarriedHolding> Carried => _carried;

    /// <summary>
    /// The part of <see cref="RealizedToday"/> plus the holdings' unrealized profit and loss that was earned before today:
    /// the carried multi-day shares up to yesterday's close (docs/holding-period.md 6.3, H9). 0 with same-day holdings only.
    /// </summary>
    public decimal PnLBeforeToday
    {
        get
        {
            if (_carried.Count == 0)
            {
                return _realizedBeforeToday;
            }

            var value = _realizedBeforeToday;
            foreach (var position in _book.Positions)
            {
                if (_carried.TryGetValue(position.Symbol, out var carried))
                {
                    value += carried.ReferenceCost - position.Cost;
                }
            }

            return value;
        }
    }

    /// <summary>A new trading day: yesterday's sale proceeds become usable, today's realized profit and loss starts at zero.</summary>
    /// <remarks>
    /// Each multi-day holding is carried into the day at its last price (yesterday's close): today's profit and loss
    /// counts it from there, its days held go up by one, and a day it had no bar is counted (docs/holding-period.md 6.3,
    /// 6.4, H9). A same-day holding is not carried that way: it still counts from its purchase price, as always.
    /// </remarks>
    public void StartDay()
    {
        _cash += _unsettledProceeds;
        _unsettledProceeds = 0m;
        _realizedToday = 0m;
        _realizedBeforeToday = 0m;

        var known = new Dictionary<string, CarriedHolding>(_carried, StringComparer.Ordinal);
        _carried.Clear();
        foreach (var position in _book.Positions)
        {
            if (IsSameDay(position.Symbol))
            {
                continue;
            }

            var price = _lastPrice.TryGetValue(position.Symbol, out var last) ? last : position.AveragePrice;
            var traded = _lastBarTimeToday.ContainsKey(position.Symbol);
            known.TryGetValue(position.Symbol, out var before);
            _carried[position.Symbol] = new CarriedHolding(
                price,
                _lastPrice.ContainsKey(position.Symbol) ? price * position.Quantity : position.Cost,
                (before?.DaysHeld ?? 0) + 1,
                traded ? 0 : (before?.DaysWithoutBar ?? 0) + 1);
        }

        _lastBarTimeToday.Clear();
    }

    /// <summary>
    /// Accrues cash dividends for positions carried over ex-dividend days in (<paramref name="since"/>, <see cref="PriceAdjustmentView.Day"/>]
    /// and settles any recognized dividends whose payment date has arrived into spendable cash (docs/holding-period.md 5.6):
    /// net amount = <c>quantity × cash_dividend − withholding_tax(15.4%)</c>, added to equity from <c>RecognizedOn</c>
    /// (<c>ex_date</c>, or <c>disclosed_date + 1 day</c> when disclosed after ex-date) and to spendable cash from
    /// <c>pay_date</c> (or <c>ex_date + 30 days</c> when unknown, never before <c>RecognizedOn</c>).
    /// Call on each new trading day BEFORE <see cref="ApplyPriceAdjustments"/> so simultaneous split + cash-dividend days
    /// use the pre-split eligible share count, and even when no positions are currently held so previously earned dividends settle.
    /// </summary>
    public CashDividendDayResult ApplyCashDividends(PriceAdjustmentView view, DateOnly? since)
    {
        ArgumentNullException.ThrowIfNull(view);
        var today = view.Day;
        var previousDividendDay = _dividendDay;
        _dividendDay = today;

        var accrued = new List<PendingDividend>();
        var recognized = new List<PendingDividend>();
        var paid = new List<PendingDividend>();

        if (since is { } from && from < today && _book.Positions.Count > 0)
        {
            foreach (var position in _book.Positions)
            {
                var eligibleShares = position.Quantity;
                foreach (var row in view.Since(position.Symbol, from))
                {
                    if (row.HasCashDividend && eligibleShares > 0
                        && !_pendingDividends.Any(d => d.Symbol == position.Symbol && d.ExDate == row.Date))
                    {
                        var recognizedOn = row.RecognizedOn;
                        var payDate = row.EffectivePayDate < recognizedOn ? recognizedOn : row.EffectivePayDate;
                        var gross = eligibleShares * row.CashDividend!.Value;
                        var tax = _costs.DividendTax(gross);
                        var net = Math.Max(0m, gross - tax);
                        var entry = new PendingDividend(
                            position.Symbol,
                            row.Date,
                            payDate,
                            recognizedOn,
                            eligibleShares,
                            row.CashDividend.Value,
                            gross,
                            tax,
                            net,
                            row.IsDisclosedAfterExDate);
                        _pendingDividends.Add(entry);
                        accrued.Add(entry);
                        if (entry.RecognizedOn <= today)
                        {
                            recognized.Add(entry);
                        }
                    }

                    if (row.HasPriceFactor)
                    {
                        eligibleShares = (int)Math.Floor(eligibleShares * row.SharesPerShare);
                    }
                }
            }
        }

        // Check previously accrued late-disclosed dividends that become recognized today, and settle any due for payment.
        for (var i = _pendingDividends.Count - 1; i >= 0; i--)
        {
            var entry = _pendingDividends[i];
            if (entry.RecognizedOn <= today
                && !accrued.Contains(entry)
                && (previousDividendDay is null || entry.RecognizedOn > previousDividendDay.Value))
            {
                recognized.Add(entry);
            }

            if (entry.RecognizedOn <= today && entry.PayDate <= today)
            {
                _pendingDividends.RemoveAt(i);
                _cash += entry.NetAmount;
                paid.Add(entry);
            }
        }

        paid.Reverse();
        return new CashDividendDayResult(accrued, recognized, paid);
    }

    /// <summary>
    /// Carries the positions over the factor days after <paramref name="since"/> up to the morning of
    /// <see cref="PriceAdjustmentView.Day"/> (docs/holding-period.md 5.3, 6.5): quantity ÷ r, average price × r, the
    /// fractions of a share paid out in cash at the base price (usable at once, realized today). The last known price
    /// is adjusted the same way, so the holdings are worth the same before and after. Call it after
    /// <see cref="StartDay"/>, once per new day, with the day the account was last on.
    /// </summary>
    public IReadOnlyList<PositionAdjustment> ApplyPriceAdjustments(PriceAdjustmentView view, DateOnly since)
    {
        ArgumentNullException.ThrowIfNull(view);
        var changed = _book.ApplyAdjustments(view, since);
        foreach (var adjustment in changed)
        {
            _cash += adjustment.CashInLieu;
            _realizedToday += adjustment.Net;
            var hasLast = _lastPrice.TryGetValue(adjustment.Symbol, out var last);
            if (hasLast)
            {
                // With the exact price ratios, as the average price: a holding is worth the same before and after.
                foreach (var day in adjustment.Applied)
                {
                    last = last * day.BasePrice / day.PreviousClose;
                }

                _lastPrice[adjustment.Symbol] = last;
            }

            // A carried multi-day holding counts from yesterday's close on the new basis; what the fractions of a share
            // realized against yesterday's close rather than the purchase price is the part earned before today (H9).
            if (_carried.TryGetValue(adjustment.Symbol, out var carried))
            {
                var costAfter = _book.Positions.FirstOrDefault(p => p.Symbol == adjustment.Symbol)?.Cost ?? 0m;
                var referenceAfter = hasLast ? last * adjustment.QuantityAfter : costAfter;
                _realizedBeforeToday += carried.ReferenceCost - referenceAfter - adjustment.CostOut - adjustment.BuyCommissionOut;
                if (adjustment.QuantityAfter == 0)
                {
                    _carried.Remove(adjustment.Symbol);
                }
                else
                {
                    _carried[adjustment.Symbol] = carried with { PreviousClose = hasLast ? last : adjustment.AveragePriceAfter, ReferenceCost = referenceAfter };
                }
            }
        }

        return changed;
    }

    /// <summary>A bar has closed: its close is now the symbol's last price.</summary>
    public void MarkBar(MinuteBar bar)
    {
        ArgumentNullException.ThrowIfNull(bar);
        _lastPrice[bar.Symbol] = bar.Close;
        _lastBarTimeToday[bar.Symbol] = bar.Time;
    }

    /// <summary>
    /// What a broker does with a cash account's order: refuses a limit off the tick
    /// grid, a sell of shares that are not free to sell, a buy the orderable cash
    /// does not pay for (estimated at the limit, or at the last close for a market
    /// order). Otherwise the order waits for its fill bar.
    /// </summary>
    /// <returns>The reason it was refused, or <c>null</c> when it was accepted.</returns>
    /// <param name="holding">A buy's holding style (<see cref="HoldingStyle.SameDay"/> for every rule but a format 3 recipe's).</param>
    /// <param name="recipe">A format 3 recipe's buy: that recipe's SHA-256 (<see cref="HoldingInfo.Recipe"/>).</param>
    public string? Submit(
        OrderRequest request,
        DateOnly date,
        TimeOnly signalTime,
        out SimulatedOrder? order,
        bool isFlatten = false,
        HoldingStyle holding = HoldingStyle.SameDay,
        string? recipe = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        order = null;
        if (request.Quantity <= 0)
        {
            return $"Quantity {request.Quantity} is not a positive number of shares.";
        }

        if (!_lastPrice.TryGetValue(request.Symbol, out var lastPrice))
        {
            return "No price is known for this symbol.";
        }

        if (request.Type == OrderType.Limit && !KrxTickSize.IsAligned(request.Price))
        {
            return $"Limit price {Format(request.Price)} is not on the KRX tick grid.";
        }

        var reserved = 0m;
        if (request.Side == OrderSide.Sell)
        {
            var heldQuantity = _book.QuantityOf(request.Symbol);
            var alreadySelling = _pending
                .Where(p => p.Request.Side == OrderSide.Sell && p.Request.Symbol == request.Symbol)
                .Sum(p => p.Request.Quantity);
            if (request.Quantity > heldQuantity - alreadySelling)
            {
                return $"Sell quantity {request.Quantity} exceeds the {heldQuantity - alreadySelling} shares free to sell (no short selling).";
            }
        }
        else
        {
            var estimatePrice = request.Type == OrderType.Limit ? request.Price : lastPrice;
            reserved = _costs.BuyCost(estimatePrice, request.Quantity);
            var orderable = OrderableCash;
            if (reserved > orderable)
            {
                return $"Estimated cost {Format(reserved)} exceeds orderable cash {Format(orderable)}.";
            }
        }

        order = new SimulatedOrder(++_sequence, request, date, signalTime, reserved, isFlatten) { Holding = holding, Recipe = recipe };
        _pending.Add(order);
        return null;
    }

    /// <summary>
    /// Fills the waiting orders whose symbol has a bar in <paramref name="current"/>
    /// (bars that all start at <paramref name="minute"/>), oldest order first. Call
    /// it before the bars are marked with <see cref="MarkBar"/>.
    /// </summary>
    public IReadOnlyList<SimulatedOutcome> FillOn(DateOnly date, TimeOnly minute, IReadOnlyDictionary<string, MinuteBar> current)
    {
        ArgumentNullException.ThrowIfNull(current);
        if (_pending.Count == 0)
        {
            return [];
        }

        var outcomes = new List<SimulatedOutcome>();
        foreach (var order in _pending.ToList())
        {
            if (order.Date != date || minute < order.SignalTime || !current.TryGetValue(order.Request.Symbol, out var bar))
            {
                continue; // waits for the symbol's next bar
            }

            _pending.Remove(order);
            var price = FillPrice(order.Request, bar, _fills.AdverseTicks, out var crossedAtOpen);
            if (price is null)
            {
                outcomes.Add(new SimulatedLapse(order, date, minute, SimulatedLapseKind.Expired,
                    $"Limit {Format(order.Request.Price)} was not traded through on the next bar; the order lapsed."));
                continue;
            }

            var kind = order.IsFlatten ? SimulatedFillKind.Flatten : SimulatedFillKind.Signal;
            var spreadReference = crossedAtOpen ? bar.Open : price.Value;
            outcomes.Add(Execute(order, date, minute, bar.Open, spreadReference, price.Value, kind, bar.Volume));
        }

        return outcomes;
    }

    /// <summary>Cancels every waiting order (the end-of-day flatten starts with this).</summary>
    public IReadOnlyList<SimulatedLapse> CancelPending(DateOnly date, TimeOnly time, string reason, bool includeFlatten = true)
    {
        var cancelled = _pending.Where(o => includeFlatten || !o.IsFlatten).ToList();
        foreach (var order in cancelled)
        {
            _pending.Remove(order);
        }

        return cancelled.Select(o => new SimulatedLapse(o, date, time, SimulatedLapseKind.Expired, reason)).ToList();
    }

    /// <summary>A market sell of everything held, waiting for the bar after <paramref name="signalTime"/>.</summary>
    /// <param name="sameDayOnly">
    /// Sell only the holdings bought same-day (docs/holding-period.md 6.1, 7.1): a holding of a multi-day style is carried
    /// over night. Off by default: everything is sold, as before.
    /// </param>
    public IReadOnlyList<SimulatedOrder> AddFlattenOrders(DateOnly date, TimeOnly signalTime, bool sameDayOnly = false)
    {
        var added = new List<SimulatedOrder>();
        foreach (var position in _book.Positions)
        {
            if (sameDayOnly && !IsSameDay(position.Symbol))
            {
                continue;
            }

            var order = new SimulatedOrder(
                ++_sequence,
                new OrderRequest(position.Symbol, OrderSide.Sell, OrderType.Market, position.Quantity, Reason: "End-of-day flatten"),
                date,
                signalTime,
                ReservedCash: 0m,
                IsFlatten: true);
            _pending.Add(order);
            added.Add(order);
        }

        return added;
    }

    /// <summary>
    /// The end of a trading day: orders that have not filled lapse, and when
    /// <paramref name="flatten"/> is on, whatever is still held is sold at the
    /// day's last close moved against the sale (the symbol had no bar after the
    /// flatten time).
    /// </summary>
    /// <param name="sameDayOnly">With <paramref name="flatten"/>, sell only the same-day holdings (see <see cref="AddFlattenOrders"/>).</param>
    public IReadOnlyList<SimulatedOutcome> CloseDay(DateOnly date, TimeOnly marketClose, bool flatten, bool sameDayOnly = false)
    {
        var outcomes = new List<SimulatedOutcome>();
        foreach (var order in _pending.Where(o => !o.IsFlatten))
        {
            outcomes.Add(new SimulatedLapse(order, date, marketClose, SimulatedLapseKind.Expired,
                "No later bar for the symbol on this day; the order lapsed."));
        }

        _pending.Clear();
        if (!flatten)
        {
            return outcomes;
        }

        foreach (var holding in _book.Positions.ToList())
        {
            var symbol = holding.Symbol;
            if (sameDayOnly && !IsSameDay(symbol))
            {
                continue;
            }

            var reference = _lastPrice.TryGetValue(symbol, out var last) ? last : holding.AveragePrice;
            var price = KrxTickSize.StepDown(reference, _fills.AdverseTicks);
            var time = _lastBarTimeToday.TryGetValue(symbol, out var lastBarTime) ? lastBarTime : marketClose;
            var order = new SimulatedOrder(
                ++_sequence,
                new OrderRequest(symbol, OrderSide.Sell, OrderType.Market, holding.Quantity, Reason: "End-of-day flatten (no later bar)"),
                date,
                time.AddMinutes(1),
                ReservedCash: 0m,
                IsFlatten: true);
            outcomes.Add(Execute(order, date, time, reference, reference, price, SimulatedFillKind.FlattenAtLastClose, barVolume: 0));
        }

        return outcomes;
    }

    /// <summary>
    /// What the holdings would bring if all were sold now (docs/holding-period.md 8.2, 청산 가치): cash, unsettled
    /// proceeds and recognized dividends, plus each holding at its last price moved <paramref name="adverseTicks"/> ticks
    /// down the KRX grid, less the sell commission and tax. With nothing held it is the equity.
    /// </summary>
    public decimal LiquidationValue(int adverseTicks)
    {
        var value = _cash + _unsettledProceeds + ReceivableDividends;
        foreach (var position in _book.Positions)
        {
            var reference = _lastPrice.GetValueOrDefault(position.Symbol, position.AveragePrice);
            var price = KrxTickSize.StepDown(reference, adverseTicks);
            var amount = price * position.Quantity;
            value += amount - _costs.Commission(amount) - _costs.SellTax(amount);
        }

        return value;
    }

    /// <summary>The holding style of the holding in <paramref name="symbol"/>, or <c>null</c> when nothing is held.</summary>
    public HoldingStyle? HoldingStyleOf(string symbol) => _book.QuantityOf(symbol) > 0 ? _book.HoldingOf(symbol)?.Style ?? HoldingStyle.SameDay : null;

    private bool IsSameDay(string symbol) => (_book.HoldingOf(symbol)?.Style ?? HoldingStyle.SameDay) == HoldingStyle.SameDay;

    /// <summary>The account as a rule sees it: cash, holdings at their last price, today's realized profit and loss.</summary>
    public AccountBalance BuildBalance(DateTimeOffset retrievedAt)
    {
        var positions = new List<Position>();
        var unrealized = 0m;
        foreach (var holding in _book.Positions)
        {
            var symbol = holding.Symbol;
            var average = holding.AveragePrice;
            var price = _lastPrice.TryGetValue(symbol, out var last) ? last : average;
            var pnl = (price - average) * holding.Quantity;
            unrealized += pnl;
            var bought = _book.HoldingOf(symbol);
            _carried.TryGetValue(symbol, out var carried);
            positions.Add(new Position(
                Symbol: symbol,
                Name: string.Empty,
                Quantity: holding.Quantity,
                AveragePurchasePrice: average,
                CurrentPrice: price,
                EvaluationAmount: price * holding.Quantity,
                UnrealizedPnL: pnl,
                ProfitRate: average == 0m ? 0m : (price / average - 1m) * 100m)
            {
                BoughtOn = bought?.BoughtOn,
                Holding = bought?.Style,
                Recipe = bought?.Recipe,
                PreviousClose = carried?.PreviousClose,
                DaysHeld = carried?.DaysHeld ?? (bought is { Style: not HoldingStyle.SameDay } ? 0 : null),
                DaysWithoutBar = carried?.DaysWithoutBar
            });
        }

        return new AccountBalance(
            TotalCash: _cash + _unsettledProceeds,
            OrderableCash: OrderableCash,
            TotalEvaluationAmount: Equity,
            RealizedPnL: _realizedToday,
            UnrealizedPnL: unrealized,
            Positions: positions.AsReadOnly(),
            RetrievedAt: retrievedAt)
        {
            PnLBeforeToday = PnLBeforeToday,
            PendingBuys = PendingBuys()
        };
    }

    /// <summary>The buys waiting for a fill (amount: the cash set aside), or <c>null</c> when there are none (H9).</summary>
    public IReadOnlyList<PendingBuy>? PendingBuys()
    {
        List<PendingBuy>? buys = null;
        foreach (var order in _pending)
        {
            if (order.Request.Side == OrderSide.Buy && !order.IsFlatten)
            {
                (buys ??= []).Add(new PendingBuy(order.Request.Symbol, order.ReservedCash, order.Holding));
            }
        }

        return buys;
    }

    /// <summary>
    /// The price an order gets on the bar after its decision, or <c>null</c> when a
    /// limit order does not fill.
    /// Market: the bar's open moved against the order by <paramref name="adverseTicks"/>.
    /// Limit: when the open is already at or through the limit, as a market order
    /// but never worse than the limit; otherwise at the limit, and only when the
    /// bar traded strictly through it (a touch is not counted as a fill).
    /// </summary>
    public static decimal? FillPrice(OrderRequest request, MinuteBar bar, int adverseTicks, out bool crossedAtOpen)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(bar);
        var isBuy = request.Side == OrderSide.Buy;
        var marketable = isBuy ? KrxTickSize.StepUp(bar.Open, adverseTicks) : KrxTickSize.StepDown(bar.Open, adverseTicks);

        if (request.Type == OrderType.Market)
        {
            crossedAtOpen = true;
            return marketable;
        }

        var limit = request.Price;
        if (isBuy ? bar.Open <= limit : bar.Open >= limit)
        {
            crossedAtOpen = true;
            return isBuy ? Math.Min(limit, marketable) : Math.Max(limit, marketable);
        }

        crossedAtOpen = false;
        return (isBuy ? bar.Low < limit : bar.High > limit) ? limit : null;
    }

    private SimulatedOutcome Execute(
        SimulatedOrder order,
        DateOnly date,
        TimeOnly time,
        decimal referencePrice,
        decimal spreadReference,
        decimal price,
        SimulatedFillKind kind,
        long barVolume)
    {
        var request = order.Request;

        if (request.Side == OrderSide.Buy)
        {
            // Never spend cash that is not there: a gap up shrinks the order.
            var quantity = request.Quantity;
            if (_costs.BuyCost(price, quantity) > _cash)
            {
                quantity = _costs.MaxAffordableQuantity(_cash, price);
            }

            if (quantity <= 0)
            {
                return new SimulatedLapse(order, date, time, SimulatedLapseKind.Unfillable,
                    $"Cash {Format(_cash)} does not pay for one share at {Format(price)}.");
            }

            var amount = price * quantity;
            var commission = _costs.Commission(amount);
            _cash -= amount + commission;
            _minimumCash = Math.Min(_minimumCash, _cash);
            _book.ApplyBuy(request.Symbol, quantity, amount, commission, date, order.Holding, order.Recipe);
            if (_carried.TryGetValue(request.Symbol, out var carriedBought))
            {
                _carried[request.Symbol] = carriedBought with
                {
                    ReferenceCost = carriedBought.ReferenceCost + amount,
                    ReferenceCommission = carriedBought.ReferenceCommission + commission
                };
            }

            return new SimulatedFill(order, date, time, kind, quantity, referencePrice, price, amount, commission, 0m,
                Math.Abs(price - spreadReference) * quantity, _cash, barVolume, Sale: null);
        }

        var sellQuantity = Math.Min(request.Quantity, _book.QuantityOf(request.Symbol));
        if (sellQuantity <= 0)
        {
            return new SimulatedLapse(order, date, time, SimulatedLapseKind.Unfillable, "Nothing is held to sell.");
        }

        var sellAmount = price * sellQuantity;
        var sellCommission = _costs.Commission(sellAmount);
        var tax = _costs.SellTax(sellAmount);

        // Average cost: the sold shares take their share of the cost and of the buy commission.
        var heldBefore = _book.QuantityOf(request.Symbol);
        var sale = _book.ApplySell(request.Symbol, sellQuantity, sellAmount, sellCommission, tax);
        if (_carried.TryGetValue(request.Symbol, out var carriedSold))
        {
            // The sold shares take their part of the day's reference cost as they take their part of the cost; the
            // difference of the two is what the sale realized before today (H9).
            var sellsAll = sellQuantity == heldBefore;
            var referenceOut = sellsAll ? carriedSold.ReferenceCost : carriedSold.ReferenceCost * sellQuantity / heldBefore;
            var commissionOut = sellsAll ? carriedSold.ReferenceCommission : carriedSold.ReferenceCommission * sellQuantity / heldBefore;
            _realizedBeforeToday += referenceOut - sale.CostOut + commissionOut - sale.BuyCommissionOut;
            if (sellsAll)
            {
                _carried.Remove(request.Symbol);
            }
            else
            {
                _carried[request.Symbol] = carriedSold with
                {
                    ReferenceCost = carriedSold.ReferenceCost - referenceOut,
                    ReferenceCommission = carriedSold.ReferenceCommission - commissionOut
                };
            }
        }

        var proceeds = sellAmount - sellCommission - tax;
        if (_proceedsUse == SaleProceedsUse.SameDay)
        {
            _cash += proceeds;
        }
        else
        {
            _unsettledProceeds += proceeds;
        }

        _realizedToday += sale.Net;

        return new SimulatedFill(order, date, time, kind, sellQuantity, referencePrice, price, sellAmount, sellCommission, tax,
            Math.Abs(price - spreadReference) * sellQuantity, _cash, barVolume, sale);
    }

    private static string Format(decimal value) => value.ToString("0.####", CultureInfo.InvariantCulture);
}
