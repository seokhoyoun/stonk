namespace Stonk.Backtest.LongHistory;

/// <summary>
/// A watchlist with the symbols not listed today taken out of the universe (docs/long-history.md 2.3 point 3, 7.2): the
/// (나) side of the survivor-bias measurement on part B. The inner list is asked as it is; a symbol not in
/// <paramref name="survivors"/> is dropped from the watched symbols and from the day's ranks. When the day has ranks (a
/// feed), the survivors keep their order and are renumbered 1, 2, … with no gap, and the watched symbols are refilled
/// from them to as many as the inner list watched, so a delisted company's place in the top N goes to the next listed
/// one, as if it had never been in the universe. The ranks are not recomputed from the screen's numbers (removing a
/// company could swap two close neighbours in a real re-ranking); the report says so.
/// </summary>
public sealed class SurvivorsOnlyWatchlist(IWatchlistSource inner, IReadOnlySet<string> survivors) : IWatchlistSource
{
    public WatchlistSelection GetWatchlist(DateOnly tradingDate, IReadOnlyList<string> symbolsWithData)
    {
        ArgumentNullException.ThrowIfNull(symbolsWithData);
        var selection = inner.GetWatchlist(tradingDate, symbolsWithData.Where(survivors.Contains).ToList().AsReadOnly());
        if (selection.Ranks is not { } ranks)
        {
            return selection with { Symbols = selection.Symbols.Where(survivors.Contains).ToList().AsReadOnly() };
        }

        var order = ranks
            .Where(r => survivors.Contains(r.Key))
            .OrderBy(r => r.Value)
            .ThenBy(r => r.Key, StringComparer.Ordinal)
            .Select(r => r.Key)
            .ToList();
        var renumbered = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < order.Count; i++)
        {
            renumbered[order[i]] = i + 1;
        }

        // The ranked symbols the inner list watched are its top N; the ones it watched without a rank (none from a
        // feed) are kept when listed.
        var unranked = selection.Symbols.Where(s => !ranks.ContainsKey(s) && survivors.Contains(s)).ToList();
        var rankedCount = selection.Symbols.Count(ranks.ContainsKey);
        var symbols = order.Take(rankedCount).Concat(unranked).ToList().AsReadOnly();
        return selection with { Symbols = symbols, Ranks = renumbered };
    }

    public string Describe() =>
        inner.Describe() + " 지금 상장 종목만 남김: 그날 목록에서 상장 목록(토스)에 없는 종목을 빼고 순서를 당김 (순위를 다시 계산하지 않음).";
}
