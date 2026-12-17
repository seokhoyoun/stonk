using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Stonk.Worker.MarketData;

/// <summary>
/// What the backfill has learned that the bar files themselves do not show: the
/// symbol-days the broker answered with no bars (holidays, days before a listing,
/// days older than the broker keeps). Without this they would be asked for again
/// on every pass. A day that has bars needs no entry: its file is the record.
/// </summary>
public sealed class BackfillState
{
    public const string FileName = "backfill.json";

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly string _path;
    private readonly Dictionary<string, SortedSet<string>> _empty = new(StringComparer.Ordinal);

    private BackfillState(string path)
    {
        _path = path;
    }

    public int EmptyCount => _empty.Values.Sum(v => v.Count);

    /// <summary>Loads the state, or starts empty when the file is missing or unreadable.</summary>
    public static BackfillState Load(string stateDirectory)
    {
        var state = new BackfillState(Path.Combine(stateDirectory, FileName));
        try
        {
            if (File.Exists(state._path))
            {
                var document = JsonSerializer.Deserialize<Document>(File.ReadAllText(state._path));
                foreach (var (symbol, dates) in document?.Empty ?? [])
                {
                    state._empty[symbol] = new SortedSet<string>(dates ?? [], StringComparer.Ordinal);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // A lost state file only costs some repeated questions to the broker.
            state._empty.Clear();
        }

        return state;
    }

    public bool IsKnownEmpty(string symbol, DateOnly date) =>
        _empty.TryGetValue(symbol, out var dates) && dates.Contains(Format(date));

    public void MarkEmpty(string symbol, DateOnly date)
    {
        if (!_empty.TryGetValue(symbol, out var dates))
        {
            dates = new SortedSet<string>(StringComparer.Ordinal);
            _empty[symbol] = dates;
        }

        dates.Add(Format(date));
    }

    /// <summary>Writes the state through a temporary file, so a crash leaves the old one intact.</summary>
    public void Save()
    {
        var document = new Document
        {
            Version = 1,
            Empty = _empty.OrderBy(e => e.Key, StringComparer.Ordinal).ToDictionary(e => e.Key, e => e.Value.ToList())
        };
        var directory = Path.GetDirectoryName(_path)!;
        Directory.CreateDirectory(directory);
        var temporary = Path.Combine(directory, $".{FileName}.{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(document, JsonOptions) + "\n", Utf8NoBom);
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

    private sealed class Document
    {
        public int Version { get; set; }

        public Dictionary<string, List<string>>? Empty { get; set; }
    }
}
