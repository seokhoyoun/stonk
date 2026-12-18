using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Stonk.Worker.MarketData;

/// <summary>
/// The free-disk floor of <see cref="MarketDataOptions.LowDiskFreeMegabytes"/>. Below it, the
/// work that only grows the recorded data pauses: the backfill, and the recording of the
/// symbols that are recorded but not traded (and their after-close fetch). The trading list's
/// bars are still recorded and trading is never touched. Said once when it starts and once
/// when it ends. Thread-safe.
/// </summary>
public sealed class MarketDataDiskGuard
{
    private readonly MarketDataOptions _options;
    private readonly MarketDataStorage _storage;
    private readonly ILogger<MarketDataDiskGuard> _logger;
    private readonly Func<long?> _freeBytes;
    private readonly object _gate = new();
    private bool _low;

    public MarketDataDiskGuard(
        IOptions<MarketDataOptions> options,
        MarketDataStorage storage,
        ILogger<MarketDataDiskGuard> logger,
        Func<long?>? freeBytes = null)
    {
        _options = (options ?? throw new ArgumentNullException(nameof(options))).Value;
        _storage = storage ?? throw new ArgumentNullException(nameof(storage));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _freeBytes = freeBytes ?? _storage.TryGetFreeBytes;
    }

    /// <summary>
    /// True while the disk is below the floor: hold back the backfill and the symbols that are
    /// not traded. An unknown amount of free room counts as enough.
    /// </summary>
    public bool IsLow()
    {
        if (_options.LowDiskFreeMegabytes <= 0)
        {
            return false;
        }

        var free = _freeBytes();
        var low = free is not null && free < _options.LowDiskFreeMegabytes * 1024L * 1024L;
        lock (_gate)
        {
            if (low && !_low)
            {
                _logger.LogWarning(
                    "Only {FreeMegabytes} MB free on the disk, below MarketData:LowDiskFreeMegabytes={Floor}: the backfill and the recording of the symbols that are not traded are paused until there is room again. " +
                    "The trading list's bars are still recorded and the trading loop is not affected.",
                    free / (1024 * 1024), _options.LowDiskFreeMegabytes);
            }
            else if (!low && _low)
            {
                _logger.LogInformation(
                    "Free disk is above MarketData:LowDiskFreeMegabytes={Floor} again: the backfill and the recording of the symbols that are not traded go on.",
                    _options.LowDiskFreeMegabytes);
            }

            _low = low;
        }

        return low;
    }
}
