using Stonk.Backtest.Data;
using Stonk.Core.Interfaces;
using Stonk.Core.MarketData;
using Stonk.Core.Models;

namespace Stonk.Backtest;

/// <param name="IsConsistent">True when the rule made the same signals before the cut in both runs.</param>
public sealed record LookAheadProbeResult(bool IsConsistent, IReadOnlyList<string> Differences);

/// <summary>
/// Shows up a rule that knows the future through a side door.
///
/// The engine itself never hands a rule a bar before it closed. A rule could
/// still cheat by getting the data some other way (reading the files, being
/// built with the whole data set). This probe runs the rule twice: on the data
/// as it is, and on a copy in which every bar from a cut time onward is changed.
/// An honest rule cannot tell the two apart before the cut, so its signals up to
/// the cut are the same. A rule whose earlier signals differ used later bars.
/// </summary>
public static class LookAheadProbe
{
    /// <param name="createStrategy">
    /// Builds a fresh rule for a run. It receives the data of that run, as a
    /// cheating rule would get hold of it; an honest rule ignores it.
    /// </param>
    public static async Task<LookAheadProbeResult> RunAsync(
        InMemoryMinuteBarSource data,
        DateOnly cutDate,
        TimeOnly cutTime,
        Func<IMinuteBarSource, ITradingStrategy> createStrategy,
        IWatchlistSource watchlist,
        BacktestSettings settings,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(data);
        ArgumentNullException.ThrowIfNull(createStrategy);

        var changed = data.Transform(bar => IsFromCut(bar.Date, bar.Time, cutDate, cutTime) ? Change(bar) : bar);

        var original = await new BacktestEngine(data, watchlist, settings)
            .RunAsync(createStrategy(data), cancellationToken).ConfigureAwait(false);
        var altered = await new BacktestEngine(changed, watchlist, settings)
            .RunAsync(createStrategy(changed), cancellationToken).ConfigureAwait(false);

        // A signal stamped at or before the cut was decided on bars that are the same in both runs.
        var before = original.Signals.Where(s => IsDecidedByCut(s, cutDate, cutTime)).ToList();
        var after = altered.Signals.Where(s => IsDecidedByCut(s, cutDate, cutTime)).ToList();

        var differences = new List<string>();
        for (var i = 0; i < Math.Max(before.Count, after.Count); i++)
        {
            var a = i < before.Count ? before[i] : null;
            var b = i < after.Count ? after[i] : null;
            if (a != b)
            {
                differences.Add($"signal #{i + 1} before the cut: [{Describe(a)}] with the real later bars, [{Describe(b)}] with changed later bars");
            }
        }

        return new LookAheadProbeResult(differences.Count == 0, differences.AsReadOnly());
    }

    /// <summary>
    /// The daily probe (docs/holding-period.md 4.2): runs the rule twice, on the data as it is and on a copy in which
    /// every daily bar dated on or after <paramref name="cutDate"/>, every feed rank of a day after it and every minute
    /// bar of a day after it is changed. A rule that judges from yesterday's finished daily bars and the morning's feed
    /// cannot tell the two apart up to the cut date, so its signals on and before it are the same.
    /// </summary>
    public static async Task<LookAheadProbeResult> RunDailyAsync(
        InMemoryMinuteBarSource data,
        IReadOnlyDictionary<DateOnly, IReadOnlyList<DailyBar>> dailyBars,
        IReadOnlyDictionary<DateOnly, IReadOnlyDictionary<string, int>> ranks,
        int topN,
        DateOnly cutDate,
        Func<ITradingStrategy> createStrategy,
        BacktestSettings settings,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(data);
        ArgumentNullException.ThrowIfNull(dailyBars);
        ArgumentNullException.ThrowIfNull(ranks);
        ArgumentNullException.ThrowIfNull(createStrategy);

        var changedData = data.Transform(bar => bar.Date > cutDate ? Change(bar) : bar);
        var changedDaily = dailyBars.ToDictionary(
            d => d.Key,
            d => (IReadOnlyList<DailyBar>)d.Value.Select(b => b.Date >= cutDate ? Change(b) : b).ToList());
        var changedRanks = ranks.ToDictionary(
            d => d.Key,
            d => d.Key > cutDate ? Reverse(d.Value) : d.Value);

        var original = await RunDaily(data, dailyBars, ranks, topN, createStrategy(), settings, cancellationToken).ConfigureAwait(false);
        var altered = await RunDaily(changedData, changedDaily, changedRanks, topN, createStrategy(), settings, cancellationToken).ConfigureAwait(false);

        var before = original.Signals.Where(s => s.Date <= cutDate).ToList();
        var after = altered.Signals.Where(s => s.Date <= cutDate).ToList();
        var differences = new List<string>();
        for (var i = 0; i < Math.Max(before.Count, after.Count); i++)
        {
            var a = i < before.Count ? before[i] : null;
            var b = i < after.Count ? after[i] : null;
            if (a != b)
            {
                differences.Add($"signal #{i + 1} up to the cut day: [{Describe(a)}] with the real later days, [{Describe(b)}] with changed later days");
            }
        }

        return new LookAheadProbeResult(differences.Count == 0, differences.AsReadOnly());
    }

