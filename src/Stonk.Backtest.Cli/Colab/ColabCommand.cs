using System.Globalization;

namespace Stonk.Backtest.Cli.Colab;

/// <summary>
/// <c>stonk-research colab login | status | search | delete</c>: runs the rule search on one paid Colab CPU high-RAM
/// runtime through the official Colab MCP API, from the research PC, without a notebook (docs/colab-api.md).
/// </summary>
public static class ColabCommand
{
    /// <summary>The options of the colab command itself (before <c>--</c>); flags take no value.</summary>
    public sealed record Parsed(string Sub, IReadOnlyDictionary<string, string> Values, IReadOnlySet<string> Flags, IReadOnlyList<string> SearchArgs)
    {
        public string? Value(string name) => Values.GetValueOrDefault(name);
    }

    private static readonly HashSet<string> FlagNames = ["keep-runtime", "all"];

    private static readonly Dictionary<string, string[]> Allowed = new()
    {
        ["login"] = ["client", "scope", "project", "credentials", "config"],
        ["status"] = ["project", "credentials", "config"],
        ["delete"] = ["runtime", "all", "project", "credentials", "config"],
        ["search"] = ["tool-version", "poll", "checkpoint-every", "max-replacements", "keep-runtime", "project", "credentials", "config",
            "inputs", "remote", "folder", "archives", "rclone"]
    };

    public static Parsed Parse(IReadOnlyList<string> args)
    {
        if (args.Count == 0 || !Allowed.TryGetValue(args[0], out var allowed))
        {
            throw new ResearchUsageException("colab 다음에는 login, status, search, delete 중 하나가 옵니다.");
        }

        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        var flags = new HashSet<string>(StringComparer.Ordinal);
        var searchArgs = new List<string>();
        for (var i = 1; i < args.Count; i++)
        {
            var arg = args[i];
            if (arg == "--")
            {
                if (args[0] != "search")
                {
                    throw new ResearchUsageException("'--' 뒤의 탐색 옵션은 colab search 에만 씁니다.");
                }

                searchArgs.AddRange(args.Skip(i + 1));
                break;
            }

            if (!arg.StartsWith("--", StringComparison.Ordinal) || arg.Length == 2)
            {
                throw new ResearchUsageException($"'{arg}'은(는) 옵션이 아닙니다.");
            }

            var name = arg[2..];
            if (!allowed.Contains(name))
            {
                throw new ResearchUsageException($"colab {args[0]} 에 모르는 옵션: {arg}" +
                    (args[0] == "search" ? " (탐색의 옵션은 '--' 뒤에 둡니다)" : ""));
            }

            if (FlagNames.Contains(name))
            {
                flags.Add(name);
                continue;
            }

            if (i + 1 >= args.Count)
            {
                throw new ResearchUsageException($"{arg} 에 값이 없습니다.");
            }

            if (!values.TryAdd(name, args[++i]))
            {
                throw new ResearchUsageException($"{arg} 가 두 번 나왔습니다.");
            }
        }

        if (args[0] == "search" && searchArgs.Count == 0)
        {
            throw new ResearchUsageException("colab search 는 '--' 뒤에 탐색 옵션이 있어야 합니다: colab search -- --data <시세 폴더> --out <결과 폴더> --cash <시작 금액> ...");
        }

        return new Parsed(args[0], values, flags, searchArgs);
    }

    /// <summary><c>90s</c>, <c>5m</c>, <c>1h</c>, or a bare number of seconds.</summary>
    public static TimeSpan ParseDuration(string text, string option)
    {
        var unit = text.Length > 0 && char.IsLetter(text[^1]) ? text[^1] : 's';
        var number = char.IsLetter(text.Length > 0 ? text[^1] : ' ') ? text[..^1] : text;
        if (!double.TryParse(number, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value) || value <= 0)
        {
            throw new ResearchUsageException($"--{option} 는 90s, 5m, 1h 꼴이어야 합니다 (받은 값 '{text}').");
        }

        return unit switch
        {
            's' => TimeSpan.FromSeconds(value),
            'm' => TimeSpan.FromMinutes(value),
            'h' => TimeSpan.FromHours(value),
            _ => throw new ResearchUsageException($"--{option} 의 단위는 s, m, h 입니다 (받은 값 '{text}').")
        };
    }

