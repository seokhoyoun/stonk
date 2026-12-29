using System.Collections;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Stonk.Core.MarketData;
using Stonk.Core.Models;
using Stonk.Core.Strategies;

namespace Stonk.Backtest.Data;

/// <summary>
/// Lock-free, lazily watermarked per-symbol index layered over <see cref="DailyBarHistory"/> for backtests and
/// search runs. Each trading day in <see cref="DailyBarHistory.Dates"/> is read through
/// <see cref="DailyBarHistory.RawDay"/> at most once and never earlier than the first query whose date requires it,
/// so held-back stretches and look-ahead cut dates are never touched early.
/// </summary>
internal sealed class IndexedDailyBars
{
    private static readonly ConditionalWeakTable<DailyBarHistory, IndexedDailyBars> Cache = new();

    private readonly DailyBarHistory _daily;
    private readonly DateOnly[] _dates;
    private readonly IReadOnlyDictionary<string, DailyBar>?[] _dayMaps;
    private readonly IReadOnlyList<string>?[] _daySymbols;
    private readonly ConcurrentDictionary<string, SymbolSeries> _bySymbol = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PriceAdjustment[]>? _adjustmentsBySymbol;
    private readonly object _indexGate = new();
    private int _indexedCount;
    private bool _hasMismatchedBarDate;

    private IndexedDailyBars(DailyBarHistory daily)
    {
        _daily = daily;
        _dates = daily.Dates is DateOnly[] arr ? arr : [.. daily.Dates];
        _dayMaps = new IReadOnlyDictionary<string, DailyBar>?[_dates.Length];
        _daySymbols = new IReadOnlyList<string>?[_dates.Length];

        if (daily.Adjustments.Count > 0)
        {
            var grouped = new Dictionary<string, List<PriceAdjustment>>(StringComparer.Ordinal);
            foreach (var row in daily.Adjustments.AllRows())
            {
                if (!grouped.TryGetValue(row.Symbol, out var list))
                {
                    list = [];
                    grouped[row.Symbol] = list;
                }

                list.Add(row);
            }

            _adjustmentsBySymbol = new Dictionary<string, PriceAdjustment[]>(grouped.Count, StringComparer.Ordinal);
            foreach (var (symbol, list) in grouped)
            {
                // PriceAdjustments.AllRows() is already sorted by Date within each symbol.
                _adjustmentsBySymbol[symbol] = [.. list];
            }
        }
    }

    public static IndexedDailyBars For(DailyBarHistory daily)
    {
        ArgumentNullException.ThrowIfNull(daily);
        return Cache.GetValue(daily, static d => new IndexedDailyBars(d));
    }

    public IReadOnlyList<DateOnly> Dates => _dates;

    /// <summary>
    /// The unadjusted daily bar of <paramref name="symbol"/> on <paramref name="date"/>, or <c>null</c> when none
    /// exists. Never reads any trading day dated after <paramref name="date"/>.
    /// </summary>
    public DailyBar? TryGetRawBar(DateOnly date, string symbol)
    {
        var idx = Array.BinarySearch(_dates, date);
        if (idx < 0)
        {
            return _daily.RawDay(date) is { } extra && extra.TryGetValue(symbol, out var extraBar) ? extraBar : null;
        }

        EnsureIndexedCount(idx + 1);
        return _dayMaps[idx] is { } day && day.TryGetValue(symbol, out var bar) ? bar : null;
    }

    /// <summary>
    /// The sorted symbol list for <paramref name="date"/>, computed at most once and shared across callers.
    /// Never reads any trading day dated after <paramref name="date"/>.
    /// </summary>
    public IReadOnlyList<string> ListSymbols(DateOnly date)
    {
        var idx = Array.BinarySearch(_dates, date);
        if (idx < 0)
        {
            return _daily.RawDay(date) is { } extra ? extra.Keys.Order(StringComparer.Ordinal).ToArray() : [];
        }

        EnsureIndexedCount(idx + 1);
        var cached = Volatile.Read(ref _daySymbols[idx]);
        if (cached is not null)
        {
            return cached;
        }

        var map = _dayMaps[idx];
        IReadOnlyList<string> list;
        if (map is null || map.Count == 0)
        {
            list = [];
        }
        else
        {
            var symbols = new string[map.Count];
            var pos = 0;
            foreach (var key in map.Keys)
            {
                symbols[pos++] = key;
            }

            Array.Sort(symbols, StringComparer.Ordinal);
            list = symbols;
        }

        return Interlocked.CompareExchange(ref _daySymbols[idx], list, null) ?? list;
    }

