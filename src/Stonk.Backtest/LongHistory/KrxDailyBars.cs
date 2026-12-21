using System.Globalization;
using System.Text.Json;
using Stonk.Core.MarketData;
using Stonk.Core.Models;

namespace Stonk.Backtest.LongHistory;

/// <summary>One row of a KRX daily trading file as the long daily folder needs it (docs/long-history.md 2.4).</summary>
/// <param name="Bar">The day's bar, or <c>null</c> on a day without trades (open, high or low not positive: a halt).</param>
/// <param name="Change">KRX's <c>CMPPREVDD_PRC</c> (대비): the close minus the day's base price.</param>
/// <param name="ListedShares">KRX's <c>LIST_SHRS</c>, or <c>null</c>.</param>
public sealed record KrxDailyRow(string Symbol, decimal Close, decimal? Change, long Volume, long? ListedShares, DailyBar? Bar);

/// <summary>
/// Reads the KRX Open API daily trading files the operations team keeps (stonk#120, #141):
/// <c>&lt;folder&gt;/stk_bydd_trd/YYYYMMDD.json</c> (유가증권) and <c>&lt;folder&gt;/ksq_bydd_trd/YYYYMMDD.json</c>
/// (코스닥), each <c>{"OutBlock_1": [ ... ]}</c> with one object per share (<c>ISU_CD</c> the six-character short code,
/// <c>TDD_OPNPRC</c>, <c>TDD_HGPRC</c>, <c>TDD_LWPRC</c>, <c>TDD_CLSPRC</c>, <c>CMPPREVDD_PRC</c>, <c>ACC_TRDVOL</c>,
/// <c>LIST_SHRS</c>; numbers as strings, maybe with commas). A closed day is <c>{"OutBlock_1": []}</c>. The prices are
/// the prices that traded that day (not adjusted), like data.go.kr's and Toss's <c>adjusted=false</c>.
/// </summary>
public static class KrxDailyBars
{
    public const string OuterKey = "OutBlock_1";
    public static readonly IReadOnlyList<string> Services = ["stk_bydd_trd", "ksq_bydd_trd"];

    /// <summary>The days a KRX folder has a file of, in both markets. A day with only one market's file is an error.</summary>
    public static IReadOnlyList<DateOnly> ListDays(string folder)
    {
        var perService = Services.Select(service =>
        {
            var directory = Path.Combine(folder, service);
            if (!Directory.Exists(directory))
            {
                throw new InvalidOperationException($"KRX folder '{folder}' has no '{service}' folder.");
            }

            return Directory.EnumerateFiles(directory, "*.json")
                .Select(f => DateOnly.TryParseExact(Path.GetFileNameWithoutExtension(f), "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : (DateOnly?)null)
                .OfType<DateOnly>()
                .ToHashSet();
        }).ToList();

        var onlyOne = perService[0].Except(perService[1]).Concat(perService[1].Except(perService[0])).Order().ToList();
        if (onlyOne.Count > 0)
        {
            throw new InvalidDataException(
                $"KRX folder '{folder}': {onlyOne.Count} day(s) have only one market's file (first {onlyOne[0]:yyyy-MM-dd}). Both markets are needed, or a day would lose a market's symbols.");
        }

        return [.. perService[0].Order()];
    }

    public static string FileOf(string folder, string service, DateOnly day) =>
        Path.Combine(folder, service, day.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + ".json");

    /// <summary>
    /// Both markets of a day, one row per symbol (a symbol in both markets keeps its first, 유가증권, row and counts as a
    /// duplicate). Rows without a usable code or close are counted as unreadable.
    /// </summary>
    public static (IReadOnlyList<KrxDailyRow> Rows, int Unreadable, int Duplicates) ReadDay(string folder, DateOnly day)
    {
        var rows = new Dictionary<string, KrxDailyRow>(StringComparer.Ordinal);
        int unreadable = 0, duplicates = 0;
        foreach (var service in Services)
        {
            var (read, bad) = Parse(File.ReadAllBytes(FileOf(folder, service, day)), day);
            unreadable += bad;
            foreach (var row in read)
            {
                if (!rows.TryAdd(row.Symbol, row))
                {
                    duplicates++;
                }
            }
        }

        return ([.. rows.Values.OrderBy(r => r.Symbol, StringComparer.Ordinal)], unreadable, duplicates);
    }

    /// <summary>One KRX answer: its rows and how many could not be read.</summary>
    public static (IReadOnlyList<KrxDailyRow> Rows, int Unreadable) Parse(ReadOnlySpan<byte> json, DateOnly day)
    {
        if (json.Trim(" \r\n\t"u8).IsEmpty)
        {
            return ([], 0);
        }

        using var doc = JsonDocument.Parse(json.ToArray());
        if (doc.RootElement.ValueKind != JsonValueKind.Object
            || !doc.RootElement.TryGetProperty(OuterKey, out var items)
            || items.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidDataException($"A KRX daily trading file of {day:yyyy-MM-dd} has no '{OuterKey}' array.");
        }

        var rows = new List<KrxDailyRow>();
        var unreadable = 0;
        foreach (var item in items.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || ToRow(item, day) is not { } row)
            {
                unreadable++;
                continue;
            }

            rows.Add(row);
        }

        return (rows, unreadable);
    }

    private static KrxDailyRow? ToRow(JsonElement item, DateOnly day)
    {
        var code = Text(item, "ISU_CD")?.Trim() ?? string.Empty;
        if (code.Length == 7 && code[0] == 'A')
        {
            code = code[1..];
        }

        var close = Number(Text(item, "TDD_CLSPRC"));
        var volume = Number(Text(item, "ACC_TRDVOL"));
        if (!MinuteBarFile.IsValidSymbol(code) || close is not > 0m || volume is not >= 0m)
        {
            return null;
        }

        var open = Number(Text(item, "TDD_OPNPRC"));
        var high = Number(Text(item, "TDD_HGPRC"));
        var low = Number(Text(item, "TDD_LWPRC"));
        var shares = (long)decimal.Truncate(volume.Value);
        DailyBar? bar = null;
        if (open is > 0m && high is > 0m && low is > 0m
            && DailyBarFile.DescribeProblem(open.Value, high.Value, low.Value, close.Value, shares) is null)
        {
            bar = new DailyBar(code, day, open.Value, high.Value, low.Value, close.Value, shares);
        }

        var listed = Number(Text(item, "LIST_SHRS"));
        return new KrxDailyRow(code, close.Value, Number(Text(item, "CMPPREVDD_PRC")), shares, listed is > 0m ? (long)listed.Value : null, bar);
    }

    private static string? Text(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null ? value.ToString() : null;

    /// <summary>Text or a JSON number, maybe with commas; blank or <c>-</c> is none.</summary>
    private static decimal? Number(string? text)
    {
        text = text?.Replace(",", string.Empty, StringComparison.Ordinal).Trim();
        return decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out var value) ? value : null;
    }
}
