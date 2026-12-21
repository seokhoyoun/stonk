using System.Globalization;
using System.Text.Json;

namespace Stonk.Backtest.Cli.MfHistory;

/// <summary>
/// One market of the KRX Open API daily trading files the research PC keeps (stonk#120): <c>stk_bydd_trd</c>
/// (유가증권 일별매매정보) and <c>ksq_bydd_trd</c> (코스닥 일별매매정보), one file per weekday,
/// <c>&lt;folder&gt;/&lt;service&gt;/YYYYMMDD.json</c>, the answer as received.
/// </summary>
public sealed record KrxMarket(string Service, string Market)
{
    public static readonly KrxMarket Kospi = new("stk_bydd_trd", "KOSPI");
    public static readonly KrxMarket Kosdaq = new("ksq_bydd_trd", "KOSDAQ");
    public static readonly KrxMarket[] All = [Kospi, Kosdaq];

    public string FileOf(string folder, DateOnly day) =>
        Path.Combine(folder, Service, day.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + ".json");
}

/// <summary>One row of a KRX daily trading file, as this tool reads it. Numbers are null when blank or <c>-</c>.</summary>
public sealed record KrxRow(string Code, string? Isin, string Name, long? Close, decimal? ChangePercent, long? MarketCap, long? ListedShares)
{
    /// <summary>A foreign company: by its ISIN when the file gives one, else by the short code (foreign shares are 9xxxxx).</summary>
    public bool Foreign => Isin is { Length: > 0 } isin ? !isin.StartsWith("KR", StringComparison.Ordinal) : Code.StartsWith('9');
}

/// <summary>What one KRX file came to: its rows (none on a closed day), the outer key and the field names seen.</summary>
public sealed record KrxFile(IReadOnlyList<KrxRow> Rows, string? OuterKey, IReadOnlyList<string> Fields, int Skipped);

/// <summary>
/// Reads a KRX Open API daily trading answer. The layout is assumed from the Open API's published form until the
/// operations team confirms it (stonk#120): an object whose array <c>OutBlock_1</c> holds one object per share, with
/// <c>BAS_DD</c>, <c>ISU_CD</c>, <c>ISU_NM</c>, <c>TDD_CLSPRC</c>, <c>FLUC_RT</c>, <c>MKTCAP</c> and <c>LIST_SHRS</c>;
/// numbers as strings that may hold commas, or as JSON numbers. To stay usable whichever way it turns out: any
/// outer key holding an array of objects is taken when <c>OutBlock_1</c> is not there, as is a bare array; the
/// share code may be the short code (<c>005930</c>, <c>A005930</c>) or the ISIN (<c>KR7005930003</c>, whose
/// 4th–9th characters are the short code); a closed day may be an empty array, an object with no array, or an
/// empty file.
/// </summary>
public static class KrxDailyFile
{
    public const string DefaultOuterKey = "OutBlock_1";

    public static readonly string[] CodeFields = ["ISU_CD", "ISU_SRT_CD"];
    public const string IsinField = "ISU_CD";
    public const string NameField = "ISU_NM";
    public const string CloseField = "TDD_CLSPRC";
    public const string ChangeField = "FLUC_RT";
    public const string MarketCapField = "MKTCAP";
    public const string SharesField = "LIST_SHRS";

    public static KrxFile Read(ReadOnlySpan<byte> json)
    {
        if (json.Trim((byte)' ').Trim("\r\n\t"u8).IsEmpty)
        {
            return new KrxFile([], null, [], 0);
        }

        using var doc = JsonDocument.Parse(json.ToArray());
        var root = doc.RootElement;
        string? outer = null;
        JsonElement? array = null;
        if (root.ValueKind == JsonValueKind.Array)
        {
            array = root;
        }
        else if (root.ValueKind == JsonValueKind.Object)
        {
            if (root.TryGetProperty(DefaultOuterKey, out var block) && block.ValueKind == JsonValueKind.Array)
            {
                (outer, array) = (DefaultOuterKey, block);
            }
            else
            {
                foreach (var p in root.EnumerateObject())
                {
                    if (p.Value.ValueKind == JsonValueKind.Array)
                    {
                        (outer, array) = (p.Name, p.Value);
                        break;
                    }
                }
            }
        }
        else
        {
            throw new JsonException("KRX 파일의 맨 바깥이 객체도 배열도 아닙니다.");
        }

        if (array is not { } items)
        {
            return new KrxFile([], outer, [], 0);
        }

        var rows = new List<KrxRow>();
        var fields = new SortedSet<string>(StringComparer.Ordinal);
        var skipped = 0;
        foreach (var item in items.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                skipped++;
                continue;
            }

            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var p in item.EnumerateObject())
            {
                fields.Add(p.Name);
                values[p.Name] = p.Value.ValueKind == JsonValueKind.Null ? string.Empty : p.Value.ToString();
            }

