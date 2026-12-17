namespace Stonk.Core.MarketData;

/// <summary>
/// KRX tick sizes (호가가격단위) for stocks on KOSPI and KOSDAQ.
///
/// Source: Korea Exchange, "Tick size" table (one table, no market split):
/// https://global.krx.co.kr/contents/GLB/06/0602/0602010201/GLB0602010201T3.jsp
/// and the same bands for 유가증권시장/코스닥시장 on 찾기 쉬운 생활법령정보, citing
/// 유가증권시장 업무규정 시행세칙 제32조제2항 and 코스닥시장 업무규정 시행세칙 제18조제2항:
/// https://www.easylaw.go.kr/CSA/template/hwp/csm/1701/2-1-2-12/parsed/content.view.html
/// Both read on 2026-12-17. The table covers stocks; ETF, ETN and ELW use
/// other tick sizes and are not covered here.
/// </summary>
public static class KrxTickSize
{
    // (exclusive upper bound of the band, tick size)
    private static readonly (decimal Below, decimal Tick)[] Bands =
    [
        (2_000m, 1m),
        (5_000m, 5m),
        (20_000m, 10m),
        (50_000m, 50m),
        (200_000m, 100m),
        (500_000m, 500m)
    ];

    private const decimal TopBandTick = 1_000m;

    /// <summary>The tick size that applies at <paramref name="price"/>.</summary>
    public static decimal At(decimal price)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(price);
        foreach (var (below, tick) in Bands)
        {
            if (price < below)
            {
                return tick;
            }
        }

        return TopBandTick;
    }

    /// <summary>Whether an order may be quoted at <paramref name="price"/>.</summary>
    public static bool IsAligned(decimal price) => price > 0m && price % At(price) == 0m;

    /// <summary>The lowest quotable price at or above <paramref name="price"/>.</summary>
    public static decimal AlignUp(decimal price)
    {
        var tick = At(price);
        return Math.Ceiling(price / tick) * tick;
    }

    /// <summary>The highest quotable price at or below <paramref name="price"/> (never below one tick).</summary>
    public static decimal AlignDown(decimal price)
    {
        var tick = At(price);
        return Math.Max(tick, Math.Floor(price / tick) * tick);
    }

    /// <summary>
    /// <paramref name="price"/> moved up by <paramref name="ticks"/> ticks, taking each
    /// step at the tick size of the band it starts in. A price off the grid is first
    /// rounded up to the grid.
    /// </summary>
    public static decimal StepUp(decimal price, int ticks)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(ticks);
        var current = AlignUp(price);
        for (var i = 0; i < ticks; i++)
        {
            current += At(current);
        }

        return current;
    }

    /// <summary>
    /// <paramref name="price"/> moved down by <paramref name="ticks"/> ticks. A step down
    /// from a band boundary uses the lower band's tick (2,000 goes to 1,999). The result
    /// never drops below 1. A price off the grid is first rounded down to the grid.
    /// </summary>
    public static decimal StepDown(decimal price, int ticks)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(ticks);
        var current = AlignDown(price);
        for (var i = 0; i < ticks; i++)
        {
            if (current <= 1m)
            {
                return 1m;
            }

            // The tick for a move down is the tick of the price just below.
            current -= At(current - 1m);
        }

        return current;
    }
}
