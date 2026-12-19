namespace Stonk.Screener;

/// <summary>Where the run writes, and the thresholds that decide a bad day.</summary>
public sealed record ScreenerSettings
{
    /// <summary>The folder the worker reads the feed from (latest.json, history/).</summary>
    public string FeedDirectory { get; init; } = "/var/lib/stonk/feeds/magic-formula";

    /// <summary>The folder the daily report goes to (uploaded by a separate unit).</summary>
    public string ReportDirectory { get; init; } = "/var/lib/stonk-screener/reports";

    /// <summary>
    /// <c>--force</c>: one manual run on a weekend, holiday or before the close. Skips the
    /// weekend and clock guards and takes the last trading day the sources report as the
    /// as-of date; everything after that is the same as a weekday run.
    /// </summary>
    public bool Force { get; init; }

    /// <summary>Common shares below this market cap are not screened (500 billion KRW).</summary>
    public long MinMarketCapKrw { get; init; } = 500_000_000_000;

    /// <summary>Korean time before which a run does nothing: the day's closing prices are not final yet.</summary>
    public TimeOnly EarliestRunKst { get; init; } = new(15, 40);

    /// <summary>Bad day: fewer companies to screen (after the financial and special exclusions) than this.</summary>
    public int MinCandidates { get; init; } = 100;

    /// <summary>Bad day: WiseReport answered for fewer of the candidates than this share.</summary>
    public double MinWiseReportCoverage { get; init; } = 0.90;

    /// <summary>Bad day: Daum's quote answered for fewer of the candidates than this share.</summary>
    public double MinDaumCoverage { get; init; } = 0.80;

    /// <summary>Bad day: Yahoo answered (price or fundamentals) for fewer of the candidates than this share.</summary>
    public double MinYahooCoverage { get; init; } = 0.70;

    /// <summary>Bad day: fewer ranked companies than this.</summary>
    public int MinRanked { get; init; } = 50;

    /// <summary>Bad day: fewer ranked companies than this share of the feed in place.</summary>
    public double MinShareOfPrevious { get; init; } = 0.70;

    /// <summary>Bad day: more than this share of the candidates left out for an unresolved price.</summary>
    public double MaxPriceUnresolvedShare { get; init; } = 0.05;

    /// <summary>Companies whose sources are fetched at the same time (each host still has its own limit).</summary>
    public int CompanyConcurrency { get; init; } = 4;
}
