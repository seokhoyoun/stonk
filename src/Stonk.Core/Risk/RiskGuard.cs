using System.Collections.Concurrent;
using Stonk.Core.Interfaces;
using Stonk.Core.Models;

namespace Stonk.Core.Risk;

public sealed class RiskGuard : IRiskGuard
{
    private readonly RiskConfig _config;
    private readonly TimeProvider _timeProvider;
    private readonly TimeZoneInfo _marketTimeZone;
    private readonly IMarketCalendar? _calendar;
    private readonly ConcurrentDictionary<(string Symbol, OrderSide Side), DateTimeOffset> _lastOrderTimes = new();

    // Every submission of the current market date, oldest first, for the order-count limits.
    private readonly object _countGate = new();
    private readonly List<DateTimeOffset> _submissionsToday = [];
    private DateOnly _submissionsDate;

    /// <param name="calendar">
    /// The exchange calendar, when there is one (the live worker). With a calendar
    /// the market counts as open only on a date it reports as a trading day and
    /// inside that day's regular session; a date it knows nothing about counts as
    /// closed. Without one (the backtest) only the configured hours and weekdays apply.
    /// </param>
    public RiskGuard(RiskConfig config, TimeProvider? timeProvider = null, IMarketCalendar? calendar = null)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _timeProvider = timeProvider ?? TimeProvider.System;
        _marketTimeZone = ResolveTimeZone(_config.MarketSession.TimeZoneId);
        _calendar = calendar;
    }

    public RiskCheckResult EvaluateOrder(
        OrderRequest request,
        decimal referencePrice,
        decimal dailyRealizedPnL,
        decimal dailyUnrealizedPnL) =>
        Evaluate(request, referencePrice, dailyRealizedPnL, dailyUnrealizedPnL, 0m, balance: null);

    public RiskCheckResult EvaluateOrder(OrderRequest request, decimal referencePrice, AccountBalance balance)
    {
        ArgumentNullException.ThrowIfNull(balance);
        return Evaluate(request, referencePrice, balance.RealizedPnL ?? 0m, balance.UnrealizedPnL, balance.PnLBeforeToday, balance);
    }

    /// <param name="pnlBeforeToday">The part of realized + unrealized earned before today (<see cref="AccountBalance.PnLBeforeToday"/>).</param>
    /// <param name="balance">The account, for the limits of multi-day buys; <c>null</c>: those limits are not asked.</param>
    private RiskCheckResult Evaluate(
        OrderRequest request,
        decimal referencePrice,
        decimal dailyRealizedPnL,
        decimal dailyUnrealizedPnL,
        decimal pnlBeforeToday,
        AccountBalance? balance)
    {
        ArgumentNullException.ThrowIfNull(request);

        // 1. Kill switch
        if (!_config.TradingEnabled)
        {
            return RiskCheckResult.Reject("Trading is disabled by kill switch (TradingEnabled = false).");
        }

        // 2. Basic request sanity checks
        if (string.IsNullOrWhiteSpace(request.Symbol))
        {
            return RiskCheckResult.Reject("Order symbol must not be empty.");
        }

        if (request.Quantity <= 0)
        {
            return RiskCheckResult.Reject($"Order quantity must be positive (received {request.Quantity}).");
        }

        var effectivePrice = request.Type == OrderType.Limit ? request.Price : referencePrice;
        if (effectivePrice <= 0m)
        {
            return RiskCheckResult.Reject($"Effective order price must be positive (received {effectivePrice}).");
        }

        // 3. KRX market hours & new-entry cutoff guard
        var nowUtc = _timeProvider.GetUtcNow();
        if (!IsMarketOpen(nowUtc))
        {
            var localNow = TimeZoneInfo.ConvertTime(nowUtc, _marketTimeZone);
            var (open, close) = _config.MarketSession.HoursOn(DateOnly.FromDateTime(localNow.DateTime));
            return RiskCheckResult.Reject(
                $"Market is closed ({localNow:yyyy-MM-dd HH:mm:ss} {_marketTimeZone.Id}). " +
                $"Regular session is {open:HH:mm}-{close:HH:mm}" +
                (_calendar is null ? "." : " on trading days the exchange calendar confirms."));
        }

        if (request.Side == OrderSide.Buy && !IsNewEntryAllowed(nowUtc))
        {
            var localNow = TimeZoneInfo.ConvertTime(nowUtc, _marketTimeZone);
            return RiskCheckResult.Reject(
                $"New buy entries are blocked after cutoff {_config.MarketSession.NewEntryCutoffTime:HH:mm} " +
                $"(current time: {localNow:HH:mm:ss}).");
        }

        // 4. Max single-order amount cap. It stops large buys only: a sell is split
        // under the cap before it gets here (SellSplitter), and a position must stay
        // closable even when its value has grown past the cap.
        var orderAmount = effectivePrice * request.Quantity;
        if (request.Side == OrderSide.Buy && _config.MaxSingleOrderAmount > 0m && orderAmount > _config.MaxSingleOrderAmount)
        {
            return RiskCheckResult.Reject(
                $"Single order amount {orderAmount:N0} KRW exceeds cap {_config.MaxSingleOrderAmount:N0} KRW.");
        }

        // 5. Max daily loss limit: today's realized profit and loss plus the holdings against their value at the day's
        // start (a multi-day holding carried over counts from yesterday's close, docs/holding-period.md 6.3). With
        // same-day holdings only nothing was earned before today, so this is realized + unrealized as it always was.
        // It stops new buys only: past the limit a position must still be closable, so a sell is never refused here.
        var totalDailyPnL = dailyRealizedPnL + dailyUnrealizedPnL - pnlBeforeToday;
        if (request.Side == OrderSide.Buy && _config.MaxDailyLoss > 0m && totalDailyPnL <= -_config.MaxDailyLoss)
        {
            var beforeToday = pnlBeforeToday == 0m ? string.Empty : $", of which before today (multi-day holdings up to yesterday's close): {pnlBeforeToday:N0}";
            return RiskCheckResult.Reject(
                $"Daily loss limit breached (Realized: {dailyRealizedPnL:N0}, Unrealized: {dailyUnrealizedPnL:N0}{beforeToday}, " +
                $"Total: {totalDailyPnL:N0} KRW <= limit -{_config.MaxDailyLoss:N0} KRW). New buys are blocked; sells are not.");
        }

        // 5b. The limits of a buy that opens a multi-day holding (docs/holding-period.md 6.3). Buys only: a sell, and a
        // same-day buy, never meet them.
        if (request.Side == OrderSide.Buy && request.Holding != HoldingStyle.SameDay && balance is not null
            && MultiDayBuyLimit(request, orderAmount, balance) is { } refusal)
        {
            return RiskCheckResult.Reject(refusal);
        }

        // 6. Order-count limits (buys and sells are counted; only buys are refused).
        if (request.Side == OrderSide.Buy)
        {
            var (today, lastMinute) = CountSubmissions(nowUtc);
            if (_config.MaxOrdersPerDay > 0 && today >= _config.MaxOrdersPerDay)
            {
                return RiskCheckResult.Reject(
                    $"Daily order limit reached ({today} orders today, limit {_config.MaxOrdersPerDay}). New buys are blocked; sells are not.");
            }

            if (_config.MaxOrdersPerMinute > 0 && lastMinute >= _config.MaxOrdersPerMinute)
            {
                return RiskCheckResult.Reject(
                    $"Per-minute order limit reached ({lastMinute} orders in the last 60s, limit {_config.MaxOrdersPerMinute}). New buys are blocked; sells are not.");
            }
        }

        // 7. Duplicate order prevention (cooldown window per symbol/side). The second
        // and later parts of one split sell are not duplicates of the first.
        if (_config.DuplicateOrderCooldown > TimeSpan.Zero && !(request.Side == OrderSide.Sell && request.Part > 1))
        {
            var key = (NormalizeSymbol(request.Symbol), request.Side);
            if (_lastOrderTimes.TryGetValue(key, out var lastSubmitted))
            {
                var elapsed = nowUtc - lastSubmitted;
                if (elapsed < _config.DuplicateOrderCooldown)
                {
                    var remaining = _config.DuplicateOrderCooldown - elapsed;
                    return RiskCheckResult.Reject(
                        $"Duplicate {request.Side} order for {key.Item1} blocked by cooldown " +
                        $"({remaining.TotalSeconds:F1}s remaining of {_config.DuplicateOrderCooldown.TotalSeconds:F1}s).");
                }
            }
        }

        return RiskCheckResult.Allow();
    }

    /// <summary>Why a multi-day buy of <paramref name="amount"/> must not be made, or <c>null</c>.</summary>
    private string? MultiDayBuyLimit(OrderRequest request, decimal amount, AccountBalance balance)
    {
        var symbol = NormalizeSymbol(request.Symbol);
        var held = balance.Positions.Where(p => p.Quantity > 0).ToList();
        var pending = balance.PendingBuys ?? [];

        if (_config.MaxHeldPositions > 0)
        {
            var symbols = held.Select(p => NormalizeSymbol(p.Symbol))
                .Concat(pending.Select(p => NormalizeSymbol(p.Symbol)))
                .ToHashSet(StringComparer.Ordinal);
            if (!symbols.Contains(symbol) && symbols.Count + 1 > _config.MaxHeldPositions)
            {
                return $"Held positions limit reached ({symbols.Count} symbols held or being bought, limit {_config.MaxHeldPositions}). " +
                       "This multi-day buy of a new symbol is blocked; sells are not.";
            }
        }

        // A format 3 recipe may set its own weight limit (positionWeightPercent, decision 18); otherwise the server's.
        var weightLimit = request.PositionWeightPercent is { } recipeWeight ? Math.Clamp(recipeWeight, 0m, 100m) : _config.MaxPositionWeightPercent;
        var weightSource = request.PositionWeightPercent is null ? "Risk:MaxPositionWeightPercent" : "the recipe's positionWeightPercent";
        var exposureLimit = _config.MaxOvernightExposurePercent;
        if (weightLimit <= 0m && exposureLimit <= 0m)
        {
            return null;
        }

        var equity = balance.TotalEvaluationAmount;
        if (equity <= 0m)
        {
            return $"The account's evaluation amount is {equity:N0} KRW, so the weight of a multi-day buy cannot be measured. It is blocked; sells are not.";
        }

        if (weightLimit > 0m)
        {
            var value = held.Where(p => NormalizeSymbol(p.Symbol) == symbol).Sum(ValueOf)
                        + pending.Where(p => NormalizeSymbol(p.Symbol) == symbol).Sum(p => p.Amount)
                        + amount;
            if (value > equity * weightLimit / 100m)
            {
                return $"Position weight limit: {symbol} would be {value:N0} KRW, {value / equity * 100m:0.##}% of the evaluation amount {equity:N0} KRW " +
                       $"(limit {weightLimit:0.##}%, {weightSource}). This multi-day buy is blocked; sells are not.";
            }
        }

        if (exposureLimit > 0m)
        {
            var overnight = held.Where(p => p.Holding is { } style && style != HoldingStyle.SameDay).Sum(ValueOf)
                            + pending.Where(p => p.Holding != HoldingStyle.SameDay).Sum(p => p.Amount)
                            + amount;
            if (overnight > equity * exposureLimit / 100m)
            {
                return $"Overnight exposure limit: multi-day holdings would be {overnight:N0} KRW, {overnight / equity * 100m:0.##}% of the evaluation amount {equity:N0} KRW " +
                       $"(limit {exposureLimit:0.##}%). This multi-day buy is blocked; sells are not.";
            }
        }

        return null;
    }

    /// <summary>A holding's value now: its evaluation amount, or quantity × current price when that is not given.</summary>
    private static decimal ValueOf(Position position) =>
        position.EvaluationAmount != 0m ? position.EvaluationAmount : position.CurrentPrice * position.Quantity;

    public void RecordOrderSubmission(string symbol, OrderSide side, DateTimeOffset? submittedAt = null)
    {
        if (string.IsNullOrWhiteSpace(symbol))
        {
            return;
        }

        var at = submittedAt ?? _timeProvider.GetUtcNow();
        var key = (NormalizeSymbol(symbol), side);
        _lastOrderTimes.AddOrUpdate(key, at, (_, known) => at > known ? at : known);

        var date = MarketDate(at);
        lock (_countGate)
        {
            if (date > _submissionsDate)
            {
                _submissionsToday.Clear();
                _submissionsDate = date;
            }

            if (date == _submissionsDate)
            {
                _submissionsToday.Add(at);
            }
        }
    }

    /// <summary>Orders submitted on the market date of <paramref name="nowUtc"/>, and in the 60 seconds before it.</summary>
    private (int Today, int LastMinute) CountSubmissions(DateTimeOffset nowUtc)
    {
        var date = MarketDate(nowUtc);
        lock (_countGate)
        {
            if (date != _submissionsDate)
            {
                return (0, 0);
            }

            var since = nowUtc - TimeSpan.FromSeconds(60);
            return (_submissionsToday.Count, _submissionsToday.Count(t => t > since && t <= nowUtc));
        }
    }

    private DateOnly MarketDate(DateTimeOffset instant) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(instant, _marketTimeZone).DateTime);

    public bool IsMarketOpen(DateTimeOffset? utcNow = null)
    {
        var now = utcNow ?? _timeProvider.GetUtcNow();
        if (!IsWithinSessionHours(now))
        {
            return false;
        }

        if (_calendar is null)
        {
            return true;
        }

        // A holiday, or a day the calendar could not be read for: not open.
        var localNow = TimeZoneInfo.ConvertTime(now, _marketTimeZone);
        var day = _calendar.GetDay(DateOnly.FromDateTime(localNow.DateTime));
        if (day.Status != TradingDayStatus.Open)
        {
            return false;
        }

        // The exchange's own hours for the day (a late open, an early close) narrow
        // the configured hours; they never widen them.
        var localTime = TimeOnly.FromDateTime(localNow.DateTime);
        return (day.RegularOpen is null || localTime >= day.RegularOpen)
               && (day.RegularClose is null || localTime <= day.RegularClose);
    }

    public bool IsWithinSessionHours(DateTimeOffset? utcNow = null)
    {
        var session = _config.MarketSession;
        var localNow = TimeZoneInfo.ConvertTime(utcNow ?? _timeProvider.GetUtcNow(), _marketTimeZone);

        if (!session.AllowWeekends && localNow.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
        {
            return false;
        }

        // The day's own close (KrxSessionDays: a CSAT day closes at 16:30); any other day the configured one. A late
        // open (10:00 on a CSAT day and on the year's first trading day) does not narrow the clock: the exchange
        // calendar narrows IsMarketOpen to it, and a backtest's files have no bar before it (as in BacktestEngine).
        var close = session.HoursOn(DateOnly.FromDateTime(localNow.DateTime)).Close;
        var localTime = TimeOnly.FromDateTime(localNow.DateTime);
        return localTime >= session.MarketOpenTime && localTime <= close;
    }

    public bool IsNewEntryAllowed(DateTimeOffset? utcNow = null)
    {
        if (!IsMarketOpen(utcNow))
        {
            return false;
        }

        var session = _config.MarketSession;
        var localNow = TimeZoneInfo.ConvertTime(utcNow ?? _timeProvider.GetUtcNow(), _marketTimeZone);
        var localTime = TimeOnly.FromDateTime(localNow.DateTime);
        return localTime < session.NewEntryCutoffTime;
    }

    private static string NormalizeSymbol(string symbol) => symbol.Trim().ToUpperInvariant();

    private static TimeZoneInfo ResolveTimeZone(string timeZoneId)
    {
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(timeZoneId);
        }
        catch (TimeZoneNotFoundException) when (timeZoneId == "Asia/Seoul")
        {
            try
            {
                return TimeZoneInfo.FindSystemTimeZoneById("Korea Standard Time");
            }
            catch (TimeZoneNotFoundException)
            {
                return TimeZoneInfo.CreateCustomTimeZone("KST", TimeSpan.FromHours(9), "Korea Standard Time", "KST");
            }
        }
    }
}
