using Microsoft.Extensions.Options;
using Stonk.Core.Interfaces;
using Stonk.Core.MarketData;

namespace Stonk.Worker.MarketData;

/// <summary>
/// The previous close of a symbol, read from the recorded bar files: the close of the symbol's last bar on the latest
/// recorded date before today, or <c>null</c> when the symbol has no file on that date. This is exactly how the backtest
/// derives it from the same files (the data date before the one being run), so live and backtest agree.
///
/// With <see cref="MarketDataOptions.PreviousCloseBasePriceEnabled"/> on (off by default), that last close goes through
/// the same <see cref="BasePriceBook.Answer"/> as the backtest (docs/holding-period.md 5.5, H4): it becomes the day's base
/// price when the server knows it (the fetched factor table, or this morning's estimate), and stays the last close,
/// marked as such, when it does not; the ±30% guard is applied once the day's first bar is in
/// (<see cref="Stonk.Core.Strategies.StrategyContextFactory.Summarize"/>). Off: the last close, unchecked, as before.
///
/// Last closes are remembered for the day; the base prices are read again when the morning queries finish. Never throws.
/// </summary>
public sealed class RecordedPreviousCloseProvider : IPreviousCloseProvider
{
    private readonly MarketDataStorage _storage;
    private readonly bool _basePrices;
    private readonly Func<DateOnly, BasePriceBook> _books;
    private readonly Func<int> _generation;
    private readonly Dictionary<string, (DateOnly? Date, decimal? Close)> _lastCloses = new(StringComparer.Ordinal);
    private DateOnly _answersFor;
    private BasePriceBook? _book;
    private (DateOnly Day, int Generation) _bookFor;

    /// <summary>The last close, unchecked (no base prices).</summary>
    public RecordedPreviousCloseProvider(MarketDataStorage storage)
        : this(storage, basePrices: false, _ => BasePriceBook.Empty)
    {
    }

    /// <summary>The worker's provider: base prices from <paramref name="morning"/> when the option is on.</summary>
    public RecordedPreviousCloseProvider(MarketDataStorage storage, IOptions<MarketDataOptions> options, MorningBasePrices morning)
        : this(
            storage,
            (options ?? throw new ArgumentNullException(nameof(options))).Value.PreviousCloseBasePriceEnabled,
            (morning ?? throw new ArgumentNullException(nameof(morning))).LoadBasePriceBook,
            () => morning.Generation)
    {
    }

    /// <param name="basePrices">Whether to look for base prices at all.</param>
    /// <param name="books">What base prices are known on a morning (read only when <paramref name="basePrices"/>).</param>
    /// <param name="generation">Changes when new morning estimates are written, so the book is read again.</param>
    public RecordedPreviousCloseProvider(MarketDataStorage storage, bool basePrices, Func<DateOnly, BasePriceBook> books, Func<int>? generation = null)
    {
        _storage = storage ?? throw new ArgumentNullException(nameof(storage));
        _basePrices = basePrices;
        _books = books ?? throw new ArgumentNullException(nameof(books));
        _generation = generation ?? (() => 0);
    }

    public decimal? GetPreviousClose(string symbol, DateOnly today) => GetPreviousCloseAnswer(symbol, today).Value;

    public PreviousCloseAnswer GetPreviousCloseAnswer(string symbol, DateOnly today)
    {
        var (date, close) = LastClose(symbol, today);
        if (!_basePrices)
        {
            return PreviousCloseAnswer.Unchecked(close);
        }

        try
        {
            return Book(today).Answer(symbol, today, date, close);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or ArgumentException)
        {
            // Not knowing the base prices is the same as an empty book: the last close, marked, and guarded.
            return BasePriceBook.Empty.Answer(symbol, today, date, close);
        }
    }

    private BasePriceBook Book(DateOnly today)
    {
        var key = (today, _generation());
        if (_book is null || _bookFor != key)
        {
            _book = _books(today);
            _bookFor = key;
        }

        return _book;
    }

    private (DateOnly? Date, decimal? Close) LastClose(string symbol, DateOnly today)
    {
        if (_answersFor != today)
        {
            _lastCloses.Clear();
            _answersFor = today;
        }

        if (_lastCloses.TryGetValue(symbol, out var known))
        {
            return known;
        }

        (DateOnly? Date, decimal? Close) answer = (null, null);
        try
        {
            if (MinuteBarFile.IsValidSymbol(symbol) && Directory.Exists(_storage.MinuteDirectory))
            {
                var store = _storage.Store;
                var earlier = store.ListDates().Where(d => d < today).ToList();
                if (earlier.Count > 0)
                {
                    var content = store.TryRead(earlier[^1], symbol);
                    answer = content is { Bars.Count: > 0 } ? (earlier[^1], content.Bars[^1].Close) : (null, null);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or MinuteBarFormatException)
        {
            answer = (null, null);
        }

        _lastCloses[symbol] = answer;
        return answer;
    }
}
