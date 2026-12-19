using Stonk.Core.MarketData;

namespace Stonk.Tests.MarketData;

/// <summary>
/// Deriving KRX stock base prices back from upper/lower ±30% price limits (docs/holding-period.md 5.4, H3),
/// including every tick-size band boundary (2,000 / 5,000 / 20,000 / 50,000 / 200,000 / 500,000).
/// </summary>
public sealed class KrxPriceLimitsTests
{
    [Theory]
    [InlineData(70_000, 91_000, 49_000)]
    [InlineData(103_400, 134_400, 72_400)] // EcoPro 2024-04-25 post-split base price
    [InlineData(1_999, 2_595, 1_400)]      // crosses 2,000 boundary on upper limit (tick 1 -> 5)
    [InlineData(2_000, 2_600, 1_400)]      // exact 2,000 boundary
    [InlineData(4_995, 6_490, 3_500)]      // crosses 5,000 boundary (tick 5 -> 10)
    [InlineData(5_000, 6_500, 3_500)]      // exact 5,000 boundary
    [InlineData(19_990, 25_950, 14_000)]   // crosses 20,000 boundary (tick 10 -> 50)
    [InlineData(20_000, 26_000, 14_000)]   // exact 20,000 boundary
    [InlineData(49_900, 64_800, 34_950)]   // crosses 50,000 boundary (tick 50 -> 100)
    [InlineData(49_950, 64_900, 35_000)]   // just below 50,000 boundary
    [InlineData(50_000, 65_000, 35_000)]   // exact 50,000 boundary
    [InlineData(199_900, 259_500, 140_000)] // crosses 200,000 boundary (tick 100 -> 500)
    [InlineData(200_000, 260_000, 140_000)] // exact 200,000 boundary
    [InlineData(499_000, 648_000, 349_500)] // crosses 500,000 boundary (tick 500 -> 1,000)
    [InlineData(499_500, 649_000, 350_000)] // just below 500,000 boundary
    [InlineData(500_000, 650_000, 350_000)] // exact 500,000 boundary
    public void ComputeLimits_AndInvert_MatchKnownTickSizeBoundaries(decimal basePrice, decimal expectedUpper, decimal expectedLower)
    {
        var (upper, lower) = KrxPriceLimits.ComputeLimits(basePrice);
        Assert.Equal(expectedUpper, upper);
        Assert.Equal(expectedLower, lower);

        var inverted = KrxPriceLimits.Invert(upper, lower);
        Assert.True(inverted.IsMatched);
        Assert.True(inverted.ContainsCandidate(basePrice));
        Assert.Single(inverted.Candidates);
        Assert.Equal(basePrice, inverted.BasePrice);
        Assert.False(inverted.IsAmbiguous);
    }

    [Theory]
    [InlineData(1_993, 1_994, 2_590, 1_396, 1_993.5)]       // 1 -> 5 won tick jump
    [InlineData(19_930, 19_940, 25_900, 13_960, 19_935)]    // 10 -> 50 won tick jump
    [InlineData(199_300, 199_400, 259_000, 139_600, 199_350)] // 100 -> 500 won tick jump
    public void Invert_WhenTwoBasePricesShareTheSameLimitsAtATickBoundary_ReturnsMidpointAndMarksAmbiguous(
        decimal first,
        decimal second,
        decimal upper,
        decimal lower,
        decimal expectedMidpoint)
    {
        Assert.Equal((upper, lower), KrxPriceLimits.ComputeLimits(first));
        Assert.Equal((upper, lower), KrxPriceLimits.ComputeLimits(second));

        var inverted = KrxPriceLimits.Invert(upper, lower);
        Assert.True(inverted.IsMatched);
        Assert.True(inverted.IsAmbiguous);
        Assert.Equal([first, second], inverted.Candidates);
        Assert.Equal(expectedMidpoint, inverted.BasePrice);
        Assert.Equal(first, inverted.CandidateMin);
        Assert.Equal(second, inverted.CandidateMax);
        Assert.True(inverted.ContainsCandidate(first));
        Assert.True(inverted.ContainsCandidate(second));
    }

    [Fact]
    public void Invert_RecoversEveryKrxAlignedBasePrice_FromOneWonToOneMillionWon()
    {
        var price = 1m;
        var tested = 0;
        var ambiguousCount = 0;
        while (price <= 1_000_000m)
        {
            var tick = KrxTickSize.At(price);
            var (upper, lower) = KrxPriceLimits.ComputeLimits(price);
            Assert.True(KrxTickSize.IsAligned(upper), $"Upper {upper} not aligned for base {price}");
            Assert.True(KrxTickSize.IsAligned(lower), $"Lower {lower} not aligned for base {price}");

            var inverted = KrxPriceLimits.Invert(upper, lower);
            Assert.True(inverted.IsMatched, $"Failed to invert ({upper}, {lower}) for base {price}");
            Assert.True(inverted.ContainsCandidate(price), $"Base {price} missing from candidates [{string.Join(',', inverted.Candidates)}]");
            Assert.InRange(inverted.Candidates.Count, 1, 2);
            Assert.True(Math.Abs(inverted.BasePrice!.Value - price) <= tick / 2m,
                $"Midpoint {inverted.BasePrice} drifted more than half a tick from {price}");

            foreach (var candidate in inverted.Candidates)
            {
                Assert.Equal((upper, lower), KrxPriceLimits.ComputeLimits(candidate));
            }

            if (inverted.IsAmbiguous)
            {
                ambiguousCount++;
            }

            tested++;
            price += tick;
        }

        Assert.Equal(7_300, tested);
        Assert.True(ambiguousCount > 0, "Expected boundary collisions where 5x tick jumps occur.");
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(-100, -200)]
    [InlineData(50_000, 70_000)]     // upper < lower
    [InlineData(91_005, 49_000)]     // upper not aligned to 100-won tick
    [InlineData(91_000, 49_001)]     // lower not aligned to 50-won tick
    [InlineData(400_000, 60_000)]    // IPO day 60% ~ 400% range, not ±30%
    [InlineData(93_000, 50_400)]     // mismatched pair (not ±30% of any single KRX base price)
    public void Invert_ReturnsUnmatched_ForInvalidOrNonStandardLimits(decimal upper, decimal lower)
    {
        var inverted = KrxPriceLimits.Invert(upper, lower);
        Assert.False(inverted.IsMatched);
        Assert.Empty(inverted.Candidates);
        Assert.Null(inverted.BasePrice);
    }
}