    /// <summary>
    /// Exact equivalent of <see cref="DailyBarHistory.Before"/> without per-day locks or dictionary scans.
    /// Never reads any trading day dated on or after <paramref name="day"/>.
    /// </summary>
    public IReadOnlyList<DailyBar> Before(string symbol, DateOnly day, int maxDays = DailyBarHistory.DefaultDays)
    {
        ArgumentNullException.ThrowIfNull(symbol);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxDays);

        var endIdx = Array.BinarySearch(_dates, day);
        if (endIdx < 0)
        {
            endIdx = ~endIdx;
        }

        if (endIdx == 0)
        {
            return [];
        }

        // Only index dates strictly before 'day', preserving holdout and look-ahead cut isolation.
        EnsureIndexedCount(endIdx);

        if (!_bySymbol.TryGetValue(symbol, out var series))
        {
            return [];
        }

        // Acquire count before chunk (writer publishes chunk before count), guaranteeing chunk.Length >= count
        // and that indices [0..count) are fully written and immutable.
        var count = Volatile.Read(ref series.Count);
        var chunk = Volatile.Read(ref series.Chunk);
        if (count == 0)
        {
            return [];
        }

        var barEnd = chunk.Dates.AsSpan(0, count).BinarySearch(day);
        if (barEnd < 0)
        {
            barEnd = ~barEnd;
        }

        if (barEnd == 0)
        {
            return [];
        }

        var start = barEnd > maxDays ? barEnd - maxDays : 0;
        var len = barEnd - start;

        if (_adjustmentsBySymbol is null || !_adjustmentsBySymbol.TryGetValue(symbol, out var adjRows))
        {
            return new DailyBarSlice(chunk.Bars, start, len);
        }

        if (Volatile.Read(ref _hasMismatchedBarDate))
        {
            var view = _daily.Adjustments.AsOf(day);
            var adjusted = new DailyBar[len];
            for (var i = 0; i < len; i++)
            {
                adjusted[i] = DailyBarHistory.Adjust(view, chunk.Bars[start + i]);
            }

            return adjusted;
        }

        // Find adjustment rows in (firstDate, day], oldest first.
        var firstDate = chunk.Bars[start].Date;
        var rowStart = UpperBound(adjRows, firstDate);
        var rowEnd = UpperBound(adjRows, day);
        if (rowStart >= rowEnd)
        {
            return new DailyBarSlice(chunk.Bars, start, len);
        }

