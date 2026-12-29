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
    /// <summary>Stage of the daily-base search (docs/daily-base-search.md 3.3, D5).</summary>
    public const string StageDaily = "daily";
    /// <summary>Stage of the minute-addon search (docs/daily-base-search.md 3.3, D6).</summary>
    public const string StageAddon = "addon";
    private const string Kind = "stonk-search-ledger";
    private const int Version = 1;

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never
    };

    private readonly Lock _gate = new();
    private readonly List<Entry> _entries;
    private List<GateRead>? _gateReads;

    private TrialLedger(string? path, List<Entry> entries, List<GateRead>? gateReads = null)
    {
        Path = path;
        _entries = entries;
        _gateReads = gateReads;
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
            saved.Searches.Any(e => e is null || string.IsNullOrEmpty(e.Fingerprint) || e.HoldoutReads is null || e.CandidatesTried < 0) ||
            saved.GateReads?.Any(g => g is null || string.IsNullOrEmpty(g.Key) || string.IsNullOrEmpty(g.Candidate)) == true)
        {
            throw new InvalidDataException($"The trial ledger {path} is not a version {Version} ledger.");
        }

        return new TrialLedger(path, saved.Searches, saved.GateReads);
    }

    /// <summary>Candidates tried by the other searches of this held-back stretch (and stage, when set).</summary>
    public int EarlierTrials(string fingerprint, DateOnly holdoutFrom, DateOnly holdoutTo, string? stage = null)
    {
        lock (_gate)
        {
            return Others(fingerprint, holdoutFrom, holdoutTo, stage).Sum(e => e.CandidatesTried);
        }
    }

    /// <summary>The other searches of this held-back stretch (and stage, when set).</summary>
    public int EarlierSearches(string fingerprint, DateOnly holdoutFrom, DateOnly holdoutTo, string? stage = null)
    {
        lock (_gate)
        {
            return Others(fingerprint, holdoutFrom, holdoutTo, stage).Count();
        }
    }

    /// <summary>Records the candidates this search tried; a search run again keeps the larger count.</summary>
    public void RecordTrials(string fingerprint, DateOnly from, DateOnly to, DateOnly holdoutFrom, DateOnly holdoutTo, int candidatesTried, string? stage = null)
    {
        lock (_gate)
        {
            var entry = Own(fingerprint, from, to, holdoutFrom, holdoutTo, stage);
            entry.CandidatesTried = Math.Max(entry.CandidatesTried, candidatesTried);
        }
    }

    /// <summary>
    /// Records that this search's pick <paramref name="candidate"/> reads the held-back stretch, and
    /// returns how many times it has been read by any search of the same stage (each search's different picks each count once), this one included.
    /// </summary>
    public int RecordHoldoutRead(string fingerprint, DateOnly from, DateOnly to, DateOnly holdoutFrom, DateOnly holdoutTo, string candidate, string? stage = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(candidate);
        lock (_gate)
        {
            var entry = Own(fingerprint, from, to, holdoutFrom, holdoutTo, stage);
            if (!entry.HoldoutReads.Contains(candidate, StringComparer.Ordinal))
            {
                entry.HoldoutReads.Add(candidate);
            }

            return _entries
                .Where(e => e.HoldoutFrom == holdoutFrom && e.HoldoutTo == holdoutTo && string.Equals(e.Stage, stage, StringComparison.Ordinal))
                .Sum(e => e.HoldoutReads.Count);
        }
    }

    /// <summary>
    /// The finished long-history gate read of <paramref name="key"/> (docs/long-history.md 4.2 point 1), or <c>null</c>
    /// when there is none: the same search's pick is never read again, its earlier verdict stands.
    /// </summary>
    public GateRead? FinishedGateRead(string key) => FinishedGateRead(g => string.Equals(g.Key, key, StringComparison.Ordinal));

    /// <summary>The last finished gate read <paramref name="match"/> accepts, or <c>null</c>.</summary>
    public GateRead? FinishedGateRead(Func<GateRead, bool> match)
    {
        ArgumentNullException.ThrowIfNull(match);
        lock (_gate)
        {
            return _gateReads?.LastOrDefault(g => g.Verdict is not null && match(g));
        }
    }

    /// <summary>
    /// Records, before anything of the gate is read, that <paramref name="candidate"/> reads the gate period (4.2 point 2;
    /// a read cut short still counts), and returns how many reads that period and criteria version now have (K), this one included.
    /// </summary>
    public int RecordGateRead(string key, string candidate, DateOnly from, DateOnly to, string dataVersion, string criteriaVersion)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        ArgumentException.ThrowIfNullOrEmpty(candidate);
        lock (_gate)
        {
            _gateReads ??= [];
            _gateReads.Add(new GateRead
            {
                Key = key, Candidate = candidate, From = from, To = to, DataVersion = dataVersion, CriteriaVersion = criteriaVersion
            });
            return GateReadCountLocked(from, to, criteriaVersion);
        }
    }

    /// <summary>How many times the gate period from <paramref name="from"/> to <paramref name="to"/> (and <paramref name="criteriaVersion"/>, when given) has been read (K).</summary>
    public int GateReadCount(DateOnly from, DateOnly to, string? criteriaVersion = null)
    {
        lock (_gate)
        {
            return GateReadCountLocked(from, to, criteriaVersion);
        }
    }

    /// <summary>Writes the verdict onto the last unfinished read of <paramref name="key"/>.</summary>
    public void RecordGateVerdict(string key, string verdict)
    {
        ArgumentException.ThrowIfNullOrEmpty(verdict);
        lock (_gate)
        {
            var read = _gateReads?.LastOrDefault(g => string.Equals(g.Key, key, StringComparison.Ordinal) && g.Verdict is null)
                       ?? throw new InvalidOperationException($"No unfinished gate read of {key} is in the ledger.");
            read.Verdict = verdict;
        }
    }

    private int GateReadCountLocked(DateOnly from, DateOnly to, string? criteriaVersion) =>
        _gateReads?.Count(g => g.From == from && g.To == to
            && (criteriaVersion is null || string.Equals(g.CriteriaVersion, criteriaVersion, StringComparison.Ordinal))) ?? 0;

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
            bytes = JsonSerializer.SerializeToUtf8Bytes(new Saved(Kind, Version, _entries, _gateReads), Json);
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

    private IEnumerable<Entry> Others(string fingerprint, DateOnly holdoutFrom, DateOnly holdoutTo, string? stage) =>
        _entries.Where(e =>
            e.HoldoutFrom == holdoutFrom
            && e.HoldoutTo == holdoutTo
            && string.Equals(e.Stage, stage, StringComparison.Ordinal)
            && !string.Equals(e.Fingerprint, fingerprint, StringComparison.Ordinal));

    private Entry Own(string fingerprint, DateOnly from, DateOnly to, DateOnly holdoutFrom, DateOnly holdoutTo, string? stage)
    {
        ArgumentException.ThrowIfNullOrEmpty(fingerprint);
        var entry = _entries.FirstOrDefault(e =>
            string.Equals(e.Fingerprint, fingerprint, StringComparison.Ordinal)
            && string.Equals(e.Stage, stage, StringComparison.Ordinal));
        if (entry is null)
        {
            entry = new Entry { Fingerprint = fingerprint, Stage = stage, From = from, To = to, HoldoutFrom = holdoutFrom, HoldoutTo = holdoutTo };
            _entries.Add(entry);
        }

        return entry;
    }

    /// <summary>One search: its fingerprint, optional stage (<c>daily</c>, <c>addon</c>), its period and held-back stretch, the candidates it tried, the picks that read the held-back stretch.</summary>
    private sealed class Entry
    {
        public string Fingerprint { get; set; } = "";

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Stage { get; set; }

        public DateOnly From { get; set; }

        public DateOnly To { get; set; }

        public DateOnly HoldoutFrom { get; set; }

        public DateOnly HoldoutTo { get; set; }

        public int CandidatesTried { get; set; }

        public List<string> HoldoutReads { get; set; } = [];
    }

    /// <summary>
    /// One read of the long-history gate period (docs/long-history.md 4.2): which search (or hand-written recipe) and
    /// which pick, the period, the data and criteria versions, and the verdict once it is known (<c>null</c> while
    /// reading, and forever when the read was cut short: it still counts in K).
    /// </summary>
    public sealed class GateRead
    {
        public string Key { get; set; } = "";

        public string Candidate { get; set; } = "";

        public DateOnly From { get; set; }

        public DateOnly To { get; set; }

        public string DataVersion { get; set; } = "";

        public string CriteriaVersion { get; set; } = "";

        public string? Verdict { get; set; }
    }

    private sealed record Saved(
        string Kind,
        int Version,
        List<Entry>? Searches,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] List<GateRead>? GateReads = null);
}
