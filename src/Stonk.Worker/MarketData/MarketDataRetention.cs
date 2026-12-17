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

    public static RetentionResult Apply(string minuteDirectory, int retentionDays, long maxTotalBytes, DateOnly today, DateTime utcNow)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(minuteDirectory);
        if (!Directory.Exists(minuteDirectory))
        {
            return new RetentionResult([], 0, 0, 0);
        }

        var days = new List<(DateOnly Date, string Path, long Bytes)>();
        var deletedTemporary = 0;
        foreach (var directory in Directory.EnumerateDirectories(minuteDirectory))
        {
            if (!DateOnly.TryParseExact(Path.GetFileName(directory), DateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            {
                continue; // not ours to touch
            }

            long bytes = 0;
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
            }

            days.Add((date, directory, bytes));
        }

        days.Sort((a, b) => a.Date.CompareTo(b.Date));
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
}
