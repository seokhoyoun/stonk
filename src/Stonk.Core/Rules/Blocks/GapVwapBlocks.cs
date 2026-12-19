using Stonk.Core.Models;

namespace Stonk.Core.Rules.Blocks;

/// <summary>
/// The day's volume-weighted average price up to a bar: the sum of (high + low +
/// close) / 3 × volume over the day's bars from the open up to and including the
/// last bar given, divided by the sum of their volume (docs/rule-blocks.md 1.3).
///
/// Comparisons are made without the division, so a close exactly on a boundary is
/// on it: <c>close ≥ VWAP × f</c> is <c>close × 3 × volume ≥ Σ (H + L + C) × V × f</c>.
/// </summary>
public readonly record struct DayVwap(decimal WeightedSum, long Volume)
{
    /// <summary>The day's bars up to and including the last one in <paramref name="bars"/>; nothing after it.</summary>
    public static DayVwap Of(IReadOnlyList<MinuteBar> bars)
    {
        ArgumentNullException.ThrowIfNull(bars);
        var sum = 0m;
        long volume = 0;
        foreach (var bar in bars)
        {
            sum += (bar.High + bar.Low + bar.Close) * bar.Volume;
            volume += bar.Volume;
        }

        return new DayVwap(sum, volume);
    }

    /// <summary>False when no share traded yet: there is no VWAP, and every test on it is false.</summary>
    public bool IsKnown => Volume > 0;

    /// <summary>The VWAP itself (for reasons; the tests use <see cref="IsAtOrAbove"/> and <see cref="IsAtOrBelow"/>).</summary>
    public decimal Value => IsKnown ? WeightedSum / (3m * Volume) : 0m;

    /// <summary><paramref name="price"/> ≥ VWAP × <paramref name="factor"/>, exactly. False when the VWAP is not known.</summary>
    public bool IsAtOrAbove(decimal price, decimal factor = 1m) => IsKnown && price * 3m * Volume >= WeightedSum * factor;

    /// <summary><paramref name="price"/> ≤ VWAP × <paramref name="factor"/>, exactly. False when the VWAP is not known.</summary>
    public bool IsAtOrBelow(decimal price, decimal factor = 1m) => IsKnown && price * 3m * Volume <= WeightedSum * factor;
}

/// <summary>
/// "갭 메우기" as a block (docs/rule-blocks.md 1.3), in one of two directions.
///
/// <list type="bullet">
/// <item><c>gap-down</c>: the day opened at least <see cref="GapPercent"/>% under the
/// previous close (open ≤ previous close × (1 − gap/100)) and the bar that just
/// closed is still under the previous close (the gap is not filled yet).</item>
/// <item><c>gap-up</c>: the day opened at least <see cref="GapPercent"/>% above the
/// previous close (open ≥ previous close × (1 + gap/100)) and the bar that just
/// closed is still above it.</item>
/// </list>
///
/// The day's open is the open of the first bar at or after the market open.
/// False when the previous close is not known.
///
/// No look-ahead: the previous close is known before the open, the day's open once
/// the first bar closed; the block reads only those and the close of the bar being
/// judged.
///
/// The previous close is the day's base price when it is known (the factor table, or
/// the server's morning estimate: docs/holding-period.md 5.5), so a split or rights day
/// is no gap; otherwise the close of the symbol's last recorded bar on the recorded day
/// before, and none on a day that opens more than 30% away from it. A cash ex-dividend
/// day is not adjusted (the exchange keeps the base price); see docs/rule-blocks.md 1.3.
/// </summary>
public sealed class GapBlock : EntryBlock
{
    public GapBlock(bool down, decimal gapPercent)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(gapPercent);
        Down = down;
        GapPercent = gapPercent;
        Numbers = new Dictionary<string, decimal> { ["gapPercent"] = gapPercent };
    }

    /// <summary>True for <c>gap-down</c>, false for <c>gap-up</c>.</summary>
    public bool Down { get; }

    public decimal GapPercent { get; }

    public override string Name => Down ? BlockCatalog.GapDown : BlockCatalog.GapUp;

    public override IReadOnlyDictionary<string, decimal> Numbers { get; }

    public override string? Check(BlockDay day)
    {
        ArgumentNullException.ThrowIfNull(day);
        if (day.PreviousClose is not { } previous || previous <= 0m)
        {
            return null;
        }

        var open = day.Bars[0].Open;
        var close = day.Last.Close;
        var gapped = Down
            ? open <= previous * (1m - GapPercent / 100m)
            : open >= previous * (1m + GapPercent / 100m);
        var notFilled = Down ? close < previous : close > previous;
        return gapped && notFilled
            ? $"opened {Format(open)} {(Down ? "under" : "above")} the previous close {Format(previous)} and closed {Format(close)}, not filled"
            : null;
    }
}