    private static Task<BacktestResult> RunDaily(
        InMemoryMinuteBarSource data,
        IReadOnlyDictionary<DateOnly, IReadOnlyList<DailyBar>> dailyBars,
        IReadOnlyDictionary<DateOnly, IReadOnlyDictionary<string, int>> ranks,
        int topN,
        ITradingStrategy strategy,
        BacktestSettings settings,
        CancellationToken cancellationToken)
    {
        var history = new Core.Strategies.DailyBarHistory(
            dailyBars.Keys,
            date => dailyBars.TryGetValue(date, out var bars) ? bars.ToDictionary(b => b.Symbol, StringComparer.Ordinal) : null);
        return new BacktestEngine(data, new RankedWatchlist(ranks, topN), settings, history).RunAsync(strategy, cancellationToken);
    }

    private static IReadOnlyDictionary<string, int> Reverse(IReadOnlyDictionary<string, int> ranks)
    {
        var worst = ranks.Count == 0 ? 0 : ranks.Values.Max();
        return ranks.ToDictionary(r => r.Key, r => worst + 1 - r.Value, StringComparer.Ordinal);
    }

    // A different but still valid daily bar.
    private static DailyBar Change(DailyBar bar)
    {
        var ticks = 3 + bar.Date.Day % 5;
        return bar with
        {
            Open = KrxTickSize.StepUp(bar.Close, ticks),
            Close = KrxTickSize.StepUp(bar.Open, ticks),
            High = KrxTickSize.StepUp(bar.High, ticks),
            Low = KrxTickSize.StepUp(bar.Low, ticks),
            Volume = bar.Volume + 1000
        };
    }

    private static bool IsFromCut(DateOnly date, TimeOnly time, DateOnly cutDate, TimeOnly cutTime) =>
        date > cutDate || (date == cutDate && time >= cutTime);

    private static bool IsDecidedByCut(SignalRecord signal, DateOnly cutDate, TimeOnly cutTime) =>
        signal.Date < cutDate || (signal.Date == cutDate && signal.Time <= cutTime);

    // A different but still valid bar: prices moved up the tick grid, open and close swapped.
    private static MinuteBar Change(MinuteBar bar)
    {
        var ticks = 3 + bar.Time.Minute % 5;
        return bar with
        {
            Open = KrxTickSize.StepUp(bar.Close, ticks),
            Close = KrxTickSize.StepUp(bar.Open, ticks),
            High = KrxTickSize.StepUp(bar.High, ticks),
            Low = KrxTickSize.StepUp(bar.Low, ticks),
            Volume = bar.Volume + 1000
        };
    }

    private static string Describe(SignalRecord? signal) => signal is null
        ? "no signal"
        : $"{signal.Date:yyyy-MM-dd} {signal.Time:HH\\:mm} {signal.Side} {signal.Quantity} {signal.Symbol}";
}
