namespace Stonk.Backtest.Cli.MfHistory;

/// <summary>
/// The mf-history folder on the research PC (docs/magic-formula-history.md, 4): <c>raw/</c>,
/// <c>state/</c>, <c>derived/</c>, <c>feeds/</c>, <c>reports/</c>. Every file goes in through
/// <see cref="WriteAtomic"/>: written whole under a temporary name, then renamed into place, and
/// refused if it holds one of the API keys.
/// </summary>
public sealed class MfHistoryStore(string root, SecretRedactor redactor)
{
    public const string Raw = "raw";
    public const string State = "state";
    public const string Derived = "derived";
    public const string Feeds = "feeds";
    public const string Reports = "reports";

    public static readonly string[] Folders = [Raw, State, Derived, Feeds, Reports];

    public string Root { get; } = Path.GetFullPath(root);

    public string BudgetPath => Path.Combine(Root, State, DailyBudget.FileName);

    public string PathOf(string relative)
    {
        var full = Path.GetFullPath(Path.Combine(Root, relative));
        var inside = Root.EndsWith(Path.DirectorySeparatorChar) ? Root : Root + Path.DirectorySeparatorChar;
        if (!full.StartsWith(inside, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"'{relative}'은(는) mf-history 폴더 밖입니다.");
        }

        return full;
    }

    /// <summary>Writes <paramref name="bytes"/> to <paramref name="relative"/> (under the folder) atomically.</summary>
    public void WriteAtomic(string relative, ReadOnlySpan<byte> bytes)
    {
        if (redactor.Contains(bytes))
        {
            throw new InvalidOperationException(
                $"'{relative}'에 쓸 내용에 API 키가 들어 있어 쓰지 않았습니다. 받은 응답이나 만든 파일에 키가 섞였습니다.");
        }

        AtomicFile.Write(PathOf(relative), bytes);
    }

    /// <summary>
    /// Writes <paramref name="bytes"/> gzip-compressed (the raw answers, <c>raw/…json.gz</c>). The key check is
    /// made on the plain bytes, where a key would be readable, not on the compressed ones.
    /// </summary>
    public void WriteGzipAtomic(string relative, ReadOnlySpan<byte> bytes)
    {
        if (redactor.Contains(bytes))
        {
            throw new InvalidOperationException(
                $"'{relative}'에 쓸 내용에 API 키가 들어 있어 쓰지 않았습니다. 받은 응답이나 만든 파일에 키가 섞였습니다.");
        }

        using var compressed = new MemoryStream();
        using (var gzip = new System.IO.Compression.GZipStream(compressed, System.IO.Compression.CompressionLevel.Optimal, leaveOpen: true))
        {
            gzip.Write(bytes);
        }

        AtomicFile.Write(PathOf(relative), compressed.ToArray());
    }

    /// <summary>
    /// Writes a feed (<c>feeds/D.json</c>) the way the screener puts its feed in place: a temporary file in the same
    /// folder (not <c>*.json</c>, so <c>--feed-history</c> never reads it), read back with the worker's own reader,
    /// then renamed. Refused, like every other file, if it holds a key.
    /// </summary>
    public Task WriteFeedAsync(string relative, byte[] bytes, CancellationToken ct)
    {
        if (redactor.Contains(bytes))
        {
            throw new InvalidOperationException($"'{relative}'에 쓸 내용에 API 키가 들어 있어 쓰지 않았습니다.");
        }

        var path = PathOf(relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        return Stonk.Screener.Publishing.FeedPublisher.WriteAtomicAsync(path, bytes, ct);
    }

    /// <summary>Reads a file written by <see cref="WriteGzipAtomic"/>, uncompressed.</summary>
    public byte[] ReadGzip(string relative)
    {
        using var file = File.OpenRead(PathOf(relative));
        using var gzip = new System.IO.Compression.GZipStream(file, System.IO.Compression.CompressionMode.Decompress);
        using var plain = new MemoryStream();
        gzip.CopyTo(plain);
        return plain.ToArray();
    }

    public bool Exists(string relative) => File.Exists(PathOf(relative));

    /// <summary>The number of files under one top folder (0 when it is not there yet). Temporary files are not counted.</summary>
    public int CountFiles(string folder)
    {
        var path = Path.Combine(Root, folder);
        return Directory.Exists(path)
            ? Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories).Count(f => !AtomicFile.IsTemporary(f))
            : 0;
    }
}

/// <summary>Write whole under a temporary name in the same folder, flush, then rename over the target.</summary>
public static class AtomicFile
{
    private const string TemporarySuffix = ".tmp";

    public static bool IsTemporary(string path)
    {
        var name = Path.GetFileName(path);
        return name.StartsWith('.') && name.EndsWith(TemporarySuffix, StringComparison.Ordinal);
    }

    public static void Write(string path, ReadOnlySpan<byte> bytes)
    {
        var full = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(full)!;
        Directory.CreateDirectory(directory);
        var temporary = Path.Combine(directory, $".{Path.GetFileName(full)}.{Guid.NewGuid():N}{TemporarySuffix}");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }

            File.Move(temporary, full, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary))
            {
                File.Delete(temporary);
            }
        }
    }
}
