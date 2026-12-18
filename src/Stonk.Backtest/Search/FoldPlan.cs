namespace Stonk.Backtest.Search;

/// <summary>
/// One walk-forward fold: the search looks only at <see cref="SearchFrom"/>..<see cref="SearchTo"/>;
/// what it finds is judged on <see cref="CheckFrom"/>..<see cref="CheckTo"/>, all later days.
/// </summary>
public sealed record SearchFold(int Number, DateOnly SearchFrom, DateOnly SearchTo, int SearchDays, DateOnly CheckFrom, DateOnly CheckTo, int CheckDays);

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
