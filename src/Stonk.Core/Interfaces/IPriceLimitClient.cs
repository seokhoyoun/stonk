using Stonk.Core.Models;

namespace Stonk.Core.Interfaces;

/// <summary>
/// Read-only daily price-limit query (upper and lower limit prices for today's session).
/// Used only before the market opens to estimate today's exchange base price (docs/holding-period.md 5.4, H3).
/// </summary>
public interface IPriceLimitClient
{
    /// <summary>
    /// Today's upper and lower price limits for <paramref name="symbol"/>.
    /// Throws when the broker refuses or cannot be reached.
    /// </summary>
    Task<PriceLimit> GetPriceLimitAsync(string symbol, CancellationToken cancellationToken = default);
}
