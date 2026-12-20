using System.Diagnostics;
using System.Formats.Tar;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Stonk.Core.MarketData;

namespace Stonk.Backtest.Cli.Colab;

/// <summary>One file in the private Drive folder, as rclone lists it (the ID is what the runtime fetches by).</summary>
public sealed record DriveObject(string Name, long Size, string Id);

/// <summary>One file the runtime fetches from Drive into its cache folder (SHA-256 checked where known).</summary>
/// <param name="Label">The file's name in the folder, for messages. Never the ID.</param>
public sealed record DriveDownload(string Id, string CacheName, long Size, string? Sha256, string Label);

/// <summary>One input file: its path in the runtime's input folder, where it is on the PC, its size and SHA-256.</summary>
public sealed record HashedFile(string Name, string Source, long Size, string Sha256);

/// <summary>A server day archive (<c>daily/stonk-day-….tar.gz</c>) the runtime takes some of a day's files from.</summary>
/// <param name="Take">File names in the archive's <c>bars/&lt;date&gt;/</c> that are byte for byte the PC's.</param>
public sealed record DriveArchiveUse(string Name, DateOnly Date, string Sha256, long Size, IReadOnlyList<string> Take, long TakeBytes)
{
    /// <summary>Its name in the runtime's cache: a newer archive of the same day gets another name.</summary>
    public string CacheName => Name + "." + Sha256[..16];
}

/// <summary>A tar.gz of research-PC files (one month, or everything without a date), named by its content.</summary>
public sealed record DrivePiece(string Name, IReadOnlyList<HashedFile> Files)
{
    public long Bytes => Files.Sum(f => f.Size);
}

/// <summary>What the runtime's input folder will hold, and where each part of it comes from.</summary>
public sealed record DrivePlan(
    string InputSha256,
    IReadOnlyList<HashedFile> Files,
    IReadOnlyList<DriveArchiveUse> Archives,
    IReadOnlyList<DrivePiece> Pieces,
    string ManifestName,
    string ManifestSha256,
    byte[] ManifestJson);

/// <summary>The private Drive folder (<c>&lt;remote&gt;:&lt;folder&gt;</c>), through rclone on the research PC.</summary>
public interface IDriveFolder
{
    /// <summary>The files directly in <c>&lt;folder&gt;/&lt;sub&gt;</c>; empty when that folder does not exist yet.</summary>
    Task<IReadOnlyList<DriveObject>> ListAsync(string sub, CancellationToken cancellationToken);

    /// <summary>Copies every file of a local folder into <c>&lt;folder&gt;/&lt;sub&gt;</c>.</summary>
    Task UploadAsync(string localDirectory, string sub, CancellationToken cancellationToken);

    /// <summary>Removes the driver's old files there (pieces and manifests older than <paramref name="minAge"/>) not in <paramref name="keep"/>.</summary>
    Task DeleteUnusedAsync(string sub, IReadOnlyCollection<string> keep, TimeSpan minAge, CancellationToken cancellationToken);
}

/// <summary>
/// The hashes of the files in one server day archive (<c>bars/&lt;date&gt;/…</c>), kept next to the config file
/// so an archive is read once, not on every search. An archive whose size or time changed is read again.
/// </summary>
public sealed class ArchiveIndexCache(string? path)
{
    public sealed record Index(string Sha256, long Size, IReadOnlyDictionary<string, string> Entries);

    private sealed record Stored(long Size, long Ticks, string Sha256, Dictionary<string, string> Entries);

    private Dictionary<string, Stored>? _stored;
    private bool _changed;

    public Index Get(string archivePath, DateOnly date)
    {
        Load();
        var info = new FileInfo(archivePath);
        var key = info.Name;
        if (_stored!.TryGetValue(key, out var hit) && hit.Size == info.Length && hit.Ticks == info.LastWriteTimeUtc.Ticks)
        {
            return new Index(hit.Sha256, hit.Size, hit.Entries);
        }

        var read = Read(archivePath, date);
        _stored[key] = new Stored(info.Length, info.LastWriteTimeUtc.Ticks, read.Sha256, new Dictionary<string, string>(read.Entries, StringComparer.Ordinal));
        _changed = true;
        return read;
    }

