using System.Text.Json;
using System.Text.RegularExpressions;

namespace Stonk.Screener.Parsing;

/// <summary>
/// Reads WiseReport's statement data (navercomp.wisereport.co.kr/v2/company/cF3002.aspx,
/// quarterly, rpt=0 income statement, rpt=1 balance sheet). Columns are labelled like
/// <c>"2026/09&lt;br /&gt;(IFRS연결)"</c>; an estimate carries <c>(E)</c> and is left out, as is
/// any column that is not K-IFRS. Figures come in 억원 (100 million KRW, <c>UNT_TYP</c> 2)
/// and are returned in KRW; rows in any other unit are ignored.
/// </summary>
public static partial class WiseReportParser
{
    /// <summary>억원.</summary>
    public const int HundredMillionUnit = 2;

    private const decimal HundredMillion = 100_000_000m;

    public static WiseReportStatement Parse(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            throw new SourceFormatException("WiseReport returned an empty answer (the page's session key was not accepted).");
        }

        using var doc = NaverParser.Parse(json, "WiseReport statement");
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("YYMM", out var yymm) || yymm.ValueKind != JsonValueKind.Array
            || !root.TryGetProperty("DATA", out var data) || data.ValueKind != JsonValueKind.Array)
        {
            throw new SourceFormatException("WiseReport statement has no 'YYMM' and 'DATA' arrays.");
        }

        // Column i of YYMM is DATA{i+1} in each row.
        List<(QuarterEnd Quarter, string Field)> columns = [];
        var index = 0;
        foreach (var label in yymm.EnumerateArray())
        {
            index++;
            if (label.ValueKind != JsonValueKind.String)
            {
                continue;
            }

            var text = label.GetString() ?? "";
            var m = ColumnRegex().Match(text);
            if (!m.Success || m.Groups["est"].Success || !text.Contains("IFRS", StringComparison.Ordinal))
            {
                continue;
            }

            var quarter = new QuarterEnd(int.Parse(m.Groups["y"].Value), int.Parse(m.Groups["m"].Value));
            if (quarter.Month is < 1 or > 12)
            {
                continue;
            }

            columns.Add((quarter, "DATA" + index));
        }

        columns.Sort((a, b) => a.Quarter.CompareTo(b.Quarter));
        var accounts = new Dictionary<string, decimal?[]>(StringComparer.Ordinal);
        foreach (var row in data.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Object
                || NaverParser.Str(row, "ACCODE") is not { Length: > 0 } code
                || !row.TryGetProperty("UNT_TYP", out var unit) || !unit.TryGetInt32(out var unitType)
                || unitType != HundredMillionUnit)
            {
                continue;
            }

            var values = new decimal?[columns.Count];
            for (var i = 0; i < columns.Count; i++)
            {
                if (row.TryGetProperty(columns[i].Field, out var v) && v.ValueKind == JsonValueKind.Number
                    && v.TryGetDecimal(out var amount))
                {
                    values[i] = decimal.Round(amount * HundredMillion, 0, MidpointRounding.AwayFromZero);
                }
            }

            accounts[code] = values;
        }

        return new WiseReportStatement(columns.Select(c => c.Quarter).ToList(), accounts);
    }

    /// <summary>The page key (<c>encparam</c>) the company page hands its data requests.</summary>
    public static string? FindPageKey(string html)
    {
        var m = PageKeyRegex().Match(html ?? "");
        return m.Success ? m.Groups["key"].Value : null;
    }

    [GeneratedRegex(@"^(?<y>\d{4})/(?<m>\d{2})(?<est>\(E\))?", RegexOptions.CultureInvariant)]
    private static partial Regex ColumnRegex();

    [GeneratedRegex(@"encparam\s*:\s*'(?<key>[A-Za-z0-9+/=_-]{8,200})'", RegexOptions.CultureInvariant)]
    private static partial Regex PageKeyRegex();
}
