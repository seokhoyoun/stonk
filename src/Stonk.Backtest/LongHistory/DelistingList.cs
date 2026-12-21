using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Stonk.Core.MarketData;

namespace Stonk.Backtest.LongHistory;

/// <summary>One delisting of KIND's list: a (code, date) pair (stonk#135: a code may be delisted more than once).</summary>
public sealed record DelistingEvent(string Symbol, DateOnly Date);

/// <summary>
/// KIND's 상장폐지현황 (stonk#135) as the long daily folder keeps it (<c>delisted.csv</c>: <c>symbol,date</c>, no company
/// names or reasons), and the rule the gate uses with it (docs/long-history.md 2.5): a holding still held after its
/// symbol's last daily bar is <b>delisted</b> when the list has a delisting of that code on or after that last bar; it
/// is then worth 0 from the trading day after the last bar. A code whose bars go on after a delisting (a move from
/// 코스닥 to 유가증권, a relisting) is not stuck, so the delisting does not touch it.
/// </summary>
public sealed partial class DelistingList
{
    public const string FileName = "delisted.csv";
    public const string Header = "symbol,date";

    private readonly Dictionary<string, List<DateOnly>> _bySymbol;

    public DelistingList(IEnumerable<DelistingEvent> events)
    {
        ArgumentNullException.ThrowIfNull(events);
        Events = [.. events.Distinct().OrderBy(e => e.Symbol, StringComparer.Ordinal).ThenBy(e => e.Date)];
        _bySymbol = Events.GroupBy(e => e.Symbol, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Select(e => e.Date).ToList(), StringComparer.Ordinal);
    }

    public IReadOnlyList<DelistingEvent> Events { get; }

    /// <summary>The first delisting of <paramref name="symbol"/> on or after <paramref name="lastBar"/>, or <c>null</c>.</summary>
    public DateOnly? DelistedOnOrAfter(string symbol, DateOnly lastBar)
    {
        if (_bySymbol.TryGetValue(symbol, out var dates))
        {
            foreach (var date in dates)
            {
                if (date >= lastBar)
                {
                    return date;
                }
            }
        }

        return null;
    }

    /// <summary>The list in a long daily folder, or <c>null</c> when the folder has none.</summary>
    public static DelistingList? Load(string longDailyFolder)
    {
        var path = Path.Combine(longDailyFolder, FileName);
        return File.Exists(path) ? Parse(File.ReadAllText(path, Encoding.UTF8), path) : null;
    }

    public byte[] ToBytes()
    {
        var b = new StringBuilder(Header).Append('\n');
        foreach (var e in Events)
        {
            b.Append(e.Symbol).Append(',').Append(e.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).Append('\n');
        }

        return new UTF8Encoding(false).GetBytes(b.ToString());
    }

    public static DelistingList Parse(string text, string? path = null)
    {
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (lines.Length == 0 || lines[0] != Header)
        {
            throw new InvalidDataException($"{path ?? FileName}: the first line must be '{Header}'.");
        }

        return new DelistingList(lines.Skip(1).Select(line =>
        {
            var f = line.Split(',');
            return f.Length == 2 && DateOnly.TryParseExact(f[1], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
                ? new DelistingEvent(f[0], date)
                : throw new InvalidDataException($"{path ?? FileName}: '{line}' is not 'symbol,date'.");
        }));
    }

    /// <summary>
    /// KIND's download (<c>forward=delcompany_down</c>): an <c>.xls</c>-named HTML table, EUC-KR (cp949) or UTF-8, with the
    /// columns 번호, 회사명, 종목코드, 폐지일자, 폐지사유, 비고. Only 종목코드 and 폐지일자 are kept. A row whose code or date
    /// cannot be read is counted, not kept.
    /// </summary>
    public static (IReadOnlyList<DelistingEvent> Events, int Rows, int Unreadable) ReadKind(byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        var html = Decode(bytes);
        int? codeColumn = null, dateColumn = null;
        var events = new List<DelistingEvent>();
        int rows = 0, unreadable = 0;
        foreach (Match tr in RowPattern().Matches(html))
        {
            var cells = CellPattern().Matches(tr.Groups[1].Value).Select(m => CellText(m.Groups[2].Value)).ToList();
            if (codeColumn is null)
            {
                var code = cells.FindIndex(c => c == "종목코드");
                var date = cells.FindIndex(c => c == "폐지일자");
                if (code >= 0 && date >= 0)
                {
                    (codeColumn, dateColumn) = (code, date);
                }

                continue;
            }

            if (cells.Count == 0)
            {
                continue;
            }

            rows++;
            var symbol = cells.ElementAtOrDefault(codeColumn.Value) ?? string.Empty;
            var day = (cells.ElementAtOrDefault(dateColumn!.Value) ?? string.Empty).Replace('/', '-').Replace('.', '-');
            if (symbol.Length == 7 && symbol[0] == 'A')
            {
                symbol = symbol[1..];
            }

            if (MinuteBarFile.IsValidSymbol(symbol)
                && DateOnly.TryParseExact(day, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
            {
                events.Add(new DelistingEvent(symbol, parsed));
            }
            else
            {
                unreadable++;
            }
        }

        if (codeColumn is null)
        {
            throw new InvalidDataException("No table with the columns 종목코드 and 폐지일자 (is this KIND's 상장폐지현황 download?).");
        }

        return (events, rows, unreadable);
    }

    private static string Decode(byte[] bytes)
    {
        try
        {
            return new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            return CodePagesEncodingProvider.Instance.GetEncoding(949)!.GetString(bytes);
        }
    }

    private static string CellText(string inner) =>
        WebUtility.HtmlDecode(TagPattern().Replace(inner, string.Empty)).Replace(' ', ' ').Trim();

    [GeneratedRegex(@"<tr\b[^>]*>(.*?)</tr>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex RowPattern();

    [GeneratedRegex(@"<(td|th)\b[^>]*>(.*?)</\1>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex CellPattern();

    [GeneratedRegex(@"<[^>]+>")]
    private static partial Regex TagPattern();
}