    public void Save()
    {
        if (path is null || !_changed || _stored is null)
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            var temporary = path + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(_stored));
            File.Move(temporary, path, overwrite: true);
            _changed = false;
        }
        catch (IOException)
        {
            // only a cache: read again next time
        }
    }

    /// <summary>The archive's SHA-256 and the SHA-256 of each file directly under <c>bars/&lt;date&gt;/</c>.</summary>
    public static Index Read(string archivePath, DateOnly date)
    {
        string sha;
        using (var stream = File.OpenRead(archivePath))
        {
            sha = Convert.ToHexStringLower(SHA256.HashData(stream));
        }

        var prefix = MinuteBarBundle.BarsFolder + "/" + date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + "/";
        var entries = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            using var file = File.OpenRead(archivePath);
            using var gzip = new GZipStream(file, CompressionMode.Decompress);
            using var tar = new TarReader(gzip);
            while (tar.GetNextEntry(copyData: false) is { } entry)
            {
                if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile) || !entry.Name.StartsWith(prefix, StringComparison.Ordinal))
                {
                    continue;
                }

                var name = entry.Name[prefix.Length..];
                if (name.Length == 0 || name.Contains('/', StringComparison.Ordinal) || entry.DataStream is null)
                {
                    continue;
                }

                entries[name] = Convert.ToHexStringLower(SHA256.HashData(entry.DataStream));
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException or FormatException)
        {
            entries.Clear(); // an unreadable archive gives nothing: the PC sends those files itself
        }

        return new Index(sha, new FileInfo(archivePath).Length, entries);
    }

    private void Load()
    {
        if (_stored is not null)
        {
            return;
        }

        _stored = new Dictionary<string, Stored>(StringComparer.Ordinal);
        if (path is null || !File.Exists(path))
        {
            return;
        }

        try
        {
            _stored = JsonSerializer.Deserialize<Dictionary<string, Stored>>(File.ReadAllText(path)) ?? _stored;
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            // a broken cache is read again from the archives
        }
    }
}

/// <summary>
/// Decides where each input file reaches the runtime from (docs/colab-api.md "데이터 전달"): a file of a day that is
/// byte for byte the one in the server's day archive on Drive comes out of that archive; every other file (days the
/// PC made, files the PC changed or added, the top of the price folder, Risk values, factors, feeds) goes in a piece
/// of the research PC's own, one per month (by the first date in its path) and one for files without a date. A
/// piece is named by what it holds, so an unchanged month is never sent again.
/// </summary>
public static partial class DrivePlanner
{
    public const string DailyFolder = "daily";
    public const string InputsFolder = "colab-inputs";
    public const string PiecePrefix = "piece-";
    public const string ManifestPrefix = "manifest-";

    public static IReadOnlyList<HashedFile> Hash(InputSelection selection)
    {
        var files = new List<HashedFile>(selection.Entries.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (source, name) in selection.Entries)
        {
            if (!seen.Add(name))
            {
                throw new InvalidOperationException($"입력에 같은 경로가 두 번 나옵니다: {name}");
            }

            using var stream = File.OpenRead(source);
            files.Add(new HashedFile(name, source, stream.Length, Convert.ToHexStringLower(SHA256.HashData(stream))));
        }

        return files;
    }

    /// <summary>The identity of the inputs: every path, size and SHA-256. The same files are the same inputs, however they travel.</summary>
    public static string InputSha256(IEnumerable<HashedFile> files) => ListingSha256(files);

