using Stonk.Core.Models;

namespace Stonk.Core.Interfaces;

/// <summary>
/// One page of a symbol's long daily history from the broker (docs/long-history.md L3). Read-only market data, used
/// only by the one-off command a person runs on the server (<c>Stonk.Worker market-data daily-history</c>); the worker
/// never calls it.
/// </summary>
public interface IDailyHistoryClient
{
    /// <summary>
    /// One query: the newest daily bars of <paramref name="symbol"/> up to and including <paramref name="through"/>
    /// (at most one page, oldest first), in the prices that really traded (<paramref name="adjusted"/> false) or in the
    /// broker's adjusted prices (true). <see cref="DailyHistoryPage.NextThrough"/> is the day to ask for next, or
    /// <c>null</c> on the last page.
    /// </summary>
    Task<DailyHistoryPage> GetDailyHistoryPageAsync(
        string symbol,
        DateOnly through,
        bool adjusted,
        CancellationToken cancellationToken = default);
}

/// <summary>One answer of <see cref="IDailyHistoryClient"/>.</summary>
/// <param name="Bars">Oldest first, none after the day asked for.</param>
/// <param name="NextThrough">The newest day of the next older page, or <c>null</c> when there is none.</param>
public sealed record DailyHistoryPage(IReadOnlyList<DailyBar> Bars, DateOnly? NextThrough);
