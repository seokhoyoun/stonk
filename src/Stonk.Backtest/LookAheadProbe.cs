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
