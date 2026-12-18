using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Stonk.Screener.Parsing;

/// <summary>
/// Reads Naver's mobile stock pages (m.stock.naver.com/api/stocks/...): the market-cap
/// list, the industry groups and the shares of one industry. These are unofficial pages;
/// anything that does not look as expected is a <see cref="SourceFormatException"/>.
/// </summary>
public static partial class NaverParser
{
    public sealed record ListPage(IReadOnlyList<ListedStock> Stocks, int TotalCount, int RawCount);

    public sealed record IndustryGroup(int Number, string Name, int TotalCount);

    public sealed record IndustryPage(IReadOnlyList<string> Codes, int TotalCount, int RawCount);

    /// <summary>
    /// One page of <c>/api/stocks/marketValue/{KOSPI|KOSDAQ}</c>. Only shares
    /// (<c>stockEndType == "stock"</c>) are kept; ETFs, ETNs and the like are dropped.
    /// <see cref="ListPage.RawCount"/> counts every row, for paging.
    /// </summary>
    public static ListPage ParseMarketValuePage(string json, string market)
    {
        using var doc = Parse(json, "Naver market-cap list");
        var root = doc.RootElement;
        var total = RequireInt(root, "totalCount", "Naver market-cap list");
        if (!root.TryGetProperty("stocks", out var stocks) || stocks.ValueKind != JsonValueKind.Array)
        {
            throw new SourceFormatException("Naver market-cap list has no 'stocks' array.");
        }

        List<ListedStock> result = [];
        var raw = 0;
        foreach (var s in stocks.EnumerateArray())
        {
            raw++;
            if (Str(s, "stockEndType") != "stock")
            {
                continue;
            }

            var code = Str(s, "itemCode");
            var name = Str(s, "stockName");
            if (!IsKrxCode(code) || string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            var cap = ParseLong(Str(s, "marketValueRaw"));
            var price = ParseLong(Str(s, "closePriceRaw")) ?? ParseLong(Str(s, "closePrice"));
            if (cap is null or <= 0 || price is null or <= 0)
            {
                continue;
            }

            result.Add(new ListedStock(
                code,
                name.Trim(),
                market,
                cap.Value,
                price.Value,
                ParseDecimal(Str(s, "fluctuationsRatio")),
                ParseKoreanDate(Str(s, "localTradedAt"))));
        }

        return new ListPage(result, total, raw);
    }

    /// <summary>The industry groups of <c>/api/stocks/industry</c>.</summary>
    public static IReadOnlyList<IndustryGroup> ParseIndustryGroups(string json)
    {
        using var doc = Parse(json, "Naver industry groups");
        if (!doc.RootElement.TryGetProperty("groups", out var groups) || groups.ValueKind != JsonValueKind.Array)
        {
            throw new SourceFormatException("Naver industry groups have no 'groups' array.");
        }

        List<IndustryGroup> result = [];
        foreach (var g in groups.EnumerateArray())
        {
            if (g.TryGetProperty("no", out var no) && no.TryGetInt32(out var number)
                && Str(g, "name") is { Length: > 0 } name)
            {
                var count = g.TryGetProperty("totalCount", out var tc) && tc.TryGetInt32(out var c) ? c : 0;
                result.Add(new IndustryGroup(number, name.Trim(), count));
            }
        }

        return result;
    }

    /// <summary>One page of <c>/api/stocks/industry/{no}</c>: the share codes in it.</summary>
    public static IndustryPage ParseIndustryPage(string json)
    {
        using var doc = Parse(json, "Naver industry page");
        var root = doc.RootElement;
        var total = RequireInt(root, "totalCount", "Naver industry page");
        if (!root.TryGetProperty("stocks", out var stocks) || stocks.ValueKind != JsonValueKind.Array)
        {
            throw new SourceFormatException("Naver industry page has no 'stocks' array.");
        }

        List<string> codes = [];
        var raw = 0;
        foreach (var s in stocks.EnumerateArray())
        {
            raw++;
            if (Str(s, "itemCode") is { } code && IsKrxCode(code))
            {
                codes.Add(code);
            }
        }

        return new IndustryPage(codes, total, raw);
    }

    /// <summary>A KRX short code (005930, 0126Z0). Codes go into request addresses, so nothing else passes.</summary>
    public static bool IsKrxCode([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] string? code)
        => code is not null && KrxCodeRegex().IsMatch(code);

    [GeneratedRegex(@"^[0-9][0-9A-Z]{5}$", RegexOptions.CultureInvariant)]
    private static partial Regex KrxCodeRegex();

    internal static JsonDocument Parse(string json, string what)
    {
        try
        {
            return JsonDocument.Parse(json);
        }
        catch (JsonException ex)
        {
            throw new SourceFormatException($"{what} is not JSON: {ex.Message}");
        }
    }

    private static int RequireInt(JsonElement root, string name, string what)
        => root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var e) && e.TryGetInt32(out var v)
            ? v
            : throw new SourceFormatException($"{what} has no '{name}'.");

    internal static string? Str(JsonElement e, string name)
        => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;

    internal static long? ParseLong(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var cleaned = text.Replace(",", "", StringComparison.Ordinal).Trim();
        return long.TryParse(cleaned, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var v) ? v : null;
    }

    internal static decimal? ParseDecimal(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var cleaned = text.Replace(",", "", StringComparison.Ordinal).Trim();
        return decimal.TryParse(cleaned, NumberStyles.Number, CultureInfo.InvariantCulture, out var v) ? v : null;
    }

    private static DateOnly? ParseKoreanDate(string? text)
        => DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var at)
            ? DateOnly.FromDateTime(at.ToOffset(TimeSpan.FromHours(9)).DateTime)
            : null;
}

/// <summary>A source answered, but not in the shape this program knows.</summary>
public sealed class SourceFormatException(string message) : Exception(message);
