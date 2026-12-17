using Stonk.Core.Interfaces;
using Stonk.Core.MarketData;

namespace Stonk.Worker.MarketData;

/// <summary>
/// The previous close of a symbol, read from the recorded bar files: the close of
/// the symbol's last bar on the latest recorded date before today, or <c>null</c>
/// when the symbol has no file on that date. This is exactly how the backtest
/// derives it from the same files (the data date before the one being run), so
/// live and backtest agree. Answers are remembered for the day; never throws.
/// </summary>
public sealed class RecordedPreviousCloseProvider : IPreviousCloseProvider
{
    private readonly MarketDataStorage _storage;
    private readonly Dictionary<string, decimal?> _answers = new(StringComparer.Ordinal);
    private DateOnly _answersFor;

    public RecordedPreviousCloseProvider(MarketDataStorage storage)
    {
        _storage = storage ?? throw new ArgumentNullException(nameof(storage));
    }

    public decimal? GetPreviousClose(string symbol, DateOnly today)
    {
        if (_answersFor != today)
        {
            _answers.Clear();
            _answersFor = today;
        }

        if (_answers.TryGetValue(symbol, out var known))
        {
            return known;
        }

        decimal? answer = null;
        try
        {
            if (MinuteBarFile.IsValidSymbol(symbol) && Directory.Exists(_storage.MinuteDirectory))
            {
                var store = _storage.Store;
                var earlier = store.ListDates().Where(d => d < today).ToList();
                if (earlier.Count > 0)
                {
                    var content = store.TryRead(earlier[^1], symbol);
                    answer = content is { Bars.Count: > 0 } ? content.Bars[^1].Close : null;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or MinuteBarFormatException)
        {
            answer = null;
        }

        _answers[symbol] = answer;
        return answer;
    }
}
