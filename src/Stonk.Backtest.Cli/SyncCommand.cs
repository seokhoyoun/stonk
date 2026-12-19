using System.ComponentModel;
using System.Diagnostics;

namespace Stonk.Backtest.Cli;

/// <summary>
/// <c>sync</c>: <c>rclone copy &lt;remote&gt;:&lt;folder&gt;/daily &lt;archives&gt; --include "stonk-day-*.tar.gz"</c>,
/// <c>rclone copy &lt;remote&gt;:&lt;folder&gt;/extra &lt;archives&gt;/extra --include "stonk-extra-*"</c> (the server's extra
/// minute bars and its status file, docs/magic-formula-history.md section 7), then <c>import-days</c>, in one step
/// (docs/data-sync.md). The extra archives are checked against the data.go.kr closes of the <c>mfHistory</c> folder. The remote name, folder and paths
/// come from options or the config file; none is built in. rclone is started directly, with its
/// arguments as a list (no shell), so the same code runs on Windows and Linux.
/// </summary>
public static class SyncCommand
{
    public const int ExitRcloneMissing = 3;

    public const string DayArchivePattern = "stonk-day-*.tar.gz";

    /// <summary>The extra archives and the server's status file (<c>stonk-extra-status.json</c>).</summary>
    public const string ExtraPattern = "stonk-extra-*";

    /// <summary>rclone's exit code for "directory not found": the server has not uploaded any extra archive yet.</summary>
    private const int RcloneDirectoryNotFound = 3;

    public static async Task<int> RunAsync(
        string[] args,
        TextWriter output,
        TextWriter error,
        ResearchEnvironment environment,
        CancellationToken cancellationToken)
    {
        var options = SyncOptions.Parse(args);
        var configPath = options.Config ?? environment.DefaultConfigPath ?? ResearchConfig.DefaultPath();
        var config = ResearchConfig.Load(configPath, mustExist: options.Config is not null);

        var archives = Pick(options.Archives, config.Archives);
        var data = Pick(options.Data, config.Data);
        var remote = Pick(options.Remote, config.Remote);
        var folder = (Pick(options.Folder, config.Folder) ?? ResearchConfig.DefaultFolder).Trim('/', '\\');
        var rclone = Pick(options.Rclone, config.Rclone) ?? environment.DefaultRcloneProgram ?? "rclone";

        var missing = new List<string>();
        if (archives is null)
        {
            missing.Add("--archives (받은 묶음 폴더)");
        }

        if (data is null)
        {
            missing.Add("--data (시세 폴더)");
        }

        if (remote is null && !options.NoDownload)
        {
            missing.Add("--remote (rclone에서 만든 원격 이름)");
        }

        if (missing.Count > 0)
        {
            throw new ResearchUsageException(
                "다음이 필요합니다: " + string.Join(", ", missing) + $". 옵션으로 주거나 설정 파일 '{configPath}'에 적으십시오. " +
                "설정 파일 예: {\"remote\": \"<rclone 원격 이름>\", \"archives\": \"<묶음 폴더>\", \"data\": \"<시세 폴더>\"}");
        }

        if (!options.NoDownload)
        {
            if (remote!.Contains(':') || remote.StartsWith('-') || remote.Length == 0 || folder.StartsWith('-'))
            {
                throw new ResearchUsageException("--remote 는 rclone 원격 이름만 (':' 없이), --folder 는 그 안의 폴더입니다.");
            }

            Directory.CreateDirectory(archives!);
            var source = $"{remote}:{folder}/daily";
            output.WriteLine($"받기: rclone copy {source} {archives} (stonk-day-*.tar.gz)");
            var download = await RunRcloneAsync(
                rclone,
                ["copy", source, archives!, "--include", DayArchivePattern],
                output,
                error,
                cancellationToken).ConfigureAwait(false);
            if (download == RcloneMissing)
            {
                error.WriteLine($"실패: rclone을 실행할 수 없습니다 ('{rclone}'). rclone을 설치하고 PATH에 두거나 --rclone <경로> 로 알려 주십시오 (docs/data-sync.md).");
                error.WriteLine("이미 받아 둔 묶음만 가져오려면: --no-download");
                return ExitRcloneMissing;
            }

            if (download != 0)
            {
                error.WriteLine($"실패: rclone이 끝 코드 {download}로 끝났습니다. 위 메시지를 보십시오. 받기가 끝나지 않아 가져오기는 하지 않았습니다.");
                return BacktestCommandLine.ExitFailed;
            }

            var extraSource = $"{remote}:{folder}/extra";
            var extraDestination = Path.Combine(archives!, Stonk.Backtest.Data.DailyArchiveImporter.ExtraFolder);
            Directory.CreateDirectory(extraDestination);
            output.WriteLine($"받기: rclone copy {extraSource} {extraDestination} ({ExtraPattern})");
            var extra = await RunRcloneAsync(
                rclone,
                ["copy", extraSource, extraDestination, "--include", ExtraPattern],
                output,
                error,
                cancellationToken).ConfigureAwait(false);
            if (extra == RcloneDirectoryNotFound)
            {
                output.WriteLine("  원격에 extra/ 가 아직 없습니다 (서버가 빠진 분봉을 받아 올린 적이 없음). 하루 묶음만 가져옵니다.");
            }
            else if (extra != 0)
            {
                error.WriteLine($"실패: rclone이 extra/ 를 받다가 끝 코드 {extra}로 끝났습니다. 위 메시지를 보십시오. 가져오기는 하지 않았습니다.");
                return BacktestCommandLine.ExitFailed;
            }
        }

        if (!Directory.Exists(archives))
        {
            throw new ResearchUsageException($"묶음 폴더 '{archives}'가 없습니다.");
        }

        // The extra archives are added only after their closes match data.go.kr's (mf-history step 2).
        Stonk.Backtest.Data.ExtraCloseLookup? closes = null;
        var mfHistory = Pick(options.MfHistory, config.MfHistory);
        if (mfHistory is not null && Directory.Exists(mfHistory))
        {
            closes = new MfHistory.DataGoCloses(new MfHistory.MfHistoryStore(mfHistory, new MfHistory.SecretRedactor([]))).Lookup;
        }

        output.WriteLine("가져오기: import-days");
        try
        {
            return BacktestCommandLine.ImportDays(archives!, data!, closes, output);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Stonk.Core.MarketData.MinuteBarFormatException)
        {
            error.WriteLine("실패: " + ex.Message);
            return BacktestCommandLine.ExitFailed;
        }
    }

