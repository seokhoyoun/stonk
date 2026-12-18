using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Stonk.Worker.MarketData;

/// <summary>
/// The trading days whose recorded bars were freed from the server after their daily archive
/// was confirmed uploaded (<c>state/released.json</c>, docs/market-data.md). The backfill does
/// not fetch these days again: Google Drive and the research machine hold them.
/// </summary>
public sealed class ReleasedDays
{
    public const string FileName = "released.json";

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly string _path;
    private readonly SortedDictionary<string, int> _days = new(StringComparer.Ordinal);

    private ReleasedDays(string path)
    {
        _path = path;
    }

    public int Count => _days.Count;

    /// <summary>Loads the list, or starts empty when the file is missing or unreadable.</summary>
    public static ReleasedDays Load(string stateDirectory)
    {
        var released = new ReleasedDays(Path.Combine(stateDirectory, FileName));
        try
        {
            if (File.Exists(released._path))
            {
                var document = JsonSerializer.Deserialize<Document>(File.ReadAllText(released._path));
                foreach (var (date, symbols) in document?.Days ?? [])
                {
                    if (DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
                    {
                        released._days[date] = symbols;
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // A lost list costs at most a fetch of days that are already uploaded.
            released._days.Clear();
        }

        return released;
    }

    public bool Contains(DateOnly date) => _days.ContainsKey(Format(date));

    /// <summary>Notes a freed day with the number of symbol files it had.</summary>
    public void Add(DateOnly date, int symbols) => _days[Format(date)] = symbols;

    /// <summary>Writes the list through a temporary file, so a crash leaves the old one intact.</summary>
    public void Save()
    {
        var document = new Document { Version = 1, Days = new Dictionary<string, int>(_days, StringComparer.Ordinal) };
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

        public Dictionary<string, int>? Days { get; set; }
    }
}
