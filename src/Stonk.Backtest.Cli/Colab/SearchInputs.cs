using System.Formats.Tar;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using Stonk.Backtest.LongHistory;

namespace Stonk.Backtest.Cli.Colab;

/// <summary>Where things live on the runtime. All under <c>/content/stonk</c> (the runtime's local disk).</summary>
public sealed record RemoteLayout(string Root = "/content/stonk")
{
    public string ToolDir => Root + "/tool";
    public string InputDir => Root + "/input";
    public string UploadDir => Root + "/upload";
    public string UploadFile => UploadDir + "/input.tar.gz";
    public string OutDir => Root + "/out";
    public string RunDir => Root + "/run";
    public string LogFile => RunDir + "/search.log";

    /// <summary>Files fetched from Drive, kept under content names so a reused runtime does not fetch them again.</summary>
    public string DriveCacheDir => Root + "/drive";

    /// <summary>The short Drive token for one fetch call; the call reads it and removes it first thing.</summary>
    public string DriveTokenFile => RunDir + "/drive-token";
}

/// <summary>The files a search needs (source on the PC, path in the runtime's input folder) and the days they cover.</summary>
public sealed record InputSelection(IReadOnlyList<(string Source, string Name)> Entries, int Days, DateOnly? FirstDay, DateOnly? LastDay);

/// <summary>What one pack of inputs held.</summary>
public sealed record PackResult(string Path, long Bytes, int Files, int Days, DateOnly? FirstDay, DateOnly? LastDay, string Sha256);

/// <summary>
/// The <c>search</c> options the driver passes through, with the local paths it must carry to the runtime:
/// <c>--data</c> (only the days the search reads; optional when <c>--base daily</c> is set), <c>--risk-settings</c>,
/// <c>--feed-history</c>, <c>--adjustments</c>, <c>--daily</c>, <c>--gate-long-daily</c>, <c>--gate-synthetic</c>,
/// and <c>--out</c> (stays on the research PC: the checkpoint and the results are copied back into it).
/// </summary>
public sealed class SearchInputs
{
    public const int ColabThreads = 8;

    private SearchInputs(List<(string Name, string Value)> options)
    {
        Options = options;
    }

    public IReadOnlyList<(string Name, string Value)> Options { get; }

    public string? Data => Value("data");

    public string Out => Value("out")!;

    public bool IsDailyBase => string.Equals(Value("base"), "daily", StringComparison.OrdinalIgnoreCase);

    public DateOnly? From => Date("from");

    public DateOnly? To => Date("to");

    public string? Value(string name) => Options.FirstOrDefault(o => o.Name == name).Value;

    /// <summary>
    /// Reads <c>--name value</c> pairs exactly as the search command takes them (every option has a value;
    /// <c>--param</c> may repeat). Needs <c>--out</c>, <c>--cash</c>, and either <c>--daily</c> (with <c>--base daily</c>)
    /// or <c>--data</c>; adds <c>--threads 8</c> when not given.
    /// </summary>
    public static SearchInputs Parse(IReadOnlyList<string> args)
    {
        var options = new List<(string, string)>();
        for (var i = 0; i < args.Count; i += 2)
        {
            var name = args[i];
            if (!name.StartsWith("--", StringComparison.Ordinal) || name.Length == 2)
            {
                throw new ResearchUsageException($"search 옵션 '{name}'은(는) --이름 값 꼴이어야 합니다.");
            }

            if (i + 1 >= args.Count)
            {
                throw new ResearchUsageException($"search 옵션 {name} 에 값이 없습니다.");
            }

            var key = name[2..];
            if (key != "param" && options.Any(o => o.Item1 == key))
            {
                throw new ResearchUsageException($"search 옵션 {name} 가 두 번 나왔습니다.");
            }

            options.Add((key, args[i + 1]));
        }

        var isDailyBase = string.Equals(
            options.FirstOrDefault(o => o.Item1 == "base").Item2,
            "daily",
            StringComparison.OrdinalIgnoreCase);

        if (isDailyBase)
        {
            if (!options.Any(o => o.Item1 == "daily"))
            {
                throw new ResearchUsageException("search 옵션 --base daily 에는 --daily <일봉 폴더>가 필요합니다 (colab search ... -- --holding on --base daily --daily <일봉 폴더> --out <결과 폴더> --cash <시작 금액> ...).");
            }
        }
        else if (!options.Any(o => o.Item1 == "data"))
        {
            throw new ResearchUsageException("search 옵션 --data 가 필요합니다 (colab search ... -- --data <시세 폴더> --out <결과 폴더> --cash <시작 금액> ...).");
        }

        foreach (var required in new[] { "out", "cash" })
        {
            if (!options.Any(o => o.Item1 == required))
            {
                throw new ResearchUsageException($"search 옵션 --{required} 가 필요합니다 (colab search ... -- --data <시세 폴더> --out <결과 폴더> --cash <시작 금액> ...).");
            }
        }

        if (options.Any(o => o.Item1 == "gate-synthetic") && !options.Any(o => o.Item1 == "gate-long-daily"))
        {
            throw new ResearchUsageException("search 옵션 --gate-synthetic 는 --gate-long-daily 와 함께 써야 합니다.");
        }

        if (!options.Any(o => o.Item1 == "threads"))
        {
            options.Add(("threads", ColabThreads.ToString(CultureInfo.InvariantCulture)));
        }

        var inputs = new SearchInputs(options);
        _ = inputs.From;
        _ = inputs.To;
        return inputs;
    }

