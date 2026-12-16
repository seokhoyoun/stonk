namespace Stonk.Core.Feeds;

public interface IMagicFormulaFeedProvider
{
    /// <summary>
    /// Loads and validates the latest Magic Formula feed file.
    /// Returns <c>null</c> only when the feed file does not exist yet so callers can fall back gracefully.
    /// </summary>
    /// <exception cref="MagicFormulaFeedValidationException">
    /// Thrown when the feed file contains malformed JSON, an unsupported schema major version, or invalid field values.
    /// </exception>
    Task<MagicFormulaFeed?> LoadLatestAsync(CancellationToken ct = default);

    /// <summary>
    /// Returns up to <paramref name="topN"/> symbols ordered by rank ascending from the latest feed,
    /// or an empty list when the feed file does not exist yet.
    /// </summary>
    Task<IReadOnlyList<string>> GetTopSymbolsAsync(int topN, CancellationToken ct = default);
}
