using System.Globalization;
using Stonk.Backtest.Data;
using Stonk.Core.Interfaces;
using Stonk.Core.MarketData;
using Stonk.Core.Models;
using Stonk.Core.Risk;
using Stonk.Core.Strategies;

namespace Stonk.Backtest;

/// <summary>
/// Replays minute bars through a trading rule for a cash account.
///
/// Per trading day, per minute that has a bar, in this order:
///   1. orders placed earlier fill on this bar (at its open, moved against the order);
///   2. the bar closes and joins the history the rule may see;
///   3. from the flatten time on, the engine sells everything and stops calling the rule;
///   4. otherwise the rule is called once per watched symbol that has this bar, and
///      its signal goes through RiskGuard and the cash-account checks.
/// So a rule never sees a bar before it closed, and no order fills on the bar it
/// was decided on. docs/backtest.md spells out every assumption.
/// </summary>
public sealed class BacktestEngine
{
    private readonly IMinuteBarSource _source;
    private readonly IWatchlistSource _watchlist;
    private readonly BacktestSettings _settings;

    public BacktestEngine(IMinuteBarSource source, IWatchlistSource watchlist, BacktestSettings settings)
    {
        _source = source ?? throw new ArgumentNullException(nameof(source));
        _watchlist = watchlist ?? throw new ArgumentNullException(nameof(watchlist));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _settings.Validate();
    }

    public Task<BacktestResult> RunAsync(ITradingStrategy strategy, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(strategy);
        return new Run(_source, _watchlist, _settings, strategy).ExecuteAsync(cancellationToken);
    }

    private sealed class Holding
    {
        public int Quantity;

        /// <summary>Sum of fill amounts of the shares held (no commission).</summary>
        public decimal Cost;

        /// <summary>Buy commission paid for the shares held, not yet charged to a closed trade.</summary>
        public decimal BuyCommission;

        public decimal AveragePrice => Quantity == 0 ? 0m : Cost / Quantity;
    }

    private sealed record PendingOrder(
        long Sequence,
        OrderRequest Request,
        TimeOnly SignalTime,
        decimal ReservedCash,
        bool IsFlatten);

    private sealed class SessionAccumulator
    {
        public List<MinuteBar> Bars { get; } = [];

        public decimal High { get; set; }

        public decimal Low { get; set; }

        public long Volume { get; set; }

        public decimal? PreviousClose { get; init; }
    }

    private sealed class Run
    {
        private readonly IMinuteBarSource _source;
        private readonly IWatchlistSource _watchlist;
        private readonly BacktestSettings _settings;
        private readonly ITradingStrategy _strategy;
        private readonly CostModel _costs;
        private readonly SimulatedClock _clock = new();
        private readonly RiskGuard _riskGuard;
        private readonly TimeZoneInfo _zone;
        private readonly MarketSessionConfig _session;

        private readonly Dictionary<string, Holding> _holdings = new(StringComparer.Ordinal);
        private readonly Dictionary<string, decimal> _lastPrice = new(StringComparer.Ordinal);
        private readonly Dictionary<string, TimeOnly> _lastBarTimeToday = new(StringComparer.Ordinal);
        private readonly Dictionary<string, (DateOnly Date, decimal Close)> _lastCloseRead = new(StringComparer.Ordinal);
        private readonly List<PendingOrder> _pending = [];

        private readonly List<DayResult> _days = [];
        private readonly List<SignalRecord> _signals = [];
        private readonly List<FillRecord> _fills = [];
        private readonly List<ClosedTrade> _trades = [];
        private readonly List<RejectedOrder> _rejections = [];
        private readonly List<string> _notes = [];
        private readonly SortedSet<string> _dataSources = new(StringComparer.Ordinal);

        private decimal _cash;
        private decimal _unsettledProceeds;
        private decimal _minimumCash;
        private decimal _realizedToday;
        private long _sequence;

        public Run(IMinuteBarSource source, IWatchlistSource watchlist, BacktestSettings settings, ITradingStrategy strategy)
        {
            _source = source;
            _watchlist = watchlist;
            _settings = settings;
            _strategy = strategy;
            _costs = new CostModel(settings.Costs);
            _session = settings.Risk.MarketSession;
            _zone = MarketTimeZone.Resolve(_session.TimeZoneId);

            // The live worker's RiskGuard, on the simulated clock.
            _riskGuard = new RiskGuard(settings.Risk, _clock);
            _cash = settings.InitialCash;
            _minimumCash = settings.InitialCash;
        }

