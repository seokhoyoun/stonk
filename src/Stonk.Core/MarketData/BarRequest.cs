using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Stonk.Core.MarketData;

/// <summary>
/// A list of missing minute bars ("빠진 분봉 목록", docs/bar-request-format.md): which (symbol, day) pairs the
/// research PC has no bars for, for the server to fetch. It holds share codes and dates only: no prices, no
/// ranks, no keys. The research PC writes it (<c>stonk-research mf-history bars-request</c>), the server checks
/// it with the same <see cref="BarRequestFile"/> before it may replace the list in use.
/// </summary>
public sealed record BarRequest(string RequestId, DateTimeOffset CreatedAt, IReadOnlyList<BarRequestItem> Items)
{
    /// <summary>Number of (symbol, day) pairs.</summary>
    public int PairCount => Items.Sum(i => i.Dates.Count);
}

/// <summary>One symbol and the days it is missing, oldest first.</summary>
public sealed record BarRequestItem(string Symbol, IReadOnlyList<DateOnly> Dates);

/// <summary>The outcome of reading a bar request: the request, or why there is none.</summary>
public sealed record BarRequestReadResult(BarRequest? Request, string? Problem)
{
    public static BarRequestReadResult Fail(string problem) => new(null, problem);
}

/// <summary>
/// Writes and checks bar-request files. The one check both sides run (the research tool's and the worker's
/// <c>bar-request verify</c>): anything it does not fully understand is refused.
/// </summary>
public static partial class BarRequestFile
{
    public const string Format = "stonk-bar-request";
    public const int Version = 1;

    /// <summary>The server reads at most this many bytes of the remote file (<c>rclone cat --count</c>).</summary>
    public const int MaxBytes = 2 * 1024 * 1024;

    /// <summary>At most this many (symbol, day) pairs in one list.</summary>
    public const int MaxPairs = 50_000;

    /// <summary>The first day Toss's candle API has domestic minute bars for.</summary>
    public static readonly DateOnly FirstDay = new(2022, 11, 23);

    private const string DateFormat = "yyyy-MM-dd";

    private static readonly string[] TopLevel = ["format", "version", "requestId", "createdAt", "items"];
    private static readonly string[] ItemFields = ["symbol", "dates"];

    /// <summary>The file's bytes: UTF-8 without BOM, indented, symbols and dates in order, one line per item.</summary>
    public static byte[] Serialize(BarRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var text = new StringBuilder();
        text.Append("{\n");
        text.Append(CultureInfo.InvariantCulture, $"  \"format\": \"{Format}\",\n");
        text.Append(CultureInfo.InvariantCulture, $"  \"version\": {Version},\n");
        text.Append("  \"requestId\": ").Append(JsonSerializer.Serialize(request.RequestId)).Append(",\n");
        text.Append("  \"createdAt\": \"")
            .Append(request.CreatedAt.ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture)).Append("\",\n");
        text.Append("  \"items\": [");
        var items = request.Items.OrderBy(i => i.Symbol, StringComparer.Ordinal).ToList();
        for (var n = 0; n < items.Count; n++)
        {
            var dates = string.Join(", ", items[n].Dates.Order().Select(d => "\"" + d.ToString(DateFormat, CultureInfo.InvariantCulture) + "\""));
            text.Append(n == 0 ? "\n" : ",\n");
            text.Append("    { \"symbol\": ").Append(JsonSerializer.Serialize(items[n].Symbol)).Append(", \"dates\": [").Append(dates).Append("] }");
        }

