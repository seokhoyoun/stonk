using System.Globalization;
using System.Text;
using Stonk.Core.Interfaces;
using Stonk.Core.Models;
using Stonk.Core.Rules.Blocks;

namespace Stonk.Backtest.Search;

/// <summary>
/// The fast interpreter of a block combination, for the search only
/// (docs/rule-blocks.md 4.2, step 5). It decides exactly what the reference
/// interpreter <see cref="BlockRule"/> (Stonk.Core) decides, on the same bars, but
/// keeps each block's figures per symbol and day and moves them one bar at a time,
/// instead of reading the whole day again on every bar.
///
/// <list type="bullet">
/// <item>Not holding: it tells from its figures whether the combination turns true
/// on the bar that just closed (true now, not true on the bar before). Only then
/// does it call the reference rule, which checks again, sizes the buy and writes
/// the reason; on every other bar it answers "no signal" itself.</item>
/// <item>Holding: it asks the same exits in the same order from its figures (the
/// day's VWAP is kept as it goes). Only when one answers does it call the reference
/// rule, which writes the sell.</item>
/// </list>
///
/// <para>With a holding (recipe format 3, docs/holding-period.md 4) it reads only the minute entry blocks: a daily
/// block gives the same answer on every bar of a day, so the combination can turn true only on a bar on which its
/// minute blocks turn true, and it is the reference rule that then asks the daily blocks, the withheld previous close,
/// the target positions and the rebalance day. A combination of daily blocks only can buy only on its buy bar, and a
/// multi-day holding is sold only on its decision bar: on every other bar the answer is "no signal" without the
/// reference rule, and for a held symbol without a context (<see cref="IHeldScreen"/>). Issue #129: the holding
/// search ran the reference rule, which reads the whole day again, on every bar of every candidate.</para>
///
/// So every signal it hands over is one the reference rule made itself, to the
/// byte. Its own work is only "no signal" on the bars where its figures say the
/// reference would make none, and every figure is the reference block's own
/// expression on the same decimals in the same order. Tests compare the two on
/// hundreds of random combinations (FastBlockRuleTests).
///
/// The server never runs it: the worker runs <see cref="BlockRule"/> (one call per
/// symbol per minute, where simple matters more than fast).
/// </summary>
public sealed class FastBlockRule : ITradingStrategy, IFlatScreen, IHeldScreen
{
    private static readonly Task<TradeSignal?> NoSignal = Task.FromResult<TradeSignal?>(null);

    private readonly BlockRule _rule;
    private readonly Func<EntryFigure>[] _newEntries;
    private readonly ExitTest[] _exits;
    private readonly TimeOnly _marketOpen;
    private readonly Dictionary<string, SymbolDay> _days = new(StringComparer.Ordinal);

    // With a holding: a combination of daily blocks only buys on this bar alone (BlockRule.Enter), else null.
    private readonly TimeOnly? _dailyOnlyBuyBar;

    // With a multi-day holding: what is held is sold only on the decision bar (BlockRule.ExitMultiDay).
    private readonly bool _multiDay;

    private FastBlockRule(BlockRule rule, Func<EntryFigure>[] newEntries, ExitTest[] exits, string entryKey)
    {
        _rule = rule;
        _newEntries = newEntries;
        _exits = exits;
        _marketOpen = rule.Settings.MarketOpen;
        _multiDay = rule.Holding is { IsMultiDay: true };
        _dailyOnlyBuyBar = rule.Holding is not null && !rule.HasMinuteEntry ? rule.BuyBar ?? TimeOnly.MaxValue : null;
        EntryKey = entryKey;
    }

    /// <summary>True when a daily-only combination may buy on a bar that starts at <paramref name="time"/>.</summary>
    private bool IsDailyOnlyBuyBar(TimeOnly time) => _dailyOnlyBuyBar is { } buyBar && time == buyBar;

    /// <summary>The reference rule it stands for.</summary>
    public BlockRule Reference => _rule;

    public string Name => _rule.Name;

    /// <summary>The entry blocks with their numbers, in order, and the market open: all that <see cref="MayEnter"/> reads.</summary>
    public string EntryKey { get; }

    /// <summary>The rule buys nothing on a bar that closes at or after the latest holding time (BlockRule.Enter).</summary>
    public TimeOnly? LatestEntryClose => _rule.ExitBy;