        public async Task<BacktestResult> ExecuteAsync(CancellationToken cancellationToken)
        {
            var allDates = _source.ListDates();
            var dates = allDates
                .Where(d => (_settings.From is null || d >= _settings.From) && (_settings.To is null || d <= _settings.To))
                .ToList();

            if (dates.Count == 0)
            {
                _notes.Add("기간 안에 시세가 있는 날이 없습니다.");
            }

            foreach (var date in dates)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var index = IndexOf(allDates, date);
                DateOnly? previousDate = index > 0 ? allDates[index - 1] : null;
                await RunDayAsync(date, previousDate, cancellationToken).ConfigureAwait(false);
            }

            return new BacktestResult(
                _strategy.Name,
                _settings,
                _watchlist.Describe(),
                _dataSources.ToList().AsReadOnly(),
                _days.AsReadOnly(),
                _signals.AsReadOnly(),
                _fills.AsReadOnly(),
                _trades.AsReadOnly(),
                _rejections.AsReadOnly(),
                _notes.AsReadOnly(),
                _minimumCash);
        }

        private async Task RunDayAsync(DateOnly date, DateOnly? previousDate, CancellationToken cancellationToken)
        {
            // Money from yesterday's sales is usable today under either proceeds rule.
            _cash += _unsettledProceeds;
            _unsettledProceeds = 0m;
            _realizedToday = 0m;
            _lastBarTimeToday.Clear();

            var startEquity = Equity();
            var fillsBefore = _fills.Count;
            var tradesBefore = _trades.Count;

            var selection = _watchlist.GetWatchlist(date, _source.ListSymbols(date));

            // Watched symbols, plus anything still held (it has to be priced and sold).
            var dayBars = new Dictionary<string, IReadOnlyList<MinuteBar>>(StringComparer.Ordinal);
            var sessions = new Dictionary<string, SessionAccumulator>(StringComparer.Ordinal);
            var held = _holdings.Where(h => h.Value.Quantity > 0).Select(h => h.Key).OrderBy(s => s, StringComparer.Ordinal);
            foreach (var symbol in selection.Symbols.Concat(held).Distinct(StringComparer.Ordinal))
            {
                // Look up yesterday's close first: loading today's file replaces the remembered close.
                var previousClose = previousDate is null ? null : LastCloseOn(previousDate.Value, symbol);
                var bars = LoadSessionBars(date, symbol);
                if (bars.Count == 0)
                {
                    continue;
                }

                dayBars[symbol] = bars;
                sessions[symbol] = new SessionAccumulator { PreviousClose = previousClose };
            }

            var watched = selection.Symbols.Where(dayBars.ContainsKey).ToList();
            var cursors = dayBars.Keys.ToDictionary(s => s, _ => 0, StringComparer.Ordinal);
            var timeline = dayBars.Values.SelectMany(b => b).Select(b => b.Time).Distinct().Order().ToList();
            var current = new Dictionary<string, MinuteBar>(StringComparer.Ordinal);
            var flattened = false;

            foreach (var minute in timeline)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var barOpen = MarketTimeZone.ToInstant(_zone, date, minute);
                var closeTime = minute.AddMinutes(1);

                current.Clear();
                foreach (var (symbol, bars) in dayBars)
                {
                    var cursor = cursors[symbol];
                    if (cursor < bars.Count && bars[cursor].Time == minute)
                    {
                        current[symbol] = bars[cursor];
                        cursors[symbol] = cursor + 1;
                    }
                }

                // 1. Orders decided on earlier bars fill on this bar.
                _clock.Set(barOpen);
                FillPendingOrders(date, minute, current);

                // 2. The bar closes: only now may a rule see it.
                _clock.Set(barOpen.AddMinutes(1));
                foreach (var (symbol, bar) in current)
                {
                    var session = sessions[symbol];
                    if (session.Bars.Count == 0)
                    {
                        session.High = bar.High;
                        session.Low = bar.Low;
                    }

                    session.Bars.Add(bar);
                    session.High = Math.Max(session.High, bar.High);
                    session.Low = Math.Min(session.Low, bar.Low);
                    session.Volume += bar.Volume;
                    _lastPrice[symbol] = bar.Close;
                    _lastBarTimeToday[symbol] = bar.Time;
                }

                // 3. End-of-day flatten.
                if (!flattened && _settings.FlattenAt is { } flattenAt && closeTime >= flattenAt)
                {
                    Flatten(date, closeTime);
                    flattened = true;
                }

                if (flattened)
                {
                    continue;
                }

                // 4. The rule, once per watched symbol that has this bar. One balance
                // snapshot for the whole minute, like the live loop's one per cycle.
                var balance = BuildBalance();
                foreach (var symbol in watched)
                {
                    if (!current.ContainsKey(symbol))
                    {
                        continue;
                    }

                    var session = sessions[symbol];
                    var summary = new SessionSummary(
                        session.Bars[0].Open,
                        session.High,
                        session.Low,
                        session.Volume,
                        session.PreviousClose);
                    // A frozen view: the bars closed so far and, even if the rule keeps it, never more.
                    var visibleBars = new BarPrefixView(session.Bars, session.Bars.Count);
                    var context = StrategyContextFactory.Create(visibleBars, summary, balance, _zone);

                    var signal = await _strategy.EvaluateAsync(context, cancellationToken).ConfigureAwait(false);
                    if (signal is null)
                    {
                        continue;
                    }

                    _signals.Add(new SignalRecord(
                        date, closeTime, symbol, signal.Symbol, signal.Side, signal.OrderType,
                        signal.Quantity, signal.LimitPrice, signal.Reason));

                    SubmitSignalOrder(signal.ToOrderRequest(), context.LastPrice, balance, date, closeTime);
                }
            }

