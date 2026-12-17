using System.Globalization;

namespace Stonk.Core.MarketData;

/// <summary>
/// The folder layout of minute-bar data (docs/minute-bar-format.md):
/// <c>&lt;root&gt;/&lt;YYYY-MM-DD&gt;/&lt;SYMBOL&gt;.csv</c>.
/// </summary>
public sealed class MinuteBarStore
{
    private const string DateFormat = "yyyy-MM-dd";

    public MinuteBarStore(string rootDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);
        RootDirectory = rootDirectory;
    }

    public string RootDirectory { get; }

    public string GetDateDirectory(DateOnly date) =>
        Path.Combine(RootDirectory, date.ToString(DateFormat, CultureInfo.InvariantCulture));

    public string GetPath(DateOnly date, string symbol)
    {
        if (!MinuteBarFile.IsValidSymbol(symbol))
        {
            throw new ArgumentException($"'{symbol}' is not a 6-character KRX stock code.", nameof(symbol));
        }

        return Path.Combine(GetDateDirectory(date), symbol + MinuteBarFile.FileExtension);
    }

    /// <summary>Trading dates that have a folder, oldest first. Folders with other names are ignored.</summary>
    public IReadOnlyList<DateOnly> ListDates()
    {
        if (!Directory.Exists(RootDirectory))
        {
            return [];
        }

        var dates = new List<DateOnly>();
        foreach (var directory in Directory.EnumerateDirectories(RootDirectory))
        {
            if (DateOnly.TryParseExact(
                    Path.GetFileName(directory),
                    DateFormat,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.None,
                    out var date))
            {
                dates.Add(date);
            }
        }

        dates.Sort();
        return dates.AsReadOnly();
    }

    /// <summary>Symbols that have a file on <paramref name="date"/>, in ordinal order.</summary>
    public IReadOnlyList<string> ListSymbols(DateOnly date)
    {
        var directory = GetDateDirectory(date);
        if (!Directory.Exists(directory))
        {
            return [];
        }

        var symbols = new List<string>();
        foreach (var file in Directory.EnumerateFiles(directory, "*" + MinuteBarFile.FileExtension))
        {
            var symbol = Path.GetFileNameWithoutExtension(file);
            if (MinuteBarFile.IsValidSymbol(symbol))
            {
                symbols.Add(symbol);
            }
        }

        symbols.Sort(StringComparer.Ordinal);
        return symbols.AsReadOnly();
    }

    public bool Exists(DateOnly date, string symbol) => File.Exists(GetPath(date, symbol));

    /// <summary>
    /// Reads one file, or returns <c>null</c> when it does not exist. The symbol and
    /// date written inside the file must match its place in the folder layout.
    /// </summary>
    public MinuteBarFileContent? TryRead(DateOnly date, string symbol)
    {
        var path = GetPath(date, symbol);
        if (!File.Exists(path))
        {
            return null;
        }

        var content = MinuteBarFile.Read(path);
        if (content.Symbol != symbol || content.Date != date)
        {
            throw new MinuteBarFormatException(
                $"the file says symbol={content.Symbol} date={content.Date:yyyy-MM-dd}, but its path says {symbol} {date:yyyy-MM-dd}.",
                path,
                1);
        }

        return content;
    }

    public void Write(DateOnly date, string symbol, string source, IEnumerable<Models.MinuteBar> bars) =>
        MinuteBarFile.Write(GetPath(date, symbol), symbol, date, source, bars);
}
