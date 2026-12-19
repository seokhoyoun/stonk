namespace Stonk.Backtest.Cli.MfHistory;

/// <summary>
/// What could be known on a day (docs/magic-formula-history.md, 2). Two rules, settled by the owner:
/// <list type="bullet">
/// <item><b>Filing date, a day later than the day after</b>: the feed of trading day D holds a report only if it was
/// filed (<c>rcept_dt</c>) on or before D − <c>--filing-lag-days</c> (calendar days, 1 by default). That feed is
/// used on the trading day after D, so a report filed on X is first traded on the second trading day after X.</item>
/// <item><b>P3, corrections</b>: a period's values count from the filing date of the report they came from (the
/// <c>rcept_no</c> of DART's answer). When that is a correction filed on D1, the period does not exist before D1
/// passes the rule above, and the quarter before it is the latest (the company is a quarter behind meanwhile). When
/// the values are the original report's, they count from its date even if a correction came later.</item>
/// </list>
/// </summary>
public static class PointInTime
{
    public const int DefaultFilingLagDays = 1;

    /// <summary>True when a report filed on <paramref name="filed"/> may be in the feed of <paramref name="day"/>.</summary>
    public static bool InFeedOf(DateOnly filed, DateOnly day, int filingLagDays = DefaultFilingLagDays)
    {
        if (filingLagDays < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(filingLagDays), "--filing-lag-days 는 0 이상입니다.");
        }

        return filed.DayNumber <= day.DayNumber - filingLagDays;
    }

    /// <summary>The first day whose feed may hold a report filed on <paramref name="filed"/> (a calendar day; the feed is the first trading day on or after it).</summary>
    public static DateOnly FirstFeedDay(DateOnly filed, int filingLagDays = DefaultFilingLagDays) => filed.AddDays(filingLagDays);

    /// <summary>
    /// P3: the filing date the period's values count from, and whether they are a correction's; null when the values
    /// came from no report of the period (not taken).
    /// </summary>
    public static (DateOnly Filed, bool FromCorrection)? ValuesFiled(IEnumerable<DartCompanies.Filing> periodReports, string? valuesRceptNo)
    {
        if (valuesRceptNo is null)
        {
            return null;
        }

        var report = periodReports.FirstOrDefault(r => r.RceptNo == valuesRceptNo);
        return report is null ? null : (report.Filed, report.Correction);
    }

    /// <summary>
    /// The quarters whose values could be known on <paramref name="day"/>, oldest first: a quarter counts from
    /// <paramref name="knownFrom"/> (its values' filing date, P3; for a fourth quarter the later of the annual
    /// report's and the third quarter's), and one with no date does not count.
    /// </summary>
    public static List<T> KnownOn<T>(
        IEnumerable<T> quarters,
        Func<T, DateOnly?> knownFrom,
        Func<T, DateOnly> periodEnd,
        DateOnly day,
        int filingLagDays = DefaultFilingLagDays) =>
        quarters.Where(q => knownFrom(q) is { } filed && InFeedOf(filed, day, filingLagDays)).OrderBy(periodEnd).ToList();

    /// <summary>The latest quarter known on <paramref name="day"/> (<see cref="KnownOn"/>), or default when none is.</summary>
    public static T? LatestOn<T>(
        IEnumerable<T> quarters,
        Func<T, DateOnly?> knownFrom,
        Func<T, DateOnly> periodEnd,
        DateOnly day,
        int filingLagDays = DefaultFilingLagDays) =>
        KnownOn(quarters, knownFrom, periodEnd, day, filingLagDays).LastOrDefault();
}