    public static async Task<int> RunAsync(
        string[] args,
        TextWriter output,
        TextWriter error,
        ResearchEnvironment environment,
        string currentVersion,
        CancellationToken cancellationToken)
    {
        var parsed = Parse(args);
        var configPath = parsed.Value("config") ?? environment.DefaultConfigPath ?? ResearchConfig.DefaultPath();
        var config = ResearchConfig.Load(configPath, mustExist: parsed.Value("config") is not null);
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(11) }; // execute_code may hold a call 600 s
        http.DefaultRequestHeaders.UserAgent.ParseAdd("stonk-research/" + currentVersion);
        var delay = environment.Delay ?? ((d, ct) => Task.Delay(d, ct));
        var search = parsed.Sub == "search" ? PrepareSearch(parsed, currentVersion) : default;

        if (parsed.Sub == "login")
        {
            var clientPath = parsed.Value("client")
                ?? throw new ResearchUsageException("colab login 은 --client <OAuth 클라이언트 JSON 파일>이 필요합니다 (Google Cloud 콘솔에서 받은 데스크톱 앱 클라이언트).");
            var client = ColabLogin.ReadClient(clientPath);
            var scopes = parsed.Value("scope") is { } scopeList
                ? scopeList
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Select(s => s.Contains('/', StringComparison.Ordinal) ? s : "https://www.googleapis.com/auth/" + s)
                    .ToList()
                : ColabCredentialStore.DefaultScopes.ToList();
            var project = parsed.Value("project") ?? config.ColabProject ?? environment.GetEnvironmentVariable(ColabCredentialStore.ProjectVariable);
            var credentials = await ColabLogin.RunAsync(client, scopes, project, Console.In, output, http, cancellationToken).ConfigureAwait(false);
            var target = parsed.Value("credentials") ?? ColabCredentialStore.DefaultPath(configPath);
            ColabCredentialStore.Save(target, credentials);
            output.WriteLine($"로그인을 {target}에 저장했습니다 (이 파일은 비밀입니다: 저장소, 이슈, 로그에 올리지 않습니다).");
            return BacktestCommandLine.ExitOk;
        }

        var drive = parsed.Sub == "search" ? DriveSettingsFor(parsed, config, environment) : null;
        var (tokens, where, quotaProject, login) = ColabCredentialStore.ResolveLogin(
            parsed.Value("credentials"), configPath, environment.GetEnvironmentVariable, http, environment.Time);
        if (drive is not null && login is null)
        {
            throw new ResearchUsageException(
                $"드라이브로 보내려면 refresh token 로그인 파일이 있어야 합니다 ({ColabCredentialStore.AccessTokenVariable}만으로는 drive.readonly 토큰을 따로 받지 못합니다). " +
                "로그인 파일을 쓰거나 --inputs upload 로 돌리십시오.");
        }
        var projectId = parsed.Value("project")
            ?? environment.GetEnvironmentVariable(ColabCredentialStore.ProjectVariable)
            ?? config.ColabProject
            ?? quotaProject
            ?? throw new ResearchUsageException(
                $"Google Cloud 프로젝트 ID가 없습니다: --project, 환경 변수 {ColabCredentialStore.ProjectVariable}, 또는 설정 파일의 \"colabProject\".");
        output.WriteLine($"[colab] 로그인: {where}, 프로젝트: {projectId}");
        var tools = new McpHttpClient(http, new Uri(McpHttpClient.DefaultEndpoint), tokens, projectId, currentVersion);
        var log = new ColabLog(output, environment.Time, null);
        var api = new ColabApi(tools, delay, log.Note);

