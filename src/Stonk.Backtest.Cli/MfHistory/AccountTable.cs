using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Stonk.Backtest.Cli.MfHistory;

/// <summary>One line of a DART full statement (<c>fnlttSinglAcntAll</c>), in the order DART gives (<c>ord</c>).</summary>
public sealed record DartLine(
    string Statement,
    string AccountId,
    string AccountName,
    decimal? Amount,
    decimal? CumulativeAmount,
    string RceptNo,
    string Currency)
{
    public const string NoStandardId = "-표준계정코드 미사용-";

    /// <summary>True when the company used no standard account for the line (only its name tells what it is).</summary>
    public bool Custom => string.IsNullOrWhiteSpace(AccountId) || AccountId.Trim() == NoStandardId;

    /// <summary>The lines of one answer body, each statement in <c>ord</c> order (file order where <c>ord</c> is missing).</summary>
    public static List<DartLine> Parse(byte[] body)
    {
        using var json = JsonDocument.Parse(body);
        if (!json.RootElement.TryGetProperty("list", out var list) || list.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var rows = new List<(DartLine Line, int Ord, int Index)>();
        var index = 0;
        foreach (var row in list.EnumerateArray())
        {
            string Field(string n) => row.TryGetProperty(n, out var v) && v.ValueKind != JsonValueKind.Null ? v.ToString().Trim() : string.Empty;
            var ord = int.TryParse(Field("ord"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var o) ? o : int.MaxValue;
            rows.Add((new DartLine(
                Field("sj_div"),
                Field("account_id"),
                Field("account_nm"),
                ParseAmount(Field("thstrm_amount")),
                ParseAmount(Field("thstrm_add_amount")),
                Field("rcept_no"),
                Field("currency")), ord, index++));
        }

        return rows.OrderBy(r => r.Line.Statement, StringComparer.Ordinal).ThenBy(r => r.Ord).ThenBy(r => r.Index).Select(r => r.Line).ToList();
    }

    /// <summary>A DART amount: digits with an optional sign and thousands commas; empty or <c>-</c> is no amount.</summary>
    public static decimal? ParseAmount(string text)
    {
        var t = text.Replace(",", string.Empty, StringComparison.Ordinal).Trim();
        return t.Length == 0 || t == "-"
            ? null
            : decimal.TryParse(t, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var v) ? v : null;
    }
}

/// <summary>
/// The account table (docs/magic-formula-history.md, 3 "계정 맞추기", 9 step 5): which DART lines make each WiseReport
/// account today's screener reads. It is a file, <c>dart-accounts.json</c> next to this code (built in), so the
/// names can be fixed after looking at the first real <c>reports/filings.md</c>; <c>mf-history filings --accounts</c>
/// tries an edited copy without a new build. A line is taken by its standard <c>account_id</c> first, by its name
/// otherwise, and only inside its part of the statement (current assets, non-current liabilities, …): the same
/// name (<c>상각후원가측정금융부채</c>) stands under current and non-current liabilities.
/// </summary>
public sealed partial class AccountTable
{
    public const string ResourceName = "Stonk.Backtest.Cli.MfHistory.dart-accounts.json";

    /// <summary>Where an account's lines are looked for.</summary>
    public static readonly string[] Places = ["IS", "IS:revenue", "IS:cost", "IS:operating", "BS", "CA", "NCA", "CL", "NCL"];

    /// <summary>The two kinds of equity-method account (<c>"equityMethod"</c> in the table).</summary>
    public const string EquityIncome = "income";

    public const string EquityLoss = "loss";

    private static readonly string[] HeadNames = ["CA", "NCA", "CL", "NCL", "BSEND", "revenue", "cost", "ISEND"];

    public sealed record Account(
        string Key,
        string Wise,
        string Label,
        string Where,
        bool Required,
        IReadOnlySet<string> Ids,
        IReadOnlySet<string> Names,
        IReadOnlyList<string> Contains,
        string? EquityMethod = null)
    {
        public bool IsIncome => Where.StartsWith("IS", StringComparison.Ordinal);

        public bool Matches(DartLine line, string normalizedName)
        {
            if (!line.Custom && Ids.Contains(line.AccountId))
            {
                return true;
            }

            return Contains.Count > 0
                ? Contains.Any(c => normalizedName.Contains(c, StringComparison.Ordinal))
                : Names.Contains(normalizedName);
        }
    }

    private sealed record Head(IReadOnlySet<string> Ids, IReadOnlySet<string> Names)
    {
        public bool Matches(DartLine line, string normalizedName) =>
            (!line.Custom && Ids.Contains(line.AccountId)) || Names.Contains(normalizedName);
    }

    private readonly Dictionary<string, Head> _heads;

    private AccountTable(string version, string source, IReadOnlyList<Account> accounts, Dictionary<string, Head> heads)
    {
        Version = version;
        Source = source;
        Accounts = accounts;
        _heads = heads;
    }

    public string Version { get; }

    /// <summary>"built in" or the file it was read from.</summary>
    public string Source { get; }

    public IReadOnlyList<Account> Accounts { get; }

    public static AccountTable BuiltIn()
    {
        using var stream = typeof(AccountTable).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException($"계정 표 '{ResourceName}'가 도구 안에 없습니다.");
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return Parse(copy.ToArray(), "도구 안의 표");
    }

    public static AccountTable Load(string path)
    {
        try
        {
            return Parse(File.ReadAllBytes(path), Path.GetFullPath(path));
        }
        catch (FileNotFoundException)
        {
            throw new ResearchUsageException($"계정 표 '{path}'가 없습니다.");
        }
    }

    public static AccountTable Parse(byte[] json, string source)
    {
        try
        {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            var root = doc.RootElement;
            var version = root.GetProperty("version").GetString();
            if (string.IsNullOrWhiteSpace(version))
            {
                throw new InvalidOperationException("version이 비어 있습니다.");
            }

            var heads = new Dictionary<string, Head>(StringComparer.Ordinal);
            var headsElement = root.GetProperty("heads");
            foreach (var name in HeadNames)
            {
                var h = headsElement.GetProperty(name);
                heads[name] = new Head(Strings(h, "ids", s => s), Strings(h, "names", Normalize));
            }

            var accounts = new List<Account>();
            var keys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var a in root.GetProperty("accounts").EnumerateArray())
            {
                var key = a.GetProperty("key").GetString() ?? string.Empty;
                var where = a.GetProperty("where").GetString() ?? string.Empty;
                if (!keys.Add(key))
                {
                    throw new InvalidOperationException($"계정 '{key}'가 두 번 나옵니다.");
                }

                if (!Places.Contains(where))
                {
                    throw new InvalidOperationException($"계정 '{key}'의 where '{where}'를 모릅니다. 쓸 수 있는 것: {string.Join(", ", Places)}");
                }

                var equity = a.TryGetProperty("equityMethod", out var em) ? em.GetString() : null;
                if (equity is not (null or EquityIncome or EquityLoss))
                {
                    throw new InvalidOperationException($"계정 '{key}'의 equityMethod '{equity}'를 모릅니다. 쓸 수 있는 것: {EquityIncome}, {EquityLoss}");
                }

                var contains = a.TryGetProperty("contains", out var c) ? c.EnumerateArray().Select(e => Normalize(e.GetString() ?? string.Empty)).Where(s => s.Length > 0).ToList() : [];
                accounts.Add(new Account(
                    key,
                    a.TryGetProperty("wise", out var w) ? w.GetString() ?? string.Empty : string.Empty,
                    a.TryGetProperty("label", out var l) ? l.GetString() ?? key : key,
                    where,
                    a.TryGetProperty("required", out var r) && r.ValueKind == JsonValueKind.True,
                    Strings(a, "ids", s => s),
                    Strings(a, "names", Normalize),
                    contains,
                    equity));
            }

            return new AccountTable(version, source, accounts, heads);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            throw new InvalidOperationException($"계정 표({source})를 읽을 수 없습니다: {ex.Message}", ex);
        }
    }

    private static HashSet<string> Strings(JsonElement e, string name, Func<string, string> map) =>
        e.TryGetProperty(name, out var list)
            ? list.EnumerateArray().Select(x => map(x.GetString() ?? string.Empty)).Where(s => s.Length > 0).ToHashSet(StringComparer.Ordinal)
            : new HashSet<string>(StringComparer.Ordinal);

    /// <summary>
    /// A name as compared: no spaces, hyphens or middle dots, no leading numbering (<c>1.</c>, <c>Ⅱ.</c>, <c>(가)</c>)
    /// (also with a full-width <c>．</c>) and no trailing note marks (<c>(주5)</c>, <c>(주석 5,6)</c>, <c>(주석 3.4)</c>,
    /// <c>(주석 5및6)</c>, <c>(*1)</c>).
    /// </summary>
    public static string Normalize(string name)
    {
        var n = WhiteOrDash().Replace(name, string.Empty);
        n = Numbering().Replace(n, string.Empty);
        n = NoteMark().Replace(n, string.Empty);
        return n;
    }

    [GeneratedRegex(@"[\s\-‐–—·ㆍ・]")]
    private static partial Regex WhiteOrDash();

    [GeneratedRegex(@"^[\(（]?(?:\d{1,2}|[ⅠⅡⅢⅣⅤⅥⅦⅧⅨⅩ]{1,4}|[IVX]{1,4}|[가나다라마바사아자차카타파하])[\.\)）．、]+")]
    private static partial Regex Numbering();

    [GeneratedRegex(@"(?:[\(（]주(?:석)?[\d,\.~및]+[\)）]|[\(（]\*\d*[\)）])+$")]
    private static partial Regex NoteMark();

    /// <summary>What the table read from one period's statements.</summary>
    public sealed class Reading
    {
        /// <summary>Amount per account key (the sum of its lines); an account with no line is not in it.</summary>
        public Dictionary<string, decimal> Amounts { get; } = new(StringComparer.Ordinal);

        /// <summary>The cumulative amount per income account (<c>thstrm_add_amount</c>), only where DART gave one.</summary>
        public Dictionary<string, decimal> Cumulative { get; } = new(StringComparer.Ordinal);

        /// <summary>The DART lines taken for each account: "account_id 이름".</summary>
        public Dictionary<string, List<string>> Lines { get; } = new(StringComparer.Ordinal);

        /// <summary>Balance-sheet lines inside current/non-current assets or liabilities that no account took: (part, account_id, name).</summary>
        public List<(string Part, string AccountId, string Name)> Unmatched { get; } = [];

        /// <summary>The statement the income lines came from: IS, or CIS when there is no IS.</summary>
        public string? IncomeStatement { get; set; }

        public bool BalanceSheetSplit { get; set; }

        /// <summary>
        /// True when the income lines do not stand in the statement's own order (a revenue or cost head after the
        /// operating-income line): then no line is placed under revenue or cost (<see cref="IncomeInStatementOrder"/>).
        /// </summary>
        public bool IncomeOutOfOrder { get; set; }
    }

    /// <summary>Reads one period's lines with the table.</summary>
    public Reading Read(IReadOnlyList<DartLine> lines)
    {
        var reading = new Reading();
        var bs = lines.Where(l => l.Statement == "BS").ToList();
        var income = lines.Where(l => l.Statement == "IS").ToList();
        reading.IncomeStatement = "IS";
        if (!income.Any(l => Accounts.Any(a => a.Where == "IS" && a.Matches(l, Normalize(l.AccountName)))))
        {
            var cis = lines.Where(l => l.Statement == "CIS").ToList();
            if (cis.Count > 0)
            {
                income = cis;
                reading.IncomeStatement = "CIS";
            }
        }

        ReadPart(bs, reading, BalanceHead, isIncome: false);
        reading.IncomeOutOfOrder = !IncomeInStatementOrder(income);
        ReadPart(income, reading, reading.IncomeOutOfOrder ? NoHead : IncomeHead, isIncome: true);
        reading.BalanceSheetSplit = reading.Amounts.ContainsKey("CurrentAssets") && reading.Amounts.ContainsKey("CurrentLiabilities");
        return reading;
    }

    /// <summary>
    /// Whether the income lines stand in the statement's order, so a line's place says whether it is inside revenue or
    /// cost: no revenue or cost head comes after the operating-income line. Some OpenDART answers give <c>ord</c> in
    /// another order (stonk#56, 케이씨: the standard ids grouped, 영업이익 first and 수익 just before the
    /// equity-method line below operating income); read by place, that line was taken as equity-method income inside
    /// revenue. Such a statement yields no holding-company adjustment line (WiseReport's own tree is not known from it).
    /// A statement without an operating-income line counts as in order.
    /// </summary>
    public bool IncomeInStatementOrder(IReadOnlyList<DartLine> income)
    {
        var operating = Accounts.Where(a => a.Key == "OperatingIncome").ToList();
        var seenOperating = false;
        foreach (var line in income)
        {
            var name = Normalize(line.AccountName);
            if (seenOperating && IncomeHead(line, name) is "revenue" or "cost")
            {
                return false;
            }

            if (operating.Any(a => a.Matches(line, name)))
            {
                seenOperating = true;
            }
        }

        return true;
    }

    /// <summary>The part a balance-sheet head line opens (CA, NCA, CL, NCL), "END" for a total that closes them, null otherwise.</summary>
    private string? BalanceHead(DartLine line, string name)
    {
        foreach (var head in new[] { "CA", "NCA", "CL", "NCL" })
        {
            if (_heads[head].Matches(line, name))
            {
                return head;
            }
        }

        return _heads["BSEND"].Matches(line, name) ? "END" : null;
    }

    private static string? NoHead(DartLine line, string name) => null;

    private string? IncomeHead(DartLine line, string name) =>
        _heads["revenue"].Matches(line, name) ? "revenue"
        : _heads["cost"].Matches(line, name) ? "cost"
        : _heads["ISEND"].Matches(line, name) ? "END"
        : null;

    /// <summary>What an equity-method line's name says it holds.</summary>
    private enum EquityKind
    {
        Income,
        Loss,
        Net,

        /// <summary>The name says neither (지분법평가, 관계기업투자): taken as booked where it stands.</summary>
        Other
    }

    /// <summary>
    /// 지분법손실 is a loss, 지분법이익 an income, 지분법손익 or 지분법이익(손실) the net of the two (a subtotal when the
    /// part also lists the two).
    /// </summary>
    private static EquityKind KindOf(string normalizedName)
    {
        var income = normalizedName.Contains("이익", StringComparison.Ordinal);
        var loss = normalizedName.Contains("손실", StringComparison.Ordinal);
        return normalizedName.Contains("손익", StringComparison.Ordinal) || (income && loss) ? EquityKind.Net
            : loss ? EquityKind.Loss
            : income ? EquityKind.Income
            : EquityKind.Other;
    }

    /// <summary>
    /// Whether an equity-method account takes the line. Under revenue every equity-method line is income as booked.
    /// Under cost (영업비용 with the equity-method result inside it, as some holding companies book it) a line named
    /// as an income or a net result is the income account's (it is in operating income all the same), and a loss or
    /// a line that says neither is the loss account's, as before. A net
    /// line is left when the same part lists the income or the loss on their own lines (it is their subtotal).
    /// </summary>
    private static bool TakesEquity(Account account, string? part, EquityKind kind, ISet<string> partsWithGross)
    {
        if (kind == EquityKind.Net && part is not null && partsWithGross.Contains(part))
        {
            return false;
        }

        return account.EquityMethod == EquityLoss
            ? part == "cost" && kind is (EquityKind.Loss or EquityKind.Other)
            : part == "revenue" || kind is (EquityKind.Income or EquityKind.Net);
    }

    private void ReadPart(List<DartLine> lines, Reading reading, Func<DartLine, string, string?> headOf, bool isIncome)
    {
        // First the parts that list an equity-method income or loss on its own line (their net line is a subtotal).
        var partsWithGross = new HashSet<string>(StringComparer.Ordinal);
        if (isIncome)
        {
            string? at = null;
            foreach (var line in lines)
            {
                var name = Normalize(line.AccountName);
                if (headOf(line, name) is { } h)
                {
                    at = h == "END" ? null : h;
                    continue;
                }

                if (at is not null && KindOf(name) != EquityKind.Net && Accounts.Any(a => a.EquityMethod is not null && a.Matches(line, name)))
                {
                    partsWithGross.Add(at);
                }
            }
        }

        string? part = null;
        var seen = new HashSet<(string?, string, string)>();
        foreach (var line in lines)
        {
            var name = Normalize(line.AccountName);
            var head = headOf(line, name);
            if (head is not null)
            {
                part = head == "END" ? null : head;
            }

            var isHead = head is not null;
            var account = Accounts.FirstOrDefault(a => a.IsIncome == isIncome && Fits(a.Where, part, isHead, isIncome) && a.Matches(line, name)
                && (a.EquityMethod is null || TakesEquity(a, part, KindOf(name), partsWithGross)));
            if (account is null)
            {
                if (!isIncome && !isHead && part is not null && line.Amount is not null)
                {
                    reading.Unmatched.Add((part, line.Custom ? DartLine.NoStandardId : line.AccountId, line.AccountName));
                }

                continue;
            }

            // The same line twice (same part, id and name) is counted once.
            if (!seen.Add((part, line.AccountId, name)) || line.Amount is not { } amount)
            {
                continue;
            }

            // A loss is taken as a loss whatever sign it is shown with (under 영업비용's 지분법손익 it may be negative).
            var asLoss = account.EquityMethod == EquityLoss;
            if (asLoss)
            {
                amount = Math.Abs(amount);
            }

            reading.Amounts[account.Key] = reading.Amounts.GetValueOrDefault(account.Key) + amount;
            if (isIncome)
            {
                if (line.CumulativeAmount is { } cumulative)
                {
                    reading.Cumulative[account.Key] = reading.Cumulative.GetValueOrDefault(account.Key) + (asLoss ? Math.Abs(cumulative) : cumulative);
                }
            }

            if (!reading.Lines.TryGetValue(account.Key, out var taken))
            {
                reading.Lines[account.Key] = taken = [];
            }

            taken.Add($"{(line.Custom ? "(표준계정 없음)" : line.AccountId)} {line.AccountName}");
        }
    }

    private static bool Fits(string where, string? part, bool isHead, bool isIncome) => where switch
    {
        "BS" or "IS" => true,
        "IS:revenue" => part == "revenue" && !isHead,
        "IS:cost" => part == "cost" && !isHead,
        "IS:operating" => part is "revenue" or "cost" && !isHead,
        _ => !isIncome && part == where && !isHead
    };
}
