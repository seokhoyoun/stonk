using Stonk.Core.Models;

namespace Stonk.Core.Interfaces;

/// <summary>Exact minute bars from the broker's minute-bar queries (not sampled from polls).</summary>
public interface IMinuteBarHistoryClient
{
    /// <summary>
    /// The minute bars of <paramref name="date"/> for <paramref name="symbol"/>, oldest first.
    /// <paramref name="today"/> is the current market date: the broker answers today's
    /// bars and past bars through different queries. An empty list means the broker
    /// has no bars for that day (a holiday, or outside what it keeps).
    /// </summary>
    Task<IReadOnlyList<MinuteBar>> GetMinuteBarsAsync(
        string symbol,
        DateOnly date,
        DateOnly today,
        CancellationToken cancellationToken = default);
}
