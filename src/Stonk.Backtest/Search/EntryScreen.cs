using System.Globalization;
using Stonk.Core.Interfaces;
using Stonk.Core.Models;
using Stonk.Core.Rules;
using Stonk.Core.Rules.Blocks;

namespace Stonk.Backtest.Search;

/// <summary>
/// Makes the search's backtests cheaper without changing them. An intraday rule
/// looks at the whole day so far on every bar to decide whether to buy, so a day of
/// n bars costs about n²/2 bar reads per symbol, and that was over half of a
/// candidate's backtest. The screen keeps the same day figures as it goes (the
/// opening range's high and whether it was already broken; the high so far and the
/// lowest low after it), one bar at a time, per symbol and day.
///
/// The rule still makes every decision. When nothing is held and the screen's
/// figures show the rule's buy condition cannot hold on this bar, the screen answers
/// "no signal" itself; in every other case (something held, or a buy is possible) it
/// calls the rule, which decides as always. The figures are the rule's own
/// expressions on the same bars, so the screen never says "no" where the rule would
/// buy: the backtests, the scores and the ranking stay the same to the byte
/// (RuleSearchTests compares them with the screen on and off).
///
/// It is used only by the search. The rules themselves (Stonk.Core), which the server
/// runs, are not changed.
/// </summary>
public static class EntryScreen
{
    /// <summary>
    /// The rule wrapped with its screen, a block combination as its fast interpreter
    /// (<see cref="FastBlockRule"/>), or the rule itself for a type that has neither.
    /// </summary>
    public static ITradingStrategy Wrap(ITradingStrategy rule) => rule switch
    {
        // A format 3 holding (docs/holding-period.md 4.1) is not what the fast interpreter does: the reference one runs it.
        BlockRule { Holding: not null } => rule,
        BlockRule blocks => FastBlockRule.TryCreate(blocks) ?? rule,
        OpeningRangeBreakoutRule breakout => new Screened(
            breakout, () => new BreakoutDay(breakout.RangeEnd), Key("orb", breakout.Settings.MarketOpen.Ticks, breakout.RangeEnd.Ticks)),
        OversoldReboundRule rebound => new Screened(
            rebound, () => new ReboundDay(rebound.DropPercent, rebound.ReboundPercent),
            Key("rebound", rebound.Settings.MarketOpen.Ticks, rebound.DropPercent, rebound.ReboundPercent)),
        _ => rule
    };

    private static string Key(string type, params object[] numbers) =>
        type + "(" + string.Join(",", numbers.Select(n => Convert.ToString(n, CultureInfo.InvariantCulture))) + ")";

    private static readonly Task<TradeSignal?> NoSignal = Task.FromResult<TradeSignal?>(null);

    /// <summary>One symbol's figures for one day, fed the day's bars at or after the open, in order.</summary>
    private interface IDayFigures
    {
        /// <summary>Takes the next bar; returns whether the rule's buy condition may hold with it as the last bar.</summary>
        bool Add(MinuteBar bar);
    }

    private sealed class Screened(IntradayRule rule, Func<IDayFigures> newDay, string entryKey) : ITradingStrategy, IFlatScreen
    {
        private readonly Dictionary<string, SymbolDay> _days = new(StringComparer.Ordinal);

        public string Name => rule.Name;

        /// <summary>The rule type and the numbers its figures read.</summary>
        public string EntryKey => entryKey;

        /// <summary>The screen does not know the rule's latest entry time; the rule checks it itself.</summary>
        public TimeOnly? LatestEntryClose => null;

        public bool MayEnter(IReadOnlyList<MinuteBar> bars, decimal? previousClose)
        {
            ArgumentNullException.ThrowIfNull(bars);
            return MayEnter(bars[^1].Symbol, bars);
        }

        public Task<TradeSignal?> EvaluateAsync(StrategyContext context, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(context);

            // Holding: the rule decides whether to sell. The figures catch up on the next call.
            if (context.Position is { Quantity: > 0 })
            {
                return rule.EvaluateAsync(context, cancellationToken);
            }

            return MayEnter(context) ? rule.EvaluateAsync(context, cancellationToken) : NoSignal;
        }

        private bool MayEnter(StrategyContext context) => MayEnter(context.Symbol, context.Bars);