            if (ToRow(values) is { } row)
            {
                rows.Add(row);
            }
            else
            {
                skipped++;
            }
        }

        return new KrxFile(rows, outer, [.. fields], skipped);
    }

    private static KrxRow? ToRow(Dictionary<string, string> values)
    {
        string? isin = null;
        string? code = null;
        foreach (var field in CodeFields)
        {
            var text = values.GetValueOrDefault(field)?.Trim() ?? string.Empty;
            if (text.Length == 12 && char.IsAsciiLetter(text[0]) && char.IsAsciiLetter(text[1]))
            {
                isin ??= text;
                code ??= text.StartsWith("KR", StringComparison.Ordinal) ? text[3..9] : null;
            }
            else if (MarketDay.Normalize(text) is { Length: 6 } shortCode)
            {
                code ??= shortCode;
            }
        }

        if (code is null)
        {
            return null;
        }

        var name = values.GetValueOrDefault(NameField)?.Trim();
        return new KrxRow(
            code,
            isin,
            string.IsNullOrEmpty(name) ? code : name,
            Long(values.GetValueOrDefault(CloseField)),
            Number(values.GetValueOrDefault(ChangeField)),
            Long(values.GetValueOrDefault(MarketCapField)),
            Long(values.GetValueOrDefault(SharesField)));
    }

    /// <summary>Text or a JSON number, maybe with commas; blank or <c>-</c> is none.</summary>
    public static decimal? Number(string? text)
    {
        text = text?.Replace(",", string.Empty, StringComparison.Ordinal).Trim();
        return decimal.TryParse(text, NumberStyles.Number | NumberStyles.AllowExponent, CultureInfo.InvariantCulture, out var value) ? value : null;
    }

    private static long? Long(string? text) => Number(text) is { } d ? (long)Math.Round(d) : null;

    /// <summary>
    /// The day's two markets as data.go.kr's two answers would hold them (the shape <see cref="DataGoRows"/> reads):
    /// the price answer with every row (<c>srtnCd</c>, <c>isinCd</c> when KRX gave one, <c>itmsNm</c>, <c>mrktCtg</c>,
    /// <c>clpr</c>, <c>fltRt</c>, <c>mrktTotAmt</c>, <c>lstgStCnt</c>), and a listed-items answer with the common
    /// shares only (short code ending in 0, the screener's rule), as data.go.kr's leaves preferred shares out. KRX has
    /// no 법인등록번호, so <c>crno</c> is not there and DART is tied by share code and name. Where KRX gave no ISIN,
    /// <c>krxKorean</c> carries whether the company is Korean (<see cref="KrxRow.Foreign"/>).
    /// </summary>
    public static (byte[] Prices, byte[] Listed) ToDataGo(DateOnly day, IEnumerable<(KrxMarket Market, KrxRow Row)> rows)
    {
        var basDt = day.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        var prices = new List<Dictionary<string, string>>();
        var listed = new List<Dictionary<string, string>>();
        foreach (var (market, row) in rows)
        {
            var price = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["basDt"] = basDt,
                ["srtnCd"] = row.Code,
                ["isinCd"] = row.Isin ?? string.Empty,
                ["itmsNm"] = row.Name,
                ["mrktCtg"] = market.Market,
                ["clpr"] = Text(row.Close),
                ["fltRt"] = row.ChangePercent?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
                ["mrktTotAmt"] = Text(row.MarketCap),
                ["lstgStCnt"] = Text(row.ListedShares)
            };
            if (row.Isin is null)
            {
                price[MarketDay.KrxKoreanField] = row.Foreign ? "N" : "Y";
            }

            prices.Add(price);
            if (row.Code[5] == '0')
            {
                listed.Add(new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["basDt"] = basDt,
                    ["srtnCd"] = "A" + row.Code,
                    ["isinCd"] = row.Isin ?? string.Empty,
                    ["mrktCtg"] = market.Market,
                    ["itmsNm"] = row.Name
                });
            }
        }

        return (Answer(prices), Answer(listed));
    }

    private static string Text(long? value) => value?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;

    private static byte[] Answer(List<Dictionary<string, string>> items) => JsonSerializer.SerializeToUtf8Bytes(new
    {
        response = new
        {
            header = new { resultCode = "00", resultMsg = "KRX daily trading (converted)" },
            body = new { numOfRows = items.Count, pageNo = 1, totalCount = items.Count, items = items.Count == 0 ? (object)string.Empty : new { item = items } }
        }
    });
}

