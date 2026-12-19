using System.Globalization;
using System.Text.Json;

namespace Stonk.Backtest.Cli.MfHistory;

/// <summary>
/// <c>mf-history</c>: rebuilds past magic-formula rankings from DART and KRX (docs/magic-formula-history.md).
/// This is the frame only (step 1 of section 9): the folder from the config file, the two API keys,
/// today's call budget, and <c>status</c>. Nothing here calls DART or KRX yet.
/// Everything the command prints passes through a <see cref="SecretRedactor"/> holding the keys.
/// </summary>
public static class MfHistoryCommand
{
    public static int Run(string[] args, TextWriter output, TextWriter error, ResearchEnvironment environment)
    {
        var keyDirectory = Path.GetDirectoryName(Path.GetFullPath(environment.DefaultConfigPath ?? ResearchConfig.DefaultPath()))!;
        var dart = ApiKeys.Read(MfApi.Dart, keyDirectory, environment.GetEnvironmentVariable);
        var krx = ApiKeys.Read(MfApi.Krx, keyDirectory, environment.GetEnvironmentVariable);
        var redactor = new SecretRedactor([dart.Value, krx.Value]);

        using var safeOutput = new RedactingTextWriter(output, redactor);
        using var safeError = new RedactingTextWriter(error, redactor);
        try
        {
            if (args.Length == 0)
            {
                throw new ResearchUsageException("mf-history 다음에 명령이 필요합니다: status");
            }

            return args[0] switch
            {
                "status" => Status(Options.Parse(args[1..]), safeOutput, environment, keyDirectory, dart, krx, redactor),
                "fetch" or "build" or "compare" or "bars-request" or "bars-coverage" =>
                    throw new ResearchUsageException($"mf-history {args[0]} 은(는) 아직 없습니다 (docs/magic-formula-history.md 9의 다음 단계)."),
                _ => throw new ResearchUsageException($"모르는 mf-history 명령입니다. 쓸 수 있는 것: status")
            };
        }
        catch (ResearchUsageException ex)
        {
            safeError.WriteLine("사용법 오류: " + ex.Message);
            safeError.WriteLine("도움말: stonk-research --help");
            return BacktestCommandLine.ExitUsage;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or JsonException)
        {
            safeError.WriteLine("실패: " + ex.Message);
            return BacktestCommandLine.ExitFailed;
        }
    }

    private static int Status(
        Options options,
        TextWriter output,
        ResearchEnvironment environment,
        string keyDirectory,
        ApiKey dart,
        ApiKey krx,
        SecretRedactor redactor)
    {
        var configPath = options.Config ?? environment.DefaultConfigPath ?? ResearchConfig.DefaultPath();
        var config = ResearchConfig.Load(configPath, mustExist: options.Config is not null);
        var folder = !string.IsNullOrWhiteSpace(options.Dir) ? options.Dir : config.MfHistory;
        if (string.IsNullOrWhiteSpace(folder))
        {
            throw new ResearchUsageException(
                $"mf-history 폴더가 필요합니다. --dir <폴더>로 주거나 설정 파일 '{configPath}'에 적으십시오. " +
                "설정 파일 예: {\"mfHistory\": \"<저장소 밖의 폴더>\"}");
        }

        var store = new MfHistoryStore(ResearchConfig.ExpandHome(folder), redactor);
        output.WriteLine($"mf-history 폴더: {store.Root}");
        if (!Directory.Exists(store.Root))
        {
            output.WriteLine("  아직 없습니다. 처음 받을 때 만듭니다.");
        }
        else
        {
            output.WriteLine("  " + string.Join(", ", MfHistoryStore.Folders.Select(f => $"{f}/ {store.CountFiles(f)}개")));
        }

        output.WriteLine("키 (값은 보여 주지 않습니다):");
        var keyProblem = false;
        foreach (var key in new[] { dart, krx })
        {
            output.WriteLine($"  {Label(key.Api)}: {Describe(key, keyDirectory)}");
            keyProblem |= key.Problem is not null;
        }

        var budget = DailyBudget.Load(
            store,
            environment.Time,
            config.MfHistoryDartDailyCalls ?? DailyBudget.DefaultDartCalls,
            config.MfHistoryKrxDailyCalls ?? DailyBudget.DefaultKrxCalls);
        output.WriteLine($"오늘({budget.Day:yyyy-MM-dd}, 한국 날짜)의 호출 몫:");
        foreach (var api in new[] { MfApi.Dart, MfApi.Krx })
        {
            var line = string.Create(
                CultureInfo.InvariantCulture,
                $"  {Label(api)}: {budget.Used(api):N0} / {budget.Limit(api):N0}건 씀, {budget.Remaining(api):N0}건 남음");
            if (budget.StoppedByProvider(api))
            {
                line += " (오늘은 한도로 거절되어 그만둠)";
            }

            output.WriteLine(line);
        }

        return keyProblem ? BacktestCommandLine.ExitFailed : BacktestCommandLine.ExitOk;
    }

    private static string Label(MfApi api) => api == MfApi.Dart ? "DART" : "KRX";

    private static string Describe(ApiKey key, string keyDirectory) => key switch
    {
        { Problem: { } problem } => "쓸 수 없음. " + problem,
        { Source: KeySource.EnvironmentVariable } => $"있음 (환경 변수 {ApiKeys.VariableName(key.Api)})",
        { Source: KeySource.KeyFile } => $"있음 (키 파일 '{Path.Combine(keyDirectory, ApiKeys.FileName(key.Api))}')",
        _ => $"없음. 환경 변수 {ApiKeys.VariableName(key.Api)}나 키 파일 '{Path.Combine(keyDirectory, ApiKeys.FileName(key.Api))}'에 두십시오."
    };

    private sealed class Options
    {
        public string? Dir { get; private init; }
        public string? Config { get; private init; }

        public static Options Parse(string[] args)
        {
            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            for (var i = 0; i < args.Length; i++)
            {
                var name = args[i];
                if (!name.StartsWith("--", StringComparison.Ordinal) || name.Length == 2)
                {
                    // Not echoed: a key pasted here by mistake must not reach the screen (it is also masked).
                    throw new ResearchUsageException("옵션은 --이름 값 꼴입니다. 키는 명령줄로 받지 않습니다 (환경 변수나 키 파일).");
                }

                if (i + 1 >= args.Length)
                {
                    throw new ResearchUsageException($"{name} 에 값이 없습니다.");
                }

                var key = name[2..];
                if (key is not ("dir" or "config"))
                {
                    throw new ResearchUsageException($"모르는 옵션: {name}. 키는 명령줄로 받지 않습니다 (환경 변수나 키 파일).");
                }

                if (!values.TryAdd(key, args[++i]))
                {
                    throw new ResearchUsageException($"{name} 가 두 번 나왔습니다.");
                }
            }

            return new Options { Dir = values.GetValueOrDefault("dir"), Config = values.GetValueOrDefault("config") };
        }
    }
}
