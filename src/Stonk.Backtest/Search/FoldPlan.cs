namespace Stonk.Backtest.Search;

/// <summary>
/// One walk-forward fold: the search looks only at <see cref="SearchFrom"/>..<see cref="SearchTo"/>;
/// what it finds is judged on <see cref="CheckFrom"/>..<see cref="CheckTo"/>, all later days.
/// </summary>
public sealed record SearchFold(int Number, DateOnly SearchFrom, DateOnly SearchTo, int SearchDays, DateOnly CheckFrom, DateOnly CheckTo, int CheckDays);

/// <summary>
/// The whole cut of a search period: the folds on the earlier days, and the held-back
/// stretch at the very end that neither the search nor the ranking ever reads. Only the
/// chosen candidate runs on it, once, after the choice is made.
/// </summary>
public sealed record SearchPlan(IReadOnlyList<SearchFold> Folds, DateOnly HoldoutFrom, DateOnly HoldoutTo, int HoldoutDays)
{
    /// <summary>Last day the search and the ranking may read: the day before the held-back stretch.</summary>
    public DateOnly RankingEnd => Folds[0].CheckTo;
}

/// <summary>
/// How the period is cut into folds (docs/rule-search.md).
///
/// The last <c>checkShare</c> of the trading days is the checked part, cut into
/// <c>folds</c> consecutive windows of (nearly) equal length. Fold k searches every day
/// from the start of the period up to the day before window k, and its finds are
/// checked on every day from window k to the end of the period: days its search never
/// saw. So the first fold's finds are checked longest and the last fold's finds have
/// the longest search part.
/// </summary>
public static class FoldPlan
{
    /// <summary>A check window shorter than this is too short to say anything; folds are dropped until each has this many days.</summary>
    public const int MinCheckDaysPerFold = 5;

    /// <summary>The first fold's search part must have at least this many days.</summary>
    public const int MinSearchDays = 10;

    /// <summary>The held-back stretch must have at least this many days.</summary>
    public const int MinHoldoutDays = 5;

    /// <summary>Throws <see cref="ArgumentException"/> for a fold count, check share or held-back share that can never work.</summary>
    public static void CheckOptions(int folds, decimal checkShare, decimal holdoutShare)
    {
        CheckOptions(folds, checkShare);
        if (holdoutShare <= 0m || holdoutShare >= 1m)
        {
            throw new ArgumentException("The held-back share of the period must be between 0 and 1.", nameof(holdoutShare));
        }
    }

    /// <summary>
    /// Holds back the last <paramref name="holdoutShare"/> of <paramref name="dates"/> and
    /// cuts the days before it into folds (<see cref="Plan(IReadOnlyList{DateOnly}, int, decimal)"/>).
    /// </summary>
    /// <exception cref="ArgumentException">The period is too short.</exception>
    public static SearchPlan Plan(IReadOnlyList<DateOnly> dates, int folds, decimal checkShare, decimal holdoutShare)
    {
        ArgumentNullException.ThrowIfNull(dates);
        CheckOptions(folds, checkShare, holdoutShare);
        var total = dates.Count;
        var holdoutDays = (int)Math.Round(total * holdoutShare, MidpointRounding.AwayFromZero);
        if (holdoutDays < MinHoldoutDays)
        {
            throw new ArgumentException(
                $"The period has {total} trading days: {holdoutDays} to hold back. At least {MinHoldoutDays} held-back days are needed.");
        }

        var earlier = dates.Take(total - holdoutDays).ToList();
        IReadOnlyList<SearchFold> plan;
        try
        {
            plan = Plan(earlier, folds, checkShare);
        }
        catch (ArgumentException ex)
        {
            throw new ArgumentException($"After holding back the last {holdoutDays} of {total} trading days: {ex.Message}", ex);
        }

        return new SearchPlan(plan, dates[total - holdoutDays], dates[^1], holdoutDays);
    }

    /// <summary>
    /// The plan of the search with the holding dimension (docs/holding-period.md 8.2, 7; decision 11): every candidate
    /// on the same days, cut by calendar month. The held-back stretch is the last <paramref name="holdoutMonths"/>
    /// months (from the first trading day of the earliest of them; the last month may be partial). Of the days before
    /// it, the check part starts on the first trading day of the month nearest to the last <paramref name="checkShare"/>
    /// of them, and its whole months are cut into at most <paramref name="folds"/> windows of (nearly) as many months.
    /// Fold k searches every day up to its window and is checked on every day from its window to the held-back stretch,
    /// as in <see cref="Plan(IReadOnlyList{DateOnly}, int, decimal, decimal)"/>.
    /// </summary>
    /// <exception cref="ArgumentException">The period is too short.</exception>
    public static SearchPlan PlanByMonths(IReadOnlyList<DateOnly> dates, int folds, decimal checkShare, int holdoutMonths)
    {
        ArgumentNullException.ThrowIfNull(dates);
        CheckOptions(folds, checkShare);
        if (holdoutMonths < 1)
        {
            throw new ArgumentException("The held-back stretch must be at least 1 month.", nameof(holdoutMonths));
        }

        if (dates.Count == 0)
        {
            throw new ArgumentException("The period has no trading days.");
        }

        static int MonthOf(DateOnly d) => d.Year * 12 + d.Month - 1;
        var lastMonth = MonthOf(dates[^1]);
        var holdoutStart = 0;
        while (holdoutStart < dates.Count && MonthOf(dates[holdoutStart]) <= lastMonth - holdoutMonths)
        {
            holdoutStart++;
        }

        var holdoutDays = dates.Count - holdoutStart;
        if (holdoutStart == 0 || holdoutDays < MinHoldoutDays)
        {
            throw new ArgumentException(
                $"The period has {dates.Count} trading days in {lastMonth - MonthOf(dates[0]) + 1} month(s): " +
                $"holding back the last {holdoutMonths} month(s) leaves {holdoutStart} day(s) before them and {holdoutDays} held back. " +
                $"Months before the held-back ones and at least {MinHoldoutDays} held-back days are needed.");
        }

        var earlier = dates.Take(holdoutStart).ToList();
        IReadOnlyList<SearchFold> plan;
        try
        {
            plan = PlanFoldsByMonths(earlier, folds, checkShare);
        }
        catch (ArgumentException ex)
        {
            throw new ArgumentException($"After holding back the last {holdoutMonths} month(s) ({holdoutDays} of {dates.Count} trading days), {ex.Message}", ex);
        }

        return new SearchPlan(plan, dates[holdoutStart], dates[^1], holdoutDays);
    }