    /// <summary>
    /// The fast interpreter of <paramref name="rule"/>, or <c>null</c> when the rule has a
    /// block this interpreter does not know (then the reference rule is used as it is).
    /// </summary>
    public static FastBlockRule? TryCreate(BlockRule rule)
    {
        ArgumentNullException.ThrowIfNull(rule);

        // With a holding the daily blocks are left to the reference rule (see the class remarks); without one there are none.
        var minuteEntries = rule.Entries.Where(e => rule.Holding is null || e is not DailyEntryBlock).ToList();
        var entries = new Func<EntryFigure>[minuteEntries.Count];
        var key = new StringBuilder("open=").Append(rule.Settings.MarketOpen.Ticks);
        if (rule.Holding is not null && !rule.HasMinuteEntry)
        {
            // Daily blocks only: MayEnter reads the buy bar alone.
            key.Append("&buy=").Append(rule.BuyBar?.Ticks.ToString(CultureInfo.InvariantCulture) ?? "none");
        }

        for (var i = 0; i < entries.Length; i++)
        {
            // Every number a figure reads goes into the key, so equal keys are equal figures.
            (Func<EntryFigure>? figure, string what) = minuteEntries[i] switch
            {
                OpeningRangeBreakoutBlock b => (() => new BreakoutFigure(b.RangeEnd), Key("orb", b.RangeEnd.Ticks)),
                OversoldReboundBlock b => (() => new ReboundFigure(b.DropPercent, b.ReboundPercent), Key("rebound", b.DropPercent, b.ReboundPercent)),
                GapBlock b => (() => new GapFigure(b.Down, b.GapPercent), Key("gap", b.Down, b.GapPercent)),
                VwapDistanceBlock b => (() => new VwapDistanceFigure(b.Below, b.DistancePercent), Key("vwap", b.Below, b.DistancePercent)),
                RsiReboundBlock b => (() => new RsiFigure(b.Period, b.Level), Key("rsi", b.Period, b.Level)),
                VolumeSurgeBlock b => (() => new VolumeSurgeFigure(b.SurgeMultiple, b.LookbackBars), Key("volume", b.SurgeMultiple, b.LookbackBars)),
                TimeWindowBlock b => (() => new TimeWindowFigure(b.StartMinute, b.LengthMinutes, b.MarketOpen), Key("time", b.StartMinute, b.LengthMinutes, b.MarketOpen.Ticks)),
                _ => ((Func<EntryFigure>?)null, string.Empty)
            };
            if (figure is null)
            {
                return null;
            }

            entries[i] = figure;
            key.Append('&').Append(what);
        }

        var exits = new ExitTest[rule.Exits.Count];
        for (var i = 0; i < exits.Length; i++)
        {
            ExitTest? test = rule.Exits[i] switch
            {
                LatestHoldingTimeExit e => (context, _, _) => context.LastBar.CloseTime >= e.ExitBy,
                TakeProfitExit e => TakeProfit(1m + e.Percent / 100m),
                StopLossExit e => StopLoss(1m - e.Percent / 100m),
                PreviousCloseTargetExit => PreviousCloseReached,
                VwapTargetExit => VwapReached,
                _ => null
            };
            if (test is null)
            {
                return null;
            }

            exits[i] = test;
        }

        return new FastBlockRule(rule, entries, exits, key.ToString());
    }

    private static string Key(string block, params object[] numbers) =>
        block + "(" + string.Join(",", numbers.Select(n => Convert.ToString(n, CultureInfo.InvariantCulture))) + ")";

    /// <summary>
    /// Not holding: whether the combination turns true on the last bar (true now, not true on
    /// the bar before), the bar is at or after the open and has a price. The same answer
    /// <see cref="EvaluateAsync"/> gives before it calls the reference rule, leaving the latest
    /// holding time to <see cref="LatestEntryClose"/>.
    /// </summary>
    public bool MayEnter(IReadOnlyList<MinuteBar> bars, decimal? previousClose)
    {
        ArgumentNullException.ThrowIfNull(bars);
        var last = bars[^1];
        if (_dailyOnlyBuyBar is not null && _multiDay)
        {
            return last.Time >= _marketOpen && last.Close > 0m && IsDailyOnlyBuyBar(last.Time);
        }

        var day = CatchUp(last.Symbol, bars, previousClose);
        return last.Time >= _marketOpen
            && last.Close > 0m
            && (_dailyOnlyBuyBar is null ? TurnedTrue(day) : IsDailyOnlyBuyBar(last.Time));
    }

    /// <summary>
    /// Holding, with a multi-day holding: nothing is sold off the decision bar (BlockRule.ExitMultiDay), so the engine
    /// need not build a context. The figures catch up on the skipped bars at the next call.
    /// </summary>
    public bool KeepsWithoutSignal(IReadOnlyList<MinuteBar> bars)
    {
        ArgumentNullException.ThrowIfNull(bars);
        return _multiDay && !(_rule.DecisionBar is { } decision && bars[^1].Time == decision);
    }

