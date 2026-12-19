using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Stonk.Worker.MarketData;

/// <summary>
/// <c>state/extra.json</c>: what the server learned about each (symbol, day) of the research PC's lists of
/// missing bars, and which archives of extra bars it wrote (<see cref="ExtraBars"/>). Kept across lists and
/// restarts, so a pair that has an answer is never asked for again, whichever list names it next.
/// </summary>
public sealed class ExtraBarsState
{
    public const string FileName = "extra.json";

    /// <summary>The bars came and were written into <c>extra/</c>.</summary>
    public const string Fetched = "fetched";

    /// <summary>The broker answered, but with no regular-session bar that day.</summary>
    public const string NoBars = "no-bars";

    /// <summary>The broker said twice that it does not know the symbol: none of its days is asked for.</summary>
    public const string UnknownSymbol = "unknown-symbol";

    /// <summary>Every attempt failed (<see cref="ExtraBars.AttemptsBeforeGivingUp"/>). A new list may name it again.</summary>
    public const string Failed = "failed";

    /// <summary>The server's own recording has the day (<c>minute/</c>): the daily archive carries it.</summary>
    public const string OnServer = "on-server";

    /// <summary>Not answered yet; has failed attempts.</summary>
    public const string Pending = "pending";

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault
    };

    private readonly string _path;
    private Document _document = new();

    private ExtraBarsState(string path)
    {
        _path = path;
    }

    /// <summary>The list the pairs were last planned from.</summary>
    public string? RequestId
    {
        get => _document.RequestId;
        set => _document.RequestId = value;
    }

    /// <summary>Loads the state, or starts empty when the file is missing or unreadable.</summary>
    public static ExtraBarsState Load(string stateDirectory)
    {
        var state = new ExtraBarsState(Path.Combine(stateDirectory, FileName));
        try
        {
            if (File.Exists(state._path)
                && JsonSerializer.Deserialize<Document>(File.ReadAllText(state._path), JsonOptions) is { Version: 1 } document)
            {
                document.Pairs ??= new(StringComparer.Ordinal);
                document.Archives ??= new(StringComparer.Ordinal);
                state._document = document;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // A lost state only costs some repeated questions; the files in extra/ still count as fetched.
            state._document = new Document();
        }

        return state;
    }

    public PairEntry? Get(string symbol, DateOnly date) =>
        _document.Pairs!.TryGetValue(symbol, out var dates) && dates.TryGetValue(Format(date), out var entry) ? entry : null;

    /// <summary>The pair has its answer (anything but pending).</summary>
    public bool IsSettled(string symbol, DateOnly date) => Get(symbol, date) is { Status: not Pending };

    /// <summary>The broker does not know the symbol (found on an earlier day or list).</summary>
    public bool IsUnknownSymbol(string symbol) =>
        _document.Pairs!.TryGetValue(symbol, out var dates) && dates.Values.Any(e => e.Status == UnknownSymbol);

    /// <summary>The broker has answered a day of the symbol (with bars or without): it knows the symbol.</summary>
    public bool HasBarsAnswer(string symbol) =>
        _document.Pairs!.TryGetValue(symbol, out var dates) && dates.Values.Any(e => e.Status is Fetched or NoBars);

    public void Set(string symbol, DateOnly date, string status, int attempts = 0)
    {
        if (!_document.Pairs!.TryGetValue(symbol, out var dates))
        {
            dates = new SortedDictionary<string, PairEntry>(StringComparer.Ordinal);
            _document.Pairs[symbol] = dates;
        }

        dates[Format(date)] = new PairEntry { Status = status, Attempts = attempts };
    }

    /// <summary>Every pair with an entry, by symbol then day.</summary>
    public IEnumerable<(string Symbol, DateOnly Date, PairEntry Entry)> Pairs()
    {
        foreach (var (symbol, dates) in _document.Pairs!.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            foreach (var (date, entry) in dates)
            {
                yield return (symbol, DateOnly.ParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture), entry);
            }
        }
    }

    public IReadOnlyDictionary<string, ArchiveEntry> Archives => _document.Archives!;

    public void AddArchive(string name, ArchiveEntry entry) => _document.Archives![name] = entry;

    /// <summary>The symbols of <paramref name="date"/> that are in an archive (not one lost before its upload).</summary>
    public HashSet<string> ArchivedSymbols(DateOnly date)
    {
        var key = Format(date);
        return _document.Archives!.Values
            .Where(a => a.Date == key && !a.Lost)
            .SelectMany(a => a.Symbols ?? [])
            .ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>The number the next archive of <paramref name="date"/> gets: never one used before.</summary>
    public int NextNumber(DateOnly date)
    {
        var key = Format(date);
        return _document.Archives!.Values.Where(a => a.Date == key).Select(a => a.Number).DefaultIfEmpty(0).Max() + 1;
    }

    /// <summary>Writes the state through a temporary file, so a crash leaves the old one intact.</summary>
    public void Save()
    {
        var directory = Path.GetDirectoryName(_path)!;
        Directory.CreateDirectory(directory);
        var temporary = Path.Combine(directory, $".{FileName}.{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(_document, JsonOptions) + "\n", Utf8NoBom);
            File.Move(temporary, _path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary))
            {
                File.Delete(temporary);
            }
        }
    }

    private static string Format(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    public sealed class PairEntry
    {
        public string Status { get; set; } = Pending;

        public int Attempts { get; set; }
    }

    public sealed class ArchiveEntry
    {
        public string Date { get; set; } = string.Empty;

        public int Number { get; set; }

        public List<string>? Symbols { get; set; }

        public long Bytes { get; set; }

        public string Sha256 { get; set; } = string.Empty;

        /// <summary>stonk-data-sync confirmed it on the remote; its files left the server.</summary>
        public bool Uploaded { get; set; }

        /// <summary>Gone from the outbox before any confirmation: its symbols go into a new number.</summary>
        public bool Lost { get; set; }
    }

    private sealed class Document
    {
        public int Version { get; set; } = 1;

        public string? RequestId { get; set; }

        public Dictionary<string, SortedDictionary<string, PairEntry>>? Pairs { get; set; } = new(StringComparer.Ordinal);

        public Dictionary<string, ArchiveEntry>? Archives { get; set; } = new(StringComparer.Ordinal);
    }
}
