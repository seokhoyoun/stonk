using System.Text.Json;
using System.Text.Json.Serialization;

namespace Stonk.Backtest.Search;

/// <summary>
/// The trial ledger (docs/rule-blocks.md 3.1): how many candidates the searches written to
/// one output folder tried, and which ones read the held-back stretch, per held-back stretch.
///
/// Running the search again on the same days with another seed or other options, and
/// keeping the run that looks best, is choosing among more candidates; so is reading the
/// held-back stretch again with another pick. The ledger turns that into N: the check
/// part's deflated Sharpe ratio counts every candidate tried by any search of the same
/// held-back stretch, and the held-back stretch's own counts every time it was read.
/// When new days push the held-back stretch forward, the count starts over with it.
///
/// One entry per search (<see cref="RuleSearch.Fingerprint"/>): running the same search
/// again (resuming, or after a larger time limit) does not add a search, only the
/// candidates it tried beyond those already counted. The file is written whole to a
/// temporary file that then replaces the old one. A file that cannot be read is not
/// replaced: the search stops instead of counting from zero.
/// </summary>
public sealed class TrialLedger
{
    public const string FileName = "search-ledger.json";
    private const string Kind = "stonk-search-ledger";
    private const int Version = 1;

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never
    };

    private readonly Lock _gate = new();
    private readonly List<Entry> _entries;

    private TrialLedger(string? path, List<Entry> entries)
    {
        Path = path;
        _entries = entries;
    }

    /// <summary>Where it is saved; <c>null</c> for a ledger kept in memory only.</summary>
    public string? Path { get; }

    /// <summary>Searches recorded, over every held-back stretch.</summary>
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

    /// <summary>An empty ledger that is never written (for tests and for one-off calls).</summary>
    public static TrialLedger InMemory() => new(null, []);

    /// <summary>The ledger at <paramref name="path"/>; empty when there is no file yet.</summary>
    /// <exception cref="InvalidDataException">The file exists but is not a ledger this tool can read.</exception>
    public static TrialLedger Open(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        if (!File.Exists(path))
        {
            return new TrialLedger(path, []);
        }

        Saved? saved;
        try
        {
            saved = JsonSerializer.Deserialize<Saved>(File.ReadAllBytes(path), Json);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"The trial ledger {path} cannot be read: {ex.Message}", ex);
        }

        if (saved is null || saved.Kind != Kind || saved.Version != Version || saved.Searches is null ||
            saved.Searches.Any(e => e is null || string.IsNullOrEmpty(e.Fingerprint) || e.HoldoutReads is null || e.CandidatesTried < 0))
        {
            throw new InvalidDataException($"The trial ledger {path} is not a version {Version} ledger.");
        }

        return new TrialLedger(path, saved.Searches);
    }

    /// <summary>Candidates tried by the other searches of this held-back stretch.</summary>
    public int EarlierTrials(string fingerprint, DateOnly holdoutFrom, DateOnly holdoutTo)
    {
        lock (_gate)
        {
            return Others(fingerprint, holdoutFrom, holdoutTo).Sum(e => e.CandidatesTried);
        }
    }

    /// <summary>The other searches of this held-back stretch.</summary>
    public int EarlierSearches(string fingerprint, DateOnly holdoutFrom, DateOnly holdoutTo)
    {
        lock (_gate)
        {
            return Others(fingerprint, holdoutFrom, holdoutTo).Count();
        }
    }

    /// <summary>Records the candidates this search tried; a search run again keeps the larger count.</summary>
    public void RecordTrials(string fingerprint, DateOnly from, DateOnly to, DateOnly holdoutFrom, DateOnly holdoutTo, int candidatesTried)
    {
        lock (_gate)
        {
            var entry = Own(fingerprint, from, to, holdoutFrom, holdoutTo);
            entry.CandidatesTried = Math.Max(entry.CandidatesTried, candidatesTried);
        }
    }

    /// <summary>
    /// Records that this search's pick <paramref name="candidate"/> reads the held-back stretch, and
    /// returns how many times it has been read by any search (each search's different picks each count once), this one included.
    /// </summary>
    public int RecordHoldoutRead(string fingerprint, DateOnly from, DateOnly to, DateOnly holdoutFrom, DateOnly holdoutTo, string candidate)
    {
        ArgumentException.ThrowIfNullOrEmpty(candidate);
        lock (_gate)
        {
            var entry = Own(fingerprint, from, to, holdoutFrom, holdoutTo);
            if (!entry.HoldoutReads.Contains(candidate, StringComparer.Ordinal))
            {
                entry.HoldoutReads.Add(candidate);
            }

            return _entries.Where(e => e.HoldoutFrom == holdoutFrom && e.HoldoutTo == holdoutTo).Sum(e => e.HoldoutReads.Count);
        }
    }

    /// <summary>Writes the ledger (nothing for one kept in memory).</summary>
    public void Save()
    {
        if (Path is null)
        {
            return;
        }

        byte[] bytes;
        lock (_gate)
        {
            bytes = JsonSerializer.SerializeToUtf8Bytes(new Saved(Kind, Version, _entries), Json);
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
            stream.Flush(flushToDisk: true);
        }

        File.Move(temporary, Path, overwrite: true);
    }

    private IEnumerable<Entry> Others(string fingerprint, DateOnly holdoutFrom, DateOnly holdoutTo) =>
        _entries.Where(e => e.HoldoutFrom == holdoutFrom && e.HoldoutTo == holdoutTo && !string.Equals(e.Fingerprint, fingerprint, StringComparison.Ordinal));

    private Entry Own(string fingerprint, DateOnly from, DateOnly to, DateOnly holdoutFrom, DateOnly holdoutTo)
    {
        ArgumentException.ThrowIfNullOrEmpty(fingerprint);
        var entry = _entries.FirstOrDefault(e => string.Equals(e.Fingerprint, fingerprint, StringComparison.Ordinal));
        if (entry is null)
        {
            entry = new Entry { Fingerprint = fingerprint, From = from, To = to, HoldoutFrom = holdoutFrom, HoldoutTo = holdoutTo };
            _entries.Add(entry);
        }

        return entry;
    }

    /// <summary>One search: its fingerprint, its period and held-back stretch, the candidates it tried, the picks that read the held-back stretch.</summary>
    private sealed class Entry
    {
        public string Fingerprint { get; set; } = "";

        public DateOnly From { get; set; }

        public DateOnly To { get; set; }

        public DateOnly HoldoutFrom { get; set; }

        public DateOnly HoldoutTo { get; set; }

        public int CandidatesTried { get; set; }

        public List<string> HoldoutReads { get; set; } = [];
    }

    private sealed record Saved(string Kind, int Version, List<Entry>? Searches);
}