        switch (parsed.Sub)
        {
            case "status":
            {
                var subscription = await api.GetSubscriptionAsync(cancellationToken).ConfigureAwait(false);
                output.WriteLine("구독: " + subscription.GetRawText());
                var runtimes = await api.ListRuntimesAsync(cancellationToken).ConfigureAwait(false);
                output.WriteLine($"런타임 {runtimes.Count}개");
                foreach (var runtime in runtimes)
                {
                    output.WriteLine($"  {runtime.Name}  {runtime.Spec}");
                }

                var specs = await api.ListRuntimeSpecsAsync(cancellationToken).ConfigureAwait(false);
                var highMem = specs.FirstOrDefault(s => s.Spec.IsCpuHighMem);
                output.WriteLine(highMem.Spec is null
                    ? "CPU 고용량 RAM 런타임이 목록에 없습니다."
                    : $"CPU 고용량 RAM 런타임 ({highMem.Spec}): {(highMem.Eligible ? "쓸 수 있음" : "쓸 수 없음 (유료 등급, 유닛 잔액 확인)")}");
                return BacktestCommandLine.ExitOk;
            }

            case "delete":
            {
                var runtimes = await api.ListRuntimesAsync(cancellationToken).ConfigureAwait(false);
                var name = parsed.Value("runtime");
                var targets = parsed.Flags.Contains("all")
                    ? runtimes.Select(r => r.Name).ToList()
                    : name is not null
                        ? [name]
                        : throw new ResearchUsageException("colab delete 는 --runtime <이름> 이나 --all 이 필요합니다 (이름은 colab status 에).");
                foreach (var target in targets)
                {
                    await api.DeleteRuntimeAsync(target, cancellationToken).ConfigureAwait(false);
                    output.WriteLine($"지웠습니다: {target}");
                }

                if (targets.Count == 0)
                {
                    output.WriteLine("지울 런타임이 없습니다.");
                }

                return BacktestCommandLine.ExitOk;
            }

            default:
            {
                var (inputs, options) = search;
                Directory.CreateDirectory(inputs.Out);
                var jobLog = new ColabLog(output, environment.Time, Path.Combine(inputs.Out, "colab-driver.log"));
                var jobApi = new ColabApi(tools, delay, jobLog.Note);
                var runner = new CodeRunner(tools, delay, jobLog.Note);
                var job = new ColabSearchJob(
                    jobApi,
                    runner,
                    runtime => new RuntimeFiles(
                        http,
                        async ct => (await jobApi.GetRuntimeAsync(runtime.Name, ct).ConfigureAwait(false)).Connection
                            ?? throw new InvalidOperationException("get_runtime이 connectionInfo를 주지 않았습니다."),
                        environment.Time,
                        delay),
                    jobLog,
                    environment.Time,
                    delay);
                Func<string, IInputDelivery>? delivery = null;
                if (drive is not null)
                {
                    jobLog.Note("입력: 드라이브 경유 (--inputs drive). 서버의 하루 묶음은 드라이브의 것을 쓰고, 드라이브에 없는 것만 rclone으로 올립니다.");
                    var driveTokens = new RefreshTokenSource(login!, http, environment.Time, ColabCredentialStore.DriveReadonlyScope);
                    var folder = new RcloneDriveFolder(drive.Rclone, drive.Remote, drive.Folder, error);
                    var indexes = new ArchiveIndexCache(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(configPath)) ?? ".", ArchiveIndexFileName));
                    delivery = work => new DriveDelivery(inputs, folder, drive.Archives, indexes, driveTokens, work, jobLog, new RemoteLayout());
                }
                else
                {
                    jobLog.Note("입력: 런타임 주소로 직접 올림 (--inputs upload).");
                }