/// <summary>
/// "VWAP과의 거리" as a block (docs/rule-blocks.md 1.3), in one of two directions.
///
/// <list type="bullet">
/// <item><c>vwap-below</c>: the bar that just closed closed at least
/// <see cref="DistancePercent"/>% under the day's VWAP (close ≤ VWAP × (1 − d/100)).</item>
/// <item><c>vwap-above</c>: at least that much above it (close ≥ VWAP × (1 + d/100)).</item>
/// </list>
///
/// False while no share has traded (the VWAP is not known).
///
/// No look-ahead: the VWAP is made of the day's bars from the open up to and
/// including the bar being judged (<see cref="DayVwap"/>), never a later one.
/// </summary>
public sealed class VwapDistanceBlock : EntryBlock
{
    public VwapDistanceBlock(bool below, decimal distancePercent)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(distancePercent);
        Below = below;
        DistancePercent = distancePercent;
        Numbers = new Dictionary<string, decimal> { ["distancePercent"] = distancePercent };
    }

    /// <summary>True for <c>vwap-below</c>, false for <c>vwap-above</c>.</summary>
    public bool Below { get; }

    public decimal DistancePercent { get; }

    public override string Name => Below ? BlockCatalog.VwapBelow : BlockCatalog.VwapAbove;

    public override IReadOnlyDictionary<string, decimal> Numbers { get; }

    public override string? Check(BlockDay day)
    {
        ArgumentNullException.ThrowIfNull(day);
        var vwap = DayVwap.Of(day.Bars);
        var close = day.Last.Close;
        var far = Below
            ? vwap.IsAtOrBelow(close, 1m - DistancePercent / 100m)
            : vwap.IsAtOrAbove(close, 1m + DistancePercent / 100m);
        return far
            ? $"closed {Format(close)} {(Below ? "under" : "above")} the VWAP {Format(Math.Round(vwap.Value, 2))}"
            : null;
    }
}

/// <summary>
/// The optional exit "전일 종가 목표" (docs/rule-blocks.md 1.4): sell when the last
/// close reaches the previous close. "Reaches" is from the side the holding was
/// bought on: a holding bought at or under the previous close (after a gap down)
/// sells when the close is at or above it (the gap is filled); one bought above it
/// sells when the close is at or under it. Never answers when the previous close is
/// not known.
/// </summary>
public sealed class PreviousCloseTargetExit : ExitBlock
{
    public override string Name => BlockCatalog.PreviousCloseTarget;

    public override string? Check(ExitInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (input.Context.Session.PreviousClose is not { } previous || previous <= 0m || input.AveragePurchasePrice <= 0m)
        {
            return null;
        }

        var close = input.Context.LastPrice;
        var reached = input.AveragePurchasePrice <= previous ? close >= previous : close <= previous;
        return reached ? $"previous close {Format(previous)} reached" : null;
    }
}

/// <summary>
/// The optional exit "VWAP 목표" (docs/rule-blocks.md 1.4): sell when the last close
/// reaches the day's VWAP up to that bar. "Reaches" is from the side the holding is
/// on: a holding whose average purchase price is at or under the VWAP sells when the
/// close is at or above it (the price came back); one above it sells when the close
/// is at or under it. Never answers while no share has traded.
/// </summary>
public sealed class VwapTargetExit : ExitBlock
{
    public override string Name => BlockCatalog.VwapTarget;

    public override string? Check(ExitInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (input.Day.Count == 0 || input.AveragePurchasePrice <= 0m)
        {
            return null;
        }

        var vwap = DayVwap.Of(input.Day);
        if (!vwap.IsKnown)
        {
            return null;
        }

        var close = input.Context.LastPrice;
        var reached = vwap.IsAtOrBelow(input.AveragePurchasePrice) ? vwap.IsAtOrAbove(close) : vwap.IsAtOrBelow(close);
        return reached ? $"VWAP {Format(Math.Round(vwap.Value, 2))} reached" : null;
    }
}
