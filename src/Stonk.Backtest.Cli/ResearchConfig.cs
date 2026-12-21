using System.Text.Json;

namespace Stonk.Backtest.Cli;

/// <summary>
/// The small settings file of the research PC. It lives outside the repository
/// (by default next to the user's other settings) and holds only choices, never
/// secrets: the rclone remote's name, the folder in it, and where the files go.
/// The rclone login itself stays in rclone's own config.
/// </summary>
public sealed class ResearchConfig
{
    public const string FileName = "config.json";

    /// <summary>The rclone remote's name, as made by <c>rclone config</c>. No default: it is the user's.</summary>
    public string? Remote { get; init; }

    /// <summary>The folder in the remote that holds <c>daily/</c> (default <see cref="DefaultFolder"/>).</summary>
    public string? Folder { get; init; }

    /// <summary>Where the downloaded day archives go.</summary>
    public string? Archives { get; init; }

    /// <summary>The price folder the archives are imported into.</summary>
    public string? Data { get; init; }

    /// <summary>The rclone program, if it is not on the PATH.</summary>
    public string? Rclone { get; init; }

    /// <summary>False turns the newer-release check off.</summary>
    public bool? CheckForUpdates { get; init; }

    /// <summary>The mf-history folder (docs/magic-formula-history.md, 4). Never the place of the API keys.</summary>
    public string? MfHistory { get; init; }

    /// <summary>Today's share of DART calls (default <see cref="Stonk.Backtest.Cli.MfHistory.DailyBudget.DefaultDartCalls"/>).</summary>
    public int? MfHistoryDartDailyCalls { get; init; }

    /// <summary>Today's share of data.go.kr calls, both services together (default <see cref="Stonk.Backtest.Cli.MfHistory.DailyBudget.DefaultDataGoCalls"/>).</summary>
    public int? MfHistoryDataGoDailyCalls { get; init; }

    /// <summary>
    /// The data.go.kr address the two 금융위원회 services hang under (default
    /// <see cref="Stonk.Backtest.Cli.MfHistory.DataGoApi.DefaultBaseUrl"/>). Only for when it moves; https only.
    /// </summary>
    public string? MfHistoryDataGoUrl { get; init; }

    /// <summary>
    /// The folder of the KRX Open API daily trading files <c>mf-history fetch --krx</c> reads (stonk#120):
    /// <c>&lt;folder&gt;/stk_bydd_trd/YYYYMMDD.json</c> and <c>&lt;folder&gt;/ksq_bydd_trd/YYYYMMDD.json</c>. Only read.
    /// </summary>
    public string? MfHistoryKrxDaily { get; init; }

    /// <summary>
    /// The OpenDART address the API operations hang under (default
    /// <see cref="Stonk.Backtest.Cli.MfHistory.DartClient.DefaultBaseUrl"/>). Only for when it moves; https only.
    /// </summary>
    public string? MfHistoryDartUrl { get; init; }

    /// <summary>
    /// How to connect to OpenDART when the defaults do not go through (issue #56; <c>mf-history diag dart</c> shows
    /// which to change): <c>{"keepAlive": false, "tls": "1.2", "userAgent": "…", "ipv4Only": true, "compression": false, "client": "curl"}</c>.
    /// </summary>
    public Stonk.Backtest.Cli.MfHistory.DartConnectionSettings? MfHistoryDartConnection { get; init; }

    /// <summary>
    /// The Google Cloud project ID for <c>colab</c> (quota and billing of the Colab API calls, docs/colab-api.md).
    /// An ID, not a secret; the login itself lives in <c>colab-credentials.json</c> next to this file.
    /// </summary>
    public string? ColabProject { get; init; }

    public const string DefaultFolder = "stonk-data";

    public static string DefaultPath()
    {
        var fromEnvironment = Environment.GetEnvironmentVariable("STONK_RESEARCH_CONFIG");
        if (!string.IsNullOrWhiteSpace(fromEnvironment))
        {
            return fromEnvironment;
        }

        string baseDirectory;
        if (OperatingSystem.IsWindows())
        {
            baseDirectory = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        }
        else
        {
            var xdg = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
            baseDirectory = !string.IsNullOrWhiteSpace(xdg)
                ? xdg
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");
        }

        return Path.Combine(baseDirectory, "stonk-research", FileName);
    }

    /// <summary>
    /// Reads the file. A missing file is an empty config when <paramref name="mustExist"/> is
    /// false; a file that cannot be read is an error either way (the user wrote it).
    /// </summary>
    public static ResearchConfig Load(string path, bool mustExist)
    {
        if (!File.Exists(path))
        {
            return mustExist
                ? throw new InvalidOperationException($"설정 파일 '{path}'가 없습니다.")
                : new ResearchConfig();
        }

        try
        {
            using var stream = File.OpenRead(path);
            var options = new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
                ReadCommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true
            };
            return JsonSerializer.Deserialize<ResearchConfig>(stream, options) ?? new ResearchConfig();
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"설정 파일 '{path}'를 읽을 수 없습니다: {ex.Message}", ex);
        }
    }

    /// <summary>"~" at the start means the user's home folder (the shell does not do it inside a file).</summary>
    public static string ExpandHome(string path)
    {
        if (path == "~" || path.StartsWith("~/", StringComparison.Ordinal) || path.StartsWith("~\\", StringComparison.Ordinal))
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return path.Length == 1 ? home : Path.Combine(home, path[2..]);
        }

        return path;
    }
}