    public static DrivePlan Plan(IReadOnlyList<HashedFile> files, string? archivesDirectory, IReadOnlyList<DriveObject> daily, ArchiveIndexCache indexes)
    {
        var onDrive = daily.GroupBy(d => d.Name, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var fromArchive = new HashSet<string>(StringComparer.Ordinal);
        var archives = new List<DriveArchiveUse>();
        foreach (var day in files
                     .Select(f => (File: f, Match: DayFileRegex().Match(f.Name)))
                     .Where(x => x.Match.Success)
                     .GroupBy(x => x.Match.Groups[1].Value, StringComparer.Ordinal)
                     .OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            if (archivesDirectory is null || !DateOnly.TryParseExact(day.Key, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            {
                continue;
            }

            var name = DailyArchive.FileName(date);
            var local = Path.Combine(archivesDirectory, name);
            if (!File.Exists(local) || !onDrive.TryGetValue(name, out var remote) || remote.Size != new FileInfo(local).Length)
            {
                continue; // not on Drive, or Drive has another version of it than the PC: the PC sends the day
            }

            var index = indexes.Get(local, date);
            var take = day
                .Where(x => index.Entries.TryGetValue(x.Match.Groups[2].Value, out var sha) && sha == x.File.Sha256)
                .Select(x => x.File)
                .ToList();
            if (take.Count == 0)
            {
                continue;
            }

            foreach (var file in take)
            {
                fromArchive.Add(file.Name);
            }

            archives.Add(new DriveArchiveUse(
                name, date, index.Sha256, index.Size,
                take.Select(f => f.Name[(f.Name.LastIndexOf('/') + 1)..]).Order(StringComparer.Ordinal).ToList(),
                take.Sum(f => f.Size)));
        }

        var pieces = files
            .Where(f => !fromArchive.Contains(f.Name))
            .GroupBy(f => DateInPathRegex().Match(f.Name) is { Success: true } m ? m.Groups[1].Value : "misc", StringComparer.Ordinal)
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g =>
            {
                var members = g.OrderBy(f => f.Name, StringComparer.Ordinal).ToList();
                return new DrivePiece(PiecePrefix + g.Key + "-" + ListingSha256(members)[..32] + ".tar.gz", members);
            })
            .ToList();

        var inputSha = InputSha256(files);
        var manifest = new JsonObject
        {
            ["format"] = "stonk-colab-inputs",
            ["version"] = 1,
            ["inputSha256"] = inputSha,
            ["files"] = new JsonArray(files.OrderBy(f => f.Name, StringComparer.Ordinal)
                .Select(f => (JsonNode)new JsonArray(f.Name, f.Size, f.Sha256)).ToArray()),
            ["archives"] = new JsonArray(archives.Select(a => (JsonNode)new JsonObject
            {
                ["name"] = a.Name,
                ["date"] = a.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                ["sha256"] = a.Sha256,
                ["cache"] = a.CacheName,
                ["take"] = new JsonArray(a.Take.Select(t => (JsonNode)JsonValue.Create(t)!).ToArray())
            }).ToArray()),
            ["pieces"] = new JsonArray(pieces.Select(p => (JsonNode)new JsonObject
            {
                ["name"] = p.Name,
                ["cache"] = p.Name
            }).ToArray())
        };
        var json = Encoding.UTF8.GetBytes(manifest.ToJsonString());
        var manifestSha = Convert.ToHexStringLower(SHA256.HashData(json));
        return new DrivePlan(inputSha, files, archives, pieces, ManifestPrefix + manifestSha[..32] + ".json.gz", manifestSha, json);
    }

    /// <summary>Writes a piece as tar.gz (paths as in the runtime's input folder). Returns its size.</summary>
    public static long WritePiece(DrivePiece piece, string path)
    {
        var fixedTime = new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);
        using (var file = File.Create(path))
        using (var gzip = new GZipStream(file, CompressionLevel.Fastest))
        using (var tar = new TarWriter(gzip, TarEntryFormat.Pax, leaveOpen: false))
        {
            foreach (var member in piece.Files)
            {
                using var content = File.OpenRead(member.Source);
                tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, member.Name)
                {
                    DataStream = content,
                    ModificationTime = fixedTime,
                    Mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead
                });
            }
        }

        return new FileInfo(path).Length;
    }

    public static long WriteManifest(DrivePlan plan, string path)
    {
        using (var file = File.Create(path))
        using (var gzip = new GZipStream(file, CompressionLevel.Optimal))
        {
            gzip.Write(plan.ManifestJson);
        }

        return new FileInfo(path).Length;
    }

    private static string ListingSha256(IEnumerable<HashedFile> files)
    {
        var text = new StringBuilder();
        foreach (var file in files.OrderBy(f => f.Name, StringComparer.Ordinal))
        {
            text.Append(file.Name).Append('\t').Append(file.Size.ToString(CultureInfo.InvariantCulture)).Append('\t').Append(file.Sha256).Append('\n');
        }

        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
    }

    [GeneratedRegex(@"^data/([0-9]{4}-[0-9]{2}-[0-9]{2})/([^/]+)$", RegexOptions.CultureInvariant)]
    private static partial Regex DayFileRegex();

    [GeneratedRegex(@"([0-9]{4}-[0-9]{2})-[0-9]{2}", RegexOptions.CultureInvariant)]
    private static partial Regex DateInPathRegex();
}

