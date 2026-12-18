using Microsoft.Extensions.Options;
using Stonk.Core.Feeds;
using Stonk.Core.MarketData;

namespace Stonk.Worker.MarketData;

/// <summary>
/// The two symbol lists of the market-data side (docs/market-data.md):
/// <list type="bullet">
/// <item>the <b>trading</b> list: the same choice the trading loop makes (the top
/// <c>MalphiteFeed:TopN</c> of the Malphite feed, or <c>Worker:WatchSymbols</c> when there
/// is no usable feed). This is what the day's record keeps as the watchlist;</item>
/// <item>the <b>recording</b> list: the trading list first, then the rest of the top
/// <c>MarketData:RecordTopN</c> of the same feed. It always holds the whole trading list.</item>
/// </list>
/// The trading loop does not use this class: it chooses its own symbols
/// (<c>TradingHostedService.ResolveWatchSymbolsAsync</c>), and nothing here changes them.
/// The feed is read again only when its file changes or the day changes.
/// </summary>
public sealed class MarketDataWatchlist
{
    private readonly IMagicFormulaFeedProvider _feedProvider;
    private readonly MagicFormulaFeedOptions _feedOptions;
    private readonly WorkerOptions _workerOptions;
    private readonly MarketDataOptions _marketDataOptions;
    private readonly TimeProvider _timeProvider;

    // One reference, swapped whole: the market-data service and the recording-only poller
    // both read it from their own tasks.
    private volatile CacheEntry? _cache;

    public MarketDataWatchlist(
        IMagicFormulaFeedProvider feedProvider,
        IOptions<MagicFormulaFeedOptions> feedOptions,
        IOptions<WorkerOptions> workerOptions,
        TimeProvider timeProvider,
        IOptions<MarketDataOptions>? marketDataOptions = null)
    {
        _feedProvider = feedProvider ?? throw new ArgumentNullException(nameof(feedProvider));
        _feedOptions = (feedOptions ?? throw new ArgumentNullException(nameof(feedOptions))).Value;
        _workerOptions = (workerOptions ?? throw new ArgumentNullException(nameof(workerOptions))).Value;
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _marketDataOptions = marketDataOptions?.Value ?? new MarketDataOptions();
    }

    /// <summary>Origin of a list that came from <c>Worker:WatchSymbols</c>.</summary>
    public const string OriginWatchSymbols = "watch-symbols";

    /// <summary>The trading list (what the trading loop watches).</summary>
    public async Task<IReadOnlyList<string>> ResolveAsync(CancellationToken cancellationToken = default) =>
        (await ResolveWithOriginAsync(cancellationToken).ConfigureAwait(false)).Symbols;

    /// <summary>
    /// The trading list and where it came from: <c>feed YYYY-MM-DD</c> (the feed's as-of date)
    /// or <see cref="OriginWatchSymbols"/>.
    /// </summary>
    public async Task<(IReadOnlyList<string> Symbols, string Origin)> ResolveWithOriginAsync(CancellationToken cancellationToken = default)
    {
        var lists = await ResolveListsAsync(cancellationToken).ConfigureAwait(false);
        return (lists.Trading, lists.Origin);
    }

    /// <summary>
    /// The recording list: the trading list first, then the rest of the feed's top
    /// <c>MarketData:RecordTopN</c>. Without a usable feed it is the trading list.
    /// </summary>
    public async Task<IReadOnlyList<string>> ResolveRecordingAsync(CancellationToken cancellationToken = default) =>
        (await ResolveListsAsync(cancellationToken).ConfigureAwait(false)).Recording;

    /// <summary>Both lists from one look at the feed, so they always agree with each other.</summary>
    public async Task<Lists> ResolveListsAsync(CancellationToken cancellationToken = default)
    {
        IReadOnlyList<string> fallback = _workerOptions.WatchSymbols
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s.Trim())
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var fallbackLists = new Lists(fallback, fallback, OriginWatchSymbols);
        if (!_feedOptions.Enabled)
        {
            return fallbackLists;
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
            return fallbackLists;
        }

        var today = DateOnly.FromDateTime(_timeProvider.GetUtcNow().UtcDateTime);
        if (_cache is { } cache && cache.LastWriteUtc == lastWriteUtc && cache.On == today)
        {
            return cache.Lists;
        }

        var lists = fallbackLists;
        try
        {
            var feed = await _feedProvider.LoadLatestAsync(cancellationToken).ConfigureAwait(false);
            var feedSymbols = feed?.Items.Select(i => i.Symbol).ToList() ?? [];

            // The same rule as the trading loop: the feed's first TopN, as they are.
            var trading = feedSymbols.Take(Math.Max(0, _feedOptions.TopN)).ToList();
            if (trading.Count > 0)
            {
                lists = new Lists(
                    trading,
                    RecordingList(trading, feedSymbols, _marketDataOptions.RecordTopN),
                    "feed " + feed!.AsOfDate.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture));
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

        _cache = new CacheEntry(lists, lastWriteUtc, today);
        return lists;
    }

    /// <summary>
    /// The trading list, then the feed's symbols up to <paramref name="recordTopN"/> that are
    /// not in it yet. The trading list is always all there, whatever <paramref name="recordTopN"/> says.
    /// </summary>
    public static IReadOnlyList<string> RecordingList(IReadOnlyList<string> trading, IEnumerable<string> feedSymbols, int recordTopN)
    {
        ArgumentNullException.ThrowIfNull(trading);
        ArgumentNullException.ThrowIfNull(feedSymbols);
        var seen = new HashSet<string>(trading, StringComparer.Ordinal);
        var list = new List<string>(trading);
        foreach (var symbol in feedSymbols.Take(Math.Max(0, recordTopN)))
        {
            if (MinuteBarFile.IsValidSymbol(symbol) && seen.Add(symbol))
            {
                list.Add(symbol);
            }
        }

        return list.AsReadOnly();
    }

    private sealed record CacheEntry(Lists Lists, DateTime? LastWriteUtc, DateOnly On);

    /// <param name="Trading">What the trading loop watches (the day's watchlist).</param>
    /// <param name="Recording">What is recorded: <paramref name="Trading"/> first, then the rest.</param>
    /// <param name="Origin"><c>feed YYYY-MM-DD</c> or <see cref="OriginWatchSymbols"/>.</param>
    public sealed record Lists(IReadOnlyList<string> Trading, IReadOnlyList<string> Recording, string Origin)
    {
        /// <summary>The symbols recorded that the trading loop does not fetch itself.</summary>
        public IReadOnlyList<string> RecordingOnly =>
            Recording.Except(Trading, StringComparer.Ordinal).ToList().AsReadOnly();
    }
}