        text.Append(items.Count == 0 ? "]\n" : "\n  ]\n");
        text.Append("}\n");
        return new UTF8Encoding(false).GetBytes(text.ToString());
    }

    /// <summary>Reads and checks the list at <paramref name="path"/>. Never throws for a bad or missing file.</summary>
    /// <param name="today">The checking side's today (Korean date): every day must be before it.</param>
    public static BarRequestReadResult Read(string path, DateOnly today)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return BarRequestReadResult.Fail("no bar request path is set");
        }

        byte[] bytes;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
            {
                return BarRequestReadResult.Fail($"no bar request file at {path}");
            }

            if (info.Length > MaxBytes)
            {
                return BarRequestReadResult.Fail($"bar request file {path} is larger than {MaxBytes} bytes");
            }

            bytes = File.ReadAllBytes(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return BarRequestReadResult.Fail($"bar request file {path} could not be read: {ex.Message}");
        }

        return Parse(bytes, today);
    }

    /// <summary>Parses and checks a list from the file's bytes.</summary>
    public static BarRequestReadResult Parse(byte[] bytes, DateOnly today)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        if (bytes.Length > MaxBytes)
        {
            return BarRequestReadResult.Fail($"bar request is larger than {MaxBytes} bytes");
        }

        try
        {
            using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
                MaxDepth = 8
            });
            return ParseRoot(document.RootElement, today);
        }
        catch (JsonException ex)
        {
            return BarRequestReadResult.Fail($"bar request is not valid JSON: {ex.Message}");
        }
    }

    private static BarRequestReadResult ParseRoot(JsonElement root, DateOnly today)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            return BarRequestReadResult.Fail("bar request is not a JSON object");
        }

        if (Properties(root, TopLevel, "bar request", out var props) is { } problem)
        {
            return BarRequestReadResult.Fail(problem);
        }

        if (!props.TryGetValue("format", out var format) || format.ValueKind != JsonValueKind.String || format.GetString() != Format)
        {
            return BarRequestReadResult.Fail($"bar request format must be \"{Format}\"");
        }

        if (!props.TryGetValue("version", out var versionElement) || versionElement.ValueKind != JsonValueKind.Number
            || !versionElement.TryGetInt32(out var version))
        {
            return BarRequestReadResult.Fail("bar request has no whole-number version");
        }

        if (version != Version)
        {
            return BarRequestReadResult.Fail($"bar request version {version} is not known (this program reads version {Version})");
        }

        if (!props.TryGetValue("requestId", out var idElement) || idElement.ValueKind != JsonValueKind.String
            || !IdPattern().IsMatch(idElement.GetString()!))
        {
            return BarRequestReadResult.Fail("bar request requestId must be 1-64 characters of letters, digits, '.', '_' or '-'");
        }

        if (!props.TryGetValue("createdAt", out var createdElement) || createdElement.ValueKind != JsonValueKind.String
            || !createdElement.GetString()!.Contains('T', StringComparison.Ordinal)
            || !DateTimeOffset.TryParse(createdElement.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var createdAt))
        {
            return BarRequestReadResult.Fail("bar request createdAt must be a date and time with its offset, like 2026-12-20T09:00:00+09:00");
        }

        if (!props.TryGetValue("items", out var itemsElement) || itemsElement.ValueKind != JsonValueKind.Array)
        {
            return BarRequestReadResult.Fail("bar request has no items array");
        }

        var items = new List<BarRequestItem>();
        var symbols = new HashSet<string>(StringComparer.Ordinal);
        var pairs = 0;
        var index = 0;
        foreach (var item in itemsElement.EnumerateArray())
        {
            var where = $"item {index}";
            if (item.ValueKind != JsonValueKind.Object)
            {
                return BarRequestReadResult.Fail($"bar request {where} is not an object");
            }

            if (Properties(item, ItemFields, $"bar request {where}", out var fields) is { } itemProblem)
            {
                return BarRequestReadResult.Fail(itemProblem);
            }

            if (!fields.TryGetValue("symbol", out var symbolElement) || symbolElement.ValueKind != JsonValueKind.String
                || !MinuteBarFile.IsValidSymbol(symbolElement.GetString()))
            {
                return BarRequestReadResult.Fail($"bar request {where}: symbol must be a 6-character KRX stock code (digit, then digits or capital letters)");
            }

            var symbol = symbolElement.GetString()!;
            if (!symbols.Add(symbol))
            {
                return BarRequestReadResult.Fail($"bar request has symbol {symbol} twice");
            }

            if (!fields.TryGetValue("dates", out var datesElement) || datesElement.ValueKind != JsonValueKind.Array
                || datesElement.GetArrayLength() == 0)
            {
                return BarRequestReadResult.Fail($"bar request {symbol}: dates must be a non-empty array");
            }

            var dates = new List<DateOnly>();
            var seen = new HashSet<DateOnly>();
            foreach (var dateElement in datesElement.EnumerateArray())
            {
                if (dateElement.ValueKind != JsonValueKind.String
                    || !DateOnly.TryParseExact(dateElement.GetString(), DateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                {
                    return BarRequestReadResult.Fail($"bar request {symbol}: dates must be YYYY-MM-DD");
                }

                if (date < FirstDay)
                {
                    return BarRequestReadResult.Fail(
                        $"bar request {symbol}: {date.ToString(DateFormat, CultureInfo.InvariantCulture)} is before {FirstDay.ToString(DateFormat, CultureInfo.InvariantCulture)}, the first day of minute bars");
                }

                if (date >= today)
                {
                    return BarRequestReadResult.Fail(
                        $"bar request {symbol}: {date.ToString(DateFormat, CultureInfo.InvariantCulture)} is not before today ({today.ToString(DateFormat, CultureInfo.InvariantCulture)})");
                }

                if (!seen.Add(date))
                {
                    return BarRequestReadResult.Fail($"bar request {symbol}: {date.ToString(DateFormat, CultureInfo.InvariantCulture)} is there twice");
                }

                dates.Add(date);
                if (++pairs > MaxPairs)
                {
                    return BarRequestReadResult.Fail($"bar request has more than {MaxPairs} (symbol, day) pairs");
                }
            }

            dates.Sort();
            items.Add(new BarRequestItem(symbol, dates.AsReadOnly()));
            index++;
        }

        return new BarRequestReadResult(new BarRequest(idElement.GetString()!, createdAt, items.AsReadOnly()), null);
    }

    /// <summary>The Korean date of <paramref name="time"/>'s now: every day in a list must be before it.</summary>
    public static DateOnly KoreanToday(TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(time);
        return DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(
            time.GetUtcNow(), MarketTimeZone.Resolve(new Models.RiskConfig().MarketSession.TimeZoneId)).DateTime);
    }

    /// <summary>The one line every <c>bar-request verify</c> prints: <c>ok id=… symbols=… pairs=…</c> or <c>refused: …</c>.</summary>
    public static string Describe(BarRequestReadResult read)
    {
        ArgumentNullException.ThrowIfNull(read);
        return read.Request is { } request
            ? string.Create(CultureInfo.InvariantCulture, $"ok id={request.RequestId} symbols={request.Items.Count} pairs={request.PairCount}")
            : $"refused: {(read.Problem ?? "unreadable").ReplaceLineEndings(" ")}";
    }

    /// <summary>Collects the properties, refusing duplicates and names outside <paramref name="allowed"/>.</summary>
    private static string? Properties(JsonElement element, string[] allowed, string what, out Dictionary<string, JsonElement> props)
    {
        props = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        var unknown = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
        {
            if (!props.TryAdd(property.Name, property.Value))
            {
                return $"{what} has field {property.Name} twice";
            }

            if (!allowed.Contains(property.Name))
            {
                unknown.Add(property.Name);
            }
        }

        return unknown.Count > 0 ? $"{what} has unknown field(s) {string.Join(", ", unknown)}" : null;
    }

    [GeneratedRegex(@"^[A-Za-z0-9._-]{1,64}$", RegexOptions.CultureInvariant)]
    private static partial Regex IdPattern();
}