/// <summary>
/// Where a day's prices come from (docs/magic-formula-history.md, "KRX 일별매매정보"): data.go.kr's answers in
/// <c>raw/datago/</c>, or the KRX daily trading files <c>fetch --krx</c> converted to the same shape in
/// <c>derived/krx/</c>. data.go.kr wins from <see cref="DataGoFrom"/> and on any day it has rows; KRX fills the
/// days before, which data.go.kr answers empty. The day summaries are merged the same way; a KRX day's summary
/// carries <see cref="MarketDay.Source"/> <see cref="MarketDay.SourceKrx"/>.
/// </summary>
public static class PriceDays
{
    /// <summary>The first day data.go.kr has every share (stonk#120).</summary>
    public static readonly DateOnly DataGoFrom = new(2020, 1, 2);

    /// <summary>The KRX days' summaries, written by <c>fetch --krx</c>.</summary>
    public const string KrxSummaryPath = "derived/krx-days.json";

    public static readonly string KrxFolder = Path.Combine(MfHistoryStore.Derived, "krx");

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    /// <summary><c>derived/krx/&lt;name&gt;/&lt;yyyy&gt;/&lt;yyyyMMdd&gt;.json.gz</c>: a KRX day in data.go.kr's shape.</summary>
    public static string KrxPath(DataGoApi api, DateOnly day) =>
        Path.Combine(KrxFolder, api.Name, day.Year.ToString(CultureInfo.InvariantCulture),
            day.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + ".json.gz");

    /// <summary>The file holding <paramref name="api"/>'s answer of a day whose summary is <paramref name="summary"/>.</summary>
    public static string PathOf(DataGoApi api, DateOnly day, MarketDay? summary) =>
        summary?.Source == MarketDay.SourceKrx ? KrxPath(api, day) : api.RawPath(day);

    /// <summary>The KRX summaries: empty when none, null when the file cannot be read.</summary>
    public static Dictionary<string, MarketDay>? ReadKrxSummaries(MfHistoryStore store)
    {
        var path = store.PathOf(KrxSummaryPath);
        if (!File.Exists(path))
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, MarketDay>>(File.ReadAllBytes(path), JsonOptions) ?? [];
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static void WriteKrxSummaries(MfHistoryStore store, IDictionary<string, MarketDay> days) =>
        store.WriteAtomic(KrxSummaryPath, JsonSerializer.SerializeToUtf8Bytes(new SortedDictionary<string, MarketDay>(days, StringComparer.Ordinal), JsonOptions));

    /// <summary>Whether data.go.kr's summary of a day stands over KRX's: from <see cref="DataGoFrom"/>, or a day it has rows.</summary>
    public static bool DataGoWins(DateOnly day, MarketDay dataGo) => day >= DataGoFrom || !dataGo.Closed;

    /// <summary>
    /// data.go.kr's summaries with KRX's filling the days data.go.kr does not have (or has empty before
    /// <see cref="DataGoFrom"/>); null when either file cannot be read.
    /// </summary>
    public static Dictionary<string, MarketDay>? ReadSummaries(MfHistoryStore store)
    {
        var dataGo = MarketFetch.ReadSummaries(store);
        var krx = ReadKrxSummaries(store);
        if (dataGo is null || krx is null)
        {
            return null;
        }

        return Merge(dataGo, krx);
    }

    public static Dictionary<string, MarketDay> Merge(Dictionary<string, MarketDay> dataGo, Dictionary<string, MarketDay> krx)
    {
        var merged = new Dictionary<string, MarketDay>(dataGo, StringComparer.Ordinal);
        foreach (var (key, day) in krx)
        {
            if (dataGo.TryGetValue(key, out var d)
                && DataGoWins(DateOnly.ParseExact(key, "yyyy-MM-dd", CultureInfo.InvariantCulture), d))
            {
                continue;
            }

            merged[key] = day;
        }

        return merged;
    }
}