/// <summary>
/// rclone on the research PC, with the same remote and folder as <c>sync</c>. Its output goes to the console only,
/// never into <c>colab-driver.log</c> (the remote's name stays out of what is pasted into issues).
/// </summary>
public sealed class RcloneDriveFolder(string program, string remote, string folder, TextWriter console) : IDriveFolder
{
    private const int DirectoryNotFound = 3;

    private string Target(string sub) => $"{remote}:{folder}/{sub}";

    public async Task<IReadOnlyList<DriveObject>> ListAsync(string sub, CancellationToken cancellationToken)
    {
        var listing = new StringWriter();
        var exit = await RunAsync(["lsjson", "--files-only", "--no-mimetype", "--no-modtime", Target(sub)], listing, cancellationToken).ConfigureAwait(false);
        if (exit == DirectoryNotFound)
        {
            return [];
        }

        Check(exit, "lsjson");
        var objects = new List<DriveObject>();
        using var document = JsonDocument.Parse(listing.ToString());
        foreach (var item in document.RootElement.EnumerateArray())
        {
            var name = RuntimeSpec.Text(item, "Name");
            var id = RuntimeSpec.Text(item, "ID");
            if (id.Length == 0)
            {
                throw new InvalidOperationException("rclone이 파일 ID를 주지 않습니다. 원격이 구글 드라이브여야 합니다 (sync 와 같은 원격).");
            }

            objects.Add(new DriveObject(name, item.TryGetProperty("Size", out var size) ? size.GetInt64() : -1, id));
        }

        return objects;
    }

    public async Task UploadAsync(string localDirectory, string sub, CancellationToken cancellationToken) =>
        Check(await RunAsync(["copy", localDirectory, Target(sub)], console, cancellationToken).ConfigureAwait(false), "copy");

    public async Task DeleteUnusedAsync(string sub, IReadOnlyCollection<string> keep, TimeSpan minAge, CancellationToken cancellationToken)
    {
        var filter = Path.Combine(Path.GetTempPath(), "stonk-colab-filter-" + Guid.NewGuid().ToString("N") + ".txt");
        try
        {
            var lines = keep.Select(k => "- " + k)
                .Append("+ " + DrivePlanner.PiecePrefix + "*")
                .Append("+ " + DrivePlanner.ManifestPrefix + "*")
                .Append("- *");
            await File.WriteAllLinesAsync(filter, lines, cancellationToken).ConfigureAwait(false);
            var hours = ((int)Math.Ceiling(minAge.TotalHours)).ToString(CultureInfo.InvariantCulture) + "h";
            Check(await RunAsync(["delete", Target(sub), "--min-age", hours, "--filter-from", filter], console, cancellationToken).ConfigureAwait(false), "delete");
        }
        finally
        {
            File.Delete(filter);
        }
    }

    private async Task<int> RunAsync(string[] arguments, TextWriter output, CancellationToken cancellationToken)
    {
        var exit = await SyncCommand.RunRcloneAsync(program, arguments, output, console, cancellationToken).ConfigureAwait(false);
        return exit == SyncCommand.RcloneMissing
            ? throw new InvalidOperationException(
                $"rclone을 실행할 수 없습니다 ('{program}'). sync 와 같은 rclone이 있어야 드라이브로 보냅니다. 없으면 --inputs upload (docs/colab-api.md).")
            : exit;
    }

    private static void Check(int exit, string what)
    {
        if (exit != 0)
        {
            throw new InvalidOperationException($"rclone {what}이 끝 코드 {exit}로 끝났습니다 (콘솔의 rclone 메시지를 보십시오).");
        }
    }
}

/// <summary>How the inputs reach the runtime: one pack over the runtime's HTTP address, or through Drive.</summary>
public interface IInputDelivery
{
    /// <summary>Gets the inputs ready on the PC side (and on Drive). Returns their identity, which the runtime keeps once it holds them.</summary>
    Task<string> PrepareAsync(CancellationToken cancellationToken);

    /// <summary>Puts the inputs in the runtime's input folder, checked. Returns the seconds spent sending from the PC and fetching from Drive.</summary>
    Task<(double Upload, double Drive)> DeliverAsync(string session, CodeRunner runner, IRuntimeFileTransfer files, CancellationToken cancellationToken);

