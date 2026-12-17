using Stonk.Core.Interfaces;
using Stonk.Core.MarketData;

namespace Stonk.Worker.MarketData;

/// <summary>
/// The previous close of a symbol, read from the recorded bar files: the close of
/// the last bar on the latest recorded date before today that has a file for the
/// symbol. This is the same value the backtest derives from the same files, so
/// live and backtest agree. Where nothing is recorded the answer is <c>null</c>.
/// Answers are remembered for the day; never throws.
/// </summary>
public sealed class RecordedPreviousCloseProvider : IPreviousCloseProvider
{
    // How many recorded dates back to look for the symbol's file.
    private const int MaxDatesBack = 5;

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
                foreach (var date in store.ListDates().Where(d => d < today).Reverse().Take(MaxDatesBack))
                {
                    var content = store.TryRead(date, symbol);
                    if (content is { Bars.Count: > 0 })
                    {
                        answer = content.Bars[^1].Close;
                        break;
                    }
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
