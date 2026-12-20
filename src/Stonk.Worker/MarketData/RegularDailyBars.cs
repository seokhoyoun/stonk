using Stonk.Core.MarketData;
using Stonk.Core.Models;
using Stonk.Core.Strategies;

namespace Stonk.Worker.MarketData;

/// <summary>One symbol's daily bar of one day as the trading side reads it, and where its close came from.</summary>
/// <param name="Source">
/// <see cref="DailyBarFile.SourceDataGoKr"/> or <see cref="DailyBarFile.SourceMinuteBars"/>: the regular-session close.
/// <see cref="DailyBarFile.SourceTossDaily"/>: neither had the day, so the bar is Toss's and its close is the
/// "integrated" last trade after the regular session (<see cref="IsTossClose"/>), until data.go.kr's file is copied in.
/// </param>
public sealed record RegularDailyBar(DailyBar Bar, string Source)
{
    public bool IsTossClose => Source == DailyBarFile.SourceTossDaily;
}

/// <summary>
/// The server's daily bars with the regular-session close (issue #85, docs/daily-bar-format.md "서버의 정규장 일봉").
/// Toss's daily close is the last trade after the regular session (KRX after-hours, NXT after-market), so the server
/// keeps three folders and reads them by the research tools' rule:
/// <list type="number">
/// <item><c>daily-datago/</c>: data.go.kr's daily bars, the research PC's <c>derived/daily/</c> files copied in by a person
/// (KRX's official values);</item>
/// <item><c>daily-minute/</c>: the day's regular-session minute bars the server recorded, folded into one bar
/// (<see cref="RegularSessionBars.Fold"/>) when the daily bars are stored. A symbol whose minute file does not reach the
/// day's closing bar (<see cref="IRegularSessionCloses"/>), or holds only the bars seen during the session, gets none;</item>
/// <item><c>daily/</c>: Toss's daily bar as fetched (unchanged, the daily archives carry it), only where neither of the
/// above has the symbol's day, marked <see cref="RegularDailyBar.IsTossClose"/>.</item>
/// </list>
/// Reading never throws for a damaged file: that file counts as not there.
/// </summary>
public sealed class RegularDailyBars
{
    private readonly MarketDataStorage _storage;
    private readonly IRegularSessionCloses _closes;

    public RegularDailyBars(MarketDataStorage storage, IRegularSessionCloses? closes = null)
    {
        _storage = storage ?? throw new ArgumentNullException(nameof(storage));
        _closes = closes ?? FixedRegularSessionCloses.Standard;
    }

    /// <summary>The days any of the three folders has, oldest first.</summary>
    public IReadOnlyList<DateOnly> Dates() =>
        _storage.DailyStore.ListDates()
            .Concat(_storage.DailyMinuteStore.ListDates())
            .Concat(_storage.DailyDataGoStore.ListDates())
            .Distinct()
            .Order()
            .ToList();

    /// <summary>Every symbol's bar of <paramref name="date"/> by the rule above, or <c>null</c> when no folder has the day.</summary>
    public IReadOnlyDictionary<string, RegularDailyBar>? Day(DateOnly date)
    {
        var dataGo = TryRead(_storage.DailyDataGoStore, date);
        var minute = TryRead(_storage.DailyMinuteStore, date);
        var toss = TryRead(_storage.DailyStore, date);
        if (dataGo is null && minute is null && toss is null)
        {
            return null;
        }

        var bars = new Dictionary<string, RegularDailyBar>(StringComparer.Ordinal);
        foreach (var (content, source) in new[] { (dataGo, DailyBarFile.SourceDataGoKr), (minute, DailyBarFile.SourceMinuteBars), (toss, DailyBarFile.SourceTossDaily) })
        {
            foreach (var bar in content?.Bars ?? [])
            {
                bars.TryAdd(bar.Symbol, new RegularDailyBar(bar, source));
            }
        }

        return bars;
    }