    /// <summary>
    /// Cuts <paramref name="earlier"/> (days already before the held-back stretch) into at most <paramref name="folds"/>
    /// month-aligned walk-forward folds (used by <see cref="PlanByMonths"/> and the D6 minute-addon stage).
    /// </summary>
    /// <exception cref="ArgumentException">The period is too short.</exception>
    public static IReadOnlyList<SearchFold> PlanFoldsByMonths(IReadOnlyList<DateOnly> earlier, int folds, decimal checkShare)
    {
        ArgumentNullException.ThrowIfNull(earlier);
        CheckOptions(folds, checkShare);
        static int MonthOf(DateOnly d) => d.Year * 12 + d.Month - 1;

        // The first trading day of each month of the earlier days, but the very first day (that month may be partial).
        var monthStarts = new List<int>();
        for (var i = 1; i < earlier.Count; i++)
        {
            if (MonthOf(earlier[i]) != MonthOf(earlier[i - 1]))
            {
                monthStarts.Add(i);
            }
        }

        var target = earlier.Count - (int)Math.Round(earlier.Count * checkShare, MidpointRounding.AwayFromZero);
        var candidates = monthStarts.Where(i => i >= MinSearchDays && earlier.Count - i >= MinCheckDaysPerFold).ToList();
        if (candidates.Count == 0)
        {
            throw new ArgumentException(
                $"the {earlier.Count} days before have no month start that leaves at least {MinSearchDays} search days and {MinCheckDaysPerFold} check days.");
        }

        // The month start nearest to the wanted share (the earlier one on a tie).
        var checkStart = candidates.OrderBy(i => Math.Abs(i - target)).ThenBy(i => i).First();
        var windows = candidates.Where(i => i >= checkStart).ToList();
        var count = Math.Min(folds, windows.Count);
        var plan = new List<SearchFold>();
        for (var k = 0; k < count; k++)
        {
            // Spread the months over the windows, the remainder over the first ones (as the days are spread above).
            var monthIndex = k * (windows.Count / count) + Math.Min(k, windows.Count % count);
            var start = windows[monthIndex];
            plan.Add(new SearchFold(k + 1, earlier[0], earlier[start - 1], start, earlier[start], earlier[^1], earlier.Count - start));
        }

        return plan.AsReadOnly();
    }

    /// <summary>Throws <see cref="ArgumentException"/> for a fold count or check share that can never work.</summary>
    public static void CheckOptions(int folds, decimal checkShare)
    {
        if (folds < 1)
        {
            throw new ArgumentException("The number of folds must be at least 1.", nameof(folds));
        }

        if (checkShare <= 0m || checkShare >= 1m)
        {
            throw new ArgumentException("The checked share of the period must be between 0 and 1.", nameof(checkShare));
        }
    }

    /// <summary>The folds for <paramref name="dates"/> (the trading days of the period, oldest first).</summary>
    /// <exception cref="ArgumentException">The period is too short for even one fold.</exception>
    public static IReadOnlyList<SearchFold> Plan(IReadOnlyList<DateOnly> dates, int folds, decimal checkShare)
    {
        ArgumentNullException.ThrowIfNull(dates);
        CheckOptions(folds, checkShare);
        var total = dates.Count;
        var checkDays = (int)Math.Round(total * checkShare, MidpointRounding.AwayFromZero);
        var searchDays = total - checkDays;
        if (checkDays < MinCheckDaysPerFold || searchDays < MinSearchDays)
        {
            throw new ArgumentException(
                $"The period has {total} trading days: {searchDays} to search and {checkDays} to check. " +
                $"At least {MinSearchDays} search days and {MinCheckDaysPerFold} check days are needed.");
        }

        var count = Math.Min(folds, checkDays / MinCheckDaysPerFold);
        var plan = new List<SearchFold>();
        var start = searchDays;
        for (var k = 0; k < count; k++)
        {
            // Spread the remainder over the first windows.
            var length = checkDays / count + (k < checkDays % count ? 1 : 0);
            plan.Add(new SearchFold(
                k + 1,
                dates[0],
                dates[start - 1],
                start,
                dates[start],
                dates[^1],
                total - start));
            start += length;
        }

        return plan.AsReadOnly();
    }
}
