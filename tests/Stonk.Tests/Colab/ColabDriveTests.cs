using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using Stonk.Backtest.Cli;
using Stonk.Backtest.Cli.Colab;
using Stonk.Tests.TestDoubles;

namespace Stonk.Tests.Colab;

/// <summary>The private Drive folder, in memory: files by sub-folder and name, each with an ID.</summary>
internal sealed class FakeDriveFolder : IDriveFolder
{
    private int _next;

    public Dictionary<string, Dictionary<string, (byte[] Bytes, string Id)>> Folders { get; } = new(StringComparer.Ordinal);

    public List<string> Uploaded { get; } = [];

    public IReadOnlyCollection<string>? LastKeep { get; private set; }

    public string Put(string sub, string name, byte[] bytes)
    {
        if (!Folders.TryGetValue(sub, out var folder))
        {
            folder = new Dictionary<string, (byte[], string)>(StringComparer.Ordinal);
            Folders[sub] = folder;
        }

        var id = "DRIVEID-" + ++_next;
        folder[name] = (bytes, id);
        return id;
    }

    public byte[] ById(string id) => Folders.Values.SelectMany(f => f.Values).Single(v => v.Id == id).Bytes;

    public Task<IReadOnlyList<DriveObject>> ListAsync(string sub, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<DriveObject>>(Folders.TryGetValue(sub, out var folder)
            ? folder.Select(f => new DriveObject(f.Key, f.Value.Bytes.Length, f.Value.Id)).ToList()
            : []);

    public Task UploadAsync(string localDirectory, string sub, CancellationToken cancellationToken)
    {
        foreach (var file in Directory.EnumerateFiles(localDirectory))
        {
            Put(sub, Path.GetFileName(file), File.ReadAllBytes(file));
            Uploaded.Add(Path.GetFileName(file));
        }

        return Task.CompletedTask;
    }

    public Task DeleteUnusedAsync(string sub, IReadOnlyCollection<string> keep, TimeSpan minAge, CancellationToken cancellationToken)
    {
        LastKeep = keep;
        return Task.CompletedTask;
    }
}

public sealed class ColabDriveTests : IDisposable
{
    private const string Token = "ya29.SECRET-drive-token";
    private static readonly RuntimeSpec HighMem = new("VARIANT_CPU", "NONE", "SHAPE_HIGHMEM");
    private readonly string _root = Path.Combine(Path.GetTempPath(), "stonk-colab-drive-" + Guid.NewGuid().ToString("N"));
    private readonly FakeDriveFolder _drive = new();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 20, 0, 0, 0, TimeSpan.Zero));
    private readonly StringWriter _output = new();

    public ColabDriveTests()
    {
        // The server's archive of 2026-01-05, as sync downloaded it, and the same file on Drive.
        Directory.CreateDirectory(Archives);
        var archive = Archive("2026-01-05", new()
        {
            ["005930.csv"] = "server bars 005930",
            ["000660.csv"] = "server bars 000660",
            ["day.json"] = "{\"date\":\"2026-01-05\"}"
        });
        File.WriteAllBytes(Path.Combine(Archives, "stonk-day-2026-01-05.tar.gz"), archive);
        _drive.Put(DrivePlanner.DailyFolder, "stonk-day-2026-01-05.tar.gz", archive);

        // The PC's price folder: that day imported (one symbol since replaced by extra bars, one extra symbol,
        // import.json), a day the PC made itself, and a file at the top.
        Write("data/2026-01-05/005930.csv", "server bars 005930");
        Write("data/2026-01-05/000660.csv", "extra bars 000660 (changed on the PC)");
        Write("data/2026-01-05/day.json", "{\"date\":\"2026-01-05\"}");
        Write("data/2026-01-05/035420.csv", "extra symbol");
        Write("data/2026-01-05/import.json", "{\"archiveFile\":\"stonk-day-2026-01-05.tar.gz\"}");
        Write("data/2026-01-02/005930.csv", "pc-made day");
        Write("data/symbols.txt", "005930");
        Write("risk.json", "{}");
        Write("feeds/2026-01-05.json", "{\"feed\":1}");
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private string Archives => Path.Combine(_root, "archives");

    private string Out => Path.Combine(_root, "out");

    private void Write(string relative, string text)
    {
        var path = Path.Combine(_root, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private static byte[] Archive(string date, Dictionary<string, string> files)
    {
        using var memory = new MemoryStream();
        using (var gzip = new GZipStream(memory, CompressionLevel.Fastest, leaveOpen: true))
        using (var tar = new TarWriter(gzip, TarEntryFormat.Pax, leaveOpen: true))
        {
            foreach (var (name, text) in files.Append(new KeyValuePair<string, string>("../manifest.json", "{}")))
            {
                var entryName = name.StartsWith("../", StringComparison.Ordinal) ? name[3..] : $"bars/{date}/{name}";
                tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, entryName) { DataStream = new MemoryStream(Encoding.UTF8.GetBytes(text)) });
            }
        }

        return memory.ToArray();
    }

    private SearchInputs Inputs() => SearchInputs.Parse(
    [
        "--data", Path.Combine(_root, "data"), "--out", Out, "--cash", "10000000",
        "--risk-settings", Path.Combine(_root, "risk.json"), "--feed-history", Path.Combine(_root, "feeds"), "--blocks", "on"
    ]);

    private DriveDelivery Delivery(string work, RemoteLayout? layout = null) =>
        new(Inputs(), _drive, Archives, new ArchiveIndexCache(Path.Combine(_root, "index.json")), new StaticTokenSource(Token), work,
            new ColabLog(_output, _time, null), layout ?? new RemoteLayout());

    private string Work()
    {
        var work = Path.Combine(_root, "work-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        return work;
    }

    [Fact]
    public async Task Plan_TakesFromTheServerArchive_OnlyTheFilesThatAreByteForByteThePcs()
    {
        var files = DrivePlanner.Hash(Inputs().Select());
        var plan = DrivePlanner.Plan(files, Archives, await _drive.ListAsync(DrivePlanner.DailyFolder, TestContext.Current.CancellationToken), new ArchiveIndexCache(null));

        var archive = Assert.Single(plan.Archives);
        Assert.Equal("stonk-day-2026-01-05.tar.gz", archive.Name);
        Assert.Equal(["005930.csv", "day.json"], archive.Take);

        // Everything else is the PC's: one piece for January (both days and the feed), one for files without a date.
        Assert.Equal(2, plan.Pieces.Count);
        var january = plan.Pieces.Single(p => p.Name.StartsWith("piece-2026-01-", StringComparison.Ordinal));
        Assert.Equal(
            ["data/2026-01-02/005930.csv", "data/2026-01-05/000660.csv", "data/2026-01-05/035420.csv", "data/2026-01-05/import.json", "feeds/2026-01-05.json"],
            january.Files.Select(f => f.Name));
        var misc = plan.Pieces.Single(p => p.Name.StartsWith("piece-misc-", StringComparison.Ordinal));
        Assert.Equal(["data/symbols.txt", "risk/risk.json"], misc.Files.Select(f => f.Name));

        // Every file is in the list the runtime checks against, exactly once.
        Assert.Equal(files.Count, archive.Take.Count + plan.Pieces.Sum(p => p.Files.Count));
        Assert.Equal(DrivePlanner.InputSha256(files), plan.InputSha256);
    }

    [Fact]
    public async Task Plan_DoesNotUseADriveArchiveOfAnotherSize()
    {
        _drive.Put(DrivePlanner.DailyFolder, "stonk-day-2026-01-05.tar.gz", [1, 2, 3]);
        var files = DrivePlanner.Hash(Inputs().Select());

        var plan = DrivePlanner.Plan(files, Archives, await _drive.ListAsync(DrivePlanner.DailyFolder, TestContext.Current.CancellationToken), new ArchiveIndexCache(null));

        Assert.Empty(plan.Archives);
        Assert.Equal(files.Count, plan.Pieces.Sum(p => p.Files.Count));
    }

    [Fact]
    public async Task Prepare_UploadsOnlyWhatDriveLacks_AndNeverTheServerArchives()
    {
        await Delivery(Work()).PrepareAsync(TestContext.Current.CancellationToken);
        Assert.Equal(3, _drive.Uploaded.Count); // two pieces and the manifest
        Assert.DoesNotContain(_drive.Uploaded, n => n.StartsWith("stonk-day-", StringComparison.Ordinal));
        Assert.True(File.Exists(Path.Combine(_root, "index.json")));

        // Nothing changed: nothing is sent again.
        _drive.Uploaded.Clear();
        var again = await Delivery(Work()).PrepareAsync(TestContext.Current.CancellationToken);
        Assert.Empty(_drive.Uploaded);
        Assert.Contains("drive-upload files=0", _output.ToString());

        // One PC-made file changed: only its month and a new manifest go up; the other piece is reused.
        Write("data/2026-01-02/005930.csv", "pc-made day, rebuilt");
        var changed = await Delivery(Work()).PrepareAsync(TestContext.Current.CancellationToken);
        Assert.NotEqual(again, changed);
        Assert.Equal(2, _drive.Uploaded.Count);
        Assert.Contains(_drive.Uploaded, n => n.StartsWith("piece-2026-01-", StringComparison.Ordinal));
        Assert.Contains(_drive.Uploaded, n => n.StartsWith("manifest-", StringComparison.Ordinal));
        Assert.Contains(_drive.LastKeep!, n => n.StartsWith("piece-misc-", StringComparison.Ordinal));
        Assert.DoesNotContain("DRIVEID", _output.ToString());
    }

    [Fact]
    public async Task Search_FetchesFromDrive_WithTheTokenOnlyInTheRuntimesFile_AndLogsEachPartsTime()
    {
        var colab = new FakeColab { PollsBeforeExit = 2, DriveFile = _drive.ById };
        var exit = await Job(colab).RunAsync(Inputs(), Options, TestContext.Current.CancellationToken, work => Delivery(work));

        Assert.Equal(0, exit);
        var runtime = Assert.Single(colab.Created);
        var disk = colab.Disks[runtime];
        Assert.Equal([Token], colab.DriveTokens);
        Assert.DoesNotContain(disk.Files.Keys, k => k.EndsWith("drive-token", StringComparison.Ordinal)); // read and removed
        Assert.DoesNotContain("/content/stonk/upload/input.tar.gz", disk.Uploads);
        Assert.Contains("/content/stonk/drive/stonk-day-2026-01-05.tar.gz.", string.Join('\n', disk.Files.Keys));
        var args = colab.StartedArgs!.Select(a => a!.GetValue<string>()).ToList();
        Assert.Equal("/content/stonk/input/data", args[args.IndexOf("--data") + 1]);

        var log = _output.ToString();
        Assert.DoesNotContain("SECRET", log);
        Assert.DoesNotContain("DRIVEID", log);
        Assert.Contains("drive-fetch files=4", log); // the archive, two pieces, the manifest
        Assert.Contains("drive-verify ok=True", log);
        Assert.Matches(@"timing upload=[0-9.]+ drive=[0-9.]+ search=[0-9.]+ results=[0-9.]+ total=", log);
        Assert.Equal(runtime, Assert.Single(colab.Deleted));
    }

    [Fact]
    public async Task Search_StopsWhenWhatTheRuntimeBuiltDiffersFromThePc()
    {
        var colab = new FakeColab { DriveFile = _drive.ById, AssembleFindsDifference = true };

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => Job(colab).RunAsync(Inputs(), Options, TestContext.Current.CancellationToken, work => Delivery(work)));

        Assert.Contains("다릅니다", ex.Message);
        Assert.DoesNotContain("execute_code:start", colab.Calls);
        Assert.Equal(Assert.Single(colab.Created), Assert.Single(colab.Deleted));
    }

    [Fact]
    public async Task RemoteScripts_FetchAndAssemble_RebuildThePcsFilesExactly_AndRefuseADifferentOne()
    {
        var python = FindPython();
        Assert.SkipWhen(python is null, "needs python3");

        var runtimeRoot = Path.Combine(_root, "runtime").Replace('\\', '/');
        var layout = new RemoteLayout(runtimeRoot);
        Directory.CreateDirectory(layout.RunDir);
        var delivery = Delivery(Work(), layout);
        var inputSha = await delivery.PrepareAsync(TestContext.Current.CancellationToken);
        var driveDir = Path.Combine(_root, "drive-by-id");
        Directory.CreateDirectory(driveDir);
        void Publish()
        {
            foreach (var (bytes, id) in _drive.Folders.Values.SelectMany(f => f.Values))
            {
                File.WriteAllBytes(Path.Combine(driveDir, id), bytes);
            }
        }

        Publish();
        var runner = new PythonRunner(python!, driveDir, Token);
        var transfer = new LocalTransfer();
        var (_, driveSeconds) = await delivery.DeliverAsync("s", runner.CodeRunner, transfer, TestContext.Current.CancellationToken);

        Assert.True(driveSeconds >= 0);
        Assert.False(File.Exists(layout.DriveTokenFile));
        Assert.DoesNotContain(Token, runner.AllOutput);
        foreach (var file in DrivePlanner.Hash(Inputs().Select()))
        {
            Assert.Equal(File.ReadAllBytes(file.Source), File.ReadAllBytes(Path.Combine(layout.InputDir, file.Name)));
        }

        Assert.Equal(inputSha, File.ReadAllText(Path.Combine(layout.InputDir, ".pack-sha256")));
        Assert.Equal(
            DrivePlanner.Hash(Inputs().Select()).Count,
            Directory.EnumerateFiles(layout.InputDir, "*", SearchOption.AllDirectories).Count(f => !f.EndsWith(".pack-sha256", StringComparison.Ordinal)));

        // A piece on Drive that holds other bytes than the PC's file: the runtime refuses to build the folder.
        var piece = _drive.Folders[DrivePlanner.InputsFolder].Keys.Single(k => k.StartsWith("piece-misc-", StringComparison.Ordinal));
        var tampered = Path.Combine(_root, "tampered.tar.gz");
        var plan = DrivePlanner.Plan(DrivePlanner.Hash(Inputs().Select()), Archives, await _drive.ListAsync(DrivePlanner.DailyFolder, TestContext.Current.CancellationToken), new ArchiveIndexCache(null));
        var misc = plan.Pieces.Single(p => p.Name == piece);
        Write("risk.json", "{\"x\":1}");
        DrivePlanner.WritePiece(misc, tampered);
        Write("risk.json", "{}");
        _drive.Put(DrivePlanner.InputsFolder, piece, File.ReadAllBytes(tampered));
        Publish();
        Directory.Delete(layout.DriveCacheDir, recursive: true);
        var again = Delivery(Work(), layout);
        await again.PrepareAsync(TestContext.Current.CancellationToken);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => again.DeliverAsync("s", runner.CodeRunner, transfer, TestContext.Current.CancellationToken));
        Assert.Contains("다름 1", ex.Message);
        Assert.Contains("risk/risk.json", ex.Message);
        Assert.False(Directory.Exists(layout.InputDir));
    }

    [Fact]
    public async Task DriveTokenSource_AsksForDriveReadonlyAlone_AndRefusesABroaderToken()
    {
        var handler = new TokenHandler("{\"access_token\":\"ya29.d\",\"expires_in\":3600,\"scope\":\"https://www.googleapis.com/auth/drive.readonly\"}");
        using var http = new HttpClient(handler);
        var credentials = new ColabCredentials("id", "secret", "refresh", null);
        var source = new RefreshTokenSource(credentials, http, TimeProvider.System, ColabCredentialStore.DriveReadonlyScope);

        Assert.Equal("ya29.d", await source.GetAccessTokenAsync(false, TestContext.Current.CancellationToken));
        Assert.Contains("scope=" + Uri.EscapeDataString(ColabCredentialStore.DriveReadonlyScope), handler.LastBody);

        handler.Answer = "{\"access_token\":\"ya29.d\",\"expires_in\":3600,\"scope\":\"https://www.googleapis.com/auth/drive.readonly https://www.googleapis.com/auth/colaboratory\"}";
        var broad = new RefreshTokenSource(credentials, http, TimeProvider.System, ColabCredentialStore.DriveReadonlyScope);
        await Assert.ThrowsAsync<InvalidOperationException>(() => broad.GetAccessTokenAsync(false, TestContext.Current.CancellationToken));

        handler.Answer = "{\"error\":\"invalid_scope\"}";
        handler.Status = HttpStatusCode.BadRequest;
        var old = new RefreshTokenSource(credentials, http, TimeProvider.System, ColabCredentialStore.DriveReadonlyScope);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => old.GetAccessTokenAsync(false, TestContext.Current.CancellationToken));
        Assert.Contains("colab login", ex.Message);
    }

    [Fact]
    public void Login_AsksForColabAndDriveReadonly_AndSearchTakesTheDriveSettingsFromTheSyncConfig()
    {
        Assert.Equal([ColabCredentialStore.Scope, ColabCredentialStore.DriveReadonlyScope], ColabCredentialStore.DefaultScopes);

        var config = new ResearchConfig { Remote = "gd", Folder = "stonk-data/", Archives = Archives };
        var drive = ColabCommand.DriveSettingsFor(ColabCommand.Parse(["search", "--", "--data", "d", "--out", "o", "--cash", "1"]), config, new ResearchEnvironment());
        Assert.Equal(new ColabCommand.DriveSettings("rclone", "gd", "stonk-data", Archives), drive);

        Assert.Null(ColabCommand.DriveSettingsFor(ColabCommand.Parse(["search", "--inputs", "upload", "--", "--data", "d", "--out", "o", "--cash", "1"]), new ResearchConfig(), new ResearchEnvironment()));
        Assert.Throws<ResearchUsageException>(() => ColabCommand.DriveSettingsFor(ColabCommand.Parse(["search", "--", "--data", "d", "--out", "o", "--cash", "1"]), new ResearchConfig(), new ResearchEnvironment()));
        Assert.Throws<ResearchUsageException>(() => ColabCommand.DriveSettingsFor(ColabCommand.Parse(["search", "--inputs", "mount", "--", "--data", "d", "--out", "o", "--cash", "1"]), config, new ResearchEnvironment()));
    }

    private static ColabSearchOptions Options => new() { ToolVersion = "0.32.0" };

    private ColabSearchJob Job(FakeColab colab)
    {
        Func<TimeSpan, CancellationToken, Task> delay = (d, ct) =>
        {
            ct.ThrowIfCancellationRequested();
            _time.Advance(d);
            return Task.CompletedTask;
        };
        var log = new ColabLog(_output, _time, null);
        return new ColabSearchJob(new ColabApi(colab, delay, log.Note), new CodeRunner(colab, delay, log.Note), r => colab.Disk(r.Name), log, _time, delay);
    }

    private static string? FindPython()
    {
        foreach (var name in new[] { "python3", "python" })
        {
            try
            {
                using var process = Process.Start(new ProcessStartInfo(name, "--version") { RedirectStandardOutput = true, RedirectStandardError = true });
                process!.WaitForExit(10_000);
                if (process.ExitCode == 0)
                {
                    return name;
                }
            }
            catch (System.ComponentModel.Win32Exception)
            {
            }
        }

        return null;
    }

    /// <summary>Writes the runtime's files on this PC's disk (the runtime root is a temporary folder).</summary>
    private sealed class LocalTransfer : IRuntimeFileTransfer
    {
        public Task<int> UploadAsync(string localPath, string remotePath, CancellationToken cancellationToken)
        {
            File.Copy(localPath, remotePath, overwrite: true);
            return Task.FromResult(1);
        }

        public Task UploadBytesAsync(ReadOnlyMemory<byte> bytes, string remotePath, CancellationToken cancellationToken)
        {
            File.WriteAllBytes(remotePath, bytes.ToArray());
            return Task.CompletedTask;
        }

        public Task<long> DownloadAsync(string remotePath, string localPath, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    /// <summary>Runs the real snippets with this PC's Python; the Drive API call is answered from a folder of files named by ID.</summary>
    private sealed class PythonRunner(string python, string driveDir, string token) : IColabTools
    {
        private readonly StringBuilder _all = new();

        public string AllOutput => _all.ToString();

        public CodeRunner CodeRunner => new(this, (_, _) => Task.CompletedTask);

        public async Task<JsonElement> CallToolAsync(string name, System.Text.Json.Nodes.JsonObject arguments, CancellationToken cancellationToken)
        {
            var patch = $$"""
                import io, os, urllib.request
                _DRIVE = {{JsonSerializer.Serialize(driveDir)}}
                class _Answer(io.BytesIO):
                    def __enter__(self):
                        return self
                    def __exit__(self, *a):
                        self.close()
                def _urlopen(req, timeout=None):
                    if req.get_header('Authorization') != 'Bearer ' + {{JsonSerializer.Serialize(token)}}:
                        raise RuntimeError('wrong token')
                    if not req.full_url.startswith('https://www.googleapis.com/drive/v3/files/'):
                        raise RuntimeError('not the Drive API')
                    with open(os.path.join(_DRIVE, req.full_url.split('/files/')[1].split('?')[0]), 'rb') as f:
                        return _Answer(f.read())
                urllib.request.urlopen = _urlopen

                """;
            var script = Path.Combine(Path.GetTempPath(), "stonk-colab-py-" + Guid.NewGuid().ToString("N") + ".py");
            await File.WriteAllTextAsync(script, patch + arguments["code"]!.GetValue<string>(), cancellationToken);
            try
            {
                var info = new ProcessStartInfo(python) { RedirectStandardOutput = true, RedirectStandardError = true };
                info.ArgumentList.Add("-I");
                info.ArgumentList.Add(script);
                using var process = Process.Start(info)!;
                var stdout = await process.StandardOutput.ReadToEndAsync(cancellationToken);
                var stderr = await process.StandardError.ReadToEndAsync(cancellationToken);
                await process.WaitForExitAsync(cancellationToken);
                _all.Append(stdout).Append(stderr);
                var result = new System.Text.Json.Nodes.JsonObject { ["stdout"] = stdout, ["stderr"] = stderr };
                if (process.ExitCode != 0)
                {
                    var last = stderr.Trim().Split('\n')[^1];
                    result["executionError"] = new System.Text.Json.Nodes.JsonObject { ["name"] = "Error", ["value"] = last };
                }

                using var document = JsonDocument.Parse(result.ToJsonString());
                return document.RootElement.Clone();
            }
            finally
            {
                File.Delete(script);
            }
        }
    }

    private sealed class TokenHandler(string answer) : HttpMessageHandler
    {
        public string Answer { get; set; } = answer;

        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;

        public string LastBody { get; private set; } = "";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastBody = await request.Content!.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(Status) { Content = new StringContent(Answer, Encoding.UTF8, "application/json") };
        }
    }
}
