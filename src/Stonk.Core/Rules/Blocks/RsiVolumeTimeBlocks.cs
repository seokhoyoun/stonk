using Stonk.Core.Models;

namespace Stonk.Core.Rules.Blocks;

/// <summary>
/// The day's RSI by Wilder's method over <c>period</c> bars, from the closes of
/// the day's bars (docs/rule-blocks.md 1.3).
///
/// <list type="bullet">
/// <item>The changes are close − previous close, from the day's second bar on; the
/// day's first bar has no change (yesterday's close is not used).</item>
/// <item>The first average gain and loss are the plain averages of the first
/// <c>period</c> changes, so the first RSI is that of bar index <c>period</c> (the
/// <c>period</c>+1-th bar). After that each average is (previous × (period − 1) +
/// this change) / period.</item>
/// <item>RSI = 100 × gain / (gain + loss). When both are zero (no move at all) the
/// RSI is not known and every test on it is false.</item>
/// </list>
///
/// Comparisons are made without the last division: RSI ≥ level is
/// 100 × gain ≥ level × (gain + loss).
/// </summary>
public readonly record struct DayRsi(decimal AverageGain, decimal AverageLoss)
{
    /// <summary>
    /// The RSI of each of <paramref name="bars"/> that has one, oldest first: element
    /// <c>i</c> is the RSI of bar <c>period + i</c>. Empty with <c>period</c> bars or fewer.
    /// Reads the bars given and nothing after them.
    /// </summary>
    public static IReadOnlyList<DayRsi> Of(IReadOnlyList<MinuteBar> bars, int period)
    {
        ArgumentNullException.ThrowIfNull(bars);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(period);
        var list = new List<DayRsi>();
        if (bars.Count <= period)
        {
            return list;
        }

        var gain = 0m;
        var loss = 0m;
        for (var i = 1; i <= period; i++)
        {
            var change = bars[i].Close - bars[i - 1].Close;
            gain += Math.Max(change, 0m);
            loss += Math.Max(-change, 0m);
        }

        gain /= period;
        loss /= period;
        list.Add(new DayRsi(gain, loss));
        for (var i = period + 1; i < bars.Count; i++)
        {
            var change = bars[i].Close - bars[i - 1].Close;
            gain = (gain * (period - 1) + Math.Max(change, 0m)) / period;
            loss = (loss * (period - 1) + Math.Max(-change, 0m)) / period;
            list.Add(new DayRsi(gain, loss));
        }

        return list;
    }

    /// <summary>False when the price did not move at all over the averages: there is no RSI.</summary>
    public bool IsKnown => AverageGain + AverageLoss > 0m;

    /// <summary>The RSI itself (for reasons; the tests use <see cref="IsAtOrAbove"/>).</summary>
    public decimal Value => IsKnown ? 100m * AverageGain / (AverageGain + AverageLoss) : 0m;

    /// <summary>RSI ≥ <paramref name="level"/>, exactly. False when the RSI is not known.</summary>
    public bool IsAtOrAbove(decimal level) => IsKnown && 100m * AverageGain >= level * (AverageGain + AverageLoss);

    /// <summary>RSI &lt; <paramref name="level"/>, exactly. False when the RSI is not known.</summary>
    public bool IsBelow(decimal level) => IsKnown && !IsAtOrAbove(level);
}

/// <summary>
/// "과매도 탈출 (RSI)" as a block (docs/rule-blocks.md 1.3): the day's RSI
/// (<see cref="DayRsi"/>, <see cref="Period"/> bars) was under <see cref="Level"/>
/// on the bar before and is at or above it on the bar that just closed.
///
/// False until the day has <see cref="Period"/> + 2 bars (an RSI on the bar before
/// and on this one), and false when either RSI is not known (no move at all).
///
/// No look-ahead: it reads the closes of the day's bars up to and including the bar
/// being judged, never a later one, and not the previous day's.
/// </summary>
public sealed class RsiReboundBlock : EntryBlock
{
    public RsiReboundBlock(int period, decimal level)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(period);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(level);
        Period = period;
        Level = level;
        Numbers = new Dictionary<string, decimal> { ["period"] = period, ["level"] = level };
    }

    public int Period { get; }

    public decimal Level { get; }

    public override string Name => BlockCatalog.RsiRebound;

    public override IReadOnlyDictionary<string, decimal> Numbers { get; }

    public override string? Check(BlockDay day)
    {
        ArgumentNullException.ThrowIfNull(day);
        var rsi = DayRsi.Of(day.Bars, Period);
        if (rsi.Count < 2)
        {
            return null;
        }

        var before = rsi[^2];
        var now = rsi[^1];
        return before.IsBelow(Level) && now.IsAtOrAbove(Level)
            ? $"RSI({Period}) rose from {Format(Math.Round(before.Value, 2))} to {Format(Math.Round(now.Value, 2))}, through {Format(Level)}"
            : null;
    }
}

