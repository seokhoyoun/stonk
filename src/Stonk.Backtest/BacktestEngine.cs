using System.Globalization;
using System.Runtime.CompilerServices;
using Stonk.Backtest.Data;
using Stonk.Backtest.LongHistory;
using Stonk.Backtest.Search;
using Stonk.Core.Interfaces;
using Stonk.Core.MarketData;
using Stonk.Core.Models;
using Stonk.Core.Risk;
using Stonk.Core.Strategies;
using Stonk.Core.Trading;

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
    private readonly DailyBarHistory? _dailyBars;
    private readonly PriceAdjustments? _adjustments;
    private readonly SearchDelistings? _delistings;

    /// <param name="dailyBars">Daily bars a rule sees in its context (docs/holding-period.md H5), or <c>null</c> for none.</param>
    /// <param name="adjustments">
    /// The price adjustment table: a position carried over a factor day is adjusted before the day starts (quantity ÷ r,
    /// average price × r, fractions of a share paid out in cash), and daily bars are adjusted to each morning.
    /// <c>null</c> for none: nothing is adjusted, as before.
    /// </param>
    /// <param name="delistings">
    /// The search's delisting rule (docs/daily-base-search.md D4): a delisted holding's liquidation value is 0 from the
    /// trading day after its last bar. Only the valuation reads it: the orders, cash and slots are the same without it.
    /// <c>null</c>, or no delisted symbol in it: every value is as before.
    /// </param>
    public BacktestEngine(
        IMinuteBarSource source,
        IWatchlistSource watchlist,
        BacktestSettings settings,
        DailyBarHistory? dailyBars = null,
        PriceAdjustments? adjustments = null,
        SearchDelistings? delistings = null)
    {
        _source = source ?? throw new ArgumentNullException(nameof(source));
        _watchlist = watchlist ?? throw new ArgumentNullException(nameof(watchlist));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _settings.Validate();
        _dailyBars = dailyBars;
        _adjustments = adjustments;
        _delistings = delistings is { Delisted.Count: > 0 } ? delistings : null;
    }

    public Task<BacktestResult> RunAsync(ITradingStrategy strategy, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(strategy);
        return new Run(_source, _watchlist, _settings, strategy, _dailyBars, _adjustments, _delistings).ExecuteAsync(cancellationToken);
    }

    // Bars and timelines that only depend on the data, made once and shared by every run
    // (and thread) that reads the same files: a search runs thousands of backtests on them.
    // Keyed by the file content the source hands out, so they go when the source goes.
    private static readonly ConditionalWeakTable<MinuteBarFileContent, RegularBars> RegularSessionCache = new();
    private static readonly ConditionalWeakTable<IReadOnlyList<MinuteBar>, DayTimeline> TimelineCache = new();
    private static readonly IReadOnlyList<Position> NoPositions = new List<Position>().AsReadOnly();

    private sealed record RegularBars(TimeOnly Open, TimeOnly Close, IReadOnlyList<MinuteBar> Bars);

    private sealed record DayTimeline(IReadOnlyList<MinuteBar>[] Days, IReadOnlyList<TimeOnly> Minutes);

    /// <summary>
    /// The file's bars in the regular session of its day (a bar stamped at the close time is kept:
    /// the closing auction print). With the ordinary 09:00~15:30 configured, a day of
    /// <see cref="KrxSessionDays"/> that closes late keeps its bars to its own close (a CSAT day to
    /// 16:30). A late open does not narrow it: a real file has no bar before it, and the daily
    /// skeleton's bars stay where they were. Not to be changed: the list is shared.
    /// </summary>
    internal static IReadOnlyList<MinuteBar> RegularSession(MinuteBarFileContent content, MarketSessionConfig session)
    {
        var open = session.MarketOpenTime;
        var close = DayClose(content.Date, session);
        if (RegularSessionCache.TryGetValue(content, out var known) && known.Open == open && known.Close == close)
        {
            return known.Bars;
        }

        var all = content.Bars;
        var kept = 0;
        foreach (var bar in all)
        {
            if (bar.Time >= open && bar.Time <= close)
            {
                kept++;
            }
        }

        IReadOnlyList<MinuteBar> bars;
        if (kept == all.Count)
        {
            bars = all;
        }
        else
        {
            var list = new List<MinuteBar>(kept);
            foreach (var bar in all)
            {
                if (bar.Time >= open && bar.Time <= close)
                {
                    list.Add(bar);
                }
            }

            bars = list.AsReadOnly();
        }

        RegularSessionCache.AddOrUpdate(content, new RegularBars(open, close, bars));
        return bars;
    }

    /// <summary>The close of <paramref name="date"/>'s regular session: the configured one, or a later one of <see cref="KrxSessionDays"/> (a CSAT day's 16:30).</summary>
    internal static TimeOnly DayClose(DateOnly date, MarketSessionConfig session)
    {
        var close = KrxSessionDays.ForConfigured(date, session.MarketOpenTime, session.MarketCloseTime).Close;
        return close > session.MarketCloseTime ? close : session.MarketCloseTime;
    }

    /// <summary>Every minute that has a bar in one of <paramref name="days"/>, in order, once each. Not to be changed: the list is shared.</summary>
    private static IReadOnlyList<TimeOnly> Timeline(IReadOnlyList<MinuteBar>[] days)
    {
        if (days.Length == 0)
        {
            return [];
        }

        if (TimelineCache.TryGetValue(days[0], out var known) && known.Days.AsSpan().SequenceEqual(days))
        {
            return known.Minutes;
        }

        var minutes = days.SelectMany(b => b).Select(b => b.Time).Distinct().Order().ToList().AsReadOnly();
        TimelineCache.AddOrUpdate(days[0], new DayTimeline(days, minutes));
        return minutes;
    }

    /// <summary>
    /// <see cref="SimulatedAccount.BuildBalance"/> of an account that holds nothing, worked out
    /// the same way to the last decimal place, without listing and sorting the empty holdings.
    /// Only for an account with no holdings (tests compare the two).
    /// </summary>
    public static AccountBalance BalanceWithoutHoldings(SimulatedAccount account, DateTimeOffset retrievedAt)
    {
        ArgumentNullException.ThrowIfNull(account);
        var cash = account.Cash + account.UnsettledProceeds;
        return new AccountBalance(
            TotalCash: cash,
            OrderableCash: account.OrderableCash,
            TotalEvaluationAmount: cash + account.ReceivableDividends,
            RealizedPnL: account.RealizedToday,
            UnrealizedPnL: 0m,
            Positions: NoPositions,
            RetrievedAt: retrievedAt)
        {
            PnLBeforeToday = account.PnLBeforeToday,
            PendingBuys = account.PendingBuys()
        };
    }

    private sealed class SessionAccumulator(int capacity)
    {
        public List<MinuteBar> Bars { get; } = new(capacity);

        public decimal High { get; set; }

        public decimal Low { get; set; }

        public long Volume { get; set; }

        public decimal? PreviousClose { get; init; }

        public PreviousCloseBasis PreviousCloseBasis { get; init; }
    }

    private sealed class Run
    {
        private readonly IMinuteBarSource _source;
        private readonly IFastSkeletonSource? _fastSkeleton;
        private readonly IWatchlistSource _watchlist;
        private readonly BacktestSettings _settings;
        private readonly ITradingStrategy _strategy;
        private readonly SimulatedClock _clock = new();
        private readonly RiskGuard _riskGuard;
        private readonly TimeZoneInfo _zone;
        private readonly MarketSessionConfig _session;
        private readonly IndexedDailyBars? _indexedDaily;
        private readonly PriceAdjustments? _adjustments;
        private readonly SearchDelistings? _delistings;
        private readonly BasePriceBook _basePrices;
        private readonly PreviousCloseTally _previousCloses = new();
        private DateOnly? _lastRunDate;

        // Cash, positions, waiting orders, fills and costs: the same class the live
        // worker's virtual fills use (DryRun), so an order fills the same way in both.
        private readonly SimulatedAccount _account;
        private readonly Dictionary<string, (DateOnly Date, decimal Close)> _lastCloseRead = new(StringComparer.Ordinal);

        private readonly List<DayResult> _days = [];
        private readonly List<SignalRecord> _signals = [];
        private readonly List<FillRecord> _fills = [];
        private readonly List<ClosedTrade> _trades = [];
        private readonly List<RejectedOrder> _rejections = [];
        private readonly List<CashDividendEvent> _dividends = [];
        private readonly List<HoldingInterval> _intervals = [];
        private readonly Dictionary<string, int> _openInterval = new(StringComparer.Ordinal);
        private readonly List<DateOnly> _runDates = [];

        // Shares and price each holding was carried into today with, until its first bar of the day (7.2).
        private readonly Dictionary<string, (int Quantity, decimal Price)> _carried = new(StringComparer.Ordinal);
        private decimal _gapToday;
        private decimal _dividendsToday;
        private readonly List<string> _notes = [];
        private readonly SortedSet<string> _dataSources = new(StringComparer.Ordinal);

        // A rule that can say "no signal" for a symbol not held without a context (the search's).
        private readonly IFlatScreen? _screen;

        // A rule that can say "no signal" for a symbol it holds without a context (the search's, multi-day holdings).
        private readonly IHeldScreen? _heldScreen;

        // Whether anything is held; null after a fill until asked again. Holdings change only by fills.
        private bool? _holding;

        public Run(
            IMinuteBarSource source,
            IWatchlistSource watchlist,
            BacktestSettings settings,
            ITradingStrategy strategy,
            DailyBarHistory? dailyBars,
            PriceAdjustments? adjustments,
            SearchDelistings? delistings)
        {
            _delistings = delistings;
            _indexedDaily = dailyBars is null ? null : IndexedDailyBars.For(dailyBars);
            _adjustments = adjustments;
            _basePrices = BasePriceBook.FromTable(adjustments);
            _source = source;
            _fastSkeleton = FastSkeletonHelper.TryUnwrap(source);
            _watchlist = watchlist;
            _settings = settings;
            _strategy = strategy;
            _screen = strategy as IFlatScreen;
            _heldScreen = strategy as IHeldScreen;
            _session = settings.Risk.MarketSession;
            _zone = MarketTimeZone.Resolve(_session.TimeZoneId);

            // The live worker's RiskGuard, on the simulated clock.
            _riskGuard = new RiskGuard(settings.Risk, _clock);
            _account = new SimulatedAccount(settings.InitialCash, settings.Costs, settings.Fills, settings.ProceedsUse);
        }

        public async Task<BacktestResult> ExecuteAsync(CancellationToken cancellationToken)
        {
            var allDates = _source.ListDates();
            var (sortedUniqueDates, strictlyAscending) = PrepareSortedDates(allDates);
            var ranAny = false;

            for (var i = 0; i < allDates.Count; i++)
            {
                var date = allDates[i];
                if ((_settings.From is not null && date < _settings.From)
                    || (_settings.To is not null && date > _settings.To))
                {
                    continue;
                }

                ranAny = true;
                cancellationToken.ThrowIfCancellationRequested();
                var index = strictlyAscending ? i : IndexOf(allDates, date);
                DateOnly? previousDate = index > 0 ? allDates[index - 1] : null;
                var daysBeforeCount = strictlyAscending ? i : LowerBound(sortedUniqueDates, date);
                await RunDayAsync(date, previousDate, sortedUniqueDates, daysBeforeCount, cancellationToken).ConfigureAwait(false);
                _lastRunDate = date;
            }

            if (!ranAny)
            {
                _notes.Add("기간 안에 시세가 있는 날이 없습니다.");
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
                _account.MinimumCash)
            {
                PreviousCloses = _previousCloses.ToCounts(),
                Dividends = _dividends.AsReadOnly(),
                EndingReceivableDividends = _account.ReceivableDividends,
                HoldingIntervals = _intervals.AsReadOnly(),
                EndingHoldings = EndingHoldings(),
                StuckHoldings = StuckHoldings()
            };
        }

        private async Task RunDayAsync(
            DateOnly date,
            DateOnly? previousDate,
            DateOnly[] sortedUniqueDates,
            int daysBeforeCount,
            CancellationToken cancellationToken)
        {
            // Money from yesterday's sales is usable today under either proceeds rule.
            _account.StartDay();
            _runDates.Add(date);
            var startEquity = _account.Equity;
            _dividendsToday = 0m;
            _gapToday = 0m;
            ApplyCashDividends(date);
            AdjustCarriedPositions(date);
            _carried.Clear();
            foreach (var position in _account.Positions)
            {
                if (_account.LastPriceOf(position.Symbol) is { } last)
                {
                    _carried[position.Symbol] = (position.Quantity, last);
                }
            }

            var fillsBefore = _fills.Count;
            var tradesBefore = _trades.Count;

            var dayClose = DayClose(date, _session);
            var useFastSkeleton = _fastSkeleton is not null && _fastSkeleton.MatchesSession(_session.MarketOpenTime, dayClose);
            var selection = _watchlist is FrozenWatchlist
                ? _watchlist.GetWatchlist(date, [])
                : _watchlist.GetWatchlist(date, _source.ListSymbols(date));

            // Watched symbols, plus anything still held (it has to be priced and sold).
            var dayBars = new Dictionary<string, IReadOnlyList<MinuteBar>>(StringComparer.Ordinal);
            var sessions = new Dictionary<string, SessionAccumulator>(StringComparer.Ordinal);
            var held = _account.Positions.Select(p => p.Symbol);
            foreach (var symbol in selection.Symbols.Concat(held).Distinct(StringComparer.Ordinal))
            {
                // Look up yesterday's close first: loading today's file replaces the remembered close.
                var previousClose = previousDate is null ? null : LastCloseOn(previousDate.Value, symbol);
                var bars = LoadSessionBars(date, symbol, useFastSkeleton);
                if (bars.Count == 0)
                {
                    continue;
                }

                // The base price when the table knows the day, else the last close; withheld when the day opened beyond
                // the day's price limit from an unchecked last close (±30%, ±15% before 2015-06-15; docs/holding-period.md
                // 5.4, 5.5, docs/daily-base-search.md D3). From 2015-06-15 on the live worker works it out the same way
                // (RecordedPreviousCloseProvider, StrategyContextFactory.SummarizeBars). No rule is asked before the
                // first bar closes, so knowing its open here sees nothing early.
                var (value, basis) = DatedGuardBand.ForOpen(_basePrices.Answer(symbol, date, previousDate, previousClose), date, bars[0].Open);
                _previousCloses.Add(basis);
                dayBars[symbol] = bars;
                sessions[symbol] = new SessionAccumulator(bars.Count) { PreviousClose = value, PreviousCloseBasis = basis };
            }

            var watched = selection.Symbols.Where(dayBars.ContainsKey).ToList();
            var watchedWithData = watched.Count;

            // A multi-day holding is asked every day whether it is in today's list or not (docs/holding-period.md 6.4);
            // a same-day one is bought from the list the same day, so nothing changes for it.
            if (_account.Positions.Count > 0)
            {
                var watchedSet = new HashSet<string>(watched, StringComparer.Ordinal);
                watched.AddRange(_account.Positions
                    .Select(p => p.Symbol)
                    .Where(s => dayBars.ContainsKey(s) && !watchedSet.Contains(s) && _account.HoldingStyleOf(s) is { } style && style != HoldingStyle.SameDay)
                    .Order(StringComparer.Ordinal));
            }

            var dayData = new FastStrategyDayData(
                date,
                sortedUniqueDates,
                daysBeforeCount,
                _indexedDaily,
                selection.RanksOn(date),
                _adjustments);
            var cursors = dayBars.Keys.ToDictionary(s => s, _ => 0, StringComparer.Ordinal);
            var timeline = dayBars.Count == 0
                ? (IReadOnlyList<TimeOnly>)[]
                : useFastSkeleton ? _fastSkeleton!.FixedTimeline : Timeline(dayBars.Values.ToArray());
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
                        if (_carried.Remove(symbol, out var carried))
                        {
                            _gapToday += carried.Quantity * (bar.Open - carried.Price);
                        }
                    }

                    session.Bars.Add(bar);
                    session.High = Math.Max(session.High, bar.High);
                    session.Low = Math.Min(session.Low, bar.Low);
                    session.Volume += bar.Volume;
                    _account.MarkBar(bar);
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

                // 4. The rule, once per watched symbol that has this bar. The balance
                // snapshot is made when first needed and invalidated whenever a buy is
                // accepted, so the next symbol in the same minute sees the reduced
                // OrderableCash (matching DryRun's virtual account and the broker).
                AccountBalance? balance = null;
                foreach (var symbol in watched)
                {
                    if (!current.ContainsKey(symbol))
                    {
                        continue;
                    }

                    var session = sessions[symbol];

                    // Not held (or held) and the rule surely says nothing on this bar: skip the context.
                    if (_screen is not null || _heldScreen is not null)
                    {
                        var isHeld = _account.QuantityOf(session.Bars[^1].Symbol) != 0;
                        if (isHeld
                            ? _heldScreen is not null && _heldScreen.KeepsWithoutSignal(session.Bars)
                            : _screen is not null && _screen.CannotEnter(session.Bars, session.PreviousClose))
                        {
                            continue;
                        }
                    }

                    var currentBalance = balance ??= Balance();
                    var summary = new SessionSummary(
                        session.Bars[0].Open,
                        session.High,
                        session.Low,
                        session.Volume,
                        session.PreviousClose)
                    {
                        PreviousCloseBasis = session.PreviousCloseBasis
                    };
                    // A frozen view: the bars closed so far and, even if the rule keeps it, never more.
                    var visibleBars = new BarPrefixView(session.Bars, session.Bars.Count);
                    var context = StrategyContextFactory.Create(visibleBars, summary, currentBalance, _zone, dayData);

                    var signal = await _strategy.EvaluateAsync(context, cancellationToken).ConfigureAwait(false);
                    if (signal is null)
                    {
                        continue;
                    }

                    _signals.Add(new SignalRecord(
                        date, closeTime, symbol, signal.Symbol, signal.Side, signal.OrderType,
                        signal.Quantity, signal.LimitPrice, signal.Reason));

                    // As in the live worker: a sell over the single-order limit goes as several orders under it.
                    foreach (var part in SellSplitter.Split(signal.ToOrderRequest(), context.LastPrice, _settings.Risk.MaxSingleOrderAmount))
                    {
                        if (SubmitSignalOrder(part, context.LastPrice, currentBalance, date, closeTime, signal.Holding)
                            && part.Side == OrderSide.Buy)
                        {
                            balance = null;
                        }
                    }
                }
            }

            // The flatten sells only same-day holdings: a multi-day one is carried over night (docs/holding-period.md 7.1).
            Record(_account.CloseDay(date, dayClose, _settings.FlattenAt is not null, sameDayOnly: true));

            if (_account.Cash < 0m)
            {
                throw new InvalidOperationException(
                    $"Backtest engine error: cash went below zero on {date:yyyy-MM-dd} ({_account.Cash}).");
            }

            var endEquity = _account.Equity;
            var fillCount = _fills.Count - fillsBefore;
            var tradedAmount = 0m;
            var commission = 0m;
            var tax = 0m;
            var spreadSlippageCost = 0m;
            for (var i = fillsBefore; i < _fills.Count; i++)
            {
                var fill = _fills[i];
                tradedAmount += fill.Amount;
                commission += fill.Commission;
                tax += fill.Tax;
                spreadSlippageCost += fill.SpreadSlippageCost;
            }

            _days.Add(new DayResult(
                Date: date,
                StartEquity: startEquity,
                EndEquity: endEquity,
                NetPnL: endEquity - startEquity,
                ReturnRate: startEquity == 0m ? 0m : (endEquity - startEquity) / startEquity,
                CumulativeReturnRate: endEquity / _settings.InitialCash - 1m,
                FillCount: fillCount,
                ClosedTradeCount: _trades.Count - tradesBefore,
                TradedAmount: tradedAmount,
                Commission: commission,
                Tax: tax,
                SpreadSlippageCost: spreadSlippageCost,
                EndCash: _account.Cash + _account.UnsettledProceeds,
                OpenPositions: _account.Positions.Count,
                WatchedSymbols: selection.Symbols.Count,
                WatchedSymbolsWithData: watchedWithData,
                WatchlistOrigin: selection.Origin)
            {
                LiquidationValue = _account.LiquidationValue(_settings.EffectiveValuationTicks) - DelistedValue(date),
                GapPnL = _gapToday,
                DividendNet = _dividendsToday
            });
        }

        /// <summary>What <paramref name="position"/> adds to <see cref="SimulatedAccount.LiquidationValue"/>.</summary>
        private decimal ValueAtLastClose(BookPosition position)
        {
            var last = _account.LastPriceOf(position.Symbol) ?? position.AveragePrice;
            var amount = KrxTickSize.StepDown(last, _settings.EffectiveValuationTicks) * position.Quantity;
            return amount - _account.Costs.Commission(amount) - _account.Costs.SellTax(amount);
        }

        /// <summary>What the holdings delisted by <paramref name="date"/> still add to the account's liquidation value (docs/daily-base-search.md D4: they are worth 0).</summary>
        private decimal DelistedValue(DateOnly date) =>
            _delistings is null ? 0m : _account.Positions.Where(p => _delistings.WorthlessOn(p.Symbol, date) is not null).Sum(ValueAtLastClose);

        /// <summary>The holdings that could not be sold to the end: no bar on the run's last day (docs/daily-base-search.md D4).</summary>
        private IReadOnlyList<StuckHolding>? StuckHoldings()
        {
            if (_delistings is null)
            {
                return null;
            }

            var stuck = new List<StuckHolding>();
            foreach (var position in _account.Positions)
            {
                // A held symbol is read every day, so the last read is its last bar in this run.
                var lastDay = _runDates[^1];
                if (_lastCloseRead.TryGetValue(position.Symbol, out var read) && read.Date < lastDay)
                {
                    var delisting = _delistings.WorthlessOn(position.Symbol, lastDay);
                    stuck.Add(new StuckHolding(
                        position.Symbol,
                        _account.Holdings.FirstOrDefault(h => h.Symbol == position.Symbol)?.BoughtOn,
                        delisting?.LastBar ?? read.Date,
                        delisting?.DelistedOn,
                        delisting is not null,
                        ValueAtLastClose(position)));
                }
            }

            return stuck.OrderBy(s => s.LastBar).ThenBy(s => s.Symbol, StringComparer.Ordinal).ToList().AsReadOnly();
        }

        /// <summary>The holdings left at the end of the run, at their liquidation value (docs/holding-period.md 8.2, 4).</summary>
        private IReadOnlyList<EndingHolding> EndingHoldings()
        {
            var ending = new List<EndingHolding>();
            foreach (var position in _account.Positions)
            {
                var last = _account.LastPriceOf(position.Symbol) ?? position.AveragePrice;
                var value = _delistings?.WorthlessOn(position.Symbol, _runDates[^1]) is null ? ValueAtLastClose(position) : 0m;
                var info = _account.Holdings.FirstOrDefault(h => h.Symbol == position.Symbol);
                ending.Add(new EndingHolding(
                    position.Symbol,
                    info?.Style ?? HoldingStyle.SameDay,
                    info?.BoughtOn,
                    position.Quantity,
                    position.AveragePrice,
                    last,
                    value,
                    value - position.Cost - position.BuyCommission));
            }

            // Intervals still open end on the last day.
            foreach (var (symbol, index) in _openInterval.ToList())
            {
                var open = _intervals[index];
                _intervals[index] = open with { TradingDaysHeld = DaysBetween(open.BoughtOn, _runDates.Count == 0 ? open.BoughtOn : _runDates[^1]) };
            }

            return ending.AsReadOnly();
        }

        private int DaysBetween(DateOnly from, DateOnly to)
        {
            var start = _runDates.BinarySearch(from);
            var end = _runDates.BinarySearch(to);
            return start < 0 || end < 0 ? 0 : end - start;
        }

        /// <summary>Opens and closes holding intervals as fills change a symbol's shares from and to zero.</summary>
        private void TrackInterval(SimulatedFill fill)
        {
            var symbol = fill.Order.Request.Symbol;
            if (fill.Order.Request.Side == OrderSide.Buy)
            {
                if (!_openInterval.ContainsKey(symbol))
                {
                    _openInterval[symbol] = _intervals.Count;
                    _intervals.Add(new HoldingInterval(symbol, fill.Order.Holding, fill.Date, null, 0, 0m));
                }

                return;
            }

            if (!_openInterval.TryGetValue(symbol, out var index))
            {
                return;
            }

            var interval = _intervals[index];
            interval = interval with { RealizedPnL = interval.RealizedPnL + (fill.Sale?.Net ?? 0m) };
            if (_account.QuantityOf(symbol) == 0)
            {
                interval = interval with { SoldOn = fill.Date, TradingDaysHeld = DaysBetween(interval.BoughtOn, fill.Date) };
                _openInterval.Remove(symbol);
            }

            _intervals[index] = interval;
        }

        /// <summary>
        /// Accrues cash dividends on ex-dividend days and settles due payment dates into spendable cash
        /// (docs/holding-period.md 5.6). Runs before <see cref="AdjustCarriedPositions"/> so simultaneous split +
        /// cash-dividend days use the pre-split eligible share count, and runs even when no positions are held so
        /// previously accrued dividends still settle on their payment date.
        /// </summary>
        private void ApplyCashDividends(DateOnly date)
        {
            if (_adjustments is null)
            {
                return;
            }

            var result = _account.ApplyCashDividends(_adjustments.AsOf(date), _lastRunDate);
            foreach (var div in result.Recognized)
            {
                _dividendsToday += div.NetAmount;
                _dividends.Add(new CashDividendEvent(
                    date, "recognized", div.Symbol, div.ExDate, div.PayDate, div.RecognizedOn,
                    div.Quantity, div.DividendPerShare, div.GrossAmount, div.Tax, div.NetAmount, div.DisclosedAfterExDate));
                var lateNote = div.DisclosedAfterExDate ? " (배당락일 뒤 공시)" : string.Empty;
                _notes.Add(string.Create(
                    CultureInfo.InvariantCulture,
                    $"{date:yyyy-MM-dd} {div.Symbol}: 현금 배당 인식 (배당락일 {div.ExDate:yyyy-MM-dd}{lateNote}, 지급일 {div.PayDate:yyyy-MM-dd}). " +
                    $"{div.Quantity}주 × {div.DividendPerShare:0.##}원 = 세전 {div.GrossAmount:0.##}원, 원천징수 {div.Tax:0.##}원, 세후 {div.NetAmount:0.##}원."));
            }

            foreach (var div in result.Paid)
            {
                _dividends.Add(new CashDividendEvent(
                    date, "paid", div.Symbol, div.ExDate, div.PayDate, div.RecognizedOn,
                    div.Quantity, div.DividendPerShare, div.GrossAmount, div.Tax, div.NetAmount, div.DisclosedAfterExDate));
                _notes.Add(string.Create(
                    CultureInfo.InvariantCulture,
                    $"{date:yyyy-MM-dd} {div.Symbol}: 현금 배당 지급 (배당락일 {div.ExDate:yyyy-MM-dd}). 세후 {div.NetAmount:0.##}원 현금 입금."));
            }
        }

        /// <summary>A position carried over a factor day is adjusted before the day starts (docs/holding-period.md 5.3, 2).</summary>
        private void AdjustCarriedPositions(DateOnly date)
        {
            if (_adjustments is null || _lastRunDate is not { } since || _account.Positions.Count == 0)
            {
                return;
            }

            foreach (var adjustment in _account.ApplyPriceAdjustments(_adjustments.AsOf(date), since))
            {
                _holding = null;
                _notes.Add(string.Create(
                    CultureInfo.InvariantCulture,
                    $"{date:yyyy-MM-dd} {adjustment.Symbol}: 가격 조정 계수 날 ({string.Join(", ", adjustment.Applied.Select(a => $"{a.Date:yyyy-MM-dd} r={a.Factor}"))}). " +
                    $"보유 {adjustment.QuantityBefore}주 → {adjustment.QuantityAfter}주, 평균 매수가 {adjustment.AveragePriceBefore:0.##} → {adjustment.AveragePriceAfter:0.##}, " +
                    $"단주 현금 {adjustment.CashInLieu:0.##}원."));
            }
        }

        private IReadOnlyList<MinuteBar> LoadSessionBars(DateOnly date, string symbol, bool useFastSkeleton)
        {
            if (useFastSkeleton)
            {
                var skeletonBars = _fastSkeleton!.TryReadSessionBars(date, symbol);
                if (skeletonBars is null)
                {
                    return [];
                }

                _dataSources.Add(_fastSkeleton.SourceName);
                _lastCloseRead[symbol] = (date, skeletonBars[^1].Close);
                return skeletonBars;
            }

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
            var bars = RegularSession(content, _session);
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

            if (_fastSkeleton is not null)
            {
                return _fastSkeleton.TryGetLastClose(date, symbol);
            }

            var content = _source.TryRead(date, symbol);
            return content is { Bars.Count: > 0 } ? content.Bars[^1].Close : null;
        }

        /// <summary>
        /// <see cref="SimulatedAccount.BuildBalance"/>, without sorting an empty list of holdings
        /// twice when nothing is held: the same numbers, worked out the same way.
        /// </summary>
        private AccountBalance Balance()
        {
            var now = _clock.GetUtcNow();
            _holding ??= _account.Positions.Count > 0;
            if (_holding.Value)
            {
                return _account.BuildBalance(now);
            }

            return BalanceWithoutHoldings(_account, now);
        }

        private bool SubmitSignalOrder(
            OrderRequest request,
            decimal riskReferencePrice,
            AccountBalance balance,
            DateOnly date,
            TimeOnly closeTime,
            HoldingStyle holding)
        {
            // Same call, same arguments as the live loop. The simulated account always
            // knows its realized profit and loss, so the fallback never applies here.
            var risk = _riskGuard.EvaluateOrder(request, riskReferencePrice, balance);
            if (!risk.IsAllowed)
            {
                Reject(date, closeTime, request, RejectionStage.RiskGuard, risk.RejectionReason ?? "Rejected by RiskGuard.");
                return false;
            }

            // The live loop records the submission whatever the broker answers.
            _riskGuard.RecordOrderSubmission(request.Symbol, request.Side);

            // What a broker does for a cash account, then a fill on the next bar.
            if (_account.Submit(request, date, closeTime, out _, holding: request.Side == OrderSide.Buy ? holding : HoldingStyle.SameDay) is { } refusal)
            {
                Reject(date, closeTime, request, RejectionStage.Submission, refusal);
                return false;
            }

            return true;
        }

        private void FillPendingOrders(DateOnly date, TimeOnly minute, Dictionary<string, MinuteBar> current) =>
            Record(_account.FillOn(date, minute, current));

        /// <summary>From the flatten time on: cancel what is open and sell everything held.</summary>
        private void Flatten(DateOnly date, TimeOnly closeTime)
        {
            Record(_account.CancelPending(date, closeTime, "Cancelled by the end-of-day flatten."));
            _account.AddFlattenOrders(date, closeTime, sameDayOnly: true);
        }

        /// <summary>Turns what happened in the account into the report's rows.</summary>
        private void Record(IEnumerable<SimulatedOutcome> outcomes)
        {
            foreach (var outcome in outcomes)
            {
                var request = outcome.Order.Request;
                if (outcome is SimulatedLapse lapse)
                {
                    var stage = lapse.Kind == SimulatedLapseKind.Unfillable ? RejectionStage.Fill : RejectionStage.Expired;
                    Reject(lapse.Date, lapse.Time, request, stage, lapse.Reason);
                    continue;
                }

                var fill = (SimulatedFill)outcome;
                _holding = null;
                TrackInterval(fill);
                var kind = fill.Kind switch
                {
                    SimulatedFillKind.Flatten => FillKind.Flatten,
                    SimulatedFillKind.FlattenAtLastClose => FillKind.FlattenAtLastClose,
                    _ => FillKind.Signal
                };
                _fills.Add(new FillRecord(
                    fill.Date, fill.Time, fill.Order.SignalTime, request.Symbol, request.Side, request.Type, kind,
                    request.Quantity, fill.Quantity, fill.ReferencePrice, fill.Price, fill.Amount, fill.Commission, fill.Tax,
                    fill.SpreadSlippageCost, fill.CashAfter, fill.BarVolume, request.Reason ?? string.Empty));

                if (fill.Sale is { } sale)
                {
                    _trades.Add(new ClosedTrade(
                        fill.Date, fill.Time, request.Symbol, fill.Quantity, sale.AverageBuyPrice, fill.Price,
                        sale.Gross, sale.BuyCommissionOut, fill.Commission, fill.Tax, sale.Net));
                }
            }
        }

        private void Reject(DateOnly date, TimeOnly time, OrderRequest request, RejectionStage stage, string reason) =>
            _rejections.Add(new RejectedOrder(
                date, time, request.Symbol, request.Side, request.Type, request.Quantity, request.Price, stage, reason));

        private static (DateOnly[] SortedUnique, bool StrictlyAscending) PrepareSortedDates(IReadOnlyList<DateOnly> allDates)
        {
            var count = allDates.Count;
            if (count == 0)
            {
                return ([], true);
            }

            var strictlyAscending = true;
            var copy = new DateOnly[count];
            copy[0] = allDates[0];
            for (var i = 1; i < count; i++)
            {
                var current = allDates[i];
                copy[i] = current;
                if (current <= allDates[i - 1])
                {
                    strictlyAscending = false;
                }
            }

            if (strictlyAscending)
            {
                return (copy, true);
            }

            Array.Sort(copy);
            var unique = 1;
            for (var i = 1; i < count; i++)
            {
                if (copy[i] != copy[unique - 1])
                {
                    copy[unique++] = copy[i];
                }
            }

            if (unique != count)
            {
                Array.Resize(ref copy, unique);
            }

            return (copy, false);
        }

        private static int LowerBound(DateOnly[] sorted, DateOnly target)
        {
            var idx = Array.BinarySearch(sorted, target);
            return idx >= 0 ? idx : ~idx;
        }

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
    }

    /// <summary>
    /// Backtest-only <see cref="IStrategyDayData"/> matching <see cref="StrategyDayData"/> semantics while sharing the
    /// run's already-sorted trading-day array and <see cref="IndexedDailyBars"/> without per-day sorting or locks.
    /// </summary>
    private sealed class FastStrategyDayData(
        DateOnly day,
        DateOnly[] sortedUniqueDates,
        int daysBeforeCount,
        IndexedDailyBars? indexedDaily,
        IReadOnlyDictionary<string, int>? ranks,
        PriceAdjustments? adjustments) : IStrategyDayData
    {
        private Dictionary<string, IReadOnlyList<DailyBar>>? _dailyCache;

        public DateOnly Day => day;

        public IReadOnlyList<DailyBar> DailyBars(string symbol)
        {
            ArgumentNullException.ThrowIfNull(symbol);
            if (indexedDaily is null)
            {
                return [];
            }

            _dailyCache ??= new Dictionary<string, IReadOnlyList<DailyBar>>(StringComparer.Ordinal);
            if (!_dailyCache.TryGetValue(symbol, out var bars))
            {
                bars = indexedDaily.Before(symbol, day);
                _dailyCache[symbol] = bars;
            }

            return bars;
        }

        public int? Rank(string symbol) => ranks is not null && ranks.TryGetValue(symbol, out var rank) ? rank : null;

        public bool RanksKnown => ranks is not null;

        public DateOnly? PreviousTradingDay => daysBeforeCount == 0 ? null : sortedUniqueDates[daysBeforeCount - 1];

        public int? TradingDaysSince(DateOnly since)
        {
            if (since > day)
            {
                return null;
            }

            if (since == day)
            {
                return 0;
            }

            if (daysBeforeCount == 0 || sortedUniqueDates[0] > since)
            {
                return null;
            }

            var after = sortedUniqueDates.AsSpan(0, daysBeforeCount).BinarySearch(since);
            var firstAfter = after >= 0 ? after + 1 : ~after;
            return daysBeforeCount - firstAfter + 1;
        }

        public HoldingInfo? Holding(string symbol) => null;

        public decimal CumulativeDividendFactor(string symbol, DateOnly since) =>
            adjustments is null || adjustments.Count == 0 || since >= day ? 1m : adjustments.AsOf(day).CumulativeDividend(symbol, since);
    }
}
