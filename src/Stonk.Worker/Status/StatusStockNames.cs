using Microsoft.Extensions.Options;
using Stonk.Core.Feeds;

namespace Stonk.Worker.Status;

/// <summary>
/// Stock names for the dashboard, taken only from the Malphite watchlist feed the worker
/// already reads (its <c>name</c> field). No broker call. The feed file is read again only
/// when it changes; names seen in an earlier version stay known while the worker runs, so a
/// holding that has dropped out of today's feed keeps its name. A symbol never seen in the
/// feed (or with the feed off) has no name, and the page shows the code alone.
/// </summary>
public sealed class StatusStockNames
{
    private const int MaxNameLength = 40;

    private readonly IMagicFormulaFeedProvider? _provider;
    private readonly MagicFormulaFeedOptions _options;
    private readonly Dictionary<string, string> _names = new(StringComparer.Ordinal);
    private readonly Lock _lock = new();
    private DateTime? _readWriteUtc;

    public StatusStockNames(IMagicFormulaFeedProvider? provider, IOptions<MagicFormulaFeedOptions>? options)
    {
        _provider = provider;
        _options = options?.Value ?? new MagicFormulaFeedOptions { Enabled = false };
    }

    /// <summary>A lookup of the names known now. Reads the feed file first if it changed.</summary>
    public Func<string, string?> Current()
    {
        lock (_lock)
        {
            Refresh();
            var copy = new Dictionary<string, string>(_names, StringComparer.Ordinal);
            return symbol => copy.TryGetValue(symbol, out var name) ? name : null;
        }
    }

    private void Refresh()
    {
        if (_provider is null || !_options.Enabled || string.IsNullOrWhiteSpace(_options.FeedFilePath))
        {
            return;
        }

        try
        {
            if (!File.Exists(_options.FeedFilePath))
            {
                return;
            }

            var lastWrite = File.GetLastWriteTimeUtc(_options.FeedFilePath);
            if (_readWriteUtc == lastWrite)
            {
                return;
            }

            _readWriteUtc = lastWrite;

            // Called from the snapshot writer's own thread-pool thread; a local file read.
            var feed = _provider.LoadLatestAsync().GetAwaiter().GetResult();
            foreach (var item in feed?.Items ?? [])
            {
                var name = item.Name?.Trim().ReplaceLineEndings(" ");
                if (string.IsNullOrEmpty(item.Symbol) || string.IsNullOrEmpty(name))
                {
                    continue;
                }

                _names[item.Symbol] = name.Length <= MaxNameLength ? name : name[..MaxNameLength] + "…";
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or MagicFormulaFeedValidationException)
        {
            // The trading loop reports a broken feed; here the names already known are kept.
        }
    }
}