    /// <summary>Checks that the local paths exist before anything is created on Colab.</summary>
    public void CheckLocalPaths()
    {
        if (Data is { } data && !Directory.Exists(data) && !File.Exists(data))
        {
            throw new ResearchUsageException($"시세 폴더나 묶음 파일 '{data}'가 없습니다.");
        }

        foreach (var name in new[] { "risk-settings", "adjustments" })
        {
            if (Value(name) is { } path && !File.Exists(path))
            {
                throw new ResearchUsageException($"--{name} 파일 '{path}'가 없습니다.");
            }
        }

        foreach (var name in new[] { "feed-history", "daily", "gate-long-daily", "gate-synthetic" })
        {
            if (Value(name) is { } dir && !Directory.Exists(dir))
            {
                throw new ResearchUsageException($"--{name} 폴더 '{dir}'가 없습니다.");
            }
        }
    }

    /// <summary>The search options for the runtime: the same, with the local paths replaced by the runtime's.</summary>
    public IReadOnlyList<string> RemoteArgs(RemoteLayout layout)
    {
        var args = new List<string> { "search" };
        foreach (var (name, value) in Options)
        {
            args.Add("--" + name);
            args.Add(name switch
            {
                "data" => File.Exists(value) ? layout.InputDir + "/data/" + Path.GetFileName(value) : layout.InputDir + "/data",
                "out" => layout.OutDir,
                "risk-settings" => layout.InputDir + "/risk/" + Path.GetFileName(value),
                "adjustments" => layout.InputDir + "/adjustments/" + Path.GetFileName(value),
                "feed-history" => layout.InputDir + "/feeds",
                "daily" => layout.InputDir + "/daily",
                "gate-long-daily" => layout.InputDir + "/gate-long-daily",
                "gate-synthetic" => layout.InputDir + "/gate-synthetic",
                _ => value
            });
        }

        return args;
    }

    /// <summary>
    /// The trading days the search reads from the price folder: those in <c>--from</c>..<c>--to</c> and the one
    /// trading day before <c>--from</c> (the search loads it for the day before; <c>PreloadedMinuteBarSource.Load</c>).
    /// </summary>
    public static IReadOnlyList<DateOnly> SelectDays(IReadOnlyList<DateOnly> all, DateOnly? from, DateOnly? to)
    {
        var sorted = all.Order().ToList();
        var first = 0;
        while (first < sorted.Count && from is not null && sorted[first] < from)
        {
            first++;
        }

        first = Math.Max(0, first - 1);
        var days = new List<DateOnly>();
        for (var i = first; i < sorted.Count && (to is null || sorted[i] <= to); i++)
        {
            days.Add(sorted[i]);
        }

        return days;
    }

