using System.Globalization;
using Stonk.Core.Models;

namespace Stonk.Core.Rules.Blocks;

/// <summary>
/// What a block may read: the day's finished bars from the market open up to and
/// including the bar being judged, and the previous day's close (known before the
/// open). Nothing else. The interpreter also hands a block the day cut one bar
/// shorter, to see whether the combination was already true on the bar before.
/// </summary>
/// <param name="Bars">Finished bars at or after the open, oldest first. Never empty.</param>
/// <param name="PreviousClose">The previous trading day's close, or <c>null</c> when it is not known.</param>
public sealed record BlockDay(IReadOnlyList<MinuteBar> Bars, decimal? PreviousClose)
{
    /// <summary>The bar being judged.</summary>
    public MinuteBar Last => Bars[^1];

    /// <summary>
    /// Finished daily bars up to yesterday, adjusted to this morning (docs/holding-period.md 4.2), for daily blocks.
    /// Empty when none are known. Minute blocks do not read it.
    /// </summary>
    public IReadOnlyList<DailyBar> DailyBars { get; init; } = [];

    /// <summary>The symbol's rank in today's feed, or <c>null</c>, for <c>mf-rank</c>.</summary>
    public int? Rank { get; init; }
}

/// <summary>
/// An entry block (docs/rule-blocks.md 1.1): answers "is this true on the bar that
/// just closed". It keeps no memory between calls and reads only the
/// <see cref="BlockDay"/> it is handed.
/// </summary>
public abstract class EntryBlock
{
    /// <summary>The block's name in a recipe, e.g. <c>opening-range-breakout</c>.</summary>
    public abstract string Name { get; }

    /// <summary>
    /// The block's numbers as a recipe sets them, for the signal's reason and to
    /// rebuild the block's setting.
    /// </summary>
    public abstract IReadOnlyDictionary<string, decimal> Numbers { get; }

    /// <summary>Why the block is true on <see cref="BlockDay.Last"/>, or <c>null</c> when it is not.</summary>
    public abstract string? Check(BlockDay day);

    /// <summary>The block and its numbers, for the signal's reason: <c>name(a=1, b=2)</c>.</summary>
    public string Label =>
        $"{Name}({string.Join(", ", Numbers.Select(n => $"{n.Key}={n.Value.ToString("0.####", CultureInfo.InvariantCulture)}"))})";

    protected static string Format(decimal value) => value.ToString("0.####", CultureInfo.InvariantCulture);
}

/// <summary>What an exit block may read: the day, the bar that just closed and the holding's average purchase price.</summary>
/// <param name="Context">The rule's whole input for this bar.</param>
/// <param name="Day">The day's bars from the open (empty when the bar that closed is before the open).</param>
/// <param name="AveragePurchasePrice">The holding's average purchase price.</param>
public sealed record ExitInput(StrategyContext Context, IReadOnlyList<MinuteBar> Day, decimal AveragePurchasePrice);

/// <summary>
/// An exit block (docs/rule-blocks.md 1.4): answers "sell the holding now". The
/// interpreter asks the exits in order and sells everything on the first one that
/// answers.
/// </summary>
public abstract class ExitBlock
{
    /// <summary>The block's name.</summary>
    public abstract string Name { get; }

    /// <summary>Why to sell now, or <c>null</c> to keep holding.</summary>
    public abstract string? Check(ExitInput input);

    protected static string Format(decimal value) => value.ToString("0.####", CultureInfo.InvariantCulture);
}

/// <summary>Exit 1 (always there): from this market time on, sell and buy nothing new.</summary>
public sealed class LatestHoldingTimeExit(TimeOnly exitBy) : ExitBlock
{
    public TimeOnly ExitBy { get; } = exitBy;

    public override string Name => "exitByMinute";

    public override string? Check(ExitInput input) =>
        input.Context.LastBar.CloseTime >= ExitBy ? $"latest holding time {ExitBy:HH\\:mm}" : null;
}

/// <summary>Exit 2 (always there): the last close is this many percent above the average purchase price.</summary>
public sealed class TakeProfitExit(decimal percent) : ExitBlock
{
    public decimal Percent { get; } = percent;

    public override string Name => "takeProfitPercent";

    public override string? Check(ExitInput input) =>
        input.AveragePurchasePrice > 0m && input.Context.LastPrice >= input.AveragePurchasePrice * (1m + Percent / 100m)
            ? $"take profit {Format(Percent)}%"
            : null;
}

/// <summary>Exit 3 (always there): the last close is this many percent below the average purchase price.</summary>
public sealed class StopLossExit(decimal percent) : ExitBlock
{
    public decimal Percent { get; } = percent;