    /// <summary>Seconds <see cref="PrepareAsync"/> spent (packing, or hashing and uploading to Drive).</summary>
    double PrepareSeconds { get; }
}

/// <summary>The old way (<c>--inputs upload</c>): one tar.gz in 24 MB pieces over the runtime's HTTP address.</summary>
public sealed class PackDelivery(SearchInputs inputs, string packPath, ColabLog log, RemoteLayout layout) : IInputDelivery
{
    private PackResult? _pack;

    public double PrepareSeconds { get; private set; }

    public Task<string> PrepareAsync(CancellationToken cancellationToken)
    {
        var watch = Stopwatch.StartNew();
        var pack = inputs.Pack(packPath);
        _pack = pack;
        PrepareSeconds = watch.Elapsed.TotalSeconds;
        log.Event("pack", ("days", pack.Days), ("first", pack.FirstDay?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
            ("last", pack.LastDay?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)), ("files", pack.Files),
            ("mb", pack.Bytes / 1e6), ("seconds", PrepareSeconds), ("sha256", pack.Sha256[..12]));
        return Task.FromResult(pack.Sha256);
    }

    public async Task<(double Upload, double Drive)> DeliverAsync(string session, CodeRunner runner, IRuntimeFileTransfer files, CancellationToken cancellationToken)
    {
        var pack = _pack ?? throw new InvalidOperationException("PrepareAsync first.");
        var total = Stopwatch.StartNew();
        for (var attempt = 1; ; attempt++)
        {
            var watch = Stopwatch.StartNew();
            var requests = await files.UploadAsync(pack.Path, layout.UploadFile, cancellationToken).ConfigureAwait(false);
            var seconds = watch.Elapsed.TotalSeconds;
            log.Event("upload", ("mb", pack.Bytes / 1e6), ("requests", requests), ("seconds", seconds),
                ("mbPerSecond", seconds > 0 ? pack.Bytes / 1e6 / seconds : 0));
            var extract = (await runner.RunAsync(session, RemoteScripts.Extract(pack.Sha256, layout), cancellationToken).ConfigureAwait(false)).Payload();
            if (extract.GetProperty("ok").GetBoolean())
            {
                log.Event("unpack", ("seconds", extract.GetProperty("seconds").GetDouble()));
                return (total.Elapsed.TotalSeconds, 0);
            }

            if (attempt >= 3)
            {
                throw new InvalidOperationException("올린 입력 묶음의 SHA-256이 세 번 다 맞지 않았습니다.");
            }

            log.Note("올린 입력 묶음의 SHA-256이 다릅니다. 처음부터 다시 올립니다.");
        }
    }
}

