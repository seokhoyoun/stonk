namespace Stonk.Backtest.Cli;

/// <summary>What the research tool takes from outside: seams the tests replace.</summary>
public sealed class ResearchEnvironment
{
    /// <summary>The newer-release check. Null means no check (tests, and the default for callers that do not ask).</summary>
    public IUpdateChecker? UpdateChecker { get; init; }

    public TimeProvider Time { get; init; } = TimeProvider.System;

    /// <summary>The config file used when <c>--config</c> is not given. Null: <see cref="ResearchConfig.DefaultPath"/>.</summary>
    public string? DefaultConfigPath { get; init; }

    /// <summary>The program that stands for rclone when none is named. Null: <c>rclone</c> from the PATH.</summary>
    public string? DefaultRcloneProgram { get; init; }

    /// <summary>The running version, e.g. <c>1.2.3</c>. Null: read it from the assembly.</summary>
    public string? CurrentVersion { get; init; }

    /// <summary>Reads an environment variable (the API keys). Tests replace it so a real key on the machine is never read.</summary>
    public Func<string, string?> GetEnvironmentVariable { get; init; } = Environment.GetEnvironmentVariable;

    /// <summary>The HTTP handler for data.go.kr and DART (mf-history fetch). Null: a real one. Tests put a fake server here.</summary>
    public HttpMessageHandler? MfHistoryHttpHandler { get; init; }

    /// <summary>
    /// Makes the handler for DART calls through curl (<c>"client": "curl"</c>, the switch to curl, and the curl line of
    /// <c>diag dart</c>). Null: a real <see cref="Stonk.Backtest.Cli.MfHistory.CurlHandler"/> when curl is on the PATH,
    /// except that when <see cref="MfHistoryHttpHandler"/> is given (tests) there is no real curl: <c>"client": "curl"</c>
    /// uses that handler and nothing switches.
    /// </summary>
    public Func<Stonk.Backtest.Cli.MfHistory.DartConnection, HttpMessageHandler>? MfHistoryCurlHandler { get; init; }

    /// <summary>Waits between and before retrying calls. Null: <see cref="Task.Delay(TimeSpan, CancellationToken)"/>. Tests advance a fake clock.</summary>
    public Func<TimeSpan, CancellationToken, Task>? Delay { get; init; }

    /// <summary>True if the update check was turned off by the environment (STONK_RESEARCH_NO_UPDATE_CHECK).</summary>
    public bool UpdateCheckDisabledByEnvironment { get; init; } =
        !string.IsNullOrEmpty(Environment.GetEnvironmentVariable(ResearchCommandLine.NoUpdateCheckVariable));
}