        return AdjustContiguous(chunk.Bars, start, len, adjRows, rowStart, rowEnd, day);
    }

    private static DailyBar[] AdjustContiguous(
        DailyBar[] bars,
        int start,
        int len,
        PriceAdjustment[] adjRows,
        int rowStart,
        int rowEnd,
        DateOnly day)
    {
        var result = new DailyBar[len];
        var cursor = rowStart;
        var (priceFactor, totalFactor) = ComputeFactors(adjRows, cursor, rowEnd, day);

        for (var i = 0; i < len; i++)
        {
            var bar = bars[start + i];
            var advanced = false;
            while (cursor < rowEnd && adjRows[cursor].Date <= bar.Date)
            {
                cursor++;
                advanced = true;
            }

            if (advanced)
            {
                (priceFactor, totalFactor) = cursor < rowEnd
                    ? ComputeFactors(adjRows, cursor, rowEnd, day)
                    : (1m, 1m);
            }

            result[i] = priceFactor == 1m && totalFactor == 1m
                ? bar
                : bar with
                {
                    Open = bar.Open * totalFactor,
                    High = bar.High * totalFactor,
                    Low = bar.Low * totalFactor,
                    Close = bar.Close * totalFactor,
                    Volume = priceFactor == 1m
                        ? bar.Volume
                        : (long)Math.Round(bar.Volume / priceFactor, MidpointRounding.AwayFromZero)
                };
        }

        return result;
    }

    /// <summary>
    /// Computes <c>(C, C × D)</c> in the exact oldest-first order of <see cref="PriceAdjustmentView.Cumulative"/> and
    /// <see cref="PriceAdjustmentView.CumulativeDividend"/> so decimal rounding matches <see cref="DailyBarHistory.Adjust"/>.
    /// </summary>
    private static (decimal PriceFactor, decimal TotalFactor) ComputeFactors(
        PriceAdjustment[] adjRows,
        int from,
        int to,
        DateOnly day)
    {
        var priceFactor = 1m;
        var divFactor = 1m;
        for (var k = from; k < to; k++)
        {
            var row = adjRows[k];
            priceFactor *= row.Factor;
            if (row.IsDividendKnownAsOf(day))
            {
                divFactor *= row.EffectiveDividendFactor;
            }
        }

        return (priceFactor, priceFactor * divFactor);
    }

    /// <summary>Index of the first row with <c>Date &gt; target</c>.</summary>
    private static int UpperBound(PriceAdjustment[] rows, DateOnly target)
    {
        var lo = 0;
        var hi = rows.Length;
        while (lo < hi)
        {
            var mid = lo + ((hi - lo) >> 1);
            if (rows[mid].Date <= target)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid;
            }
        }

        return lo;
    }

    private void EnsureIndexedCount(int targetCount)
    {
        if (Volatile.Read(ref _indexedCount) >= targetCount)
        {
            return;
        }

        lock (_indexGate)
        {
            while (_indexedCount < targetCount)
            {
                var idx = _indexedCount;
                var date = _dates[idx];
                var raw = _daily.RawDay(date);
                _dayMaps[idx] = raw;

                if (raw is not null)
                {
                    foreach (var (symbol, bar) in raw)
                    {
                        if (bar.Date != date)
                        {
                            Volatile.Write(ref _hasMismatchedBarDate, true);
                        }

                        if (!_bySymbol.TryGetValue(symbol, out var series))
                        {
                            series = new SymbolSeries();
                            _bySymbol[symbol] = series;
                        }

                        series.Append(date, bar);
                    }
                }

                Volatile.Write(ref _indexedCount, idx + 1);
            }
        }
    }

    private sealed class SymbolChunk(DateOnly[] dates, DailyBar[] bars)
    {
        public readonly DateOnly[] Dates = dates;
        public readonly DailyBar[] Bars = bars;
    }

    private sealed class SymbolSeries
    {
        private static readonly SymbolChunk Empty = new([], []);

        public SymbolChunk Chunk = Empty;
        public int Count;

        /// <summary>Single-writer append (called only under <see cref="_indexGate"/>).</summary>
        public void Append(DateOnly date, DailyBar bar)
        {
            var count = Count;
            var chunk = Chunk;
            if (count == chunk.Dates.Length)
            {
                var newCap = chunk.Dates.Length == 0 ? 16 : chunk.Dates.Length * 2;
                var newDates = new DateOnly[newCap];
                var newBars = new DailyBar[newCap];
                if (count > 0)
                {
                    Array.Copy(chunk.Dates, newDates, count);
                    Array.Copy(chunk.Bars, newBars, count);
                }

                newDates[count] = date;
                newBars[count] = bar;
                Volatile.Write(ref Chunk, new SymbolChunk(newDates, newBars));
                Volatile.Write(ref Count, count + 1);
                return;
            }

            chunk.Dates[count] = date;
            chunk.Bars[count] = bar;
            Volatile.Write(ref Count, count + 1);
        }
    }

    /// <summary>Zero-copy view over an immutable prefix slice of a symbol's unadjusted <see cref="DailyBar"/> array.</summary>
    private sealed class DailyBarSlice(DailyBar[] bars, int start, int count) : IReadOnlyList<DailyBar>
    {
        public int Count => count;

        public DailyBar this[int index]
        {
            get
            {
                if ((uint)index >= (uint)count)
                {
                    throw new ArgumentOutOfRangeException(nameof(index));
                }

                return bars[start + index];
            }
        }

        public IEnumerator<DailyBar> GetEnumerator()
        {
            for (var i = 0; i < count; i++)
            {
                yield return bars[start + i];
            }
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
