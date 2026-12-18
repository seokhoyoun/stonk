namespace Stonk.Screener.Formula;

/// <summary>How a price or market cap was settled.</summary>
public enum PriceResolution
{
    /// <summary>Naver and Daum within the tolerance: Naver's figure.</summary>
    Agreed,

    /// <summary>Daum gave nothing: Naver's figure alone.</summary>
    NaverOnly,

    /// <summary>Naver and Daum apart by more than the tolerance: the median with Yahoo.</summary>
    TieBroken,

    /// <summary>Apart, and no Yahoo figure to break the tie: not used.</summary>
    Unresolved
}

/// <summary>How a balance-sheet figure was settled.</summary>
public enum BalanceResolution
{
    /// <summary>WiseReport and Yahoo at the same latest quarter and close: their average.</summary>
    Averaged,

    /// <summary>Yahoo has no figure: WiseReport's.</summary>
    WiseReportOnlyNoYahoo,

    /// <summary>Yahoo's latest quarter is another one: WiseReport's (quarters are never mixed).</summary>
    WiseReportOnlyOtherQuarter,

    /// <summary>Same quarter but too far apart: WiseReport's.</summary>
    WiseReportOnlyDiverged
}

/// <summary>The trailing operating income one source gives for the four quarters ending at a quarter.</summary>
public sealed record TtmCandidate(string Source, decimal ValueKrw);

/// <summary>The trailing operating income settled across sources.</summary>
public sealed record TtmResult(QuarterEnd Quarter, decimal MedianKrw, IReadOnlyList<TtmCandidate> Used)
{
    /// <summary>(max − min) / |median| among the sources used, 0 with one source.</summary>
    public decimal Spread => Used.Count < 2 || MedianKrw == 0
        ? 0
        : (Used.Max(u => u.ValueKrw) - Used.Min(u => u.ValueKrw)) / Math.Abs(MedianKrw);
}

/// <summary>The cross-checking rules of issue #28.</summary>
public static class CrossCheck
{
    /// <summary>Price and market cap: Naver and Daum may differ by this much (2%).</summary>
    public const decimal PriceTolerance = 0.02m;

    /// <summary>Balance-sheet figures: WiseReport and Yahoo are averaged when this close (10%) ...</summary>
    public const decimal BalanceTolerance = 0.10m;

    /// <summary>... or when apart by no more than this (1 billion KRW), for small figures.</summary>
    public const decimal BalanceAbsoluteToleranceKrw = 1_000_000_000m;

    /// <summary>The median: the middle value, or the mean of the two middle values.</summary>
    public static decimal Median(IReadOnlyCollection<decimal> values)
    {
        if (values.Count == 0)
        {
            throw new ArgumentException("No values.", nameof(values));
        }

        var sorted = values.OrderBy(v => v).ToArray();
        var mid = sorted.Length / 2;
        return sorted.Length % 2 == 1 ? sorted[mid] : (sorted[mid - 1] + sorted[mid]) / 2m;
    }

    /// <summary>
    /// Price or market cap: Naver is the reference. Within 2% of Daum, Naver's figure; more
    /// than 2% apart, Yahoo is added as the third and the median of the three is taken. Apart
    /// with no Yahoo figure: unresolved (the company is left out that day).
    /// </summary>
    public static (decimal? Value, PriceResolution Resolution) ResolvePrice(decimal naver, decimal? daum, decimal? yahoo)
    {
        if (daum is null or <= 0)
        {
            return (naver, PriceResolution.NaverOnly);
        }

        if (RelativeGap(naver, daum.Value) <= PriceTolerance)
        {
            return (naver, PriceResolution.Agreed);
        }

        if (yahoo is null or <= 0)
        {
            return (null, PriceResolution.Unresolved);
        }

        return (Median([naver, daum.Value, yahoo.Value]), PriceResolution.TieBroken);
    }

    /// <summary>
    /// The sum of the four consecutive quarters ending at <paramref name="quarter"/>, if the
    /// source's latest quarter is exactly that one and all four are there; otherwise null.
    /// </summary>
    public static decimal? TrailingFour(IReadOnlyList<QuarterValue>? series, QuarterEnd quarter)
    {
        if (series is null || series.Count == 0 || series.Max(v => v.Quarter) != quarter)
        {
            return null;
        }

        decimal sum = 0;
        var q = quarter;
        for (var i = 0; i < 4; i++)
        {
            var hit = series.LastOrDefault(v => v.Quarter == q);
            if (hit is null)
            {
                return null;
            }

            sum += hit.ValueKrw;
            q = q.Previous();
        }

        return sum;
    }

    /// <summary>
    /// Trailing operating income: the median of the sources whose latest quarter is the
    /// reference quarter (WiseReport's latest confirmed one) and that have all four quarters.
    /// A source ending on another quarter is not used (no mixing of quarters).
    /// </summary>
    public static TtmResult? TrailingOperatingIncome(
        QuarterEnd quarter,
        IEnumerable<(string Source, IReadOnlyList<QuarterValue>? Series)> sources)
    {
        List<TtmCandidate> used = [];
        foreach (var (source, series) in sources)
        {
            if (TrailingFour(series, quarter) is { } ttm)
            {
                used.Add(new TtmCandidate(source, ttm));
            }
        }

        return used.Count == 0 ? null : new TtmResult(quarter, Median(used.Select(u => u.ValueKrw).ToList()), used);
    }

    /// <summary>
    /// A balance-sheet figure: the average of WiseReport and Yahoo when Yahoo reports the same
    /// latest quarter and the two are within 10% (or 1 billion KRW); otherwise WiseReport's.
    /// </summary>
    public static (decimal Value, BalanceResolution Resolution) ResolveBalance(
        decimal wiseReport,
        decimal? yahoo,
        bool yahooSameLatestQuarter)
    {
        if (!yahooSameLatestQuarter)
        {
            return (wiseReport, BalanceResolution.WiseReportOnlyOtherQuarter);
        }

        if (yahoo is null)
        {
            return (wiseReport, BalanceResolution.WiseReportOnlyNoYahoo);
        }

        var gap = Math.Abs(wiseReport - yahoo.Value);
        var scale = Math.Max(Math.Abs(wiseReport), Math.Abs(yahoo.Value));
        return gap <= BalanceAbsoluteToleranceKrw || gap <= scale * BalanceTolerance
            ? ((wiseReport + yahoo.Value) / 2m, BalanceResolution.Averaged)
            : (wiseReport, BalanceResolution.WiseReportOnlyDiverged);
    }

    /// <summary>|a − b| / |a|.</summary>
    public static decimal RelativeGap(decimal reference, decimal other)
        => reference == 0 ? (other == 0 ? 0 : decimal.MaxValue) : Math.Abs(other - reference) / Math.Abs(reference);
}
