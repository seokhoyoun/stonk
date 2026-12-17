using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Stonk.Core.Interfaces;
using Stonk.Core.MarketData;
using Stonk.Core.Models;

namespace Stonk.Worker.MarketData;

/// <summary>
/// Takes the finished bars the trading loop gets from the broker and, when asked,
/// writes them to the day's files. <see cref="Offer"/> only puts a bar in a bounded queue: it does
/// no disk work, never waits and never throws, so recording cannot slow down or
/// stop the trading loop. The writing happens in <see cref="Flush"/>, called by
/// the market-data service on its own task.
/// </summary>
public sealed class MinuteBarRecorder : IMinuteBarSink
{
    /// <summary>Bars kept while nothing is flushing them. Above this, new bars are dropped and counted.</summary>
    public const int QueueCapacity = 20_000;

    private readonly ConcurrentQueue<MinuteBar> _queue = new();
    private readonly ILogger<MinuteBarRecorder> _logger;
    private readonly bool _enabled;
    private readonly Dictionary<string, SortedDictionary<TimeOnly, MinuteBar>> _today = new(StringComparer.Ordinal);
    private readonly HashSet<string> _finalAlready = new(StringComparer.Ordinal);
    private DateOnly _cachedDate;
    private long _dropped;

    public MinuteBarRecorder(IOptions<MarketDataOptions> options, ILogger<MinuteBarRecorder> logger)
    {
        _enabled = (options ?? throw new ArgumentNullException(nameof(options))).Value.Enabled;
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>Bars dropped because the queue was full.</summary>
    public long DroppedCount => Interlocked.Read(ref _dropped);

    public int QueuedCount => _queue.Count;

    public void Offer(MinuteBar bar)
    {
        try
        {
            if (!_enabled || bar is null)
            {
                return;
            }

            if (_queue.Count >= QueueCapacity)
            {
                Interlocked.Increment(ref _dropped);
                return;
            }

            _queue.Enqueue(bar);
        }
        catch (Exception)
        {
            // Recording must never reach the trading loop.
        }
    }

    /// <summary>Throws away what is queued (used while nothing can be written).</summary>
    public void Discard()
    {
        while (_queue.TryDequeue(out _))
        {
        }
    }

    /// <summary>
    /// Writes the queued bars into <paramref name="store"/>, one whole file per symbol
    /// and day, marked <c>toss-candles-live</c>. Bars already in the file are kept, so a
    /// restart in the middle of the day does not lose the morning. A file that already
    /// holds the day's final bars (fetched after the close) is left alone. Returns the
    /// number of files written.
    /// </summary>
    public int Flush(MinuteBarStore store)
    {
        ArgumentNullException.ThrowIfNull(store);

        var changed = new HashSet<(DateOnly Date, string Symbol)>();
        while (_queue.TryDequeue(out var bar))
        {
            if (bar.Date != _cachedDate)
            {
                if (bar.Date < _cachedDate)
                {
                    continue; // a bar of an earlier day than the one being recorded
                }

                _today.Clear();
                _finalAlready.Clear();
                _cachedDate = bar.Date;
            }

            if (_finalAlready.Contains(bar.Symbol))
            {
                continue;
            }

            if (!_today.TryGetValue(bar.Symbol, out var bars))
            {
                bars = new SortedDictionary<TimeOnly, MinuteBar>();
                try
                {
                    var existing = store.TryRead(bar.Date, bar.Symbol);
                    if (existing is not null && existing.Source != MinuteBarFile.SourceTossCandlesLive)
                    {
                        _finalAlready.Add(bar.Symbol);
                        continue;
                    }

                    foreach (var old in existing?.Bars ?? [])
                    {
                        bars[old.Time] = old;
                    }
                }
                catch (Exception ex) when (ex is MinuteBarFormatException or IOException or UnauthorizedAccessException)
                {
                    _logger.LogWarning(
                        "Could not read the existing minute-bar file for {Symbol} on {Date:yyyy-MM-dd}; it will be replaced. ({Error})",
                        bar.Symbol, bar.Date, ex.Message);
                }

                _today[bar.Symbol] = bars;
            }

            bars[bar.Time] = bar;
            changed.Add((bar.Date, bar.Symbol));
        }

        var written = 0;
        foreach (var (date, symbol) in changed)
        {
            try
            {
                // The day's final bars may have been written since this symbol was first
                // seen (the fetch after the close): they are never replaced from memory.
                var onDisk = MinuteBarFile.TryReadSource(store.GetPath(date, symbol));
                if (onDisk is not null && onDisk != MinuteBarFile.SourceTossCandlesLive)
                {
                    _finalAlready.Add(symbol);
                    _today.Remove(symbol);
                    continue;
                }

                store.Write(date, symbol, MinuteBarFile.SourceTossCandlesLive, _today[symbol].Values);
                written++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                _logger.LogWarning(
                    "Could not write minute bars for {Symbol} on {Date:yyyy-MM-dd}: {Error}", symbol, date, ex.Message);
            }
        }

        return written;
    }
}
