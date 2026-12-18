using System.Globalization;

namespace Stonk.Worker.MarketData;

/// <summary>What a retention pass removed.</summary>
public sealed record RetentionResult(IReadOnlyList<DateOnly> DeletedDates, long BytesBefore, long BytesAfter, int DeletedTemporaryFiles);

/// <summary>
/// Keeps the recorded bars from filling the disk: deletes trading days older than
/// the retention period, then the oldest days while the total is above the cap.
/// It only ever deletes folders named like a date directly under the minute-bar
/// folder, and temporary files left behind by an interrupted write.
/// </summary>
public static class MarketDataRetention
{
    private const string DateFormat = "yyyy-MM-dd";

    /// <summary>The most recent calendar days that are never freed (the previous close, a restart).</summary>
    public const int AlwaysKeptDays = 7;

    public static RetentionResult Apply(string minuteDirectory, int retentionDays, long maxTotalBytes, DateOnly today, DateTime utcNow)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(minuteDirectory);
        if (!Directory.Exists(minuteDirectory))
        {
            return new RetentionResult([], 0, 0, 0);
        }

        var days = Scan(minuteDirectory, utcNow, out var deletedTemporary);
        var before = days.Sum(d => d.Bytes);
        var total = before;
        var deleted = new List<DateOnly>();

        foreach (var day in days)
        {
            var tooOld = retentionDays > 0 && day.Date < today.AddDays(-retentionDays);
            var overCap = maxTotalBytes > 0 && total > maxTotalBytes;

            // Today's folder is never deleted, even when it alone is above the cap.
            if ((!tooOld && !overCap) || day.Date >= today)
            {
                if (!tooOld && !overCap)
                {
                    break; // the rest is newer and the total is within the cap
                }

                continue;
            }

            Directory.Delete(day.Path, recursive: true);
            total -= day.Bytes;
            deleted.Add(day.Date);
        }

        return new RetentionResult(deleted.AsReadOnly(), before, total, deletedTemporary);
    }

    /// <summary>
    /// The server's window when the daily archives are on (docs/market-data.md): frees, oldest
    /// first, the days older than <paramref name="keepDays"/> or <paramref name="retentionDays"/>,
    /// and while the total is above <paramref name="maxTotalBytes"/> also newer ones, but only
    /// days <paramref name="isUploaded"/> confirms, and never the last <see cref="AlwaysKeptDays"/> days.
    /// </summary>
    /// <param name="beforeDelete">Called with the day and its number of files just before the day is deleted.</param>
    /// <param name="waiting">Days that would be freed but whose upload is not confirmed.</param>
    public static RetentionResult ReleaseUploaded(
        string minuteDirectory,
        int keepDays,
        int retentionDays,
        long maxTotalBytes,
        DateOnly today,
        DateTime utcNow,
        Func<DateOnly, bool> isUploaded,
        Action<DateOnly, int> beforeDelete,
        out int waiting)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(minuteDirectory);
        ArgumentNullException.ThrowIfNull(isUploaded);
        ArgumentNullException.ThrowIfNull(beforeDelete);
        waiting = 0;
        if (!Directory.Exists(minuteDirectory))
        {
            return new RetentionResult([], 0, 0, 0);
        }

        var days = Scan(minuteDirectory, utcNow, out var deletedTemporary);
        var before = days.Sum(d => d.Bytes);
        var total = before;
        var deleted = new List<DateOnly>();
        var protectFrom = today.AddDays(-AlwaysKeptDays);

        foreach (var day in days)
        {
            if (day.Date >= protectFrom)
            {
                break;
            }

            var outside = (keepDays > 0 && day.Date < today.AddDays(-keepDays))
                          || (retentionDays > 0 && day.Date < today.AddDays(-retentionDays));
            var overCap = maxTotalBytes > 0 && total > maxTotalBytes;
            if (!outside && !overCap)
            {
                break; // the rest is newer and the total is within the cap
            }

            if (!isUploaded(day.Date))
            {
                waiting++;
                continue; // never deleted before its upload is confirmed
            }

            beforeDelete(day.Date, day.Files);
            Directory.Delete(day.Path, recursive: true);
            total -= day.Bytes;
            deleted.Add(day.Date);
        }

        return new RetentionResult(deleted.AsReadOnly(), before, total, deletedTemporary);
    }

    /// <summary>The bytes of the recorded bars (the date folders under the minute folder).</summary>
    public static long TotalBytes(string minuteDirectory, DateTime utcNow) =>
        Directory.Exists(minuteDirectory) ? Scan(minuteDirectory, utcNow, out _).Sum(d => d.Bytes) : 0;

    private static List<(DateOnly Date, string Path, long Bytes, int Files)> Scan(string minuteDirectory, DateTime utcNow, out int deletedTemporary)
    {
        var days = new List<(DateOnly Date, string Path, long Bytes, int Files)>();
        deletedTemporary = 0;
        foreach (var directory in Directory.EnumerateDirectories(minuteDirectory))
        {
            if (!DateOnly.TryParseExact(Path.GetFileName(directory), DateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            {
                continue; // not ours to touch
            }

            long bytes = 0;
            var files = 0;
            foreach (var file in new DirectoryInfo(directory).EnumerateFiles())
            {
                // Left over from a write that was interrupted more than an hour ago.
                if (file.Name.StartsWith('.') && file.Name.EndsWith(".tmp", StringComparison.Ordinal))
                {
                    if (utcNow - file.LastWriteTimeUtc > TimeSpan.FromHours(1))
                    {
                        file.Delete();
                        deletedTemporary++;
                    }

                    continue;
                }

                bytes += file.Length;
                files++;
            }

            days.Add((date, directory, bytes, files));
        }

        days.Sort((a, b) => a.Date.CompareTo(b.Date));
        return days;
    }
}
