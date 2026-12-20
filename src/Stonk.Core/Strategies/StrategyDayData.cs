using Stonk.Core.MarketData;
using Stonk.Core.Models;

namespace Stonk.Core.Strategies;

/// <summary>
/// What one trading day adds to a <see cref="StrategyContext"/> besides the minute bars (docs/holding-period.md H5):
/// the finished daily bars, the feed rank, the holding's buy date and style, and the trading-day count. Everything here
/// is known on the morning of the day, so it is the same at every minute of it.
/// </summary>
public interface IStrategyDayData
{
    /// <summary>The trading day this is for.</summary>
    DateOnly Day { get; }

    /// <summary>Finished daily bars of <paramref name="symbol"/> before <see cref="Day"/>, oldest first, adjusted to its morning. Empty when none are known.</summary>
    IReadOnlyList<DailyBar> DailyBars(string symbol);

    /// <summary>The symbol's rank in the day's feed, or <c>null</c>.</summary>
    int? Rank(string symbol);

    /// <summary>Trading days after <paramref name="since"/> up to and including <see cref="Day"/> (0 when it is <see cref="Day"/>), or <c>null</c> when they cannot be counted.</summary>
    int? TradingDaysSince(DateOnly since);

    /// <summary>
    /// When and how the program bought its holding in <paramref name="symbol"/>, for a balance that does not say (a
    /// broker's), or <c>null</c>.
    /// </summary>
    HoldingInfo? Holding(string symbol);

    /// <summary>
    /// Cumulative known cash-dividend factor <c>∏ (1 − D / prevClose)</c> for <paramref name="symbol"/> after
    /// <paramref name="since"/> up to <see cref="Day"/> (docs/holding-period.md 5.6). Used to adjust average buy
    /// prices for multi-day exits; never used for <c>SessionSummary.PreviousClose</c>.
    /// </summary>
    decimal CumulativeDividendFactor(string symbol, DateOnly since) => 1m;

    /// <summary>True when a feed is used today (a <c>null</c> <see cref="Rank"/> then means "not in it").</summary>
    bool RanksKnown => false;

    /// <summary>The trading day before <see cref="Day"/>, or <c>null</c> when none is known.</summary>
    DateOnly? PreviousTradingDay => null;
}

/// <summary>The usual <see cref="IStrategyDayData"/>: given lists and lookups, each daily-bar list read once per symbol.</summary>
public sealed class StrategyDayData : IStrategyDayData
{
    private readonly IEnumerable<DateOnly> _tradingDaysGiven;
    private DateOnly[]? _tradingDays;
    private readonly Func<string, IReadOnlyList<DailyBar>>? _dailyBars;
    private readonly IReadOnlyDictionary<string, int>? _ranks;
    private readonly Func<string, HoldingInfo?>? _holdings;
    private readonly PriceAdjustments? _adjustments;
    private readonly Dictionary<string, IReadOnlyList<DailyBar>> _dailyCache = new(StringComparer.Ordinal);
    private readonly object _gate = new();

    /// <param name="day">The trading day.</param>
    /// <param name="tradingDays">
    /// Trading days known, in any order (the backtest's data days, the server's daily-bar days). Days are counted only
    /// from the first of them on; <paramref name="day"/> counts whether it is in the list or not.
    /// </param>
    /// <param name="dailyBars">The finished, adjusted daily bars of a symbol before <paramref name="day"/> (see <see cref="DailyBarHistory"/>).</param>
    /// <param name="ranks">Feed rank by symbol.</param>
    /// <param name="holdings">Buy date and style by symbol, for a balance that does not carry them.</param>
    /// <param name="adjustments">Optional price &amp; dividend adjustment table for <see cref="CumulativeDividendFactor"/>.</param>
    public StrategyDayData(
        DateOnly day,
        IEnumerable<DateOnly>? tradingDays = null,
        Func<string, IReadOnlyList<DailyBar>>? dailyBars = null,
        IReadOnlyDictionary<string, int>? ranks = null,
        Func<string, HoldingInfo?>? holdings = null,
        PriceAdjustments? adjustments = null)
    {
        Day = day;
        _tradingDaysGiven = tradingDays ?? [];
        _dailyBars = dailyBars;
        _ranks = ranks;
        _holdings = holdings;
        _adjustments = adjustments;
    }

    public DateOnly Day { get; }

    public IReadOnlyList<DailyBar> DailyBars(string symbol)
    {
        ArgumentNullException.ThrowIfNull(symbol);
        if (_dailyBars is null)
        {
            return [];
        }

        lock (_gate)
        {
            if (!_dailyCache.TryGetValue(symbol, out var bars))
            {
                bars = _dailyBars(symbol);
                _dailyCache[symbol] = bars;
            }

            return bars;
        }
    }

    public int? Rank(string symbol) => _ranks is not null && _ranks.TryGetValue(symbol, out var rank) ? rank : null;

    public bool RanksKnown => _ranks is not null;

    public DateOnly? PreviousTradingDay
    {
        get
        {
            var days = SortedDaysBefore();
            return days.Length == 0 ? null : days[^1];
        }
    }

    public int? TradingDaysSince(DateOnly since)
    {
        if (since > Day)
        {
            return null;
        }

        if (since == Day)
        {
            return 0;
        }

        var days = SortedDaysBefore();

        // Without a known trading day at or before the buy date, the days in between cannot be told.
        if (days.Length == 0 || days[0] > since)
        {
            return null;
        }

        var after = Array.BinarySearch(days, since);
        var firstAfter = after >= 0 ? after + 1 : ~after;
        return days.Length - firstAfter + 1;
    }

    public HoldingInfo? Holding(string symbol) => _holdings?.Invoke(symbol);