    public override string Name => "stopLossPercent";

    public override string? Check(ExitInput input) =>
        input.AveragePurchasePrice > 0m && input.Context.LastPrice <= input.AveragePurchasePrice * (1m - Percent / 100m)
            ? $"stop loss {Format(Percent)}%"
            : null;
}

/// <summary>
/// "장 초반 고가 돌파" as a block: true only on the first bar after the opening
/// range that closes above the range's high (the same test as
/// <see cref="OpeningRangeBreakoutRule"/>).
///
/// No look-ahead: it reads the bars of the day up to the bar being judged and
/// nothing else; the range is made of bars that finished before it.
/// </summary>
public sealed class OpeningRangeBreakoutBlock : EntryBlock
{
    public OpeningRangeBreakoutBlock(int rangeMinutes, TimeOnly marketOpen)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(rangeMinutes);
        RangeMinutes = rangeMinutes;
        RangeEnd = marketOpen.AddMinutes(rangeMinutes);
        Numbers = new Dictionary<string, decimal> { ["rangeMinutes"] = rangeMinutes };
    }

    public int RangeMinutes { get; }

    /// <summary>Market time the opening range ends; a bar starting here is the first that can break it.</summary>
    public TimeOnly RangeEnd { get; }

    public override string Name => BlockCatalog.OpeningRangeBreakout;

    public override IReadOnlyDictionary<string, decimal> Numbers { get; }

    public override string? Check(BlockDay day)
    {
        ArgumentNullException.ThrowIfNull(day);
        var bars = day.Bars;
        var last = bars[^1];
        if (last.Time < RangeEnd)
        {
            return null; // the range is still forming
        }

        var rangeCount = 0;
        var high = decimal.MinValue;
        while (rangeCount < bars.Count && bars[rangeCount].Time < RangeEnd)
        {
            high = Math.Max(high, bars[rangeCount].High);
            rangeCount++;
        }

        if (rangeCount == 0 || last.Close <= high)
        {
            return null; // no bar in the range (a late open), or no close above it
        }

        // Only the first close above the range high is a break.
        for (var i = rangeCount; i < bars.Count - 1; i++)
        {
            if (bars[i].Close > high)
            {
                return null;
            }
        }

        return $"close {Format(last.Close)} broke the {RangeMinutes}-minute opening high {Format(high)}";
    }
}

/// <summary>
/// "과하게 빠진 뒤 반등" as a block: the day's high so far, the lowest low after it,
/// and the last close; true while the low is at least <see cref="DropPercent"/>
/// under the high and the close at least <see cref="ReboundPercent"/> above the
/// low (the same test as <see cref="OversoldReboundRule"/>; the interpreter buys
/// only on the bar where it turns true).
///
/// No look-ahead: it reads the bars of the day up to the bar being judged and
/// nothing else.
/// </summary>
public sealed class OversoldReboundBlock : EntryBlock
{
    public OversoldReboundBlock(decimal dropPercent, decimal reboundPercent)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(dropPercent);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(reboundPercent);
        DropPercent = dropPercent;
        ReboundPercent = reboundPercent;
        Numbers = new Dictionary<string, decimal> { ["dropPercent"] = dropPercent, ["reboundPercent"] = reboundPercent };
    }

    public decimal DropPercent { get; }

    public decimal ReboundPercent { get; }

    public override string Name => BlockCatalog.OversoldRebound;

    public override IReadOnlyDictionary<string, decimal> Numbers { get; }

    public override string? Check(BlockDay day)
    {
        ArgumentNullException.ThrowIfNull(day);
        var bars = day.Bars;
        var count = bars.Count;
        if (count < 2)
        {
            return null;
        }

        var highIndex = 0;
        for (var i = 1; i < count; i++)
        {
            if (bars[i].High > bars[highIndex].High)
            {
                highIndex = i;
            }
        }

        if (highIndex >= count - 1)
        {
            return null; // the high is the last bar: nothing has fallen yet
        }

        var high = bars[highIndex].High;
        var low = decimal.MaxValue;
        for (var i = highIndex + 1; i < count; i++)
        {
            low = Math.Min(low, bars[i].Low);
        }

        var fell = low <= high * (1m - DropPercent / 100m);
        var turned = bars[count - 1].Close >= low * (1m + ReboundPercent / 100m);
        return fell && turned
            ? $"fell from {Format(high)} to {Format(low)} and closed {Format(bars[count - 1].Close)}"
            : null;
    }
}
