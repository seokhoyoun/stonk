using Stonk.Core.Models;

namespace Stonk.Core.Rules.Blocks;

/// <summary>
/// A daily entry block (docs/holding-period.md 4.2): answers "is this symbol true by the finished daily bars up to
/// yesterday (and today's feed rank)". It never reads today's minute bars, so its answer is the same at every minute
/// of a day, and it keeps nothing between calls: "the day before yesterday" is counted again from the daily bars.
/// </summary>
public abstract class DailyEntryBlock : EntryBlock
{
    /// <summary>
    /// False for a block that cannot be judged on the day before yesterday's bars (<c>mf-rank</c>: only today's feed
    /// is known). The interpreter's "newly true" test (4.2) uses only the blocks for which this is true.
    /// </summary>
    public virtual bool HasYesterday => true;

    public override string? Check(BlockDay day)
    {
        ArgumentNullException.ThrowIfNull(day);
        return CheckDaily(day.DailyBars, day.Rank);
    }

    /// <summary>Why the block is true on <paramref name="bars"/> (yesterday is the last), or <c>null</c>.</summary>
    public abstract string? CheckDaily(IReadOnlyList<DailyBar> bars, int? rank);
}

/// <summary>
/// "마법공식 순위" (<c>mf-rank</c>): the symbol's rank in the feed used today is <see cref="TopN"/> or better. False
/// when it is not in the feed or no feed is used (the feed of the day is the newest one made before the open).
/// </summary>
public sealed class MfRankBlock : DailyEntryBlock
{
    public MfRankBlock(int topN)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(topN);
        TopN = topN;
        Numbers = new Dictionary<string, decimal> { ["topN"] = topN };
    }

    public int TopN { get; }

    public override bool HasYesterday => false;

    public override string Name => BlockCatalog.MfRank;

    public override IReadOnlyDictionary<string, decimal> Numbers { get; }

    public override string? CheckDaily(IReadOnlyList<DailyBar> bars, int? rank) =>
        rank is { } r && r <= TopN ? $"rank {r} within the top {TopN}" : null;
}

/// <summary>
/// "신고가 돌파" (<c>daily-breakout</c>): yesterday's close is above every close of the <see cref="LookbackDays"/> days
/// before it. False with fewer than <see cref="LookbackDays"/> + 1 daily bars.
/// </summary>
public sealed class DailyBreakoutBlock : DailyEntryBlock
{
    public DailyBreakoutBlock(int lookbackDays)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(lookbackDays);
        LookbackDays = lookbackDays;
        Numbers = new Dictionary<string, decimal> { ["lookbackDays"] = lookbackDays };
    }

    public int LookbackDays { get; }

    public override string Name => BlockCatalog.DailyBreakout;

    public override IReadOnlyDictionary<string, decimal> Numbers { get; }

    public override string? CheckDaily(IReadOnlyList<DailyBar> bars, int? rank)
    {
        ArgumentNullException.ThrowIfNull(bars);
        var n = bars.Count;
        if (n < LookbackDays + 1)
        {
            return null;
        }

        var high = decimal.MinValue;
        for (var i = n - 1 - LookbackDays; i < n - 1; i++)
        {
            high = Math.Max(high, bars[i].Close);
        }

        var last = bars[n - 1].Close;
        return last > high ? $"close {Format(Round(last))} above the {LookbackDays}-day high close {Format(Round(high))}" : null;
    }

    internal static decimal Round(decimal value) => Math.Round(value, 2);
}

/// <summary>
/// "이동평균 위로" (<c>above-ma</c>): yesterday's close is above the <see cref="Period"/>-day simple moving average of
/// the closes up to yesterday, and the day before yesterday's close was not above its own. False with fewer than
/// <see cref="Period"/> + 1 daily bars.
/// </summary>
public sealed class AboveMovingAverageBlock : DailyEntryBlock
{
    public AboveMovingAverageBlock(int period)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(period);
        Period = period;
        Numbers = new Dictionary<string, decimal> { ["period"] = period };
    }

    public int Period { get; }

    public override string Name => BlockCatalog.AboveMovingAverage;

    public override IReadOnlyDictionary<string, decimal> Numbers { get; }

    public override string? CheckDaily(IReadOnlyList<DailyBar> bars, int? rank)
    {
        ArgumentNullException.ThrowIfNull(bars);
        var n = bars.Count;
        if (n < Period + 1)
        {
            return null;
        }

        // Compared without the division: close × period against the sum of the closes.
        decimal Sum(int end)
        {
            var sum = 0m;
            for (var i = end - Period + 1; i <= end; i++)
            {
                sum += bars[i].Close;
            }

            return sum;
        }

        var now = Sum(n - 1);
        var before = Sum(n - 2);
        var aboveNow = bars[n - 1].Close * Period > now;
        var aboveBefore = bars[n - 2].Close * Period > before;
        return aboveNow && !aboveBefore
            ? $"close {Format(DailyBreakoutBlock.Round(bars[n - 1].Close))} rose above the {Period}-day average {Format(DailyBreakoutBlock.Round(now / Period))}"
            : null;
    }
}