    /// <summary>The (minute) entry blocks are all true on the last bar read and were not all true on the bar before it.</summary>
    private static bool TurnedTrue(SymbolDay day) => day.AllTrueNow && (day.Count == 1 || !day.AllTrueBefore);

    public Task<TradeSignal?> EvaluateAsync(StrategyContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (_dailyOnlyBuyBar is not null && _multiDay)
        {
            if (context.Position is { Quantity: > 0 })
            {
                return _rule.DecisionBar is { } decision && context.LastBar.Time == decision
                    ? _rule.EvaluateAsync(context, cancellationToken)
                    : NoSignal;
            }

            return context.LastBar.CloseTime < _rule.ExitBy
                && context.LastBar.Time >= _marketOpen
                && context.LastPrice > 0m
                && IsDailyOnlyBuyBar(context.LastBar.Time)
                    ? _rule.EvaluateAsync(context, cancellationToken)
                    : NoSignal;
        }

        var day = CatchUp(context);

        if (context.Position is { Quantity: > 0 } held)
        {
            if (_multiDay)
            {
                // BlockRule.ExitMultiDay: nothing is sold off the decision bar; on it the reference rule decides.
                return _rule.DecisionBar is { } decision && context.LastBar.Time == decision
                    ? _rule.EvaluateAsync(context, cancellationToken)
                    : NoSignal;
            }

            // BlockRule.Exit: the first exit that answers sells. None answers: no signal.
            foreach (var exit in _exits)
            {
                if (exit(context, held.AveragePurchasePrice, day))
                {
                    return _rule.EvaluateAsync(context, cancellationToken);
                }
            }

            return NoSignal;
        }

        // BlockRule.Enter: nothing new after the latest holding time, before the open or without a price.
        if (context.LastBar.CloseTime >= _rule.ExitBy || context.LastBar.Time < _marketOpen || context.LastPrice <= 0m)
        {
            return NoSignal;
        }

        // The last bar is at or after the open, so it is the last of the day's bars the figures read.
        var mayBuy = _dailyOnlyBuyBar is null ? TurnedTrue(day) : IsDailyOnlyBuyBar(context.LastBar.Time);
        return mayBuy ? _rule.EvaluateAsync(context, cancellationToken) : NoSignal;
    }

    /// <summary>
    /// The symbol's figures moved up to the context's last bar. A new day, a different
    /// previous close, or bars that are not the ones already read followed by more
    /// start the day over from its first bar.
    /// </summary>
    private SymbolDay CatchUp(StrategyContext context) => CatchUp(context.Symbol, context.Bars, context.Session.PreviousClose);

    private SymbolDay CatchUp(string symbol, IReadOnlyList<MinuteBar> bars, decimal? previousClose)
    {
        if (!_days.TryGetValue(symbol, out var day))
        {
            day = new SymbolDay(_newEntries.Length);
            _days[symbol] = day;
        }

        var date = bars[^1].Date;
        if (day.Read == 0
            || day.Read > bars.Count
            || !ReferenceEquals(bars[day.Read - 1], day.LastRead)
            || day.Date != date
            || day.PreviousClose != previousClose)
        {
            day.Start(date, previousClose, _newEntries);
        }

        for (var i = day.Read; i < bars.Count; i++)
        {
            // The reference reads only the bars at or after the open, in the order given.
            if (bars[i].Time >= _marketOpen)
            {
                day.Add(bars[i]);
            }
        }

        day.Read = bars.Count;
        day.LastRead = bars[^1];
        return day;
    }

    // ---- exits: the reference blocks' expressions, on the context and the day's figures ----

    private delegate bool ExitTest(StrategyContext context, decimal averagePurchasePrice, SymbolDay day);

    private static ExitTest TakeProfit(decimal factor) =>
        (context, average, _) => average > 0m && context.LastPrice >= average * factor;

    private static ExitTest StopLoss(decimal factor) =>
        (context, average, _) => average > 0m && context.LastPrice <= average * factor;

    /// <summary><see cref="PreviousCloseTargetExit"/>.</summary>
    private static bool PreviousCloseReached(StrategyContext context, decimal average, SymbolDay day)
    {
        if (context.Session.PreviousClose is not { } previous || previous <= 0m || average <= 0m)
        {
            return false;
        }

        var close = context.LastPrice;
        return average <= previous ? close >= previous : close <= previous;
    }

