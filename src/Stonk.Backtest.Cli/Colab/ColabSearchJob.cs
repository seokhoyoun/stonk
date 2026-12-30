using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Stonk.Backtest.Cli.Colab;

/// <summary>Settings of one <c>colab search</c> run.</summary>
public sealed record ColabSearchOptions
{
    public required string ToolVersion { get; init; }

    public TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(60);

    public TimeSpan CheckpointEvery { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>How many times a runtime that disappeared is replaced by a new one (which resumes from the copied checkpoint).</summary>
    public int MaxReplacements { get; init; } = 2;

    public bool KeepRuntime { get; init; }

    /// <summary>How long the stop on Ctrl+C waits for the search to write its checkpoint and end.</summary>
    public int StopWaitSeconds { get; init; } = 90;

    public int MaxLogLinesPerPoll { get; init; } = 40;
}

/// <summary>Writes the driver's own lines: to the console and to <c>colab-driver.log</c> in the local output folder.</summary>
public sealed class ColabLog(TextWriter output, TimeProvider time, string? file)
{
    /// <summary>A measured event: <c>[colab 2026-12-20T01:02:03Z] event key=value …</c> (easy to grep and paste).</summary>
    public void Event(string name, params (string Key, object? Value)[] fields)
    {
        var line = new StringBuilder();
        line.Append("[colab ").Append(time.GetUtcNow().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture)).Append("] ").Append(name);
        foreach (var (key, value) in fields)
        {
            line.Append(' ').Append(key).Append('=').Append(Format(value));
        }

        Write(line.ToString());
    }

    public void Note(string text) => Write("[colab] " + text);

    /// <summary>A line of the search's own output, as is.</summary>
    public void Search(string text) => Write("  | " + text);

    private void Write(string line)
    {
        output.WriteLine(line);
        if (file is not null)
        {
            try
            {
                File.AppendAllText(file, line + Environment.NewLine);
            }
            catch (IOException)
            {
                // the console has it
            }
        }
    }

    private static string Format(object? value) => value switch
    {
        null => "-",
        double d => d.ToString("0.###", CultureInfo.InvariantCulture),
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString()!.Contains(' ', StringComparison.Ordinal) ? "\"" + value + "\"" : value.ToString()!
    };
}

/// <summary>
/// One search on one Colab runtime (docs/colab-api.md): find or create the single CPU high-RAM runtime, put the
/// release on it, send the inputs, start the search in the background, look at it with short calls, copy the
/// checkpoint home now and then, fetch the results as files, and delete the runtime, also on failure and Ctrl+C.
/// A runtime that disappears is replaced and the search resumes from the copied checkpoint.
/// </summary>
public sealed class ColabSearchJob
{
    public const string SessionId = "stonk-research";
    public const string CheckpointFile = "search-checkpoint.json";
    public const string LedgerFile = "search-ledger.json";
    public const string GateReportFile = "gate/gate-report.md";
    public const string GateJsonFile = "gate/gate.json";

    public static readonly IReadOnlyList<string> ResultFiles =
    [
        "search-report.txt", "search-ranking.json", "recipe.json", "daily.csv", CheckpointFile, LedgerFile,
        GateReportFile, GateJsonFile
    ];

    private readonly ColabApi _api;
    private readonly CodeRunner _runner;
    private readonly Func<RuntimeInfo, IRuntimeFileTransfer> _files;
    private readonly ColabLog _log;
    private readonly TimeProvider _time;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly RemoteLayout _layout = new();

    public ColabSearchJob(
        ColabApi api,
        CodeRunner runner,
        Func<RuntimeInfo, IRuntimeFileTransfer> files,
        ColabLog log,
        TimeProvider time,
        Func<TimeSpan, CancellationToken, Task> delay)
    {
        _api = api;
        _runner = runner;
        _files = files;
        _log = log;
        _time = time;
        _delay = delay;
    }

