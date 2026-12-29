using System.Globalization;
using System.Text;
using Stonk.Backtest.Data;
using Stonk.Backtest.LongHistory;
using Stonk.Core.Interfaces;
using Stonk.Core.MarketData;
using Stonk.Core.Models;
using Stonk.Core.Rules.Blocks;
using Stonk.Core.Strategies;

namespace Stonk.Backtest;

/// <summary>
/// The fast daily-only backtest (docs/holding-period.md 7.3): a combination of only daily blocks with a multi-day holding
/// decides from yesterday's daily bars, today's feed and its holdings, never from today's minute bars (4.4). So it is run
/// by the same engine and the same rule code on a skeleton of each day made from its daily bar: the open at 09:00, the
/// decision bar, the bar after it, the buy bar and the bar after that at the open, and the close at the last minute.
/// The rule gives the same decisions as on minute bars; only the fills differ: at the day's open moved
/// <see cref="DefaultExtraTicks"/> more ticks against the order (the intraday move it cannot see).
/// </summary>
public static class DailyBacktest
{
    /// <summary>Ticks added against every fill (초안: one for the unknown move from the open to the decision bar).</summary>
    public const int DefaultExtraTicks = 1;

    /// <summary>The source name of the skeleton bars, in the report's data sources.</summary>
    public const string SourceName = "daily-skeleton";

    /// <summary>Why <paramref name="strategy"/> cannot run on daily bars only, or <c>null</c> when it can.</summary>
    public static string? WhyNot(ITradingStrategy strategy) => (strategy is Search.FastBlockRule fast ? fast.Reference : strategy) switch
    {
        BlockRule { Holding: null } => "a format 2 combination is same-day and reads minute bars",
        BlockRule { Holding.IsMultiDay: false } => "a same-day holding reads minute bars (exitByMinute and the minute exits)",
        BlockRule { HasMinuteEntry: true } => "a minute entry block reads today's minute bars",
        BlockRule { DecisionBar: null } => "the combination has no decisionMinute",
        BlockRule => null,
        _ => "only a block combination of recipe format 3 can run on daily bars"
    };