/// <summary>
/// "모멘텀" (<c>momentum</c>): yesterday's close is at least <see cref="MinReturnPercent"/>% above the close
/// <see cref="LookbackDays"/> daily bars before it. False with fewer than <see cref="LookbackDays"/> + 1 daily bars.
/// </summary>
public sealed class MomentumBlock : DailyEntryBlock
{
    public MomentumBlock(int lookbackDays, decimal minReturnPercent)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(lookbackDays);
        ArgumentOutOfRangeException.ThrowIfNegative(minReturnPercent);
        LookbackDays = lookbackDays;
        MinReturnPercent = minReturnPercent;
        Numbers = new Dictionary<string, decimal> { ["lookbackDays"] = lookbackDays, ["minReturnPercent"] = minReturnPercent };
    }

    public int LookbackDays { get; }

    public decimal MinReturnPercent { get; }

    public override string Name => BlockCatalog.Momentum;

    public override IReadOnlyDictionary<string, decimal> Numbers { get; }

    public override string? CheckDaily(IReadOnlyList<DailyBar> bars, int? rank)
    {
        ArgumentNullException.ThrowIfNull(bars);
        var n = bars.Count;
        if (n < LookbackDays + 1)
        {
            return null;
        }

        var then = bars[n - 1 - LookbackDays].Close;
        var last = bars[n - 1].Close;
        return then > 0m && last >= then * (1m + MinReturnPercent / 100m)
            ? $"close {Format(DailyBreakoutBlock.Round(last))} is {Format(Math.Round((last / then - 1m) * 100m, 2))}% above {LookbackDays} days before"
            : null;
    }
}

/// <summary>
/// "일봉 과매도 탈출" (<c>daily-rsi-rebound</c>): the RSI (Wilder, <see cref="Period"/> days) of the daily closes was under
/// <see cref="Level"/> the day before yesterday and is at or above it yesterday; the same formula as the minute
/// <c>rsi-rebound</c> (<see cref="DayRsi"/>) on daily closes. False with fewer than <see cref="Period"/> + 2 daily bars.
/// </summary>
public sealed class DailyRsiReboundBlock : DailyEntryBlock
{
    public DailyRsiReboundBlock(int period, decimal level)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(period);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(level);
        Period = period;
        Level = level;
        Numbers = new Dictionary<string, decimal> { ["period"] = period, ["level"] = level };
    }

    public int Period { get; }

    public decimal Level { get; }

    public override string Name => BlockCatalog.DailyRsiRebound;

    public override IReadOnlyDictionary<string, decimal> Numbers { get; }

    public override string? CheckDaily(IReadOnlyList<DailyBar> bars, int? rank)
    {
        ArgumentNullException.ThrowIfNull(bars);
        if (bars.Count < Period + 2)
        {
            return null;
        }

        // The minute formula on daily closes: the bars as minute bars of one "day" (only the closes are read).
        var closes = bars.Select(b => new MinuteBar(b.Symbol, b.Date, default, b.Close, b.Close, b.Close, b.Close, 0)).ToList();
        var rsi = DayRsi.Of(closes, Period);
        var before = rsi[^2];
        var now = rsi[^1];
        return before.IsBelow(Level) && now.IsAtOrAbove(Level)
            ? $"daily RSI({Period}) rose from {Format(Math.Round(before.Value, 2))} to {Format(Math.Round(now.Value, 2))}, through {Format(Level)}"
            : null;
    }
}

/// <summary>
/// "고점에서 빠짐" (<c>pullback</c>): yesterday's close is at least <see cref="DropPercent"/>% under the highest close of
/// the last <see cref="LookbackDays"/> daily bars (yesterday included). False with fewer than
/// <see cref="LookbackDays"/> + 1 daily bars.
/// </summary>
public sealed class PullbackBlock : DailyEntryBlock
{
    public PullbackBlock(int lookbackDays, decimal dropPercent)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(lookbackDays);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(dropPercent);
        LookbackDays = lookbackDays;
        DropPercent = dropPercent;
        Numbers = new Dictionary<string, decimal> { ["lookbackDays"] = lookbackDays, ["dropPercent"] = dropPercent };
    }

    public int LookbackDays { get; }

    public decimal DropPercent { get; }

    public override string Name => BlockCatalog.Pullback;

    public override IReadOnlyDictionary<string, decimal> Numbers { get; }

    public override string? CheckDaily(IReadOnlyList<DailyBar> bars, int? rank)
    {
        ArgumentNullException.ThrowIfNull(bars);
        var n = bars.Count;
        if (n < LookbackDays + 1)
        {
            return null;
        }

        var high = decimal.MinValue;
        for (var i = n - LookbackDays; i < n; i++)
        {
            high = Math.Max(high, bars[i].Close);
        }

        var last = bars[n - 1].Close;
        return last <= high * (1m - DropPercent / 100m)
            ? $"close {Format(DailyBreakoutBlock.Round(last))} is {Format(DropPercent)}%+ under the {LookbackDays}-day high close {Format(DailyBreakoutBlock.Round(high))}"
            : null;
    }
}