    // Sorted when first needed: most contexts hold nothing and never ask.
    private DateOnly[] SortedDaysBefore()
    {
        var days = _tradingDays;
        if (days is null)
        {
            days = _tradingDaysGiven.Where(d => d < Day).Distinct().Order().ToArray();
            _tradingDays = days;
        }

        return days;
    }

    public decimal CumulativeDividendFactor(string symbol, DateOnly since) =>
        _adjustments is null || since >= Day ? 1m : _adjustments.AsOf(Day).CumulativeDividend(symbol, since);
}

/// <summary>
/// Daily bars of many days, handed out per symbol in the prices of one morning (docs/holding-period.md 5.3, 3): a bar
/// of day u is multiplied by <c>C(u→t)</c>, the factors after u up to t, and its volume divided by it. The files are
/// read once each, when first needed; a day that cannot be read counts as a day without bars.
/// </summary>
public sealed class DailyBarHistory
{
    /// <summary>About a year of trading days, the most a daily block looks back (4.2) and a little more.</summary>
    public const int DefaultDays = 260;

    private readonly DateOnly[] _dates;
    private readonly Func<DateOnly, IReadOnlyDictionary<string, DailyBar>?> _read;
    private readonly PriceAdjustments _adjustments;
    private readonly Dictionary<DateOnly, IReadOnlyDictionary<string, DailyBar>?> _days = [];
    private readonly object _gate = new();

    /// <param name="dates">The days that have daily bars.</param>
    /// <param name="read">One day's bars by symbol, or <c>null</c> when the day has none.</param>
    /// <param name="adjustments">The factor table; <c>null</c> for none.</param>
    public DailyBarHistory(
        IEnumerable<DateOnly> dates,
        Func<DateOnly, IReadOnlyDictionary<string, DailyBar>?> read,
        PriceAdjustments? adjustments = null)
    {
        ArgumentNullException.ThrowIfNull(dates);
        _read = read ?? throw new ArgumentNullException(nameof(read));
        _dates = dates.Distinct().Order().ToArray();
        _adjustments = adjustments ?? PriceAdjustments.Empty;
    }

    /// <summary>A folder of daily-bar files (<see cref="DailyBarStore"/>). A damaged file counts as a day without bars.</summary>
    public static DailyBarHistory FromStore(DailyBarStore store, PriceAdjustments? adjustments = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        return new DailyBarHistory(
            store.ListDates(),
            date =>
            {
                try
                {
                    return store.TryRead(date)?.Bars.ToDictionary(b => b.Symbol, StringComparer.Ordinal);
                }
                catch (Exception ex) when (ex is FormatException or IOException or UnauthorizedAccessException)
                {
                    return null;
                }
            },
            adjustments);
    }

    /// <summary>The days that have daily bars, oldest first.</summary>
    public IReadOnlyList<DateOnly> Dates => _dates;

    /// <summary>The price and cash-dividend adjustment table backing this daily-bar history.</summary>
    public PriceAdjustments Adjustments => _adjustments;

    /// <summary>
    /// The last <paramref name="maxDays"/> daily bars of <paramref name="symbol"/> dated before <paramref name="day"/>,
    /// oldest first, adjusted to the morning of <paramref name="day"/>.
    /// </summary>
    public IReadOnlyList<DailyBar> Before(string symbol, DateOnly day, int maxDays = DefaultDays)
    {
        ArgumentNullException.ThrowIfNull(symbol);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxDays);
        var end = Array.BinarySearch(_dates, day);
        end = end >= 0 ? end : ~end; // index of the first date at or after the day
        var view = _adjustments.AsOf(day);
        var found = new List<DailyBar>();
        for (var i = end - 1; i >= 0 && found.Count < maxDays; i--)
        {
            if (Day(_dates[i]) is { } bars && bars.TryGetValue(symbol, out var bar))
            {
                found.Add(Adjust(view, bar));
            }
        }

        found.Reverse();
        return found.AsReadOnly();
    }

    /// <summary>The bars of <paramref name="date"/> as they traded (not adjusted), by symbol, or <c>null</c> when the day has none.</summary>
    public IReadOnlyDictionary<string, DailyBar>? RawDay(DateOnly date) => Day(date);

    /// <summary>
    /// A bar of an earlier day in the total-return prices of the view's morning (docs/holding-period.md 5.3, 5.6):
    /// OHLC multiplied by price factors and known cash-dividend factors; volume divided by price factors only
    /// (cash dividends do not change share count). Never used for <c>SessionSummary.PreviousClose</c>.
    /// </summary>
    public static DailyBar Adjust(PriceAdjustmentView view, DailyBar bar)
    {
        ArgumentNullException.ThrowIfNull(view);
        ArgumentNullException.ThrowIfNull(bar);
        var priceFactor = view.Cumulative(bar.Symbol, bar.Date);
        var totalFactor = priceFactor * view.CumulativeDividend(bar.Symbol, bar.Date);
        if (priceFactor == 1m && totalFactor == 1m)
        {
            return bar;
        }

        return bar with
        {
            Open = bar.Open * totalFactor,
            High = bar.High * totalFactor,
            Low = bar.Low * totalFactor,
            Close = bar.Close * totalFactor,
            Volume = priceFactor == 1m
                ? bar.Volume
                : (long)Math.Round(bar.Volume / priceFactor, MidpointRounding.AwayFromZero)
        };
    }

    private IReadOnlyDictionary<string, DailyBar>? Day(DateOnly date)
    {
        lock (_gate)
        {
            if (!_days.TryGetValue(date, out var bars))
            {
                bars = _read(date);
                _days[date] = bars;
            }

            return bars;
        }
    }
}