    private static string? Pick(string? option, string? config)
    {
        var value = !string.IsNullOrWhiteSpace(option) ? option : config;
        return string.IsNullOrWhiteSpace(value) ? null : ResearchConfig.ExpandHome(value);
    }

    internal const int RcloneMissing = int.MinValue;

    /// <summary>Runs rclone and passes its output through. Returns its exit code, or <see cref="RcloneMissing"/> if it cannot start.</summary>
    internal static async Task<int> RunRcloneAsync(
        string program,
        string[] arguments,
        TextWriter output,
        TextWriter error,
        CancellationToken cancellationToken)
    {
        var info = new ProcessStartInfo(program)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true, // closed at once: rclone must never wait for a person here
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }

        Process process;
        try
        {
            process = Process.Start(info) ?? throw new Win32Exception("could not start");
        }
        catch (Exception ex) when (ex is Win32Exception or FileNotFoundException or DirectoryNotFoundException)
        {
            return RcloneMissing;
        }

        using (process)
        {
            process.StandardInput.Close();
            var stdout = PumpAsync(process.StandardOutput, output);
            var stderr = PumpAsync(process.StandardError, error);
            try
            {
                await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException)
                {
                }

                throw;
            }

            await Task.WhenAll(stdout, stderr).ConfigureAwait(false);
            return process.ExitCode;
        }
    }

    private static async Task PumpAsync(StreamReader reader, TextWriter writer)
    {
        string? line;
        while ((line = await reader.ReadLineAsync().ConfigureAwait(false)) is not null)
        {
            lock (writer)
            {
                writer.WriteLine(line);
            }
        }
    }

    private sealed class SyncOptions
    {
        public string? Remote { get; private init; }
        public string? Folder { get; private init; }
        public string? Archives { get; private init; }
        public string? Data { get; private init; }
        public string? Config { get; private init; }
        public string? Rclone { get; private init; }
        public string? MfHistory { get; private init; }
        public bool NoDownload { get; private init; }

        public static SyncOptions Parse(string[] args)
        {
            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            var noDownload = false;
            for (var i = 0; i < args.Length; i++)
            {
                var name = args[i];
                if (name == "--no-download")
                {
                    noDownload = true;
                    continue;
                }

                if (!name.StartsWith("--", StringComparison.Ordinal) || name.Length == 2)
                {
                    throw new ResearchUsageException($"'{name}'은(는) 옵션이 아닙니다. 옵션은 --이름 값 꼴입니다.");
                }

                if (i + 1 >= args.Length)
                {
                    throw new ResearchUsageException($"{name} 에 값이 없습니다.");
                }

                var key = name[2..];
                if (key is not ("remote" or "folder" or "archives" or "data" or "config" or "rclone" or "mf-history"))
                {
                    throw new ResearchUsageException($"모르는 옵션: {name}");
                }

                if (!values.TryAdd(key, args[++i]))
                {
                    throw new ResearchUsageException($"{name} 가 두 번 나왔습니다.");
                }
            }

            return new SyncOptions
            {
                Remote = values.GetValueOrDefault("remote"),
                Folder = values.GetValueOrDefault("folder"),
                Archives = values.GetValueOrDefault("archives"),
                Data = values.GetValueOrDefault("data"),
                Config = values.GetValueOrDefault("config"),
                Rclone = values.GetValueOrDefault("rclone"),
                MfHistory = values.GetValueOrDefault("mf-history"),
                NoDownload = noDownload
            };
        }
    }
}