/// <summary>
/// "거래량 급증" as a block (docs/rule-blocks.md 1.3): the bar that just closed
/// traded at least <see cref="SurgeMultiple"/> times the average volume of the
/// <see cref="LookbackBars"/> bars right before it, and it rose (close &gt; open).
///
/// False until the day has <see cref="LookbackBars"/> bars before the bar being
/// judged, and false when those bars traded nothing (no average to compare with).
/// The lookback counts bars, not clock minutes: a minute with no bar is skipped.
///
/// No look-ahead: a bar's volume is what traded within that minute
/// (docs/minute-bar-format.md); the block reads the bar being judged and the bars
/// of the day before it.
///
/// The comparison is made without the division: volume × lookback ≥ multiple × Σ volume.
/// </summary>
public sealed class VolumeSurgeBlock : EntryBlock
{
    public VolumeSurgeBlock(decimal surgeMultiple, int lookbackBars)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(surgeMultiple);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(lookbackBars);
        SurgeMultiple = surgeMultiple;
        LookbackBars = lookbackBars;
        Numbers = new Dictionary<string, decimal> { ["surgeMultiple"] = surgeMultiple, ["lookbackMinutes"] = lookbackBars };
    }

    public decimal SurgeMultiple { get; }

    /// <summary>The number <c>lookbackMinutes</c>: how many bars before the last make the average.</summary>
    public int LookbackBars { get; }

    public override string Name => BlockCatalog.VolumeSurge;

    public override IReadOnlyDictionary<string, decimal> Numbers { get; }

    public override string? Check(BlockDay day)
    {
        ArgumentNullException.ThrowIfNull(day);
        var bars = day.Bars;
        if (bars.Count <= LookbackBars)
        {
            return null;
        }

        var last = day.Last;
        if (last.Close <= last.Open)
        {
            return null;
        }

        long sum = 0;
        for (var i = bars.Count - 1 - LookbackBars; i < bars.Count - 1; i++)
        {
            sum += bars[i].Volume;
        }

        if (sum <= 0)
        {
            return null;
        }

        return (decimal)last.Volume * LookbackBars >= SurgeMultiple * sum
            ? $"volume {last.Volume} is {Format(Math.Round((decimal)last.Volume * LookbackBars / sum, 2))}x the {LookbackBars}-bar average {Format(Math.Round((decimal)sum / LookbackBars, 2))} on a rising bar"
            : null;
    }
}

/// <summary>
/// "시간대" as a block (docs/rule-blocks.md 1.3): the bar that just closed started
/// within [<see cref="StartMinute"/>, <see cref="StartMinute"/> +
/// <see cref="LengthMinutes"/>) minutes after the market open. A bar is in the
/// window by its start time: with start 30 and length 15 the bars 09:30 to 09:44
/// are in it.
///
/// It only narrows the other blocks: a combination of time windows alone is refused
/// (<see cref="EntryBlockType.StandsAlone"/>). Because the interpreter buys on the
/// bar where the combination turns true, a combination whose other blocks were
/// already true before the window buys on the window's first bar.
///
/// No look-ahead: it reads only the time of the bar being judged.
/// </summary>
public sealed class TimeWindowBlock : EntryBlock
{
    public TimeWindowBlock(int startMinute, int lengthMinutes, TimeOnly marketOpen)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(startMinute);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(lengthMinutes);
        StartMinute = startMinute;
        LengthMinutes = lengthMinutes;
        MarketOpen = marketOpen;
        Numbers = new Dictionary<string, decimal> { ["startMinute"] = startMinute, ["lengthMinutes"] = lengthMinutes };
    }

    public int StartMinute { get; }

    public int LengthMinutes { get; }

    public TimeOnly MarketOpen { get; }

    public override string Name => BlockCatalog.TimeWindow;

    public override IReadOnlyDictionary<string, decimal> Numbers { get; }

    public override string? Check(BlockDay day)
    {
        ArgumentNullException.ThrowIfNull(day);
        var time = day.Last.Time;
        if (time < MarketOpen)
        {
            return null;
        }

        var minute = (int)(time - MarketOpen).TotalMinutes;
        return minute >= StartMinute && minute < StartMinute + LengthMinutes
            ? $"bar {time:HH\\:mm} is in the window {MarketOpen.AddMinutes(StartMinute):HH\\:mm}-{MarketOpen.AddMinutes(StartMinute + LengthMinutes):HH\\:mm}"
            : null;
    }
}
