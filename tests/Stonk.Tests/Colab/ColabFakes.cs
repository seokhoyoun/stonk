using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Stonk.Backtest.Cli.Colab;

namespace Stonk.Tests.Colab;

/// <summary>The parameters a snippet carries (its <c>P = json.loads("…")</c> line).</summary>
internal static class SnippetParameters
{
    public static JsonElement Read(string code)
    {
        const string prefix = "P = json.loads(";
        var line = code.Split('\n').Single(l => l.StartsWith(prefix, StringComparison.Ordinal));
        var literal = line[prefix.Length..^1];
        var json = JsonSerializer.Deserialize<string>(literal)!;
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }
}

/// <summary>A runtime's files, kept in memory.</summary>
internal sealed class FakeTransfer : IRuntimeFileTransfer
{
    public Dictionary<string, byte[]> Files { get; } = new(StringComparer.Ordinal);

    public List<string> Uploads { get; } = [];

    public List<string> Downloads { get; } = [];

    public Task<int> UploadAsync(string localPath, string remotePath, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Files[remotePath] = File.ReadAllBytes(localPath);
        Uploads.Add(remotePath);
        return Task.FromResult(1);
    }

    public Task UploadBytesAsync(ReadOnlyMemory<byte> bytes, string remotePath, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Files[remotePath] = bytes.ToArray();
        Uploads.Add(remotePath);
        return Task.CompletedTask;
    }

    public Task<long> DownloadAsync(string remotePath, string localPath, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!Files.TryGetValue(remotePath, out var bytes))
        {
            throw new FileNotFoundException("missing " + remotePath);
        }

        Downloads.Add(remotePath);
        File.WriteAllBytes(localPath, bytes);
        return Task.FromResult((long)bytes.Length);
    }
}

/// <summary>
/// The Colab MCP server and one runtime's background search, faked: it answers each driver snippet by its step name
/// the way the real snippet would, and counts what was asked.
/// </summary>
internal sealed class FakeColab : IColabTools
{
    private readonly RemoteLayout _layout = new();
    private int _nextRuntime = 1;

    public List<(string Name, RuntimeSpec Spec)> Runtimes { get; } = [];

    public Dictionary<string, FakeTransfer> Disks { get; } = new(StringComparer.Ordinal);

    public List<string> Calls { get; } = [];

    public List<string> ExecutionIds { get; } = [];

    public List<string> Created { get; } = [];

    public List<string> Deleted { get; } = [];

    public bool CpuHighMemEligible { get; set; } = true;

    /// <summary>How many polls see the search running before it exits.</summary>
    public int PollsBeforeExit { get; set; } = 2;

    public int ExitCode { get; set; }

    /// <summary>Runs before each execute_code with its step name; may throw to fake a failure.</summary>
    public Action<string>? BeforeExecute { get; set; }

    public JsonArray? StartedArgs { get; private set; }

    public string? RunningJob { get; set; }

    public string RunState { get; set; } = "none";

    public string? InputSha { get; set; }

    /// <summary>The fake Drive behind the runtime's Drive API: a file's bytes by its ID.</summary>
    public Func<string, byte[]>? DriveFile { get; set; }

    /// <summary>The Drive tokens the runtime read (each from the token file, which it removed).</summary>
    public List<string> DriveTokens { get; } = [];

    /// <summary>Makes drive-assemble find a file that differs from the PC's.</summary>
    public bool AssembleFindsDifference { get; set; }

    private int _polls;

    public FakeTransfer Disk(string runtime)
    {
        if (!Disks.TryGetValue(runtime, out var disk))
        {
            disk = new FakeTransfer();
            Disks[runtime] = disk;
        }

        return disk;
    }

    public string AddRuntime(RuntimeSpec spec)
    {
        var name = "runtimes/r" + _nextRuntime++;
        Runtimes.Add((name, spec));
        Disk(name);
        return name;
    }

    public Task<JsonElement> CallToolAsync(string name, JsonObject arguments, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Calls.Add(name);
        JsonNode result = name switch
        {
            "list_runtimes" => new JsonObject
            {
                ["runtimes"] = new JsonArray(Runtimes.Select(r => (JsonNode)RuntimeJson(r.Name, r.Spec)).ToArray())
            },
            "list_runtime_specs" => new JsonObject
            {
                ["runtimeSpecs"] = new JsonArray(
                    new JsonObject { ["key"] = new RuntimeSpec("VARIANT_GPU", "T4", "SHAPE_STANDARD").ToJson(), ["eligible"] = true },
                    new JsonObject { ["key"] = new RuntimeSpec("VARIANT_CPU", "NONE", "SHAPE_HIGHMEM").ToJson(), ["eligible"] = CpuHighMemEligible })
            },
            "create_runtime" => Create(arguments),
            "get_runtime" => RuntimeJson(arguments["name"]!.GetValue<string>(), Runtimes.Single(r => r.Name == arguments["name"]!.GetValue<string>()).Spec),
            "delete_runtime" => Delete(arguments["name"]!.GetValue<string>()),
            "execute_code" => Execute(arguments),
            _ => throw new InvalidOperationException("unexpected tool " + name)
        };
        using var document = JsonDocument.Parse(result.ToJsonString());
        return Task.FromResult(document.RootElement.Clone());
    }

