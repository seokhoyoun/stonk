using System.Globalization;

namespace Stonk.Backtest.Search;

/// <summary>
/// How many backtests the search runs at the same time by default: the CPUs this
/// process may actually use. That is the smallest of the CPUs it may run on
/// (<see cref="Environment.ProcessorCount"/>, which already follows the affinity mask
/// and <c>DOTNET_PROCESSOR_COUNT</c>) and, on Linux, the cgroup CPU quota of its own
/// cgroup and of every cgroup above it (v2 <c>cpu.max</c>, v1 <c>cpu.cfs_quota_us</c>).
/// A quota of 1.5 CPUs gives 2: two threads use the whole share, one leaves half of it idle.
///
/// What it cannot see: a virtual machine whose vCPUs are shared with other machines
/// (time stolen by the host) looks like a machine with all its vCPUs. There
/// <c>--threads</c> sets the number by hand (docs/rule-search.md).
/// </summary>
public static class CpuBudget
{
    private const string CgroupRoot = "/sys/fs/cgroup";

    /// <summary>The default number of threads, and where it came from (for the log line).</summary>
    public sealed record Budget(int Threads, string Reason);

    public static Budget Detect() => Detect(Environment.ProcessorCount, OperatingSystem.IsLinux() ? ReadCgroupQuota() : null);

    /// <param name="processorCount">CPUs the process may run on.</param>
    /// <param name="quota">The tightest cgroup quota in CPUs, or <c>null</c> when there is none.</param>
    public static Budget Detect(int processorCount, decimal? quota)
    {
        var threads = Math.Max(1, processorCount);
        if (quota is { } q && q > 0m)
        {
            var byQuota = Math.Max(1, (int)Math.Ceiling(q));
            if (byQuota < threads)
            {
                return new Budget(byQuota, string.Create(CultureInfo.InvariantCulture, $"cgroup CPU 할당 {q:0.##}개"));
            }
        }

        return new Budget(threads, string.Create(CultureInfo.InvariantCulture, $"쓸 수 있는 CPU {threads}개"));
    }

    /// <summary>The smallest quota, in CPUs, of this process's cgroup and the cgroups above it; <c>null</c> when unlimited or unknown.</summary>
    public static decimal? ReadCgroupQuota()
    {
        try
        {
            var lines = File.Exists("/proc/self/cgroup") ? File.ReadAllLines("/proc/self/cgroup") : [];
            return TightestQuota(lines, File.Exists, File.ReadAllText);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// The tightest quota along the cgroup paths in <paramref name="procSelfCgroup"/>. Each
    /// level's file is tried at the path itself and at the root (inside a container the
    /// process usually sees its own cgroup mounted as the root).
    /// </summary>
    public static decimal? TightestQuota(IEnumerable<string> procSelfCgroup, Func<string, bool> exists, Func<string, string> read)
    {
        ArgumentNullException.ThrowIfNull(procSelfCgroup);
        decimal? tightest = null;
        void Consider(decimal? value)
        {
            if (value is { } v && v > 0m && (tightest is null || v < tightest))
            {
                tightest = v;
            }
        }

        foreach (var line in procSelfCgroup)
        {
            // "hierarchy-id:controllers:path"; v2 is "0::/path", v1 lists "cpu" among the controllers.
            var parts = line.Split(':', 3);
            if (parts.Length != 3)
            {
                continue;
            }

            var v2 = parts[0] == "0" && parts[1].Length == 0;
            var v1 = parts[1].Split(',').Contains("cpu", StringComparer.Ordinal);
            if (!v2 && !v1)
            {
                continue;
            }

            foreach (var directory in Levels(v2 ? CgroupRoot : FindV1Root(exists), parts[2]))
            {
                Consider(v2 ? ReadV2(directory, exists, read) : ReadV1(directory, exists, read));
            }
        }

        return tightest;
    }

    private static string FindV1Root(Func<string, bool> exists)
    {
        foreach (var name in new[] { "cpu", "cpu,cpuacct", "cpuacct,cpu" })
        {
            var root = CgroupRoot + "/" + name;
            if (exists(root + "/cpu.cfs_quota_us"))
            {
                return root;
            }
        }

        return CgroupRoot + "/cpu";
    }

    /// <summary>The cgroup's directory and every directory above it up to the root.</summary>
    private static IEnumerable<string> Levels(string root, string path)
    {
        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (var n = segments.Length; n >= 0; n--)
        {
            yield return n == 0 ? root : root + "/" + string.Join('/', segments.Take(n));
        }
    }

    private static decimal? ReadV2(string directory, Func<string, bool> exists, Func<string, string> read)
    {
        var file = directory + "/cpu.max";
        if (!exists(file))
        {
            return null;
        }

        // "max 100000" (no limit) or "150000 100000" (1.5 CPUs).
        var fields = read(file).Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return fields.Length == 2 && Parse(fields[0]) is { } quota && Parse(fields[1]) is { } period && period > 0 ? quota / period : null;
    }

    private static decimal? ReadV1(string directory, Func<string, bool> exists, Func<string, string> read)
    {
        var quotaFile = directory + "/cpu.cfs_quota_us";
        var periodFile = directory + "/cpu.cfs_period_us";
        if (!exists(quotaFile) || !exists(periodFile))
        {
            return null;
        }

        // A quota of -1 means no limit.
        return Parse(read(quotaFile).Trim()) is { } quota && quota > 0 && Parse(read(periodFile).Trim()) is { } period && period > 0
            ? quota / period
            : null;
    }

    private static decimal? Parse(string text) =>
        decimal.TryParse(text, NumberStyles.Integer | NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value) ? value : null;
}
