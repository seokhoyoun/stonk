using Microsoft.Extensions.Options;
using Stonk.Core.Feeds;

namespace Stonk.Worker.MarketData;

/// <summary>
/// The symbols to record: the same choice the trading loop makes (the top of the
/// Malphite feed, or <c>Worker:WatchSymbols</c> when there is no usable feed).
/// The feed is read again only when its file changes or the day changes.
/// </summary>
public sealed class MarketDataWatchlist
{
    private readonly IMagicFormulaFeedProvider _feedProvider;
    private readonly MagicFormulaFeedOptions _feedOptions;
    private readonly WorkerOptions _workerOptions;
    private readonly TimeProvider _timeProvider;

    private IReadOnlyList<string>? _cached;
    private DateTime? _cachedLastWriteUtc;
    private DateOnly _cachedOn;

    public MarketDataWatchlist(
        IMagicFormulaFeedProvider feedProvider,
        IOptions<MagicFormulaFeedOptions> feedOptions,
        IOptions<WorkerOptions> workerOptions,
        TimeProvider timeProvider)
    {
        _feedProvider = feedProvider ?? throw new ArgumentNullException(nameof(feedProvider));
        _feedOptions = (feedOptions ?? throw new ArgumentNullException(nameof(feedOptions))).Value;
        _workerOptions = (workerOptions ?? throw new ArgumentNullException(nameof(workerOptions))).Value;
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
    }

    public async Task<IReadOnlyList<string>> ResolveAsync(CancellationToken cancellationToken = default)
    {
        IReadOnlyList<string> fallback = _workerOptions.WatchSymbols
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s.Trim())
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (!_feedOptions.Enabled)
        {
            return fallback;
        }

        DateTime? lastWriteUtc = null;
        try
        {
            if (!string.IsNullOrWhiteSpace(_feedOptions.FeedFilePath) && File.Exists(_feedOptions.FeedFilePath))
            {
                lastWriteUtc = File.GetLastWriteTimeUtc(_feedOptions.FeedFilePath);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return fallback;
        }

        var today = DateOnly.FromDateTime(_timeProvider.GetUtcNow().UtcDateTime);
        if (_cached is not null && _cachedLastWriteUtc == lastWriteUtc && _cachedOn == today)
        {
            return _cached;
        }

        IReadOnlyList<string> symbols = fallback;
        try
        {
            var feed = await _feedProvider.LoadLatestAsync(cancellationToken).ConfigureAwait(false);
            var top = feed?.Items.Take(Math.Max(0, _feedOptions.TopN)).Select(i => i.Symbol).ToList();
            if (top is { Count: > 0 })
            {
                symbols = top;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            // The trading loop reports a broken feed; here the fallback list is simply used.
        }

        _cached = symbols;
        _cachedLastWriteUtc = lastWriteUtc;
        _cachedOn = today;
        return symbols;
    }
}