    /// <summary><see cref="VwapTargetExit"/>, with the VWAP of the day's bars read so far.</summary>
    private static bool VwapReached(StrategyContext context, decimal average, SymbolDay day)
    {
        if (day.Count == 0 || average <= 0m)
        {
            return false;
        }

        var vwap = day.Vwap;
        if (!vwap.IsKnown)
        {
            return false;
        }

        var close = context.LastPrice;
        return vwap.IsAtOrBelow(average) ? vwap.IsAtOrAbove(close) : vwap.IsAtOrBelow(close);
    }

    // ---- one symbol's day ----

    /// <summary>One symbol's figures for one day: what every block needs, kept one bar at a time.</summary>
    private sealed class SymbolDay(int entryCount)
    {
        private readonly EntryFigure[] _entries = new EntryFigure[entryCount];
        private decimal _vwapSum;
        private long _vwapVolume;

        public DateOnly Date { get; private set; }

        public decimal? PreviousClose { get; private set; }

        /// <summary>How many of the context's bars (before the open too) have been read.</summary>
        public int Read { get; set; }

        public MinuteBar? LastRead { get; set; }

        /// <summary>The day's bars at or after the open read so far.</summary>
        public int Count { get; private set; }

        /// <summary>The open of the day's first bar at or after the open.</summary>
        public decimal Open { get; private set; }

        /// <summary>The day's VWAP up to and including the last bar read (<see cref="DayVwap.Of"/>, summed in the same order).</summary>
        public DayVwap Vwap => new(_vwapSum, _vwapVolume);

        /// <summary>Whether every entry block is true with the last bar read as the last bar.</summary>
        public bool AllTrueNow { get; private set; }

        /// <summary>Whether every entry block was true with the bar before it as the last bar.</summary>
        public bool AllTrueBefore { get; private set; }

        public void Start(DateOnly date, decimal? previousClose, Func<EntryFigure>[] newEntries)
        {
            Date = date;
            PreviousClose = previousClose;
            Read = 0;
            LastRead = null;
            Count = 0;
            Open = 0m;
            _vwapSum = 0m;
            _vwapVolume = 0;
            AllTrueNow = false;
            AllTrueBefore = false;
            for (var i = 0; i < _entries.Length; i++)
            {
                _entries[i] = newEntries[i]();
            }
        }

        public void Add(MinuteBar bar)
        {
            if (Count == 0)
            {
                Open = bar.Open;
            }

            Count++;
            _vwapSum += (bar.High + bar.Low + bar.Close) * bar.Volume;
            _vwapVolume += bar.Volume;

            // Every block moves on every bar, even after one is false: its figures must be ready for the next bar.
            var all = true;
            foreach (var entry in _entries)
            {
                all &= entry.Add(bar, this);
            }

            AllTrueBefore = AllTrueNow;
            AllTrueNow = all;
        }
    }

    /// <summary>One entry block's figures for one symbol and day.</summary>
    private abstract class EntryFigure
    {
        /// <summary>Takes the day's next bar; returns the block's answer with it as the last bar.</summary>
        public abstract bool Add(MinuteBar bar, SymbolDay day);
    }

    /// <summary>
    /// <see cref="OpeningRangeBreakoutBlock"/>: the range is the leading run of the day's bars
    /// that started before the range end; true on a bar at or after the range end that is
    /// the first after the range to close above the range high.
    /// </summary>
    private sealed class BreakoutFigure(TimeOnly rangeEnd) : EntryFigure
    {
        private bool _pastRange;
        private int _rangeCount;
        private decimal _high = decimal.MinValue;
        private bool _brokenBefore;

        public override bool Add(MinuteBar bar, SymbolDay day)
        {
            if (!_pastRange && bar.Time < rangeEnd)
            {
                _high = Math.Max(_high, bar.High);
                _rangeCount++;
                return false; // the range is still forming
            }

            _pastRange = true;
            var answer = bar.Time >= rangeEnd && _rangeCount > 0 && bar.Close > _high && !_brokenBefore;

            // Every bar after the range counts for the next bars' "first close above".
            if (bar.Close > _high)
            {
                _brokenBefore = true;
            }

            return answer;
        }
    }

    /// <summary>
    /// <see cref="OversoldReboundBlock"/>: the (first) highest high so far and the lowest low
    /// after it; true while the low is the drop under the high and the close the rebound over the low.
    /// </summary>
    private sealed class ReboundFigure(decimal dropPercent, decimal reboundPercent) : EntryFigure
    {
        private int _count;
        private decimal _high;
        private decimal _lowAfterHigh;
        private bool _hasLowAfterHigh;