    /// <summary>The bars as the rule's context reads them (<see cref="DailyBarHistory"/>), regular-session closes first.</summary>
    public DailyBarHistory History(PriceAdjustments? adjustments = null) =>
        new(
            Dates(),
            date => Day(date)?.ToDictionary(p => p.Key, p => p.Value.Bar, StringComparer.Ordinal),
            adjustments);

    /// <summary>
    /// Folds the server's minute bars of <paramref name="symbols"/> on <paramref name="date"/> into <c>daily-minute/</c>,
    /// for the symbols that do not have a row there yet. Returns how many rows were added.
    /// </summary>
    public int Fold(DateOnly date, IEnumerable<string> symbols)
    {
        ArgumentNullException.ThrowIfNull(symbols);
        var store = _storage.DailyMinuteStore;
        var have = TryRead(store, date)?.Bars.Select(b => b.Symbol).ToHashSet(StringComparer.Ordinal)
                   ?? new HashSet<string>(StringComparer.Ordinal);
        var minutes = _storage.Store;
        TimeOnly? close = null;
        var folded = new List<DailyBar>();
        foreach (var symbol in symbols.Where(MinuteBarFile.IsValidSymbol).Distinct(StringComparer.Ordinal))
        {
            if (have.Contains(symbol) || !minutes.Exists(date, symbol))
            {
                continue;
            }

            MinuteBarFileContent? content;
            try
            {
                content = minutes.TryRead(date, symbol);
            }
            catch (MinuteBarFormatException)
            {
                continue;
            }

            // A file of bars seen only during the session is not final (its closing bar is missing or still changes
            // until 16:00); it is folded once the after-close fetch or the backfill has replaced it.
            if (content is null || content.Source == MinuteBarFile.SourceTossCandlesLive)
            {
                continue;
            }

            close ??= _closes.CloseOf(date);
            if (content is { Bars.Count: > 0 } && RegularSessionBars.Fold(symbol, date, content.Bars, close.Value) is { } bar)
            {
                folded.Add(bar);
            }
        }

        if (folded.Count > 0)
        {
            store.Merge(folded);
        }

        return folded.Count;
    }

    /// <summary>
    /// For every day of <c>daily/</c> that still has minute bars on the server: folds the symbols that have a Toss row but
    /// no regular-session row yet. This also brings the days stored before the server folded anything up to date. Returns
    /// how many rows were added.
    /// </summary>
    public int FoldMissing()
    {
        var minuteDates = _storage.Store.ListDates().ToHashSet();
        var added = 0;
        foreach (var date in _storage.DailyStore.ListDates())
        {
            if (!minuteDates.Contains(date) || TryRead(_storage.DailyStore, date) is not { } toss)
            {
                continue;
            }

            var covered = (TryRead(_storage.DailyMinuteStore, date)?.Bars ?? [])
                .Concat(TryRead(_storage.DailyDataGoStore, date)?.Bars ?? [])
                .Select(b => b.Symbol)
                .ToHashSet(StringComparer.Ordinal);
            var missing = toss.Bars.Select(b => b.Symbol).Where(s => !covered.Contains(s)).ToList();
            if (missing.Count > 0)
            {
                added += Fold(date, missing);
            }
        }

        return added;
    }

    /// <summary>How many symbol-days are read with Toss's close (no regular-session bar yet), and on how many days.</summary>
    public (int Rows, int Days) CountTossCloses()
    {
        var rows = 0;
        var days = 0;
        foreach (var date in _storage.DailyStore.ListDates())
        {
            var count = Day(date)?.Values.Count(b => b.IsTossClose) ?? 0;
            rows += count;
            days += count > 0 ? 1 : 0;
        }

        return (rows, days);
    }

    /// <summary>Deletes the regular-session files of days before <paramref name="oldestKept"/>. Returns how many.</summary>
    public int DeleteBefore(DateOnly oldestKept) =>
        _storage.DailyMinuteStore.DeleteBefore(oldestKept) + _storage.DailyDataGoStore.DeleteBefore(oldestKept);

    private static DailyBarFileContent? TryRead(DailyBarStore store, DateOnly date)
    {
        try
        {
            return store.TryRead(date);
        }
        catch (Exception ex) when (ex is FormatException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
