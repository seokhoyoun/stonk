namespace Stonk.Core.MarketData;

/// <summary>
/// Result of inverting a pair of KRX daily price limits (±30%) back to candidate base prices.
/// When more than one KRX-aligned base price produces the exact same <c>(upper, lower)</c> pair
/// (which happens near tick-size band boundaries where the upper limit crosses into a coarser tick band),
/// <see cref="BasePrice"/> is the midpoint of the matching candidates and <see cref="IsAmbiguous"/> is <c>true</c>.
/// </summary>
public sealed record BasePriceInversionResult(
    IReadOnlyList<decimal> Candidates,
    decimal? BasePrice)
{
    public bool IsMatched => Candidates.Count > 0 && BasePrice is not null;

    public bool IsAmbiguous => Candidates.Count > 1;

    public decimal? CandidateMin => Candidates.Count > 0 ? Candidates[0] : null;

    public decimal? CandidateMax => Candidates.Count > 0 ? Candidates[^1] : null;

    /// <summary>Whether <paramref name="price"/> is one of the exact matching KRX-aligned base prices.</summary>
    public bool ContainsCandidate(decimal price) => Candidates.Contains(price);
}

/// <summary>
/// KRX stock daily price-limit math (±30% with tick-size truncation, docs/holding-period.md 5.4, H3).
///
/// KRX computes upper and lower limits for a stock with KRX-aligned base price <c>B</c> as:
///   1. <c>delta = floor((B × 0.30) / tick(B)) × tick(B)</c> (1st truncation to the base price's tick size);
///   2. <c>upper = AlignDown(B + delta)</c> (2nd truncation to the upper limit's tick size when crossing up a band);
///   3. <c>lower = max(1, B − delta)</c> (every higher tick size in <see cref="KrxTickSize"/> is an exact multiple
///      of every lower tick size, so <c>B − delta</c> is already aligned to <c>tick(lower)</c>).
///
/// Covers KOSPI/KOSDAQ stocks using <see cref="KrxTickSize"/>. Non-standard limits (such as IPO day 60%~400%
/// or clearing trades with no limits) produce zero matching candidates.
/// </summary>
public static class KrxPriceLimits
{
    public const decimal LimitRate = 0.30m;

    /// <summary>Safety cap on the inversion loop in case of non-standard limit inputs.</summary>
    private const int MaxCandidateSteps = 1_000;

    /// <summary>
    /// Computes the KRX ±30% upper and lower limit prices for a KRX-aligned positive <paramref name="basePrice"/>.
    /// </summary>
    public static (decimal Upper, decimal Lower) ComputeLimits(decimal basePrice)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(basePrice);
        if (!KrxTickSize.IsAligned(basePrice))
        {
            throw new ArgumentException($"Base price {basePrice} is not aligned to the KRX tick size ({KrxTickSize.At(basePrice)}).", nameof(basePrice));
        }

        var baseTick = KrxTickSize.At(basePrice);
        var delta = Math.Floor((basePrice * LimitRate) / baseTick) * baseTick;
        var upper = KrxTickSize.AlignDown(basePrice + delta);
        var lower = Math.Max(1m, basePrice - delta);
        return (upper, lower);
    }

    /// <summary>
    /// Finds every KRX-aligned base price whose ±30% limits equal (<paramref name="upperLimitPrice"/>,
    /// <paramref name="lowerLimitPrice"/>). Returns an unmatched result when the inputs are not positive,
    /// not tick-aligned, or do not correspond to any ±30% KRX base price.
    /// </summary>
    public static BasePriceInversionResult Invert(decimal upperLimitPrice, decimal lowerLimitPrice)
    {
        if (upperLimitPrice <= 0m || lowerLimitPrice <= 0m || upperLimitPrice < lowerLimitPrice
            || !KrxTickSize.IsAligned(upperLimitPrice) || !KrxTickSize.IsAligned(lowerLimitPrice))
        {
            return new BasePriceInversionResult([], null);
        }

        // Exact mathematical bounds for any aligned base price B producing (upper, lower):
        //   upper <= B + delta <= 1.30 * B  =>  B >= upper / 1.30
        //   lower = B - delta >= 0.70 * B   =>  B <= lower / 0.70
        var minCandidate = KrxTickSize.AlignUp(upperLimitPrice / (1m + LimitRate));
        var maxCandidate = KrxTickSize.AlignDown(lowerLimitPrice / (1m - LimitRate));
        if (minCandidate > maxCandidate)
        {
            return new BasePriceInversionResult([], null);
        }

        var matches = new List<decimal>();
        var current = minCandidate;
        var steps = 0;
        while (current <= maxCandidate && steps < MaxCandidateSteps)
        {
            steps++;
            var (upper, lower) = ComputeLimits(current);
            if (upper == upperLimitPrice && lower == lowerLimitPrice)
            {
                matches.Add(current);
            }

            current += KrxTickSize.At(current);
        }

        if (matches.Count == 0)
        {
            return new BasePriceInversionResult([], null);
        }

        var chosen = matches.Count == 1
            ? matches[0]
            : (matches[0] + matches[^1]) / 2m;
        return new BasePriceInversionResult(matches.AsReadOnly(), chosen);
    }
}