    /// <summary>Picks the runtime to use. Never makes a second one: with another runtime around it stops.</summary>
    public static RuntimeInfo? ChooseExisting(IReadOnlyList<RuntimeInfo> runtimes)
    {
        if (runtimes.Count > 1)
        {
            throw new InvalidOperationException(
                $"Colab 런타임이 {runtimes.Count}개 있습니다 ({string.Join(", ", runtimes.Select(r => r.Name + " " + r.Spec))}). " +
                "런타임은 하나만 씁니다: 'stonk-research colab delete --runtime <이름>'으로 정리한 뒤 다시 하십시오.");
        }

        if (runtimes.Count == 1 && runtimes[0].Spec is { IsCpuHighMem: false } other)
        {
            throw new InvalidOperationException(
                $"CPU 고용량 RAM이 아닌 런타임 {runtimes[0].Name} ({other})이 있습니다. 둘째 런타임은 만들지 않습니다: " +
                "'stonk-research colab delete --runtime <이름>'으로 지운 뒤 다시 하십시오.");
        }

        return runtimes.Count == 1 ? runtimes[0] : null;
    }

    /// <summary>The job id: the same inputs, options and tool version are the same job (a rerun attaches to it).</summary>
    public static string JobId(string packSha256, IReadOnlyList<string> remoteArgs, string toolVersion)
    {
        var text = packSha256 + "\n" + toolVersion + "\n" + string.Join("\n", remoteArgs);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..16];
    }

    /// <summary>Seconds of each part, for the <c>timing</c> line (docs/colab-api.md "기록").</summary>
    private sealed class Timing
    {
        public double Upload;
        public double Drive;
        public double Search;
        public double Results;
    }

    /// <param name="delivery">
    /// How the inputs travel, made with a fresh temporary folder it may use (removed at the end). Null: one pack over
    /// the runtime's HTTP address (<c>--inputs upload</c>).
    /// </param>
    public async Task<int> RunAsync(
        SearchInputs inputs,
        ColabSearchOptions options,
        CancellationToken cancellationToken,
        Func<string, IInputDelivery>? delivery = null)
    {
        var localOut = inputs.Out;
        Directory.CreateDirectory(localOut);
        var remoteArgs = inputs.RemoteArgs(_layout);
        var total = Stopwatch.StartNew();
        var timing = new Timing();

        var packDir = Path.Combine(Path.GetTempPath(), "stonk-colab-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(packDir);
        try
        {
            var send = delivery?.Invoke(packDir) ?? new PackDelivery(inputs, Path.Combine(packDir, "input.tar.gz"), _log, _layout);
            var inputSha = await send.PrepareAsync(cancellationToken).ConfigureAwait(false);
            timing.Upload += send.PrepareSeconds;
            var job = JobId(inputSha, remoteArgs, options.ToolVersion);
            _log.Event("job", ("id", job), ("tool", options.ToolVersion), ("args", string.Join(' ', remoteArgs)));

            for (var round = 0; ; round++)
            {
                int? outcome;
                try
                {
                    outcome = await RunOnOneRuntimeAsync(inputs, options, send, inputSha, job, remoteArgs, localOut, timing, cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    _log.Event("timing", ("upload", timing.Upload), ("drive", timing.Drive), ("search", timing.Search),
                        ("results", timing.Results), ("total", total.Elapsed.TotalSeconds));
                }

                if (outcome is { } exit)
                {
                    return exit;
                }

                if (round >= options.MaxReplacements)
                {
                    _log.Note($"런타임이 {round + 1}번 없어져 멈춥니다. 같은 명령을 다시 돌리면 {Path.Combine(localOut, CheckpointFile)}에서 이어 합니다.");
                    return 1;
                }

                _log.Note("런타임이 없어졌습니다. 새 런타임을 만들고 받아 둔 체크포인트로 이어 합니다.");
            }
        }
        finally
        {
            try
            {
                Directory.Delete(packDir, recursive: true);
            }
            catch (IOException)
            {
                // a temporary folder
            }
        }
    }

    /// <summary>One runtime's part. Null: the runtime disappeared (try a new one); otherwise the exit code.</summary>
    private async Task<int?> RunOnOneRuntimeAsync(
        SearchInputs inputs,
        ColabSearchOptions options,
        IInputDelivery send,
        string inputSha,
        string job,
        IReadOnlyList<string> remoteArgs,
        string localOut,
        Timing timing,
        CancellationToken cancellationToken)
    {
        var runtimeWatch = Stopwatch.StartNew();
        Acquired? runtime = null;
        var ours = false; // true once the runtime is ours to delete (made by us, or running our job)
        var started = false;
        try
        {
            runtime = await AcquireRuntimeAsync(cancellationToken).ConfigureAwait(false);
            ours = runtime.Created;
            var info = runtime.Info;
            var session = info.Name + "/sessions/" + SessionId;
            var files = _files(info);

            var watch = Stopwatch.StartNew();
            var machine = (await _runner.RunAsync(session, RemoteScripts.Install(options.ToolVersion, _layout), cancellationToken).ConfigureAwait(false)).Payload();
            var nproc = machine.GetProperty("nproc").GetInt32();
            _log.Event("install", ("seconds", watch.Elapsed.TotalSeconds), ("downloaded", machine.GetProperty("downloaded").GetBoolean()),
                ("version", machine.GetProperty("version").GetString()), ("nproc", nproc),
                ("affinity", machine.GetProperty("affinity").GetInt32()), ("memGB", machine.GetProperty("memBytes").GetInt64() / 1e9));
            if (machine.GetProperty("versionExit").GetInt32() != 0)
            {
                throw new InvalidOperationException("런타임에서 stonk-research --version이 실패했습니다.");
            }

            if (nproc < SearchInputs.ColabThreads)
            {
                _log.Note($"이 런타임의 CPU는 {nproc}개입니다 (8개가 아님). 결과는 같고 느릴 뿐입니다. 보고해 주십시오.");
            }

            var state = (await _runner.RunAsync(session, RemoteScripts.State(_layout), cancellationToken).ConfigureAwait(false)).Payload();
            var remoteJob = TextOrNull(state, "job");
            var remoteState = state.GetProperty("state").GetString();
            if (remoteState == "running" && remoteJob != job)
            {
                throw new ForeignJobException(
                    $"런타임 {info.Name}에서 다른 탐색(job {remoteJob})이 돌고 있습니다. 건드리지 않고 멈춥니다. " +
                    "그 탐색을 띄운 명령을 다시 돌려 이어 보거나, 버릴 것이면 'stonk-research colab delete --runtime " + info.Name + "'.");
            }

            ours = true;
            if (remoteState == "running")
            {
                _log.Event("attach", ("runtime", info.Name), ("job", job));
            }
            else if (remoteState == "exited" && remoteJob == job)
            {
                _log.Event("already-finished", ("runtime", info.Name), ("job", job));
            }
            else
            {
                if (TextOrNull(state, "inputSha256") != inputSha)
                {
                    var (upload, drive) = await send.DeliverAsync(session, _runner, files, cancellationToken).ConfigureAwait(false);
                    timing.Upload += upload;
                    timing.Drive += drive;
                }
                else
                {
                    _log.Event("upload-skipped", ("reason", "runtime already has these inputs"));
                }

                if (remoteJob == job && state.TryGetProperty("hasCheckpoint", out var has) && has.ValueKind == JsonValueKind.True)
                {
                    // The same search ran here before: the runtime's checkpoint is at least as new as the copy at home.
                    _log.Event("resume-from-runtime", ("job", job));
                }
                else
                {
                    await _runner.RunAsync(session, RemoteScripts.ClearOut([CheckpointFile, LedgerFile, GateReportFile, GateJsonFile], _layout), cancellationToken).ConfigureAwait(false);
                    await SendCheckpointAsync(files, localOut, cancellationToken).ConfigureAwait(false);
                }

                var start = (await _runner.RunAsync(session, RemoteScripts.Start(job, machine.GetProperty("exe").GetString()!, remoteArgs.ToList(), _layout), cancellationToken)
                    .ConfigureAwait(false)).Payload();
                _log.Event("start", ("job", job), ("pid", start.TryGetProperty("pid", out var pid) ? pid.GetRawText() : null));
            }

            started = true;
            var searchWatch = Stopwatch.StartNew();
            var exit = await WatchAsync(session, files, localOut, options, cancellationToken).ConfigureAwait(false);
            timing.Search += searchWatch.Elapsed.TotalSeconds;
            var resultsWatch = Stopwatch.StartNew();
            await FetchResultsAsync(session, files, localOut, cancellationToken).ConfigureAwait(false);
            timing.Results += resultsWatch.Elapsed.TotalSeconds;
            _log.Event("search-exit", ("code", exit), ("searchSeconds", searchWatch.Elapsed.TotalSeconds), ("resultsSeconds", resultsWatch.Elapsed.TotalSeconds));
            return exit;
        }
        catch (ColabApiException ex) when (ex.Status == ColabStatus.NotFound && runtime is not null && started && !cancellationToken.IsCancellationRequested)
        {
            _log.Event("runtime-lost", ("runtime", runtime.Info.Name), ("error", ColabApiException.Shorten(ex.Message)));
            return null;
        }
        catch (ForeignJobException ex)
        {
            _log.Note(ex.Message);
            ours = false;
            return 1;
        }
        catch (Exception ex) when (runtime is not null && ours)
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromMinutes(4));
            if (cancellationToken.IsCancellationRequested)
            {
                _log.Note("Ctrl+C: 탐색을 멈추고 체크포인트를 받은 뒤 런타임을 지웁니다.");
            }
            else
            {
                _log.Note("실패: " + ex.Message + " — 체크포인트를 받고 런타임을 지웁니다.");
            }

            if (started)
            {
                await SaveWhatWeCanAsync(runtime.Info, options, localOut, cleanup.Token).ConfigureAwait(false);
            }

            throw;
        }
        finally
        {
            if (runtime is not null && ours)
            {
                if (options.KeepRuntime)
                {
                    _log.Note($"--keep-runtime: 런타임 {runtime.Info.Name}을 남깁니다. 다 쓰면 'stonk-research colab delete --runtime {runtime.Info.Name}'.");
                }
                else
                {
                    using var cleanup = new CancellationTokenSource(TimeSpan.FromMinutes(2));
                    try
                    {
                        await _api.DeleteRuntimeAsync(runtime.Info.Name, cleanup.Token).ConfigureAwait(false);
                        _log.Event("runtime-deleted", ("runtime", runtime.Info.Name), ("minutes", runtimeWatch.Elapsed.TotalMinutes));
                    }
                    catch (Exception ex)
                    {
                        _log.Note($"런타임 {runtime.Info.Name}을 지우지 못했습니다 ({Retry.Describe(ex)}). 'stonk-research colab delete --runtime {runtime.Info.Name}'으로 지우십시오 (켜 둔 만큼 유닛이 듭니다).");
                    }
                }
            }
        }
    }

    private sealed record Acquired(RuntimeInfo Info, bool Created);

    private async Task<Acquired> AcquireRuntimeAsync(CancellationToken cancellationToken)
    {
        var existing = ChooseExisting(await _api.ListRuntimesAsync(cancellationToken).ConfigureAwait(false));
        if (existing is not null)
        {
            _log.Event("runtime-reuse", ("runtime", existing.Name), ("spec", existing.Spec?.ToString()));
            return new Acquired(existing, Created: false);
        }

        var specs = await _api.ListRuntimeSpecsAsync(cancellationToken).ConfigureAwait(false);
        var spec = specs.FirstOrDefault(s => s.Spec.IsCpuHighMem && s.Eligible).Spec
            ?? throw new InvalidOperationException(
                "이 계정은 CPU 고용량 RAM 런타임을 쓸 수 없습니다 (list_runtime_specs). Colab 유료 등급과 컴퓨팅 유닛 잔액을 확인하십시오: " +
                "'stonk-research colab status'.");
        var watch = Stopwatch.StartNew();
        RuntimeInfo created;
        try
        {
            created = await _api.CreateRuntimeAsync(spec, cancellationToken).ConfigureAwait(false);
        }
        catch (ColabApiException ex) when (ex.Status == ColabStatus.FailedPrecondition)
        {
            throw new InvalidOperationException("Colab이 지금 런타임을 주지 않습니다 (FAILED_PRECONDITION: 용량, 사용 한도, 켜진 런타임 수). 나중에 다시 하십시오. " + ex.Message);
        }

        _log.Event("runtime-created", ("runtime", created.Name), ("spec", spec.ToString()), ("seconds", watch.Elapsed.TotalSeconds));
        return new Acquired(created, Created: true);
    }

    /// <summary>Puts the local checkpoint and ledger in the runtime's output folder, so the search resumes and counts N.</summary>
    private async Task SendCheckpointAsync(IRuntimeFileTransfer files, string localOut, CancellationToken cancellationToken)
    {
        foreach (var name in new[] { CheckpointFile, LedgerFile })
        {
            var local = Path.Combine(localOut, name);
            if (!File.Exists(local))
            {
                continue;
            }

            var watch = Stopwatch.StartNew();
            await files.UploadAsync(local, _layout.OutDir + "/" + name, cancellationToken).ConfigureAwait(false);
            _log.Event("resume-upload", ("file", name), ("mb", new FileInfo(local).Length / 1e6), ("seconds", watch.Elapsed.TotalSeconds));
        }
    }

    private async Task<int> WatchAsync(string session, IRuntimeFileTransfer files, string localOut, ColabSearchOptions options, CancellationToken cancellationToken)
    {
        var printed = 0;
        double? copiedMtime = null;
        var lastCopy = DateTimeOffset.MinValue;
        while (true)
        {
            var poll = (await _runner.RunAsync(session, RemoteScripts.Poll(printed, options.MaxLogLinesPerPoll, _layout), cancellationToken).ConfigureAwait(false)).Payload();
            var first = poll.GetProperty("firstLine").GetInt32();
            if (first > printed)
            {
                _log.Note($"(탐색 출력 {first - printed}줄 건너뜀: 런타임의 run/search.log와 끝에 받는 colab-search.log에 있습니다)");
            }

            foreach (var line in poll.GetProperty("lines").EnumerateArray())
            {
                _log.Search(line.GetString() ?? "");
            }

            printed = Math.Max(printed, poll.GetProperty("lineCount").GetInt32());
            var state = poll.GetProperty("state").GetString();
            if (poll.TryGetProperty("checkpoint", out var cp) && cp.ValueKind == JsonValueKind.Object)
            {
                var mtime = cp.GetProperty("mtime").GetDouble();
                if (mtime != copiedMtime && (state != "running" || _time.GetUtcNow() - lastCopy >= options.CheckpointEvery))
                {
                    if (await CopyCheckpointAsync(files, localOut, cancellationToken).ConfigureAwait(false))
                    {
                        copiedMtime = mtime;
                        lastCopy = _time.GetUtcNow();
                    }
                }
            }

            switch (state)
            {
                case "exited":
                    return poll.TryGetProperty("exit", out var exit) && exit.ValueKind == JsonValueKind.Number ? exit.GetInt32() : 1;
                case "lost":
                    throw new InvalidOperationException("런타임의 탐색 프로세스가 끝 코드 없이 사라졌습니다 (메모리 부족 등). colab-search.log를 보십시오.");
                case "none":
                    throw new InvalidOperationException("런타임에 탐색이 없습니다 (런타임이 다시 시작된 것 같습니다).");
            }

            await _delay(options.PollInterval, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Copies the runtime's checkpoint home: to a side file, checked to be JSON, then put in place. False if it could not.</summary>
    private async Task<bool> CopyCheckpointAsync(IRuntimeFileTransfer files, string localOut, CancellationToken cancellationToken)
    {
        var target = Path.Combine(localOut, CheckpointFile);
        var incoming = target + ".incoming";
        try
        {
            var watch = Stopwatch.StartNew();
            var size = await files.DownloadAsync(_layout.OutDir + "/" + CheckpointFile, incoming, cancellationToken).ConfigureAwait(false);
            await using (var stream = File.OpenRead(incoming))
            {
                using var _ = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
            }

            File.Move(incoming, target, overwrite: true);
            _log.Event("checkpoint-copied", ("mb", size / 1e6), ("seconds", watch.Elapsed.TotalSeconds), ("to", target));
            return true;
        }
        catch (Exception ex) when (ex is JsonException or FileNotFoundException or IOException)
        {
            _log.Note($"체크포인트를 받지 못했습니다 ({ex.Message}). 다음에 다시 받습니다.");
            TryDelete(incoming);
            return false;
        }
    }

    private async Task FetchResultsAsync(string session, IRuntimeFileTransfer files, string localOut, CancellationToken cancellationToken)
    {
        var list = (await _runner.RunAsync(session, RemoteScripts.Files(ResultFiles, _layout), cancellationToken).ConfigureAwait(false)).Payload();
        foreach (var file in list.GetProperty("files").EnumerateArray())
        {
            var name = file.GetProperty("name").GetString()!;
            var want = file.GetProperty("sha256").GetString()!;
            var target = Path.Combine(localOut, name.Replace('/', Path.DirectorySeparatorChar));
            if (Path.GetDirectoryName(target) is { } parent)
            {
                Directory.CreateDirectory(parent);
            }

            var incoming = target + ".incoming";
            var watch = Stopwatch.StartNew();
            var size = await files.DownloadAsync(file.GetProperty("path").GetString()!, incoming, cancellationToken).ConfigureAwait(false);
            string got;
            await using (var stream = File.OpenRead(incoming))
            {
                got = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false));
            }

            if (got != want)
            {
                TryDelete(incoming);
                throw new IOException($"받은 {name}의 SHA-256이 런타임의 것과 다릅니다.");
            }

            File.Move(incoming, target, overwrite: true);
            _log.Event("fetched", ("file", name), ("mb", size / 1e6), ("seconds", watch.Elapsed.TotalSeconds), ("sha256", want[..12]));
        }
    }

    /// <summary>After Ctrl+C or a failure: stop the search so it writes its checkpoint, then copy it and the log home.</summary>
    private async Task SaveWhatWeCanAsync(RuntimeInfo runtime, ColabSearchOptions options, string localOut, CancellationToken cancellationToken)
    {
        try
        {
            var session = runtime.Name + "/sessions/" + SessionId;
            var files = _files(runtime);
            var stopped = (await _runner.RunAsync(session, RemoteScripts.Stop(options.StopWaitSeconds, _layout), cancellationToken).ConfigureAwait(false)).Payload();
            _log.Event("stopped", ("state", stopped.GetProperty("state").GetString()));
            await CopyCheckpointAsync(files, localOut, cancellationToken).ConfigureAwait(false);
            foreach (var (remote, local) in new[] { (_layout.OutDir + "/" + LedgerFile, LedgerFile), (_layout.LogFile, "colab-search.log") })
            {
                try
                {
                    await files.DownloadAsync(remote, Path.Combine(localOut, local), cancellationToken).ConfigureAwait(false);
                }
                catch (FileNotFoundException)
                {
                    // not written yet
                }
            }
        }
        catch (Exception ex)
        {
            _log.Note($"런타임에서 체크포인트를 받지 못했습니다 ({Retry.Describe(ex)}). 마지막으로 받아 둔 것이 {Path.Combine(localOut, CheckpointFile)}에 있습니다.");
        }
    }

    private static string? TextOrNull(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
            // a side file
        }
    }

    private sealed class ForeignJobException(string message) : Exception(message);
}

/// <summary>File moves to and from a runtime (the real one is <see cref="RuntimeFiles"/>).</summary>
public interface IRuntimeFileTransfer
{
    Task<int> UploadAsync(string localPath, string remotePath, CancellationToken cancellationToken);

    /// <summary>Writes a few bytes to a runtime file in one request (the Drive token: never put on the PC's disk).</summary>
    Task UploadBytesAsync(ReadOnlyMemory<byte> bytes, string remotePath, CancellationToken cancellationToken);

    Task<long> DownloadAsync(string remotePath, string localPath, CancellationToken cancellationToken);
}