        public override bool Add(MinuteBar bar, SymbolDay day)
        {
            _count++;
            if (_count == 1 || bar.High > _high)
            {
                _high = bar.High; // a new highest high: nothing has fallen from it yet
                _hasLowAfterHigh = false;
            }
            else
            {
                _lowAfterHigh = _hasLowAfterHigh ? Math.Min(_lowAfterHigh, bar.Low) : bar.Low;
                _hasLowAfterHigh = true;
            }

            return _count >= 2
                && _hasLowAfterHigh
                && _lowAfterHigh <= _high * (1m - dropPercent / 100m)
                && bar.Close >= _lowAfterHigh * (1m + reboundPercent / 100m);
        }
    }

    /// <summary><see cref="GapBlock"/>: the day's open against the previous close, and the last close not back across it.</summary>
    private sealed class GapFigure(bool down, decimal gapPercent) : EntryFigure
    {
        public override bool Add(MinuteBar bar, SymbolDay day)
        {
            if (day.PreviousClose is not { } previous || previous <= 0m)
            {
                return false;
            }

            var gapped = down
                ? day.Open <= previous * (1m - gapPercent / 100m)
                : day.Open >= previous * (1m + gapPercent / 100m);
            var notFilled = down ? bar.Close < previous : bar.Close > previous;
            return gapped && notFilled;
        }
    }

    /// <summary><see cref="VwapDistanceBlock"/>, with the day's VWAP kept as it goes.</summary>
    private sealed class VwapDistanceFigure(bool below, decimal distancePercent) : EntryFigure
    {
        public override bool Add(MinuteBar bar, SymbolDay day)
        {
            var vwap = day.Vwap;
            return below
                ? vwap.IsAtOrBelow(bar.Close, 1m - distancePercent / 100m)
                : vwap.IsAtOrAbove(bar.Close, 1m + distancePercent / 100m);
        }
    }

    /// <summary>
    /// <see cref="RsiReboundBlock"/>: <see cref="DayRsi.Of"/> carried one bar at a time (the same
    /// sums and divisions in the same order), keeping the RSI of the last two bars.
    /// </summary>
    private sealed class RsiFigure(int period, decimal level) : EntryFigure
    {
        private int _count;
        private decimal _lastClose;
        private decimal _gain;
        private decimal _loss;
        private int _known;
        private DayRsi _before;
        private DayRsi _now;

        public override bool Add(MinuteBar bar, SymbolDay day)
        {
            var index = _count++;
            var close = bar.Close;
            if (index == 0)
            {
                _lastClose = close;
                return false; // the day's first bar has no change
            }

            var change = close - _lastClose;
            _lastClose = close;
            if (index < period)
            {
                _gain += Math.Max(change, 0m);
                _loss += Math.Max(-change, 0m);
                return false;
            }

            if (index == period)
            {
                _gain += Math.Max(change, 0m);
                _loss += Math.Max(-change, 0m);
                _gain /= period;
                _loss /= period;
            }
            else
            {
                _gain = (_gain * (period - 1) + Math.Max(change, 0m)) / period;
                _loss = (_loss * (period - 1) + Math.Max(-change, 0m)) / period;
            }

            _before = _now;
            _now = new DayRsi(_gain, _loss);
            _known++;
            return _known >= 2 && _before.IsBelow(level) && _now.IsAtOrAbove(level);
        }
    }

    /// <summary><see cref="VolumeSurgeBlock"/>: the day's running volume sums, so the lookback's sum is one subtraction.</summary>
    private sealed class VolumeSurgeFigure(decimal surgeMultiple, int lookbackBars) : EntryFigure
    {
        /// <summary>Element i is the volume of the day's first i bars.</summary>
        private readonly List<long> _sums = [0];

        public override bool Add(MinuteBar bar, SymbolDay day)
        {
            var before = _sums.Count - 1; // bars before this one
            _sums.Add(_sums[^1] + bar.Volume);
            if (before < lookbackBars || bar.Close <= bar.Open)
            {
                return false;
            }

            var sum = _sums[before] - _sums[before - lookbackBars];
            return sum > 0 && (decimal)bar.Volume * lookbackBars >= surgeMultiple * sum;
        }
    }

    /// <summary><see cref="TimeWindowBlock"/>: the bar's start time only.</summary>
    private sealed class TimeWindowFigure(int startMinute, int lengthMinutes, TimeOnly marketOpen) : EntryFigure
    {
        public override bool Add(MinuteBar bar, SymbolDay day)
        {
            if (bar.Time < marketOpen)
            {
                return false;
            }

            var minute = (int)(bar.Time - marketOpen).TotalMinutes;
            return minute >= startMinute && minute < startMinute + lengthMinutes;
        }
    }
}