    /// <summary>
    /// The files the runtime needs, each with its path in the runtime's input folder: <c>data/</c> (the selected day
    /// folders and the files at the top of the price folder, or the bundle file), <c>risk/</c>, <c>adjustments/</c>,
    /// <c>feeds/</c>, <c>daily/</c>, <c>gate-long-daily/</c> (only gate dates 2000–2009 and metadata, no <c>reports/</c>),
    /// and <c>gate-synthetic/</c> (no <c>reports/</c>). Both ways of sending (one pack, or Drive) send exactly these.
    /// </summary>
    public InputSelection Select()
    {
        var entries = new List<(string Source, string Name)>();
        int days = 0;
        DateOnly? firstDay = null, lastDay = null;
        if (Data is { } data)
        {
            if (File.Exists(data))
            {
                entries.Add((data, "data/" + Path.GetFileName(data)));
            }
            else
            {
                var byDate = new Dictionary<DateOnly, string>();
                foreach (var directory in Directory.EnumerateDirectories(data))
                {
                    if (DateOnly.TryParseExact(Path.GetFileName(directory), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                    {
                        byDate[date] = directory;
                    }
                }

                var selected = SelectDays(byDate.Keys.ToList(), From, To);
                days = selected.Count;
                firstDay = selected.Count > 0 ? selected[0] : null;
                lastDay = selected.Count > 0 ? selected[^1] : null;
                foreach (var file in Directory.EnumerateFiles(data).Order(StringComparer.Ordinal))
                {
                    entries.Add((file, "data/" + Path.GetFileName(file)));
                }

                foreach (var date in selected)
                {
                    AddTree(entries, byDate[date], "data/" + date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
                }
            }
        }

        if (Value("risk-settings") is { } risk)
        {
            entries.Add((risk, "risk/" + Path.GetFileName(risk)));
        }

        if (Value("adjustments") is { } adjustments)
        {
            entries.Add((adjustments, "adjustments/" + Path.GetFileName(adjustments)));
        }

        if (Value("feed-history") is { } feeds)
        {
            AddTree(entries, feeds, "feeds");
        }

        if (Value("daily") is { } daily)
        {
            AddTree(entries, daily, "daily");
        }

        if (Value("gate-long-daily") is { } gateLongDaily)
        {
            AddGateLongDaily(entries, gateLongDaily, "gate-long-daily");
        }

        if (Value("gate-synthetic") is { } gateSynthetic)
        {
            AddGateSynthetic(entries, gateSynthetic, "gate-synthetic");
        }

        return new InputSelection(entries, days, firstDay, lastDay);
    }

    /// <summary>
    /// Writes the inputs (<see cref="Select"/>) as one tar.gz. Entry times are fixed so the same inputs make the same
    /// file (and a reused runtime that already has them is not sent them again).
    /// </summary>
    public PackResult Pack(string packPath)
    {
        var selection = Select();
        var entries = selection.Entries;
        var fixedTime = new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);
        using (var file = File.Create(packPath))
        using (var gzip = new GZipStream(file, CompressionLevel.Fastest))
        using (var tar = new TarWriter(gzip, TarEntryFormat.Pax, leaveOpen: false))
        {
            foreach (var (source, name) in entries)
            {
                using var content = File.OpenRead(source);
                var entry = new PaxTarEntry(TarEntryType.RegularFile, name)
                {
                    DataStream = content,
                    ModificationTime = fixedTime,
                    Mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead
                };
                tar.WriteEntry(entry);
            }
        }

        string sha;
        using (var stream = File.OpenRead(packPath))
        {
            sha = Convert.ToHexStringLower(SHA256.HashData(stream));
        }

        return new PackResult(packPath, new FileInfo(packPath).Length, entries.Count, selection.Days, selection.FirstDay, selection.LastDay, sha);
    }

    private static void AddTree(List<(string, string)> entries, string directory, string prefix)
    {
        foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            var relative = Path.GetRelativePath(directory, file).Replace('\\', '/');
            entries.Add((file, prefix + "/" + relative));
        }
    }

    /// <summary>
    /// Adds only what <see cref="LongHistoryGate"/> reads from a <c>long-daily build</c> folder:
    /// metadata/factors/delistings and daily bars within <see cref="LongHistoryRules.GateFrom"/>..
    /// <see cref="LongHistoryRules.GateTo"/> (2000–2009). Skips <c>reports/</c> (research-PC-only tables)
    /// and 2010+ daily bars that the gate never reads.
    /// </summary>
    private static void AddGateLongDaily(List<(string, string)> entries, string directory, string prefix)
    {
        var dailyPrefix = LongDailyBuild.DailyFolder + "/";
        foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            var relative = Path.GetRelativePath(directory, file).Replace('\\', '/');
            if (relative.StartsWith("reports/", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (relative.StartsWith(dailyPrefix, StringComparison.Ordinal)
                && DateOnly.TryParseExact(Path.GetFileNameWithoutExtension(relative), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
                && (date < LongHistoryRules.GateFrom || date > LongHistoryRules.GateTo))
            {
                continue;
            }

            entries.Add((file, prefix + "/" + relative));
        }
    }

    /// <summary>
    /// Adds everything <see cref="SyntheticDelisted.Load"/> reads from a <c>long-daily synthetic</c> folder
    /// (<c>synthetic.json</c>, <c>delisted.csv</c>, <c>synthetic-daily/*.csv</c>), skipping <c>reports/</c>.
    /// </summary>
    private static void AddGateSynthetic(List<(string, string)> entries, string directory, string prefix)
    {
        foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            var relative = Path.GetRelativePath(directory, file).Replace('\\', '/');
            if (relative.StartsWith("reports/", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            entries.Add((file, prefix + "/" + relative));
        }
    }

    private DateOnly? Date(string name)
    {
        if (Value(name) is not { } text)
        {
            return null;
        }

        return DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? date
            : throw new ResearchUsageException($"--{name} 는 YYYY-MM-DD 여야 합니다 (받은 값 '{text}').");
    }
}
