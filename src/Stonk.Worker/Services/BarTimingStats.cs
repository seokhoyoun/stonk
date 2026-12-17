namespace Stonk.Worker.Services;

/// <summary>How late the finished minute bars of one trading day became visible.</summary>
internal sealed record BarTimingDay(DateOnly Date, int Decided, double MedianSeconds, double SlowestSeconds, int Skipped, int Failures);

/// <summary>
/// Collects, per trading day, the delay between the end of a minute and the
/// moment its bar was in hand, plus the bars that came too late and the queries
/// that failed. The trading loop reports each day once, after it is over.
/// </summary>
internal sealed class BarTimingStats
{
    private readonly SortedDictionary<DateOnly, Day> _days = [];

    public void AddEvaluated(DateOnly date, TimeSpan delay) => Get(date).Delays.Add(Math.Max(0d, delay.TotalSeconds));

    public void AddSkipped(DateOnly date, int count)
    {
        if (count > 0)
        {
            Get(date).Skipped += count;
        }
    }

    public void AddFailures(DateOnly date, int count)
    {
        if (count > 0)
        {
            Get(date).Failures += count;
        }
    }

    /// <summary>
    /// Removes and returns the days that are over: every day before
    /// <paramref name="today"/>, and today as well when <paramref name="todayIsOver"/>.
    /// </summary>
    public IReadOnlyList<BarTimingDay> TakeFinished(DateOnly today, bool todayIsOver)
    {
        var finished = new List<BarTimingDay>();
        foreach (var date in _days.Keys.Where(d => d < today || (todayIsOver && d == today)).ToList())
        {
            var day = _days[date];
            _days.Remove(date);
            var sorted = day.Delays.Order().ToList();
            var median = sorted.Count == 0
                ? 0d
                : sorted.Count % 2 == 1 ? sorted[sorted.Count / 2] : (sorted[sorted.Count / 2 - 1] + sorted[sorted.Count / 2]) / 2d;
            finished.Add(new BarTimingDay(date, sorted.Count, median, sorted.Count == 0 ? 0d : sorted[^1], day.Skipped, day.Failures));
        }

        return finished;
    }

    private Day Get(DateOnly date)
    {
        if (!_days.TryGetValue(date, out var day))
        {
            day = new Day();
            _days[date] = day;
        }

        return day;
    }

    private sealed class Day
    {
        public List<double> Delays { get; } = [];

        public int Skipped { get; set; }

        public int Failures { get; set; }
    }
}
