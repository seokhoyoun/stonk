using System.Globalization;
using System.Text.Json;

namespace Stonk.Screener.Parsing;

/// <summary>
/// Reads Daum Finance (finance.daum.net/api/...): the quote of one share
/// (<c>/api/quotes/A{code}</c>) and its recent quarterly results
/// (<c>/api/quote/A{code}/financials</c>, <c>data.QUARTER[]</c>, dated by the first day
/// of the quarter's last month, figures in KRW).
/// </summary>
public static class DaumParser
{
    public static DaumQuote ParseQuote(string json)
    {
        using var doc = NaverParser.Parse(json, "Daum quote");
        var root = doc.RootElement;
        var price = Number(root, "tradePrice");
        var cap = Number(root, "marketCap");
        var shares = Number(root, "listedShareCount");
        if (price is null or <= 0 || cap is null or <= 0)
        {
            throw new SourceFormatException("Daum quote has no positive 'tradePrice' and 'marketCap'.");
        }

        DateOnly? tradeDate = null;
        if (NaverParser.Str(root, "tradeDate") is { } text
            && DateOnly.TryParseExact(text, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
        {
            tradeDate = d;
        }

        return new DaumQuote(
            (long)decimal.Round(price.Value),
            (long)decimal.Round(cap.Value),
            shares is null ? 0 : (long)shares.Value,
            tradeDate);
    }

    /// <summary>Quarterly operating income, oldest first. Quarters without a figure are left out.</summary>
    public static IReadOnlyList<QuarterValue> ParseQuarterlyOperatingIncome(string json)
    {
        using var doc = NaverParser.Parse(json, "Daum financials");
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object
            || !data.TryGetProperty("QUARTER", out var quarters) || quarters.ValueKind != JsonValueKind.Array)
        {
            throw new SourceFormatException("Daum financials have no 'data.QUARTER' array.");
        }

        List<QuarterValue> result = [];
        foreach (var q in quarters.EnumerateArray())
        {
            if (NaverParser.Str(q, "date") is not { } dateText
                || !DateOnly.TryParseExact(dateText, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
                || Number(q, "operatingProfit") is not { } profit)
            {
                continue;
            }

            result.Add(new QuarterValue(new QuarterEnd(date.Year, date.Month), profit));
        }

        result.Sort((a, b) => a.Quarter.CompareTo(b.Quarter));
        return result;
    }

    private static decimal? Number(JsonElement e, string name)
        => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v)
            && v.ValueKind == JsonValueKind.Number && v.TryGetDecimal(out var d)
            ? d
            : null;
}
