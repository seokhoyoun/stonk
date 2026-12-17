using Stonk.Core.Models;

namespace Stonk.Core.Interfaces;

/// <summary>
/// Completed one-minute bars from the broker. Every bar returned is finished:
/// a minute that is still trading is never part of an answer. Only bars of the
/// regular session are returned, stamped with the start of their minute
/// (docs/minute-bar-format.md).
/// </summary>
public interface IMinuteBarClient
{
    /// <summary>The earliest date the broker has minute bars for, or <c>null</c> when it sets no such limit.</summary>
    DateOnly? EarliestAvailableDate { get; }

    /// <summary>
    /// The most recent completed bars of <paramref name="symbol"/>, oldest first, at
    /// most <paramref name="count"/> of them. Used by the trading loop every minute.
    /// </summary>
    Task<IReadOnlyList<MinuteBar>> GetRecentMinuteBarsAsync(
        string symbol,
        int count,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// All completed regular-session bars of <paramref name="symbol"/> on
    /// <paramref name="date"/>, oldest first. An empty list means the broker has no
    /// bars for that day (a holiday, or outside what it keeps).
    /// </summary>
    Task<IReadOnlyList<MinuteBar>> GetMinuteBarsAsync(
        string symbol,
        DateOnly date,
        CancellationToken cancellationToken = default);
}
