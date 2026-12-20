using Microsoft.Extensions.Options;
using Stonk.Core.MarketData;
using Stonk.Core.Strategies;
using Stonk.Worker.MarketData;

namespace Stonk.Worker.Services;

/// <summary>
/// The server's daily bars (<see cref="DailyBars"/>) as the trading rule sees them in its context (docs/holding-period.md
/// H5), with the regular-session close (<see cref="RegularDailyBars"/>: data.go.kr's, else the server's minute bars',
/// else Toss's; issue #85): finished days only, adjusted to the morning of the trading day with the table of
/// the <see cref="IPriceAdjustmentSource"/>. It only reads, and only when <c>MarketData:DailyBarsEnabled</c> is on;
/// otherwise a rule sees no daily bars and a holding's trading-day count is known only on the day it was bought.
/// </summary>
public sealed class LiveDailyBarHistory
{
    private readonly MarketDataOptions? _options;
    private readonly MarketDataStorage? _storage;
    private readonly IPriceAdjustmentSource _adjustments;
    private readonly object _gate = new();
    private (DateOnly Day, DailyBarHistory? History)? _current;

    public LiveDailyBarHistory(
        IOptions<MarketDataOptions>? options = null,
        MarketDataStorage? storage = null,
        IPriceAdjustmentSource? adjustments = null)
    {
        _options = options?.Value;
        _storage = storage;
        _adjustments = adjustments ?? FixedPriceAdjustmentSource.None;
    }

    /// <summary>
    /// The daily bars for <paramref name="marketDate"/>, or <c>null</c> when there are none. Made once per day: a file
    /// the daily fetch writes during the day (it never does while the market is open) is seen the next day.
    /// </summary>
    public DailyBarHistory? For(DateOnly marketDate)
    {
        lock (_gate)
        {
            if (_current is { } known && known.Day == marketDate)
            {
                return known.History;
            }

            DailyBarHistory? history = null;
            if (_options is { DailyBarsEnabled: true } && _storage is not null)
            {
                try
                {
                    // The regular-session close (issue #85): data.go.kr's, else the server's minute bars', else Toss's.
                    history = Directory.Exists(_storage.DailyDirectory) || Directory.Exists(_storage.DailyDataGoDirectory)
                        ? new RegularDailyBars(_storage).History(_adjustments.Current)
                        : null;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
                {
                    history = null; // no daily bars today; the rule sees none, the trading loop goes on
                }
            }

            _current = (marketDate, history);
            return history;
        }
    }
}
