using System.Globalization;
using Stonk.Backtest.Data;

namespace Stonk.Backtest.Cli.MfHistory;

/// <summary>
/// The official closes (<c>clpr</c>) of the data.go.kr stock prices fetched into <c>raw/datago/stock-price/</c>
/// (step 2), for <c>import-days</c> to check the server's extra minute bars against before it adds them
/// (docs/magic-formula-history.md section 7). Reads each day's file once; calls nothing.
/// </summary>
public sealed class DataGoCloses(MfHistoryStore store)
{
    private readonly Dictionary<DateOnly, Dictionary<string, decimal>?> _days = [];

    public ExtraCloseLookup Lookup => Close;

    public decimal? Close(DateOnly date, string symbol)
    {
        if (!_days.TryGetValue(date, out var closes))
        {
            _days[date] = closes = Read(date);
        }

        return closes is not null && closes.TryGetValue(symbol, out var close) ? close : null;
    }

    private Dictionary<string, decimal>? Read(DateOnly date)
    {
        var path = DataGoApi.StockPrice.RawPath(date);
        if (!store.Exists(path))
        {
            return null;
        }

        var closes = new Dictionary<string, decimal>(StringComparer.Ordinal);
        foreach (var row in DataGoRows.Read(store.ReadGzip(path)))
        {
            var text = row.GetValueOrDefault("clpr")?.Replace(",", string.Empty, StringComparison.Ordinal).Trim();
            if (MarketDay.Normalize(row.GetValueOrDefault("srtnCd")) is { Length: > 0 } code
                && decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out var close) && close > 0)
            {
                closes.TryAdd(code, close);
            }
        }

        return closes;
    }
}
