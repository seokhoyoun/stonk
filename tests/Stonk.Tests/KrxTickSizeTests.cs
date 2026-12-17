using Stonk.Core.MarketData;

namespace Stonk.Tests;

public sealed class KrxTickSizeTests
{
    // The seven bands of the KRX table, at their edges.
    [Theory]
    [InlineData(1, 1)]
    [InlineData(1_999, 1)]
    [InlineData(2_000, 5)]
    [InlineData(4_995, 5)]
    [InlineData(5_000, 10)]
    [InlineData(19_990, 10)]
    [InlineData(20_000, 50)]
    [InlineData(49_950, 50)]
    [InlineData(50_000, 100)]
    [InlineData(199_900, 100)]
    [InlineData(200_000, 500)]
    [InlineData(499_500, 500)]
    [InlineData(500_000, 1_000)]
    [InlineData(1_250_000, 1_000)]
    public void At_ReturnsTheTickOfThePriceBand(int price, int expectedTick)
    {
        Assert.Equal(expectedTick, KrxTickSize.At(price));
    }

    [Theory]
    [InlineData(4_995, 1, 5_000)]   // up into the next band
    [InlineData(4_995, 2, 5_010)]   // the second step already uses the 10-won tick
    [InlineData(1_999, 1, 2_000)]
    [InlineData(1_999, 2, 2_005)]
    [InlineData(19_990, 2, 20_050)]
    [InlineData(199_900, 2, 200_500)]
    [InlineData(499_500, 2, 501_000)]
    [InlineData(10_000, 0, 10_000)]
    public void StepUp_CrossesBandsOneTickAtATime(int price, int ticks, int expected)
    {
        Assert.Equal(expected, KrxTickSize.StepUp(price, ticks));
    }

    [Theory]
    [InlineData(5_000, 1, 4_995)]   // down from a band edge uses the lower band's tick
    [InlineData(5_010, 2, 4_995)]
    [InlineData(2_000, 1, 1_999)]
    [InlineData(2_005, 2, 1_999)]
    [InlineData(20_000, 1, 19_990)]
    [InlineData(50_000, 1, 49_950)]
    [InlineData(200_000, 1, 199_900)]
    [InlineData(500_000, 1, 499_500)]
    [InlineData(2, 5, 1)]           // never below one won
    public void StepDown_CrossesBandsOneTickAtATime(int price, int ticks, int expected)
    {
        Assert.Equal(expected, KrxTickSize.StepDown(price, ticks));
    }

    [Fact]
    public void StepUpThenStepDown_ReturnsToTheStart_OnTheGrid()
    {
        foreach (var price in new decimal[] { 1_500, 1_999, 2_000, 4_995, 5_000, 19_990, 20_000, 49_950, 50_000, 199_900, 200_000, 499_500, 500_000 })
        {
            for (var ticks = 0; ticks <= 5; ticks++)
            {
                Assert.Equal(price, KrxTickSize.StepDown(KrxTickSize.StepUp(price, ticks), ticks));
            }
        }
    }

    [Theory]
    [InlineData(10_000, true)]
    [InlineData(10_005, false)]
    [InlineData(4_995, true)]
    [InlineData(4_998, false)]
    [InlineData(200_100, false)]
    [InlineData(200_500, true)]
    public void IsAligned_TellsWhetherAPriceCanBeQuoted(int price, bool expected)
    {
        Assert.Equal(expected, KrxTickSize.IsAligned(price));
    }

    [Fact]
    public void AlignUpAndDown_MoveAnOffGridPriceToTheGrid()
    {
        Assert.Equal(5_000m, KrxTickSize.AlignUp(4_998m));
        Assert.Equal(4_995m, KrxTickSize.AlignDown(4_998m));
        Assert.Equal(10_010m, KrxTickSize.AlignUp(10_001m));
        Assert.Equal(10_000m, KrxTickSize.AlignDown(10_009m));
        Assert.Equal(10_000m, KrxTickSize.AlignUp(10_000m));
    }
}