        private bool MayEnter(string symbol, IReadOnlyList<MinuteBar> bars)
        {
            if (!_days.TryGetValue(symbol, out var day))
            {
                day = new SymbolDay();
                _days[symbol] = day;
            }

            // A new day, or bars that are not the ones already read followed by more: start the day over.
            var date = bars[^1].Date;
            if (day.Read == 0
                || day.Read > bars.Count
                || !ReferenceEquals(bars[day.Read - 1], day.LastRead)
                || day.Date != date)
            {
                day.Date = date;
                day.Read = 0;
                day.LastRead = null;
                day.Figures = newDay();
                day.LastMayEnter = false;
                day.SawOpenBar = false;
            }

            for (var i = day.Read; i < bars.Count; i++)
            {
                var bar = bars[i];

                // The rule looks only at the bars at or after the open (IntradayRule.Enter).
                if (bar.Time >= rule.Settings.MarketOpen)
                {
                    day.LastMayEnter = day.Figures!.Add(bar);
                    day.SawOpenBar = true;
                }
                else
                {
                    // The last bar is before the open: the rule does not buy on it.
                    day.LastMayEnter = false;
                }
            }

            day.Read = bars.Count;
            day.LastRead = bars[^1];
            return day.SawOpenBar && day.LastMayEnter;
        }
    }

    private sealed class SymbolDay
    {
        public DateOnly Date { get; set; }

        public int Read { get; set; }

        public MinuteBar? LastRead { get; set; }

        public IDayFigures? Figures { get; set; }

        public bool LastMayEnter { get; set; }

        public bool SawOpenBar { get; set; }
    }

    /// <summary>
    /// <see cref="OpeningRangeBreakoutRule"/>: it buys on the first close above the high of
    /// the bars that started before the range end, on a bar that started at or after it.
    /// </summary>
    private sealed class BreakoutDay(TimeOnly rangeEnd) : IDayFigures
    {
        private int _rangeCount;
        private decimal _high;
        private bool _brokenBefore;
        private bool _pastRange;
        private bool _unsure;

        public bool Add(MinuteBar bar)
        {
            if (_unsure)
            {
                return true;
            }

            if (bar.Time < rangeEnd)
            {
                if (_pastRange)
                {
                    // Out of order: the figures would not be the rule's. Let the rule decide the rest of the day.
                    _unsure = true;
                    return true;
                }

                _high = _rangeCount == 0 ? bar.High : Math.Max(_high, bar.High);
                _rangeCount++;
                return false; // the range is still forming
            }

            _pastRange = true;
            if (_rangeCount == 0)
            {
                return false; // no bar in the range: no range, no trade
            }

            var mayEnter = bar.Close > _high && !_brokenBefore;
            if (bar.Close > _high)
            {
                _brokenBefore = true;
            }

            return mayEnter;
        }
    }

    /// <summary>
    /// <see cref="OversoldReboundRule"/>: a "turn" on the first n bars is the low after the
    /// (first) highest high at least the drop under it and the n-th close at least the
    /// rebound over that low. It buys when there is a turn now and there was none a bar ago.
    /// </summary>
    private sealed class ReboundDay(decimal dropPercent, decimal reboundPercent) : IDayFigures
    {
        private int _count;
        private decimal _high;
        private decimal _lowAfterHigh;
        private bool _hasLowAfterHigh;
        private bool _turnBefore;

        public bool Add(MinuteBar bar)
        {
            _count++;
            if (_count == 1 || bar.High > _high)
            {
                // A new highest high: nothing has fallen from it yet.
                _high = bar.High;
                _hasLowAfterHigh = false;
            }
            else
            {
                _lowAfterHigh = _hasLowAfterHigh ? Math.Min(_lowAfterHigh, bar.Low) : bar.Low;
                _hasLowAfterHigh = true;
            }

            // The same expressions as OversoldReboundRule.Turn, on the same numbers.
            var turn = _count >= 2
                && _hasLowAfterHigh
                && _lowAfterHigh <= _high * (1m - dropPercent / 100m)
                && bar.Close >= _lowAfterHigh * (1m + reboundPercent / 100m);
            var mayEnter = turn && !_turnBefore;
            _turnBefore = turn;
            return mayEnter;
        }
    }
}