    /// <summary>Runs <paramref name="strategy"/> on the daily bars of <paramref name="daily"/> (the days of <paramref name="settings"/>'s range).</summary>
    public static async Task<BacktestResult> RunAsync(
        DailyBarHistory daily,
        IWatchlistSource watchlist,
        BacktestSettings settings,
        ITradingStrategy strategy,
        PriceAdjustments? adjustments = null,
        int extraTicks = DefaultExtraTicks,
        SearchDelistings? delistings = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(daily);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentOutOfRangeException.ThrowIfNegative(extraTicks);
        if (WhyNot(strategy) is { } problem)
        {
            throw new ArgumentException($"This rule cannot run on daily bars only: {problem}.", nameof(strategy));
        }

        var rule = strategy is Search.FastBlockRule fast ? fast.Reference : (BlockRule)strategy;
        var source = SkeletonSource(daily, settings.Risk.MarketSession, rule.DecisionBar!.Value);
        return await RunOnAsync(source, daily, watchlist, settings, strategy, adjustments, extraTicks, delistings, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The skeleton bars of <paramref name="daily"/> for a rule deciding on the bar starting at <paramref name="decision"/>.</summary>
    public static IMinuteBarSource SkeletonSource(DailyBarHistory daily, Stonk.Core.Models.MarketSessionConfig session, TimeOnly decision)
    {
        ArgumentNullException.ThrowIfNull(daily);
        ArgumentNullException.ThrowIfNull(session);
        return new DailySkeletonSource(daily, session.MarketOpenTime, decision, session.MarketCloseTime.AddMinutes(-1));
    }

    /// <summary>
    /// <see cref="RunAsync"/> on skeleton bars made by <see cref="SkeletonSource"/> (perhaps limited to some days): the
    /// search shares one skeleton per decision minute between its runs (docs/holding-period.md 8.3).
    /// </summary>
    public static async Task<BacktestResult> RunOnAsync(
        IMinuteBarSource source,
        DailyBarHistory daily,
        IWatchlistSource watchlist,
        BacktestSettings settings,
        ITradingStrategy strategy,
        PriceAdjustments? adjustments = null,
        int extraTicks = DefaultExtraTicks,
        SearchDelistings? delistings = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(settings);
        if (WhyNot(strategy) is { } problem)
        {
            throw new ArgumentException($"This rule cannot run on daily bars only: {problem}.", nameof(strategy));
        }

        var fastSettings = settings with
        {
            Fills = settings.Fills with { SlippageTicks = settings.Fills.SlippageTicks + extraTicks },
            ValuationTicks = settings.EffectiveValuationTicks
        };
        var result = await new BacktestEngine(source, watchlist, fastSettings, daily, adjustments, delistings)
            .RunAsync(strategy, cancellationToken)
            .ConfigureAwait(false);
        return result with
        {
            Engine = "daily",
            Notes = [$"빠른 판 (일봉만, docs/holding-period.md 7.3): 체결은 그날 시가에서 {fastSettings.Fills.AdverseTicks}틱 불리하게 (분봉 엔진의 {settings.Fills.AdverseTicks}틱 + {extraTicks}틱).", .. result.Notes]
        };
    }

    /// <summary>
    /// The minute engine against the fast one on the same days (docs/holding-period.md 7.3, 8.3): whether the decisions
    /// are the same, and how much the fast fills differ. Positive differences mean the fast engine filled worse.
    /// </summary>
    public static EngineComparison Compare(BacktestResult minute, BacktestResult fast)
    {
        ArgumentNullException.ThrowIfNull(minute);
        ArgumentNullException.ThrowIfNull(fast);

        static (DateOnly, string, OrderSide, string) Key(SignalRecord s) => (s.Date, s.Symbol, s.Side, s.Reason);
        var a = minute.Signals.Select(Key).ToList();
        var b = fast.Signals.Select(Key).ToList();
        var differences = new List<string>();
        for (var i = 0; i < Math.Max(a.Count, b.Count); i++)
        {
            var x = i < a.Count ? a[i] : default;
            var y = i < b.Count ? b[i] : default;
            if (x != y)
            {
                differences.Add(string.Create(
                    CultureInfo.InvariantCulture,
                    $"#{i + 1}: 분봉 [{(i < a.Count ? $"{x.Item1:yyyy-MM-dd} {x.Item2} {x.Item3}" : "없음")}] 빠른 판 [{(i < b.Count ? $"{y.Item1:yyyy-MM-dd} {y.Item2} {y.Item3}" : "없음")}]"));
            }
        }

        // Fills of the same signals, matched in order per (day, symbol, side).
        var fastFills = fast.Fills.Where(f => f.Kind == FillKind.Signal)
            .GroupBy(f => (f.Date, f.Symbol, f.Side))
            .ToDictionary(g => g.Key, g => new Queue<FillRecord>(g));
        var ticks = new List<decimal>();
        var basisPoints = new List<decimal>();
        foreach (var m in minute.Fills.Where(f => f.Kind == FillKind.Signal))
        {
            if (!fastFills.TryGetValue((m.Date, m.Symbol, m.Side), out var queue) || queue.Count == 0)
            {
                continue;
            }

            var f = queue.Dequeue();
            var worse = m.Side == OrderSide.Buy ? f.Price - m.Price : m.Price - f.Price;
            ticks.Add(worse / KrxTickSize.At(m.Price));
            basisPoints.Add(m.Price == 0m ? 0m : worse / m.Price * 10_000m);
        }

        return new EngineComparison(
            a.Count,
            b.Count,
            differences.AsReadOnly(),
            ticks.Count,
            ticks.Count == 0 ? 0m : ticks.Average(),
            basisPoints.Count == 0 ? 0m : basisPoints.Average(),
            HoldingPeriodSummary.From(minute),
            HoldingPeriodSummary.From(fast));
    }
}

/// <summary>What <see cref="DailyBacktest.Compare"/> found.</summary>
/// <param name="MeanTicksWorse">Mean of (fast fill − minute fill) in ticks, against the order: positive when the fast engine filled worse.</param>
/// <param name="MeanBasisPointsWorse">The same in basis points of the minute fill price.</param>
public sealed record EngineComparison(
    int MinuteSignals,
    int FastSignals,
    IReadOnlyList<string> SignalDifferences,
    int MatchedFills,
    decimal MeanTicksWorse,
    decimal MeanBasisPointsWorse,
    HoldingPeriodSummary Minute,
    HoldingPeriodSummary Fast)
{
    /// <summary>The design's promise (7.3, 8.3): the fast engine does not fill better on average.</summary>
    public bool FastIsNotBetter => MeanTicksWorse >= 0m;

    public string Describe()
    {
        var invariant = CultureInfo.InvariantCulture;
        var b = new StringBuilder();
        b.AppendLine("== 분봉 엔진과 빠른 판(일봉만) 대조 (docs/holding-period.md 7.3) ==");
        b.AppendLine(SignalDifferences.Count == 0
            ? $"신호(날, 종목, 매수·매도, 사유): 같음 ({MinuteSignals}건)"
            : $"신호(날, 종목, 매수·매도, 사유): 다름 {SignalDifferences.Count}건 (분봉 {MinuteSignals}건, 빠른 판 {FastSignals}건). " +
              "평균 매수가로 재는 청산(손절, 추적 손절, 목표 수익)은 체결 값이 달라 경계에서 갈릴 수 있고, 분봉이 빠진 판단 분은 분봉 엔진이 건너뜁니다.");
        foreach (var line in SignalDifferences.Take(10))
        {
            b.AppendLine("  " + line);
        }

        b.AppendLine(string.Create(invariant,
            $"같은 신호의 체결 {MatchedFills}건: 빠른 판이 평균 {MeanTicksWorse:0.###}틱 ({MeanBasisPointsWorse:0.##}bp) 불리 (+ 면 빠른 판이 더 나쁨)"));
        b.AppendLine(FastIsNotBetter
            ? "빠른 판이 평균적으로 분봉 엔진보다 낫지 않음: 예"
            : "빠른 판이 평균적으로 분봉 엔진보다 낫지 않음: 아니오 — 빠른 판의 틱(--fast-extra-ticks)을 더해야 합니다");
        b.AppendLine(string.Create(invariant,
            $"끝 청산 가치: 분봉 {Minute.LiquidationValueEnd:#,0}원 (연 환산 {Minute.AnnualizedReturnRate * 100m:0.00}%, 낙폭 {Minute.MaxDrawdownRate * 100m:0.00}%), " +
            $"빠른 판 {Fast.LiquidationValueEnd:#,0}원 (연 환산 {Fast.AnnualizedReturnRate * 100m:0.00}%, 낙폭 {Fast.MaxDrawdownRate * 100m:0.00}%)"));
        return b.ToString();
    }
}

/// <summary>
/// Fast path for <see cref="BacktestEngine"/> over a <see cref="DailySkeletonSource"/> (directly or through
/// <see cref="Search.DateLimitedMinuteBarSource"/> / <see cref="Search.DaySetMinuteBarSource"/>): avoids caching
/// ephemeral skeleton bars in <c>RegularSessionCache</c>/<c>TimelineCache</c> and skips allocating bars just to read
/// yesterday's close.
/// </summary>
internal interface IFastSkeletonSource
{
    bool MatchesSession(TimeOnly open, TimeOnly close);

    IReadOnlyList<TimeOnly> FixedTimeline { get; }

    string SourceName { get; }

    MinuteBar[]? TryReadSessionBars(DateOnly date, string symbol);

    decimal? TryGetLastClose(DateOnly date, string symbol);
}

internal static class FastSkeletonHelper
{
    public static IFastSkeletonSource? TryUnwrap(IMinuteBarSource source) => source switch
    {
        DailySkeletonSource s => s,
        Search.DateLimitedMinuteBarSource d => TryUnwrap(d.Inner) is { } inner ? new DateLimitedSkeleton(inner, d.LastDate) : null,
        Search.DaySetMinuteBarSource ds => TryUnwrap(ds.Inner) is { } inner ? new DaySetSkeleton(inner, ds) : null,
        _ => null
    };

    private sealed class DateLimitedSkeleton(IFastSkeletonSource inner, DateOnly lastDate) : IFastSkeletonSource
    {
        public bool MatchesSession(TimeOnly open, TimeOnly close) => inner.MatchesSession(open, close);

        public IReadOnlyList<TimeOnly> FixedTimeline => inner.FixedTimeline;

        public string SourceName => inner.SourceName;

        public MinuteBar[]? TryReadSessionBars(DateOnly date, string symbol) =>
            date <= lastDate ? inner.TryReadSessionBars(date, symbol) : null;

        public decimal? TryGetLastClose(DateOnly date, string symbol) =>
            date <= lastDate ? inner.TryGetLastClose(date, symbol) : null;
    }

    private sealed class DaySetSkeleton(IFastSkeletonSource inner, Search.DaySetMinuteBarSource gate) : IFastSkeletonSource
    {
        public bool MatchesSession(TimeOnly open, TimeOnly close) => inner.MatchesSession(open, close);

        public IReadOnlyList<TimeOnly> FixedTimeline => inner.FixedTimeline;

        public string SourceName => inner.SourceName;

        public MinuteBar[]? TryReadSessionBars(DateOnly date, string symbol) =>
            gate.Allows(date) ? inner.TryReadSessionBars(date, symbol) : null;

        public decimal? TryGetLastClose(DateOnly date, string symbol) =>
            gate.Allows(date) ? inner.TryGetLastClose(date, symbol) : null;
    }
}

/// <summary>
/// Minute "bars" made from daily bars for <see cref="DailyBacktest"/>: per symbol and day, the open at the market open,
/// at the decision bar and the three bars after it, and the close at the last minute. Prices as they traded.
/// Stateless and lock-free: builds ephemeral bars directly from <see cref="IndexedDailyBars"/> so sharing one skeleton
/// per decision minute across a full search adds essentially zero retained memory.
/// </summary>
internal sealed class DailySkeletonSource : IMinuteBarSource, IFastSkeletonSource
{
    private readonly IndexedDailyBars _index;
    private readonly TimeOnly[] _openTimes;
    private readonly TimeOnly _closeTime;
    private readonly TimeOnly[] _timeline;

    public DailySkeletonSource(DailyBarHistory daily, TimeOnly marketOpen, TimeOnly decision, TimeOnly closeBar)
    {
        _index = IndexedDailyBars.For(daily);
        _openTimes = new[] { marketOpen, decision, decision.AddMinutes(1), decision.AddMinutes(2), decision.AddMinutes(3) }
            .Where(t => t < closeBar)
            .Distinct()
            .Order()
            .ToArray();
        _closeTime = closeBar;
        _timeline = new TimeOnly[_openTimes.Length + 1];
        Array.Copy(_openTimes, _timeline, _openTimes.Length);
        _timeline[_openTimes.Length] = closeBar;
    }

    public IReadOnlyList<TimeOnly> FixedTimeline => _timeline;

    public string SourceName => DailyBacktest.SourceName;

    public bool MatchesSession(TimeOnly open, TimeOnly close) =>
        (_openTimes.Length == 0 ? _closeTime >= open : _openTimes[0] >= open) && _closeTime <= close;

    public IReadOnlyList<DateOnly> ListDates() => _index.Dates;

    public IReadOnlyList<string> ListSymbols(DateOnly date) => _index.ListSymbols(date);

    public decimal? TryGetLastClose(DateOnly date, string symbol) =>
        _index.TryGetRawBar(date, symbol) is { } bar && bar.Open > 0m && bar.Close > 0m ? bar.Close : null;

    public MinuteBar[]? TryReadSessionBars(DateOnly date, string symbol)
    {
        var bar = _index.TryGetRawBar(date, symbol);
        if (bar is null || bar.Open <= 0m || bar.Close <= 0m)
        {
            return null;
        }

        var count = _openTimes.Length;
        var bars = new MinuteBar[count + 1];
        var open = bar.Open;
        var volume = bar.Volume;
        for (var i = 0; i < count; i++)
        {
            bars[i] = new MinuteBar(symbol, date, _openTimes[i], open, open, open, open, volume);
        }

        var close = bar.Close;
        bars[count] = new MinuteBar(symbol, date, _closeTime, close, close, close, close, volume);
        return bars;
    }

    public MinuteBarFileContent? TryRead(DateOnly date, string symbol)
    {
        var bars = TryReadSessionBars(date, symbol);
        return bars is null ? null : new MinuteBarFileContent(symbol, date, DailyBacktest.SourceName, bars, false);
    }
}
