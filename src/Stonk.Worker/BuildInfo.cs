using System.Reflection;

namespace Stonk.Worker;

/// <summary>
/// Version and commit stamped into the assembly at build time
/// (release builds pass -p:Version and -p:SourceRevisionId).
/// </summary>
public sealed record BuildInfo(string Version, string Commit)
{
    public const string UnknownCommit = "unknown";

    public static BuildInfo Current { get; } = FromAssembly(typeof(BuildInfo).Assembly);

    /// <summary>The full informational version, e.g. "1.2.3+0bcae53...".</summary>
    public string InformationalVersion =>
        Commit == UnknownCommit ? Version : $"{Version}+{Commit}";

    public static BuildInfo FromAssembly(Assembly assembly)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        var informational = assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
            .InformationalVersion;
        return Parse(informational ?? assembly.GetName().Version?.ToString());
    }

    public static BuildInfo Parse(string? informationalVersion)
    {
        if (string.IsNullOrWhiteSpace(informationalVersion))
        {
            return new BuildInfo("0.0.0", UnknownCommit);
        }

        var value = informationalVersion.Trim();
        var plus = value.IndexOf('+');
        if (plus < 0)
        {
            return new BuildInfo(value, UnknownCommit);
        }

        var version = value[..plus];
        var commit = value[(plus + 1)..];
        return new BuildInfo(
            string.IsNullOrEmpty(version) ? "0.0.0" : version,
            string.IsNullOrEmpty(commit) ? UnknownCommit : commit);
    }
}
