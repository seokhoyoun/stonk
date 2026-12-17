using Stonk.Core.Models;

namespace Stonk.Core.MarketData;

/// <summary>A minute bar that just completed, with the day's bars and summary up to it.</summary>
/// <param name="Bars">Completed bars of the day for the symbol, oldest first; the last one is the new bar.</param>
public sealed record CompletedMinuteBar(IReadOnlyList<MinuteBar> Bars, SessionSummary Session);

/// <summary>
/// Turns the live loop's polled quotes into one-minute bars, kept in memory per
/// symbol for the current trading day.
///
/// These bars are an approximation: the price is sampled once per poll, so a
/// bar's high and low can miss moves between polls, and a bar's volume is the
/// change in the day's running volume between the last sample of the previous
/// minute and the last sample of this one. Bars from before the process started
/// are not known. Not thread-safe; the trading loop is its only caller.
/// </summary>
public sealed class QuoteMinuteBarAggregator
{
    private readonly TimeZoneInfo _marketTimeZone;
    private readonly Dictionary<string, SymbolState> _states = new(StringComparer.Ordinal);

    public QuoteMinuteBarAggregator(TimeZoneInfo marketTimeZone)
    {
        _marketTimeZone = marketTimeZone ?? throw new ArgumentNullException(nameof(marketTimeZone));
    }

    /// <summary>
    /// Takes one polled quote. Returns the bar that this quote shows to be complete
    /// (the quote belongs to a later minute than the bar being built), or <c>null</c>
    /// when no bar completed.
    /// </summary>
    public CompletedMinuteBar? Add(StockQuote quote)
    {
        ArgumentNullException.ThrowIfNull(quote);
        if (string.IsNullOrWhiteSpace(quote.Symbol) || quote.CurrentPrice <= 0m)
        {
            return null;
        }

        var local = TimeZoneInfo.ConvertTime(quote.Timestamp, _marketTimeZone);
        var date = DateOnly.FromDateTime(local.DateTime);
        var minute = new TimeOnly(local.Hour, local.Minute);

        if (!_states.TryGetValue(quote.Symbol, out var state) || state.Date != date)
        {
            // First quote of the day for this symbol (or of the process): start afresh.
            _states[quote.Symbol] = SymbolState.Start(date, minute, quote);
            return null;
        }

        if (minute < state.Minute)
        {
            // A quote stamped before the bar being built: ignore it.
            return null;
        }

        if (minute == state.Minute)
        {
            state.Update(quote);
            return null;
        }

        var completed = state.Complete(quote.Symbol);
        state.Roll(minute, quote);
        return completed;
    }

    private sealed class SymbolState
    {
        private readonly List<MinuteBar> _bars = [];
        private decimal _open;
        private decimal _high;
        private decimal _low;
        private decimal _close;
        private long _volumeAtBarStart;
        private StockQuote _lastQuote;

        private SymbolState(DateOnly date, TimeOnly minute, StockQuote quote)
        {
            Date = date;
            Minute = minute;
            _lastQuote = quote;
            _open = _high = _low = _close = quote.CurrentPrice;
            _volumeAtBarStart = quote.AccumulatedVolume;
        }

        public DateOnly Date { get; }

        public TimeOnly Minute { get; private set; }

        public static SymbolState Start(DateOnly date, TimeOnly minute, StockQuote quote) => new(date, minute, quote);

        public void Update(StockQuote quote)
        {
            _high = Math.Max(_high, quote.CurrentPrice);
            _low = Math.Min(_low, quote.CurrentPrice);
            _close = quote.CurrentPrice;
            _lastQuote = quote;
        }

        public CompletedMinuteBar Complete(string symbol)
        {
            var volume = Math.Max(0L, _lastQuote.AccumulatedVolume - _volumeAtBarStart);
            _bars.Add(new MinuteBar(symbol, Date, Minute, _open, _high, _low, _close, volume));

            // The day's figures come from the last quote inside the completed bar,
            // so they hold nothing newer than the bar's close.
            var last = _lastQuote;
            var session = new SessionSummary(
                Open: last.OpenPrice > 0m ? last.OpenPrice : _bars[0].Open,
                High: last.HighPrice > 0m ? last.HighPrice : _bars.Max(b => b.High),
                Low: last.LowPrice > 0m ? last.LowPrice : _bars.Min(b => b.Low),
                Volume: last.AccumulatedVolume,
                PreviousClose: last.PreviousClosePrice > 0m ? last.PreviousClosePrice : null);

            // A copy: later bars must not show up in a context that was already handed out.
            return new CompletedMinuteBar(_bars.ToArray().AsReadOnly(), session);
        }

        public void Roll(TimeOnly minute, StockQuote quote)
        {
            _volumeAtBarStart = _lastQuote.AccumulatedVolume;
            Minute = minute;
            _open = _high = _low = _close = quote.CurrentPrice;
            _lastQuote = quote;
        }
    }
}