                try
                {
                    return await job.RunAsync(inputs, options, cancellationToken, delivery).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is ColabApiException or RemoteCodeException or HttpRequestException)
                {
                    error.WriteLine("실패: " + ex.Message);
                    return BacktestCommandLine.ExitFailed;
                }
            }
        }
    }


    /// <summary>The cache of the server day archives' file hashes, next to the config file.</summary>
    public const string ArchiveIndexFileName = "colab-archive-index.json";

    /// <summary>Where the Drive way finds the private folder: the same rclone remote, folder and archive folder as <c>sync</c>.</summary>
    public sealed record DriveSettings(string Rclone, string Remote, string Folder, string? Archives);

    /// <summary>
    /// The Drive settings of <c>colab search</c>, or null with <c>--inputs upload</c>. Options win over the config
    /// file's <c>remote</c>, <c>folder</c>, <c>archives</c>, <c>rclone</c> (those <c>sync</c> uses).
    /// </summary>
    public static DriveSettings? DriveSettingsFor(Parsed parsed, ResearchConfig config, ResearchEnvironment environment)
    {
        var mode = parsed.Value("inputs") ?? "drive";
        if (mode == "upload")
        {
            return null;
        }

        if (mode != "drive")
        {
            throw new ResearchUsageException("--inputs 는 drive(기본) 또는 upload 입니다.");
        }

        static string? Pick(string? option, string? configured)
        {
            var value = !string.IsNullOrWhiteSpace(option) ? option : configured;
            return string.IsNullOrWhiteSpace(value) ? null : ResearchConfig.ExpandHome(value);
        }

        var remote = Pick(parsed.Value("remote"), config.Remote)
            ?? throw new ResearchUsageException(
                "드라이브로 보내려면 rclone 원격 이름이 필요합니다: --remote 나 설정 파일의 \"remote\" (sync 와 같은 것). 드라이브 없이 올리려면 --inputs upload.");
        var folder = (Pick(parsed.Value("folder"), config.Folder) ?? ResearchConfig.DefaultFolder).Trim('/', '\\');
        if (remote.Contains(':', StringComparison.Ordinal) || remote.StartsWith('-') || folder.StartsWith('-') || folder.Length == 0)
        {
            throw new ResearchUsageException("--remote 는 rclone 원격 이름만 (':' 없이), --folder 는 그 안의 폴더입니다.");
        }

        var archives = Pick(parsed.Value("archives"), config.Archives);
        if (archives is not null && !Directory.Exists(archives))
        {
            archives = null;
        }

        var rclone = Pick(parsed.Value("rclone"), config.Rclone) ?? environment.DefaultRcloneProgram ?? "rclone";
        return new DriveSettings(rclone, remote, folder, archives);
    }

    /// <summary>Reads and checks everything a search needs from the PC before anything is asked of Google.</summary>
    public static (SearchInputs Inputs, ColabSearchOptions Options) PrepareSearch(Parsed parsed, string currentVersion)
    {
        var toolVersion = (parsed.Value("tool-version") ?? currentVersion).TrimStart('v');
        if (parsed.Value("tool-version") is null && !IsReleaseVersion(toolVersion))
        {
            throw new ResearchUsageException("소스에서 빌드한 도구는 판이 없습니다: 런타임에서 받을 릴리스를 --tool-version <태그>로 주십시오.");
        }

        var inputs = SearchInputs.Parse(parsed.SearchArgs);
        inputs.CheckLocalPaths();
        var options = new ColabSearchOptions
        {
            ToolVersion = toolVersion,
            PollInterval = parsed.Value("poll") is { } poll ? ParseDuration(poll, "poll") : TimeSpan.FromSeconds(60),
            CheckpointEvery = parsed.Value("checkpoint-every") is { } every ? ParseDuration(every, "checkpoint-every") : TimeSpan.FromMinutes(5),
            MaxReplacements = parsed.Value("max-replacements") is { } max
                ? int.TryParse(max, NumberStyles.None, CultureInfo.InvariantCulture, out var m) ? m : throw new ResearchUsageException("--max-replacements 는 0 이상의 정수입니다.")
                : 2,
            KeepRuntime = parsed.Flags.Contains("keep-runtime")
        };
        if (options.PollInterval > TimeSpan.FromMinutes(10))
        {
            throw new ResearchUsageException("--poll 은 10m 이하로 둡니다 (런타임이 쉬는 것으로 보이지 않게).");
        }
        return (inputs, options);
    }

    /// <summary>The tool version a source build reports (no release has it): ask for <c>--tool-version</c>.</summary>
    internal static bool IsReleaseVersion(string version) => version is not ("0.0.0" or "1.0.0");
}