    private JsonObject Create(JsonObject arguments)
    {
        var spec = RuntimeSpec.FromJson(JsonDocument.Parse(arguments["runtime"]!["runtimeSpec"]!.ToJsonString()).RootElement)!;
        var name = AddRuntime(spec);
        Created.Add(name);
        RunState = "none";
        RunningJob = null;
        InputSha = null;
        _polls = 0;
        return RuntimeJson(name, spec);
    }

    private JsonObject Delete(string name)
    {
        Deleted.Add(name);
        Runtimes.RemoveAll(r => r.Name == name);
        return new JsonObject();
    }

    private static JsonObject RuntimeJson(string name, RuntimeSpec spec) => new()
    {
        ["name"] = name,
        ["runtimeSpec"] = spec.ToJson(),
        ["connectionInfo"] = new JsonObject { ["url"] = "https://fake/" + name, ["token"] = "proxy-token", ["expireTime"] = "2030-01-01T00:00:00Z" }
    };

    private JsonObject Execute(JsonObject arguments)
    {
        var code = arguments["code"]!.GetValue<string>();
        var session = arguments["session"]!.GetValue<string>();
        ExecutionIds.Add(arguments["executionId"]!.GetValue<string>());
        var step = CodeRunner.StepName(code);
        Calls.Add("execute_code:" + step);
        BeforeExecute?.Invoke(step);
        var runtime = session[..session.IndexOf("/sessions/", StringComparison.Ordinal)];
        if (Runtimes.All(r => r.Name != runtime))
        {
            throw new ColabApiException(ColabStatus.NotFound, "NOT_FOUND: runtime " + runtime);
        }

        var disk = Disk(runtime);
        var p = SnippetParameters.Read(code);
        JsonObject answer = step switch
        {
            "install" => new JsonObject
            {
                ["exe"] = "/content/stonk/tool/x/stonk-research",
                ["version"] = p.GetProperty("version").GetString(),
                ["versionExit"] = 0,
                ["downloaded"] = true,
                ["nproc"] = 8,
                ["affinity"] = 8,
                ["memBytes"] = 54_000_000_000L,
                ["seconds"] = 3.2
            },
            "state" => new JsonObject
            {
                ["job"] = RunningJob,
                ["state"] = RunState,
                ["exit"] = RunState == "exited" ? ExitCode : null,
                ["inputSha256"] = InputSha,
                ["hasCheckpoint"] = disk.Files.ContainsKey(_layout.OutDir + "/search-checkpoint.json")
            },
            "extract" => Extract(disk, p),
            "clear-out" => ClearOut(disk, p),
            "start" => Start(disk, p),
            "poll" => Poll(disk),
            "stop" => Stop(disk),
            "files" => Files(disk, p),
            "drive-fetch" => DriveFetch(disk, p),
            "drive-assemble" => DriveAssemble(p),
            _ => throw new InvalidOperationException("unexpected step " + step)
        };
        return new JsonObject
        {
            ["executionId"] = arguments["executionId"]!.GetValue<string>(),
            ["session"] = session,
            ["stdout"] = "noise\n" + ExecuteResult.Marker + answer.ToJsonString() + "\n",
            ["stderr"] = ""
        };
    }

    private JsonObject Extract(FakeTransfer disk, JsonElement p)
    {
        var bytes = disk.Files[_layout.UploadFile];
        var sha = Convert.ToHexStringLower(SHA256.HashData(bytes));
        if (sha != p.GetProperty("sha256").GetString())
        {
            return new JsonObject { ["ok"] = false, ["sha256"] = sha };
        }

        InputSha = sha;
        disk.Files.Remove(_layout.UploadFile);
        return new JsonObject { ["ok"] = true, ["seconds"] = 0.5 };
    }

