using Stonk.Core.Models;

namespace Stonk.Core.Interfaces;

/// <summary>
/// Daily bars from the broker, in the prices that really traded (never adjusted for a later
/// split). Read-only market data. docs/daily-bar-format.md.
/// </summary>
public interface IDailyBarClient
{
    /// <summary>
    /// The daily bars of <paramref name="symbol"/> up to and including <paramref name="through"/>,
    /// oldest first, at most <paramref name="count"/> of them (the most recent ones). No bar dated
    /// after <paramref name="through"/> is ever returned.
    /// </summary>
    Task<IReadOnlyList<DailyBar>> GetDailyBarsAsync(
        string symbol,
        DateOnly through,
        int count,
        CancellationToken cancellationToken = default);
}
