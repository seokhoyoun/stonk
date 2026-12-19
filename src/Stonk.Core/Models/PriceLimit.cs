namespace Stonk.Core.Models;

/// <summary>
/// One stock's daily price limits as reported by the broker (<c>GET /api/v1/price-limits</c>,
/// docs/holding-period.md 5.2 and 5.4). <see cref="UpperLimitPrice"/> and <see cref="LowerLimitPrice"/>
/// are <c>null</c> when the market or security has no daily price limit (e.g. clearing trade or US stocks).
/// </summary>
public sealed record PriceLimit(
    string Symbol,
    DateTimeOffset Timestamp,
    decimal? UpperLimitPrice,
    decimal? LowerLimitPrice,
    string Currency);
