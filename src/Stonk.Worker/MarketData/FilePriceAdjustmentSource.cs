using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Stonk.Core.MarketData;

namespace Stonk.Worker.MarketData;

/// <summary>
/// Server implementation of <see cref="IPriceAdjustmentSource"/> backed by the fetched factor table
/// (<see cref="MarketDataOptions.AdjustmentsFile"/>, placed by <c>stonk-adjustments-fetch</c>).
///
/// - Off by default: when <see cref="MarketDataOptions.BasePriceEstimateEnabled"/> is <c>false</c>,
///   always returns <see cref="PriceAdjustments.Empty"/> without reading disk.
/// - When on: reads the file with <see cref="PriceAdjustmentFile.VerifyFile"/> and caches it by
///   last-write time and byte length, reloading automatically when <c>stonk-adjustments-fetch</c>
///   replaces the file. Missing or unreadable/invalid files log once and return <see cref="PriceAdjustments.Empty"/>.
/// - Timing: <see cref="Stonk.Core.Trading.OrderLedger"/> and <see cref="Virtual.VirtualAccount"/> open
///   a new trading day just after midnight using this fetched table alone; they never wait on or depend on
///   the pre-open morning price-limit estimate (<see cref="MorningBasePrices"/>, which runs at 08:30–08:59
///   as a pre-open check, buy gate and archive record).
/// </summary>
public sealed class FilePriceAdjustmentSource : IPriceAdjustmentSource
{
    private readonly MarketDataOptions _options;
    private readonly ILogger<FilePriceAdjustmentSource> _logger;
    private readonly object _lock = new();

    private string? _cachedPath;
    private DateTime? _cachedWriteUtc;
    private long? _cachedLength;
    private PriceAdjustments _cached = PriceAdjustments.Empty;
    private string? _loggedProblem;

    public FilePriceAdjustmentSource(
        IOptions<MarketDataOptions> options,
        ILogger<FilePriceAdjustmentSource> logger)
    {
        _options = (options ?? throw new ArgumentNullException(nameof(options))).Value;
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public PriceAdjustments Current
    {
        get
        {
            if (!_options.BasePriceEstimateEnabled)
            {
                return PriceAdjustments.Empty;
            }

            var path = _options.AdjustmentsFile;
            if (string.IsNullOrWhiteSpace(path))
            {
                return PriceAdjustments.Empty;
            }

            lock (_lock)
            {
                FileInfo info;
                try
                {
                    info = new FileInfo(path);
                    if (!info.Exists)
                    {
                        _cachedPath = path;
                        _cachedWriteUtc = null;
                        _cachedLength = null;
                        _cached = PriceAdjustments.Empty;
                        _loggedProblem = null;
                        return PriceAdjustments.Empty;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
                {
                    LogOnce(path, ex.Message);
                    return PriceAdjustments.Empty;
                }

                var writeUtc = info.LastWriteTimeUtc;
                var length = info.Length;
                if (_cachedPath == path && _cachedWriteUtc == writeUtc && _cachedLength == length)
                {
                    return _cached;
                }

                var verification = PriceAdjustmentFile.VerifyFile(path);
                _cachedPath = path;
                _cachedWriteUtc = writeUtc;
                _cachedLength = length;

                if (verification.Rows is null)
                {
                    _cached = PriceAdjustments.Empty;
                    LogOnce(path, verification.Error ?? "unknown format error");
                    return _cached;
                }

                _loggedProblem = null;
                _cached = new PriceAdjustments(verification.Rows);
                return _cached;
            }
        }
    }

    private void LogOnce(string path, string error)
    {
        var key = $"{path}|{error}";
        if (key == _loggedProblem)
        {
            return;
        }

        _loggedProblem = key;
        _logger.LogWarning(
            "Price adjustment table at '{Path}' could not be loaded ({Error}); using empty adjustments.",
            path, error);
    }
}
