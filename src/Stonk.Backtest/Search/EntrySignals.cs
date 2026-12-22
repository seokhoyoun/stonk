using System.Collections;
using Stonk.Backtest.Data;
using Stonk.Core.Interfaces;
using Stonk.Core.MarketData;
using Stonk.Core.Models;

namespace Stonk.Backtest.Search;

/// <summary>
/// Counts entry signals first (docs/rule-blocks.md 5.2, step 8): the earliest bar close at
/// which a rule could buy anywhere in a stretch, from its entry screen alone, without the
/// engine, the account or the exits.
///
/// A backtest starts with nothing held, so its first signal can only be a buy, and a buy
/// only on a bar its screen lets through (<see cref="IFlatScreen.MayEnter"/>, before
/// <see cref="IFlatScreen.LatestEntryClose"/>). When no bar the engine would show the rule
/// gets through, the rule makes no signal at all, places no order, and the backtest is the
/// same as one with a rule that never trades: no trades, no costs, the starting cash every
/// day. The search then takes that result instead of running the engine. Any other case
/// (one bar gets through, even if the rule would not buy on it) runs the engine as before,
/// so the shortcut changes no result (RuleSearchTests compares searches with it on and off).
///
/// The answer depends only on what <see cref="IFlatScreen.EntryKey"/> names and on the bars,
/// so candidates with the same entry and other exits share one count.
/// </summary>
public static class EntrySignals
{
    /// <summary>
    /// The close time of the earliest bar, over every day and watched symbol of the stretch,
    /// on which <paramref name="screen"/> lets a buy through, leaving the latest entry time
    /// aside; <c>null</c> when there is none. <see cref="TimeOnly.MinValue"/> when the bars
    /// are not in strictly rising time order: the engine would then not show the rule
    /// every bar, so this does not try to say which ones it would.
    /// </summary>
    /// <param name="screen">A fresh screen: its figures are moved over every day here.</param>
    /// <param name="settings">The backtest's settings: its period, the regular session and the flatten time.</param>
    /// <param name="adjustments">The engine's factor table, so the previous close is the engine's (<see cref="BasePriceBook"/>).</param>
    public static TimeOnly? EarliestEntryClose(
        IFlatScreen screen,
        IMinuteBarSource source,
        IWatchlistSource watchlist,
        BacktestSettings settings,
        CancellationToken cancellationToken = default,
        PriceAdjustments? adjustments = null)
    {
        ArgumentNullException.ThrowIfNull(screen);
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(watchlist);
        ArgumentNullException.ThrowIfNull(settings);

        var session = settings.Risk.MarketSession;
        var allDates = source.ListDates();
        TimeOnly? earliest = null;
        var prefix = new Prefix();
        var basePrices = BasePriceBook.FromTable(adjustments);
        for (var d = 0; d < allDates.Count; d++)
        {
            // The engine's days and the day before each (BacktestEngine.ExecuteAsync).
            var date = allDates[d];
            if ((settings.From is not null && date < settings.From) || (settings.To is not null && date > settings.To))
            {
                continue;
            }

            cancellationToken.ThrowIfCancellationRequested();
            DateOnly? previousDate = d > 0 ? allDates[d - 1] : null;
            var selection = watchlist.GetWatchlist(date, source.ListSymbols(date));
            foreach (var symbol in selection.Symbols.Distinct(StringComparer.Ordinal))
            {
                var content = source.TryRead(date, symbol);
                if (content is null)
                {
                    continue;
                }

                var bars = BacktestEngine.RegularSession(content, session);
                if (bars.Count == 0)
                {
                    continue;
                }

                for (var i = 1; i < bars.Count; i++)
                {
                    if (bars[i].Time <= bars[i - 1].Time)
                    {
                        return TimeOnly.MinValue;
                    }
                }

                var lastClose = previousDate is null ? null : LastClose(source, previousDate.Value, symbol);
                var previousClose = DatedGuardBand.ForOpen(basePrices.Answer(symbol, date, previousDate, lastClose), date, bars[0].Open).Value;
                prefix.Reset(bars);
                for (var i = 0; i < bars.Count; i++)
                {
                    var bar = bars[i];

                    // From the flatten time on the engine stops calling the rule.
                    if (settings.FlattenAt is { } flattenAt && bar.CloseTime >= flattenAt)
                    {
                        break;
                    }

                    // A later bar of the day cannot be earlier than what is already known.
                    if (earliest is { } known && bar.CloseTime >= known)
                    {
                        break;
                    }

                    prefix.Count = i + 1;
                    if (screen.MayEnter(prefix, previousClose))
                    {
                        earliest = bar.CloseTime;
                        break;
                    }
                }
            }
        }

        return earliest;
    }

    /// <summary>Whether a rule whose entry screen gave <paramref name="earliestEntryClose"/> may make any signal.</summary>
    public static bool MaySignal(TimeOnly? earliestEntryClose, TimeOnly? latestEntryClose) =>
        earliestEntryClose is { } earliest && (latestEntryClose is not { } latest || earliest < latest);

    /// <summary>The symbol's last close on <paramref name="date"/>, as the engine reads it.</summary>
    private static decimal? LastClose(IMinuteBarSource source, DateOnly date, string symbol)
    {
        var content = source.TryRead(date, symbol);
        return content is { Bars.Count: > 0 } ? content.Bars[^1].Close : null;
    }

    /// <summary>The first <see cref="Count"/> bars of a day: what the engine's context would show on that bar.</summary>
    private sealed class Prefix : IReadOnlyList<MinuteBar>
    {
        private IReadOnlyList<MinuteBar> _bars = [];

        public int Count { get; set; }

        public MinuteBar this[int index] => (uint)index < (uint)Count
            ? _bars[index]
            : throw new ArgumentOutOfRangeException(nameof(index));

        public void Reset(IReadOnlyList<MinuteBar> bars)
        {
            _bars = bars;
            Count = 0;
        }

        public IEnumerator<MinuteBar> GetEnumerator()
        {
            for (var i = 0; i < Count; i++)
            {
                yield return _bars[i];
            }
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