    private JsonObject DriveFetch(FakeTransfer disk, JsonElement p)
    {
        var tokenFile = p.GetProperty("tokenFile").GetString()!;
        if (!disk.Files.Remove(tokenFile, out var token))
        {
            throw new InvalidOperationException("no token file");
        }

        DriveTokens.Add(Encoding.UTF8.GetString(token));
        long bytes = 0;
        var fetched = 0;
        foreach (var item in p.GetProperty("items").EnumerateArray())
        {
            var cache = p.GetProperty("cacheDir").GetString() + "/" + item.GetProperty("cache").GetString();
            if (disk.Files.ContainsKey(cache))
            {
                continue;
            }

            var content = DriveFile!(item.GetProperty("id").GetString()!);
            var sha = item.GetProperty("sha256");
            if (content.Length != item.GetProperty("size").GetInt64() ||
                (sha.ValueKind == JsonValueKind.String && sha.GetString() != Convert.ToHexStringLower(SHA256.HashData(content))))
            {
                return new JsonObject(); // no marker answer: the real one raises
            }

            disk.Files[cache] = content;
            bytes += content.Length;
            fetched++;
        }

        return new JsonObject { ["bytes"] = bytes, ["fetched"] = fetched, ["remaining"] = 0, ["seconds"] = 1.5 };
    }

    private JsonObject DriveAssemble(JsonElement p)
    {
        if (AssembleFindsDifference)
        {
            return new JsonObject
            {
                ["ok"] = false, ["reason"] = "files", ["missing"] = 0, ["extra"] = 0, ["different"] = 1,
                ["examples"] = new JsonArray((JsonNode)"data/2026-01-05/005930.csv")
            };
        }

        InputSha = p.GetProperty("inputSha256").GetString();
        return new JsonObject { ["ok"] = true, ["files"] = 3, ["bytes"] = 100, ["seconds"] = 0.4 };
    }

    private static JsonObject ClearOut(FakeTransfer disk, JsonElement p)
    {
        foreach (var name in p.GetProperty("names").EnumerateArray())
        {
            disk.Files.Remove(p.GetProperty("outDir").GetString() + "/" + name.GetString());
        }

        return new JsonObject { ["removed"] = new JsonArray() };
    }

    private JsonObject Start(FakeTransfer disk, JsonElement p)
    {
        if (RunState == "running")
        {
            return new JsonObject { ["state"] = "running", ["started"] = false };
        }

        StartedArgs = JsonNode.Parse(p.GetProperty("args").GetRawText())!.AsArray();
        RunningJob = p.GetProperty("job").GetString();
        RunState = "running";
        _polls = 0;
        // A resumed search keeps the checkpoint it was given; a new one writes its own.
        disk.Files.TryAdd(_layout.OutDir + "/search-checkpoint.json", Encoding.UTF8.GetBytes("{\"gen\":0}"));
        return new JsonObject { ["job"] = RunningJob, ["state"] = "running", ["pid"] = 4242, ["started"] = true };
    }

    private JsonObject Poll(FakeTransfer disk)
    {
        _polls++;
        disk.Files[_layout.OutDir + "/search-checkpoint.json"] = Encoding.UTF8.GetBytes("{\"gen\":" + _polls + "}");
        if (RunState == "running" && _polls > PollsBeforeExit)
        {
            RunState = "exited";
            disk.Files[_layout.OutDir + "/recipe.json"] = Encoding.UTF8.GetBytes("{\"id\":\"r\"}");
            disk.Files[_layout.OutDir + "/search-report.txt"] = Encoding.UTF8.GetBytes("report");
            disk.Files[_layout.LogFile] = Encoding.UTF8.GetBytes("line1\nline2\n");
        }

        return new JsonObject
        {
            ["job"] = RunningJob,
            ["state"] = RunState,
            ["exit"] = RunState == "exited" ? ExitCode : null,
            ["checkpoint"] = new JsonObject { ["size"] = 9, ["mtime"] = 1000.0 + _polls },
            ["lineCount"] = _polls,
            ["firstLine"] = _polls - 1,
            ["lines"] = new JsonArray((JsonNode)("generation " + _polls))
        };
    }

    private JsonObject Stop(FakeTransfer disk)
    {
        if (RunState == "running")
        {
            RunState = "exited";
            ExitCode = 1;
            disk.Files[_layout.OutDir + "/search-checkpoint.json"] = Encoding.UTF8.GetBytes("{\"gen\":\"stopped\"}");
        }

        return new JsonObject { ["state"] = RunState };
    }

    private JsonObject Files(FakeTransfer disk, JsonElement p)
    {
        var files = new JsonArray();
        foreach (var name in p.GetProperty("names").EnumerateArray().Select(n => n.GetString()!))
        {
            var path = _layout.OutDir + "/" + name;
            if (disk.Files.TryGetValue(path, out var bytes))
            {
                files.Add(new JsonObject { ["name"] = name, ["path"] = path, ["size"] = bytes.Length, ["sha256"] = Convert.ToHexStringLower(SHA256.HashData(bytes)) });
            }
        }

        if (disk.Files.TryGetValue(_layout.LogFile, out var log))
        {
            files.Add(new JsonObject { ["name"] = "colab-search.log", ["path"] = _layout.LogFile, ["size"] = log.Length, ["sha256"] = Convert.ToHexStringLower(SHA256.HashData(log)) });
        }

        return new JsonObject { ["files"] = files };
    }
}
