using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Stonk.Backtest.Search;

/// <summary>What <see cref="SearchCheckpoint.Open"/> found.</summary>
public enum CheckpointStart
{
    /// <summary>No saved state: the search starts from the beginning.</summary>
    Fresh = 0,

    /// <summary>A saved state of the same settings and data: the search goes on from it.</summary>
    Resumed = 1,

    /// <summary>A saved state of other settings or other data: not used; the search starts over and replaces it.</summary>
    Mismatch = 2,

    /// <summary>A file that could not be read: not used; the search starts over and replaces it.</summary>
    Unreadable = 3
}

/// <summary>
/// The search's saved state, so a search cut off (a restarted machine, Ctrl+C) goes on
/// where it stopped instead of starting over (docs/rule-search.md, "이어 하기").
///
/// What is saved is every backtest already finished: its stretch of days, its rule
/// and numbers, and its result; and the search time after each generation, so the time
/// limit counts only real search time across runs and a run the limit stopped stops at
/// the same generation when it is run again (docs/rule-blocks.md 5.4). The search itself keeps no other state worth saving:
/// its random numbers come from the seed, and every step after that depends only on
/// results. So a resumed search runs the same steps from the start, takes the results
/// it already has from here instead of running those backtests again, and ends with
/// the same ranking, to the byte, as a search that was never cut off.
///
/// The state is used only by a search with the same <see cref="Fingerprint"/>: the same
/// settings (all but the number of threads), the same bars, the same watchlist and the
/// same build of the tool. It is written after every generation, whole, to a temporary
/// file that then replaces the old one, so a cut-off write leaves the previous state.
/// </summary>
public sealed class SearchCheckpoint
{
    public const string FileName = "search-checkpoint.json";
    private const string Kind = "stonk-search-checkpoint";
    private const int Version = 2;

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never
    };

    private readonly Lock _gate = new();
    private readonly Dictionary<string, Entry> _entries;
    private readonly List<long> _searchTicks;
    private bool _dirty;

    private SearchCheckpoint(string path, string fingerprint, Dictionary<string, Entry> entries, List<long>? searchTicks = null)
    {
        Path = path;
        Fingerprint = fingerprint;
        _entries = entries;
        _searchTicks = searchTicks ?? [];
    }

    public string Path { get; }

    /// <summary>The settings and data this state belongs to (<see cref="RuleSearch.Fingerprint"/>).</summary>
    public string Fingerprint { get; }

    /// <summary>Finished backtests held.</summary>
    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _entries.Count;
            }
        }
    }

    /// <summary>An empty state at <paramref name="path"/> that replaces whatever is there on the first save.</summary>
    public static SearchCheckpoint Create(string path, string fingerprint)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentException.ThrowIfNullOrEmpty(fingerprint);
        return new SearchCheckpoint(path, fingerprint, new Dictionary<string, Entry>(StringComparer.Ordinal));
    }

    /// <summary>
    /// Opens the state at <paramref name="path"/> for a search with <paramref name="fingerprint"/>.
    /// A missing file, or one of another search, gives an empty state that will replace it on the first save.
    /// </summary>
    public static SearchCheckpoint Open(string path, string fingerprint, out CheckpointStart start)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentException.ThrowIfNullOrEmpty(fingerprint);
        if (!File.Exists(path))
        {
            start = CheckpointStart.Fresh;
            return new SearchCheckpoint(path, fingerprint, new Dictionary<string, Entry>(StringComparer.Ordinal));
        }

        Saved? saved;
        try
        {
            saved = JsonSerializer.Deserialize<Saved>(File.ReadAllBytes(path), Json);
        }
        catch (JsonException)
        {
            saved = null;
        }

        if (saved is null || saved.Kind != Kind || saved.Version != Version || saved.Entries is null || saved.SearchTicks is null)
        {
            start = CheckpointStart.Unreadable;
            return new SearchCheckpoint(path, fingerprint, new Dictionary<string, Entry>(StringComparer.Ordinal));
        }

        if (!string.Equals(saved.Fingerprint, fingerprint, StringComparison.Ordinal))
        {
            start = CheckpointStart.Mismatch;
            return new SearchCheckpoint(path, fingerprint, new Dictionary<string, Entry>(StringComparer.Ordinal));
        }

        start = CheckpointStart.Resumed;
        var entries = new Dictionary<string, Entry>(StringComparer.Ordinal);
        foreach (var entry in saved.Entries)
        {
            entries[KeyOf(entry.Result.From, entry.Result.To, entry.Candidate)] = entry;
        }

        return new SearchCheckpoint(path, fingerprint, entries, saved.SearchTicks);
    }

    /// <summary>
    /// The search time counted after the <paramref name="generation"/>-th generation (from 0, in the
    /// order the search runs them over folds and rule types) of the run this state was saved by
    /// (docs/rule-blocks.md 5.4).
    /// </summary>
    public bool TryGetSearchTime(int generation, out TimeSpan total)
    {
        lock (_gate)
        {
            if (generation >= 0 && generation < _searchTicks.Count)
            {
                total = TimeSpan.FromTicks(_searchTicks[generation]);
                return true;
            }
        }

        total = TimeSpan.Zero;
        return false;
    }

    /// <summary>Notes the search time after the next generation (<paramref name="generation"/> must be the number already held).</summary>
    public void AddSearchTime(int generation, TimeSpan total)
    {
        lock (_gate)
        {
            if (generation != _searchTicks.Count)
            {
                throw new InvalidOperationException($"Search time of generation {generation} added after {_searchTicks.Count}.");
            }

            _searchTicks.Add(total.Ticks);
            _dirty = true;
        }
    }

    /// <summary>A finished backtest of <paramref name="candidate"/> (<see cref="RuleSearch.KeyOf"/>) from <paramref name="from"/> to <paramref name="to"/>.</summary>
    public bool TryGet(DateOnly from, DateOnly to, string candidate, out PartResult result, out bool synthetic)
    {
        lock (_gate)
        {
            if (_entries.TryGetValue(KeyOf(from, to, candidate), out var entry))
            {
                result = entry.Result;
                synthetic = entry.Synthetic;
                return true;
            }
        }

        result = null!;
        synthetic = false;
        return false;
    }

    public void Add(string candidate, PartResult result, bool synthetic)
    {
        ArgumentNullException.ThrowIfNull(result);
        lock (_gate)
        {
            _entries[KeyOf(result.From, result.To, candidate)] = new Entry(candidate, result, synthetic);
            _dirty = true;
        }
    }

    /// <summary>Writes the state if anything was added since the last save, replacing the file in one step.</summary>
    public void Save()
    {
        byte[] bytes;
        lock (_gate)
        {
            if (!_dirty)
            {
                return;
            }

            var entries = _entries.OrderBy(e => e.Key, StringComparer.Ordinal).Select(e => e.Value).ToList();
            bytes = JsonSerializer.SerializeToUtf8Bytes(new Saved(Kind, Version, Fingerprint, entries, [.. _searchTicks]), Json);
            _dirty = false;
        }

        var directory = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(Path));
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var temporary = Path + ".tmp";
        using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            stream.Write(bytes);

            // On disk before the rename, so a power cut cannot leave a renamed but empty file.
            stream.Flush(flushToDisk: true);
        }

        File.Move(temporary, Path, overwrite: true);
    }

    private static string KeyOf(DateOnly from, DateOnly to, string candidate) =>
        string.Create(CultureInfo.InvariantCulture, $"{from:yyyyMMdd}|{to:yyyyMMdd}|{candidate}");

    private sealed record Entry(string Candidate, PartResult Result, bool Synthetic);

    /// <param name="SearchTicks">The search time after each generation, in ticks (docs/rule-blocks.md 5.4).</param>
    private sealed record Saved(string Kind, int Version, string Fingerprint, List<Entry>? Entries, List<long>? SearchTicks);
}