/// <summary>
/// The Drive way (<c>--inputs drive</c>, the default): the PC hashes every input file, uploads to
/// <c>&lt;folder&gt;/colab-inputs/</c> only the pieces Drive does not have yet (never the server's day archives, which are
/// in <c>daily/</c> already), and the runtime fetches everything with the Drive API using a short drive.readonly
/// token, then checks every file against the PC's hashes and stops if one differs.
/// </summary>
public sealed class DriveDelivery(
    SearchInputs inputs,
    IDriveFolder drive,
    string? archivesDirectory,
    ArchiveIndexCache indexes,
    IAccessTokenSource driveTokens,
    string workDirectory,
    ColabLog log,
    RemoteLayout layout) : IInputDelivery
{
    /// <summary>Old pieces and manifests no search used for this long are removed from Drive.</summary>
    public static readonly TimeSpan KeepUnused = TimeSpan.FromDays(14);

    /// <summary>One fetch call starts no new download after this many seconds (far under the 600 s limit).</summary>
    public int FetchBudgetSeconds { get; init; } = 300;

    public int MaxFetchCalls { get; init; } = 20;

    private DrivePlan? _plan;
    private List<DriveDownload>? _downloads;
    private DriveDownload? _manifest;

    public double PrepareSeconds { get; private set; }

    public async Task<string> PrepareAsync(CancellationToken cancellationToken)
    {
        var total = Stopwatch.StartNew();
        var selection = inputs.Select();
        var files = DrivePlanner.Hash(selection);
        log.Event("hash", ("days", selection.Days), ("first", selection.FirstDay?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
            ("last", selection.LastDay?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)), ("files", files.Count),
            ("mb", files.Sum(f => f.Size) / 1e6), ("seconds", total.Elapsed.TotalSeconds));

        var watch = Stopwatch.StartNew();
        var daily = await drive.ListAsync(DrivePlanner.DailyFolder, cancellationToken).ConfigureAwait(false);
        var existing = await drive.ListAsync(DrivePlanner.InputsFolder, cancellationToken).ConfigureAwait(false);
        var plan = DrivePlanner.Plan(files, archivesDirectory, daily, indexes);
        indexes.Save();
        _plan = plan;
        log.Event("drive-plan", ("serverDays", plan.Archives.Count), ("serverMb", plan.Archives.Sum(a => a.TakeBytes) / 1e6),
            ("pcPieces", plan.Pieces.Count), ("pcMb", plan.Pieces.Sum(p => p.Bytes) / 1e6), ("seconds", watch.Elapsed.TotalSeconds),
            ("sha256", plan.InputSha256[..12]));
        if (archivesDirectory is null)
        {
            log.Note("받은 묶음 폴더(설정 파일의 \"archives\" 또는 --archives)를 몰라 서버의 하루 묶음을 쓰지 않고 모든 날을 연구용 PC에서 올립니다.");
        }

        var have = existing.Select(e => e.Name).ToHashSet(StringComparer.Ordinal);
        var missing = plan.Pieces.Where(p => !have.Contains(p.Name)).ToList();
        var sendManifest = !have.Contains(plan.ManifestName);
        watch.Restart();
        long sentBytes = 0;
        if (missing.Count > 0 || sendManifest)
        {
            var staging = Path.Combine(workDirectory, "drive-upload");
            Directory.CreateDirectory(staging);
            foreach (var piece in missing)
            {
                sentBytes += DrivePlanner.WritePiece(piece, Path.Combine(staging, piece.Name));
            }

            if (sendManifest)
            {
                sentBytes += DrivePlanner.WriteManifest(plan, Path.Combine(staging, plan.ManifestName));
            }

            await drive.UploadAsync(staging, DrivePlanner.InputsFolder, cancellationToken).ConfigureAwait(false);
            existing = await drive.ListAsync(DrivePlanner.InputsFolder, cancellationToken).ConfigureAwait(false);
        }

        log.Event("drive-upload", ("files", missing.Count + (sendManifest ? 1 : 0)), ("mb", sentBytes / 1e6),
            ("reused", plan.Pieces.Count - missing.Count), ("seconds", watch.Elapsed.TotalSeconds));

        var byName = existing.GroupBy(e => e.Name, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var dailyByName = daily.GroupBy(e => e.Name, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        DriveObject Find(Dictionary<string, DriveObject> where, string name) =>
            where.TryGetValue(name, out var found) ? found : throw new InvalidOperationException($"드라이브 목록에 {name}이 없습니다 (올리기가 끝나지 않았습니다).");

        _downloads = [];
        foreach (var archive in plan.Archives)
        {
            _downloads.Add(new DriveDownload(Find(dailyByName, archive.Name).Id, archive.CacheName, archive.Size, archive.Sha256, archive.Name));
        }

        foreach (var piece in plan.Pieces)
        {
            var found = Find(byName, piece.Name);
            _downloads.Add(new DriveDownload(found.Id, piece.Name, found.Size, null, piece.Name));
        }

        var manifest = Find(byName, plan.ManifestName);
        _manifest = new DriveDownload(manifest.Id, plan.ManifestName, manifest.Size, null, plan.ManifestName);
        _downloads.Add(_manifest);

        try
        {
            var keep = plan.Pieces.Select(p => p.Name).Append(plan.ManifestName).ToList();
            await drive.DeleteUnusedAsync(DrivePlanner.InputsFolder, keep, KeepUnused, cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidOperationException ex)
        {
            log.Note("드라이브의 지난 조각을 지우지 못했습니다 (" + ex.Message + "). 탐색은 이어 갑니다.");
        }

        PrepareSeconds = total.Elapsed.TotalSeconds;
        return plan.InputSha256;
    }

    public async Task<(double Upload, double Drive)> DeliverAsync(string session, CodeRunner runner, IRuntimeFileTransfer files, CancellationToken cancellationToken)
    {
        var plan = _plan ?? throw new InvalidOperationException("PrepareAsync first.");
        var total = Stopwatch.StartNew();
        long bytes = 0;
        var fetched = 0;
        var calls = 0;
        for (var remaining = _downloads!.Count; remaining > 0; calls++)
        {
            if (calls >= MaxFetchCalls)
            {
                throw new InvalidOperationException($"드라이브에서 {MaxFetchCalls}번 받아도 {remaining}개가 남았습니다.");
            }

            var token = await driveTokens.GetAccessTokenAsync(forceRefresh: false, cancellationToken).ConfigureAwait(false);
            await files.UploadBytesAsync(Encoding.UTF8.GetBytes(token), layout.DriveTokenFile, cancellationToken).ConfigureAwait(false);
            System.Text.Json.JsonElement answer;
            try
            {
                answer = (await runner.RunAsync(session, RemoteScripts.DriveFetch(_downloads, FetchBudgetSeconds, layout), cancellationToken).ConfigureAwait(false)).Payload();
            }
            catch (RemoteCodeException ex)
            {
                throw new InvalidOperationException(Explain(ex.Message), ex);
            }

            bytes += answer.GetProperty("bytes").GetInt64();
            fetched += answer.GetProperty("fetched").GetInt32();
            remaining = answer.GetProperty("remaining").GetInt32();
        }

        var driveSeconds = total.Elapsed.TotalSeconds;
        log.Event("drive-fetch", ("files", fetched), ("cached", _downloads.Count - fetched), ("mb", bytes / 1e6), ("calls", calls),
            ("seconds", driveSeconds), ("mbPerSecond", driveSeconds > 0 ? bytes / 1e6 / driveSeconds : 0));

        var assemble = (await runner.RunAsync(session, RemoteScripts.DriveAssemble(plan.InputSha256, _manifest!.CacheName, plan.ManifestSha256, layout), cancellationToken)
            .ConfigureAwait(false)).Payload();
        if (!assemble.GetProperty("ok").GetBoolean())
        {
            var examples = assemble.TryGetProperty("examples", out var e) ? string.Join(", ", e.EnumerateArray().Select(x => x.GetString())) : "";
            var counts = assemble.GetProperty("reason").GetString() == "manifest"
                ? "목록 파일의 SHA-256이 다름"
                : $"빠짐 {assemble.GetProperty("missing").GetInt32()}, 더 있음 {assemble.GetProperty("extra").GetInt32()}, 다름 {assemble.GetProperty("different").GetInt32()}";
            log.Event("drive-verify", ("ok", false), ("detail", counts));
            throw new InvalidOperationException(
                $"드라이브에서 받은 자료가 연구용 PC의 것과 다릅니다 ({counts}{(examples.Length > 0 ? ", 예: " + examples : "")}). 멈춥니다. " +
                "연구용 PC의 시세가 바뀌는 중이 아니었는지 보고 같은 명령을 다시 돌리십시오.");
        }

        log.Event("drive-verify", ("ok", true), ("files", assemble.GetProperty("files").GetInt32()),
            ("mb", assemble.GetProperty("bytes").GetInt64() / 1e6), ("seconds", assemble.GetProperty("seconds").GetDouble()));
        return (0, total.Elapsed.TotalSeconds);
    }

    /// <summary>The runtime's Drive error in words the operator can act on (never the token or a file ID).</summary>
    internal static string Explain(string message)
    {
        if (message.Contains("DRIVE_DIFFERS", StringComparison.Ordinal))
        {
            return "드라이브의 파일이 연구용 PC의 것과 다릅니다. 멈춥니다. 'stonk-research sync'로 받은 묶음을 맞춘 뒤 다시 하십시오. (" + message + ")";
        }

        if (message.Contains("Drive HTTP 401", StringComparison.Ordinal) || message.Contains("Drive HTTP 403", StringComparison.Ordinal) ||
            message.Contains("Drive HTTP 404", StringComparison.Ordinal))
        {
            return "런타임이 드라이브 파일을 받지 못했습니다. colab login의 구글 계정이 rclone 원격(sync)의 계정과 같아야 하고, " +
                   "Google Cloud 프로젝트에서 Google Drive API를 사용 설정해야 합니다 (docs/colab-api.md). (" + message + ")";
        }

        return "런타임이 드라이브에서 받다가 실패했습니다: " + message;
    }
}