            CloseDay(date);

            if (_cash < 0m)
            {
                throw new InvalidOperationException(
                    $"Backtest engine error: cash went below zero on {date:yyyy-MM-dd} ({_cash}).");
            }

            var endEquity = Equity();
            var dayFills = _fills.Skip(fillsBefore).ToList();
            _days.Add(new DayResult(
                Date: date,
                StartEquity: startEquity,
                EndEquity: endEquity,
                NetPnL: endEquity - startEquity,
                ReturnRate: startEquity == 0m ? 0m : (endEquity - startEquity) / startEquity,
                CumulativeReturnRate: endEquity / _settings.InitialCash - 1m,
                FillCount: dayFills.Count,
                ClosedTradeCount: _trades.Count - tradesBefore,
                TradedAmount: dayFills.Sum(f => f.Amount),
                Commission: dayFills.Sum(f => f.Commission),
                Tax: dayFills.Sum(f => f.Tax),
                SpreadSlippageCost: dayFills.Sum(f => f.SpreadSlippageCost),
                EndCash: _cash + _unsettledProceeds,
                OpenPositions: _holdings.Count(h => h.Value.Quantity > 0),
                WatchedSymbols: selection.Symbols.Count,
                WatchedSymbolsWithData: watched.Count,
                WatchlistOrigin: selection.Origin));
        }

        private IReadOnlyList<MinuteBar> LoadSessionBars(DateOnly date, string symbol)
        {
            var content = _source.TryRead(date, symbol);
            if (content is null)
            {
                return [];
            }

            _dataSources.Add(content.Source);
            if (content.Bars.Count > 0)
            {
                _lastCloseRead[symbol] = (date, content.Bars[^1].Close);
            }

            if (content.HadIncompleteLastLine)
            {
                _notes.Add($"{date:yyyy-MM-dd} {symbol}: 파일 끝의 덜 쓰인 줄 하나를 버렸습니다.");
            }

            // Only the regular session. A bar stamped at the close time is kept
            // (the closing auction print); RiskGuard refuses any order decided on it.
            var bars = content.Bars
                .Where(b => b.Time >= _session.MarketOpenTime && b.Time <= _session.MarketCloseTime)
                .ToList();
            if (bars.Count != content.Bars.Count)
            {
                _notes.Add(
                    $"{date:yyyy-MM-dd} {symbol}: 정규장 시간 밖의 봉 {content.Bars.Count - bars.Count}개를 쓰지 않았습니다.");
            }

            return bars;
        }

        /// <summary>The symbol's last close on <paramref name="date"/>, or <c>null</c> when it has no bars that day.</summary>
        private decimal? LastCloseOn(DateOnly date, string symbol)
        {
            // Usually the day was just run and its file is not read again.
            if (_lastCloseRead.TryGetValue(symbol, out var known) && known.Date == date)
            {
                return known.Close;
            }

            var content = _source.TryRead(date, symbol);
            return content is { Bars.Count: > 0 } ? content.Bars[^1].Close : null;
        }

        private void SubmitSignalOrder(
            OrderRequest request,
            decimal riskReferencePrice,
            AccountBalance balance,
            DateOnly date,
            TimeOnly closeTime)
        {
            // Same call, same arguments as the live loop. The simulated account always
            // knows its realized profit and loss, so the fallback never applies here.
            var risk = _riskGuard.EvaluateOrder(request, riskReferencePrice, balance.RealizedPnL ?? 0m, balance.UnrealizedPnL);
            if (!risk.IsAllowed)
            {
                Reject(date, closeTime, request, RejectionStage.RiskGuard, risk.RejectionReason ?? "Rejected by RiskGuard.");
                return;
            }

            // The live loop records the submission whatever the broker answers.
            _riskGuard.RecordOrderSubmission(request.Symbol, request.Side);

            // What a broker does for a cash account.
            if (!_lastPrice.TryGetValue(request.Symbol, out var lastPrice))
            {
                Reject(date, closeTime, request, RejectionStage.Submission, "No price is known for this symbol.");
                return;
            }

            if (request.Type == OrderType.Limit && !KrxTickSize.IsAligned(request.Price))
            {
                Reject(date, closeTime, request, RejectionStage.Submission,
                    $"Limit price {Format(request.Price)} is not on the KRX tick grid.");
                return;
            }

            var reserved = 0m;
            if (request.Side == OrderSide.Sell)
            {
                var heldQuantity = _holdings.TryGetValue(request.Symbol, out var holding) ? holding.Quantity : 0;
                var alreadySelling = _pending
                    .Where(p => p.Request.Side == OrderSide.Sell && p.Request.Symbol == request.Symbol)
                    .Sum(p => p.Request.Quantity);
                if (request.Quantity > heldQuantity - alreadySelling)
                {
                    Reject(date, closeTime, request, RejectionStage.Submission,
                        $"Sell quantity {request.Quantity} exceeds the {heldQuantity - alreadySelling} shares free to sell (no short selling).");
                    return;
                }
            }
            else
            {
                var estimatePrice = request.Type == OrderType.Limit ? request.Price : lastPrice;
                reserved = _costs.BuyCost(estimatePrice, request.Quantity);
                var orderable = OrderableCash();
                if (reserved > orderable)
                {
                    Reject(date, closeTime, request, RejectionStage.Submission,
                        $"Estimated cost {Format(reserved)} exceeds orderable cash {Format(orderable)}.");
                    return;
                }
            }

            _pending.Add(new PendingOrder(++_sequence, request, closeTime, reserved, IsFlatten: false));
        }

        private void FillPendingOrders(DateOnly date, TimeOnly minute, Dictionary<string, MinuteBar> current)
        {
            if (_pending.Count == 0)
            {
                return;
            }

            foreach (var order in _pending.ToList())
            {
                if (!current.TryGetValue(order.Request.Symbol, out var bar))
                {
                    continue; // waits for the symbol's next bar
                }

                _pending.Remove(order);
                var price = FillPrice(order.Request, bar, out var crossedAtOpen);
                if (price is null)
                {
                    Reject(date, minute, order.Request, RejectionStage.Expired,
                        $"Limit {Format(order.Request.Price)} was not traded through on the next bar; the order lapsed.");
                    continue;
                }

                var kind = order.IsFlatten ? FillKind.Flatten : FillKind.Signal;
                var spreadReference = crossedAtOpen ? bar.Open : price.Value;
                Execute(order, date, minute, bar.Open, spreadReference, price.Value, kind, bar.Volume);
            }
        }

        /// <summary>
        /// The price an order gets on the bar after its signal, or <c>null</c> when a
        /// limit order does not fill.
        /// Market: the bar's open moved against the order by the configured ticks.
        /// Limit: when the open is already at or through the limit, as a market order
        /// but never worse than the limit; otherwise at the limit, and only when the
        /// bar traded strictly through it (a touch is not counted as a fill).
        /// </summary>
        private decimal? FillPrice(OrderRequest request, MinuteBar bar, out bool crossedAtOpen)
        {
            var ticks = _settings.Fills.AdverseTicks;
            var isBuy = request.Side == OrderSide.Buy;
            var marketable = isBuy ? KrxTickSize.StepUp(bar.Open, ticks) : KrxTickSize.StepDown(bar.Open, ticks);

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

        private void Execute(
            PendingOrder order,
            DateOnly date,
            TimeOnly time,
            decimal referencePrice,
            decimal spreadReference,
            decimal price,
            FillKind kind,
            long barVolume)
        {
            var request = order.Request;
            var holding = GetHolding(request.Symbol);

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
                    Reject(date, time, request, RejectionStage.Fill,
                        $"Cash {Format(_cash)} does not pay for one share at {Format(price)}.");
                    return;
                }

                var amount = price * quantity;
                var commission = _costs.Commission(amount);
                _cash -= amount + commission;
                _minimumCash = Math.Min(_minimumCash, _cash);

                holding.Quantity += quantity;
                holding.Cost += amount;
                holding.BuyCommission += commission;

                _fills.Add(new FillRecord(
                    date, time, order.SignalTime, request.Symbol, request.Side, request.Type, kind,
                    request.Quantity, quantity, referencePrice, price, amount, commission, 0m,
                    Math.Abs(price - spreadReference) * quantity, _cash, barVolume, request.Reason ?? string.Empty));
                return;
            }

            var sellQuantity = Math.Min(request.Quantity, holding.Quantity);
            if (sellQuantity <= 0)
            {
                Reject(date, time, request, RejectionStage.Fill, "Nothing is held to sell.");
                return;
            }

            var sellAmount = price * sellQuantity;
            var sellCommission = _costs.Commission(sellAmount);
            var tax = _costs.SellTax(sellAmount);

            // Average cost: the sold shares take their share of the cost and of the buy commission.
            var sellsAll = sellQuantity == holding.Quantity;
            var costOut = sellsAll ? holding.Cost : holding.Cost * sellQuantity / holding.Quantity;
            var buyCommissionOut = sellsAll ? holding.BuyCommission : holding.BuyCommission * sellQuantity / holding.Quantity;
            var averageBuyPrice = holding.AveragePrice;

            holding.Quantity -= sellQuantity;
            holding.Cost -= costOut;
            holding.BuyCommission -= buyCommissionOut;

            var proceeds = sellAmount - sellCommission - tax;
            if (_settings.ProceedsUse == SaleProceedsUse.SameDay)
            {
                _cash += proceeds;
            }
            else
            {
                _unsettledProceeds += proceeds;
            }

            var gross = sellAmount - costOut;
            var net = gross - buyCommissionOut - sellCommission - tax;
            _realizedToday += net;

            _fills.Add(new FillRecord(
                date, time, order.SignalTime, request.Symbol, request.Side, request.Type, kind,
                request.Quantity, sellQuantity, referencePrice, price, sellAmount, sellCommission, tax,
                Math.Abs(price - spreadReference) * sellQuantity, _cash, barVolume, request.Reason ?? string.Empty));
            _trades.Add(new ClosedTrade(
                date, time, request.Symbol, sellQuantity, averageBuyPrice, price,
                gross, buyCommissionOut, sellCommission, tax, net));
        }

        /// <summary>From the flatten time on: cancel what is open and sell everything held.</summary>
        private void Flatten(DateOnly date, TimeOnly closeTime)
        {
            foreach (var order in _pending)
            {
                Reject(date, closeTime, order.Request, RejectionStage.Expired, "Cancelled by the end-of-day flatten.");
            }

            _pending.Clear();
            foreach (var (symbol, holding) in _holdings.OrderBy(h => h.Key, StringComparer.Ordinal))
            {
                if (holding.Quantity > 0)
                {
                    _pending.Add(new PendingOrder(
                        ++_sequence,
                        new OrderRequest(symbol, OrderSide.Sell, OrderType.Market, holding.Quantity, Reason: "End-of-day flatten"),
                        closeTime,
                        ReservedCash: 0m,
                        IsFlatten: true));
                }
            }
        }

        private void CloseDay(DateOnly date)
        {
            var close = _session.MarketCloseTime;
            foreach (var order in _pending.ToList())
            {
                if (!order.IsFlatten)
                {
                    Reject(date, close, order.Request, RejectionStage.Expired,
                        "No later bar for the symbol on this day; the order lapsed.");
                }
            }

            _pending.Clear();

            if (_settings.FlattenAt is null)
            {
                return;
            }

            // Flatten is on, so nothing may stay overnight. A symbol with no bar after
            // the flatten time is sold at its last close, moved against the sale.
            foreach (var (symbol, holding) in _holdings.OrderBy(h => h.Key, StringComparer.Ordinal))
            {
                if (holding.Quantity <= 0)
                {
                    continue;
                }

                var reference = _lastPrice[symbol];
                var price = KrxTickSize.StepDown(reference, _settings.Fills.AdverseTicks);
                var time = _lastBarTimeToday.TryGetValue(symbol, out var lastBarTime) ? lastBarTime : close;
                var order = new PendingOrder(
                    ++_sequence,
                    new OrderRequest(symbol, OrderSide.Sell, OrderType.Market, holding.Quantity, Reason: "End-of-day flatten (no later bar)"),
                    time.AddMinutes(1),
                    ReservedCash: 0m,
                    IsFlatten: true);
                Execute(order, date, time, reference, reference, price, FillKind.FlattenAtLastClose, barVolume: 0);
            }
        }

        private AccountBalance BuildBalance()
        {
            var positions = new List<Position>();
            var unrealized = 0m;
            foreach (var (symbol, holding) in _holdings.OrderBy(h => h.Key, StringComparer.Ordinal))
            {
                if (holding.Quantity <= 0)
                {
                    continue;
                }

                var price = _lastPrice[symbol];
                var average = holding.AveragePrice;
                var pnl = (price - average) * holding.Quantity;
                unrealized += pnl;
                positions.Add(new Position(
                    Symbol: symbol,
                    Name: string.Empty,
                    Quantity: holding.Quantity,
                    AveragePurchasePrice: average,
                    CurrentPrice: price,
                    EvaluationAmount: price * holding.Quantity,
                    UnrealizedPnL: pnl,
                    ProfitRate: average == 0m ? 0m : (price / average - 1m) * 100m));
            }

            return new AccountBalance(
                TotalCash: _cash + _unsettledProceeds,
                OrderableCash: OrderableCash(),
                TotalEvaluationAmount: Equity(),
                RealizedPnL: _realizedToday,
                UnrealizedPnL: unrealized,
                Positions: positions.AsReadOnly(),
                RetrievedAt: _clock.GetUtcNow());
        }

        /// <summary>Cash not already set aside for buy orders that have not filled yet.</summary>
        private decimal OrderableCash() => Math.Max(0m, _cash - _pending.Sum(p => p.ReservedCash));

        private decimal Equity() =>
            _cash + _unsettledProceeds + _holdings.Sum(h => h.Value.Quantity * _lastPrice.GetValueOrDefault(h.Key));

        private Holding GetHolding(string symbol)
        {
            if (!_holdings.TryGetValue(symbol, out var holding))
            {
                holding = new Holding();
                _holdings[symbol] = holding;
            }

            return holding;
        }

        private void Reject(DateOnly date, TimeOnly time, OrderRequest request, RejectionStage stage, string reason) =>
            _rejections.Add(new RejectedOrder(
                date, time, request.Symbol, request.Side, request.Type, request.Quantity, request.Price, stage, reason));

        private static int IndexOf(IReadOnlyList<DateOnly> dates, DateOnly date)
        {
            for (var i = 0; i < dates.Count; i++)
            {
                if (dates[i] == date)
                {
                    return i;
                }
            }

            return -1;
        }

        private static string Format(decimal value) => value.ToString("0.####", CultureInfo.InvariantCulture);
    }
}
