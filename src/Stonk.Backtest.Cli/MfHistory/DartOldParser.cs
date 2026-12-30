using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Stonk.Backtest.Cli.MfHistory;

/// <summary>
/// Reads the statements of an annual report from before the full-statement API (fiscal years 2009–2014,
/// docs/magic-formula-history.md "2015년 앞의 사업보고서"): the filing's XBRL (<c>fnlttXbrl.xml</c>) when DART has it,
/// the original document's tables (<c>document.xml</c>) otherwise, into the lines the 2015-on answers have, so the
/// account table reads both alike. Also the common shares issued, from the document's "주식의 총수" table.
/// <list type="bullet">
/// <item>XBRL: the instance's facts of the period's end (balance sheet) and of the year ending then (income), in the
/// presentation linkbase's order of the balance-sheet (D2…), income (D3…) and comprehensive-income (D4…) roles; the
/// names from the Korean label linkbase. Consolidated facts carry no dimension or <c>ConsolidatedMember</c>,
/// separate ones <c>SeparateMember</c>; a filing with no consolidated role has only separate facts.</item>
/// <item>Document: the bytes are cp949 whatever the XML declaration says (stonk#121), so text that is not valid
/// UTF-8 is read as cp949. Consolidated or separate is the section a statement stands in ("연결재무제표",
/// "재무제표", "별도재무제표", "(개별)재무제표"), not its title (a separate statement's title has no prefix); outside
/// those sections a "연결" title is consolidated and any other separate. Summaries ("요약…") and notes ("…주석") are
/// not read. The title (재무상태표, 대차대조표, 손익계산서, 포괄손익계산서; letter-spaced in 2010; 2010's template
/// "재무상태표(대차대조표)") stands in a small table or paragraph before the statement's table, with the unit (원,
/// 천원, 백만원, 억원); small tables without amounts between them (the periods and the unit) are passed over.</item>
/// <item>Consolidated first, separate when the filing has no complete consolidated statements (the rule of the
/// 2015-on statements): every file of the ZIP is read until complete consolidated statements are found, since 2010's
/// consolidated statements are only in the attached 연결감사보고서.</item>
/// </list>
/// </summary>
public static partial class DartOldParser
{
    public const string SourceXbrl = "xbrl";
    public const string SourceDocument = "document";

    /// <summary>One statement line, in the statement's order. Amount in the statement's currency; null for a head with no amount.</summary>
    public sealed record Line(string Statement, string AccountId, string Name, decimal? Amount, decimal? CumulativeAmount = null);

    public sealed record Statements(string FsDiv, IReadOnlyList<Line> Lines, string Currency = "KRW")
    {
        public bool HasBalance => Lines.Any(l => l.Statement == "BS" && l.Amount is not null);

        public bool HasIncome => Lines.Any(l => l.Statement is "IS" or "CIS" && l.Amount is not null);

        public bool Complete => HasBalance && HasIncome;
    }

    /// <summary>
    /// What one file gave: the statements chosen (null when none complete), the common shares issued (document only),
    /// why no statements, and why no shares (document only; null when they were found) with what the tables after
    /// "주식의 총수" showed (heads and labels, no numbers: for the private list).
    /// </summary>
    public sealed record Reading(Statements? Chosen, long? CommonShares, string? Problem, string? SharesProblem = null, string? SharesHint = null);

    public const string SharesNoHeading = "원문에 \"주식의 총수\" 글이 없음";
    public const string SharesNoColumn = "\"주식의 총수\" 뒤 표에 보통주 칸이 없음";
    public const string SharesNoRow = "보통주 칸은 있으나 발행주식의 총수 줄(Ⅳ, 또는 Ⅱ·Ⅲ)이 없거나 0";

    // ---- text ----

    private static readonly Encoding StrictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>UTF-8 when the bytes are valid UTF-8, cp949 otherwise (DART's 2010–2015 documents declare utf-8 and are cp949).</summary>
    public static string DecodeText(byte[] bytes)
    {
        var offset = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF ? 3 : 0;
        try
        {
            return StrictUtf8.GetString(bytes, offset, bytes.Length - offset);
        }
        catch (DecoderFallbackException)
        {
            return Cp949.GetString(bytes);
        }
    }

    public static Encoding Cp949 { get; } = CodePagesEncodingProvider.Instance.GetEncoding(949)
        ?? throw new InvalidOperationException("cp949 인코딩을 쓸 수 없습니다.");

    /// <summary>The files of a ZIP by their own names (DART's names may carry an absolute path), in the ZIP's order.</summary>
    private static List<(string Name, byte[] Bytes)>? Entries(byte[] zip)
    {
        if (zip.Length < 4 || zip[0] != (byte)'P' || zip[1] != (byte)'K')
        {
            return null;
        }

        try
        {
            using var archive = new ZipArchive(new MemoryStream(zip, writable: false), ZipArchiveMode.Read);
            var result = new List<(string, byte[])>();
            foreach (var entry in archive.Entries.Where(e => e.Length > 0))
            {
                using var stream = entry.Open();
                using var copy = new MemoryStream();
                stream.CopyTo(copy);
                result.Add((entry.Name, copy.ToArray()));
            }

            return result;
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }

    // ---- XBRL ----

    private sealed record Context(DateOnly? Instant, DateOnly? Start, DateOnly? End, IReadOnlyList<string> Members);

    /// <summary>
    /// Reads the statements of one filing's XBRL ZIP for the period ending <paramref name="periodEnd"/>:
    /// annual (<c>11011</c>, 12-month income) or interim (<c>11013</c> 1Q, <c>11012</c> H1, <c>11014</c> 3Q:
    /// 3-month income in <see cref="Line.Amount"/> and YTD cumulative in <see cref="Line.CumulativeAmount"/>).
    /// </summary>
    public static Reading ReadXbrl(byte[] zip, DateOnly periodEnd, string reprtCode = "11011")
    {
        if (Entries(zip) is not { } entries)
        {
            return new Reading(null, null, "ZIP을 풀 수 없음");
        }

        var docs = new List<XDocument>();
        XDocument? instance = null;
        foreach (var (name, bytes) in entries)
        {
            if (LoadXml(bytes) is not { } doc)
            {
                continue;
            }

            if (name.EndsWith(".xbrl", StringComparison.OrdinalIgnoreCase))
            {
                instance ??= doc;
            }
            else
            {
                docs.Add(doc);
            }
        }

        if (instance?.Root is not { } root)
        {
            return new Reading(null, null, "XBRL 인스턴스(.xbrl)가 없음");
        }

        // Units: unit id → ISO 4217 currency code (e.g. "iso4217:KRW" → "KRW").
        var units = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var u in root.Elements().Where(e => e.Name.LocalName == "unit"))
        {
            var id = (string?)u.Attribute("id");
            var measure = u.Elements().FirstOrDefault(e => e.Name.LocalName == "measure")?.Value.Trim();
            if (id is null || string.IsNullOrEmpty(measure))
            {
                continue;
            }

            var colon = measure.IndexOf(':', StringComparison.Ordinal);
            var code = colon >= 0 ? measure[(colon + 1)..].Trim() : measure;
            if (code.Length == 3 && code.All(char.IsAsciiLetterUpper))
            {
                units[id] = code;
            }
        }

        // Contexts.
        var contexts = new Dictionary<string, Context>(StringComparer.Ordinal);
        foreach (var c in root.Elements().Where(e => e.Name.LocalName == "context"))
        {
            var id = (string?)c.Attribute("id");
            var period = c.Elements().FirstOrDefault(e => e.Name.LocalName == "period");
            if (id is null || period is null)
            {
                continue;
            }

            DateOnly? Date(string local) => period.Elements().FirstOrDefault(e => e.Name.LocalName == local) is { } d
                && DateOnly.TryParseExact(d.Value.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) ? day : null;
            var members = c.Descendants().Where(e => e.Name.LocalName is "explicitMember" or "typedMember")
                .Select(e => e.Name.LocalName == "typedMember" ? "typed" : e.Value.Trim())
                .ToList();
            contexts[id] = new Context(Date("instant"), Date("startDate"), Date("endDate"), members);
        }

        // Facts: concept key → context id → (value, currency) (the first one).
        var facts = new Dictionary<string, Dictionary<string, (decimal Value, string? Currency)>>(StringComparer.Ordinal);
        foreach (var e in root.Elements())
        {
            if ((string?)e.Attribute("contextRef") is not { } contextRef || e.HasElements)
            {
                continue;
            }

            var nil = e.Attributes().Any(a => a.Name.LocalName == "nil" && a.Value.Trim() == "true");
            if (nil || !decimal.TryParse(e.Value.Trim(), NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value))
            {
                continue;
            }

            var unitRef = (string?)e.Attribute("unitRef");
            var currency = unitRef is not null && units.TryGetValue(unitRef, out var cur) ? cur : null;
            var prefix = e.GetPrefixOfNamespace(e.Name.Namespace) ?? string.Empty;
            var key = ConceptKey(Family(prefix, e.Name.NamespaceName), e.Name.LocalName);
            if (!facts.TryGetValue(key, out var byContext))
            {
                facts[key] = byContext = new Dictionary<string, (decimal, string?)>(StringComparer.Ordinal);
            }

            byContext.TryAdd(contextRef, (value, currency));
        }

        var labels = Labels(docs);
        var definitions = RoleDefinitions(docs);
        var roles = PresentationRoles(docs)
            .Select(r => (r.Role, r.Concepts, Kind: Classify(r.Role, definitions.GetValueOrDefault(r.Role) ?? string.Empty)))
            .Where(r => r.Kind.Statement is not null)
            .ToList();
        if (roles.Count == 0)
        {
            return new Reading(null, null, "재무상태표·손익계산서의 표시 링크(presentation)가 없음");
        }

        var hasConsolidated = roles.Any(r => r.Kind.FsDiv == "CFS");
        string? KindOfContext(Context c)
        {
            if (c.Members.Count == 0)
            {
                return hasConsolidated ? "CFS" : "OFS";
            }

            if (c.Members.Count == 1 && c.Members[0].EndsWith("SeparateMember", StringComparison.Ordinal))
            {
                return "OFS";
            }

            return c.Members.Count == 1 && c.Members[0].EndsWith("ConsolidatedMember", StringComparison.Ordinal) ? "CFS" : null;
        }

        bool Current(Context c, string statement)
        {
            if (statement == "BS")
            {
                return c.Instant == periodEnd;
            }

            if (c.End != periodEnd || c.Start is not { } s)
            {
                return false;
            }

            var days = periodEnd.DayNumber - s.DayNumber;
            return reprtCode == "11011" ? days is >= 300 and <= 400 : days is >= 70 and <= 110;
        }

        bool Cumulative(Context c)
        {
            if (c.End != periodEnd || c.Start is not { } s)
            {
                return false;
            }

            var days = periodEnd.DayNumber - s.DayNumber;
            return reprtCode switch
            {
                "11012" => days is >= 150 and <= 210,
                "11014" => days is >= 240 and <= 295,
                _ => false
            };
        }

        Statements Build(string fs)
        {
            var lines = new List<Line>();
            string? statementCurrency = null;

            (decimal? Amount, decimal? Cumulative) ReadFact(string concept, string statement, ref string? currency)
            {
                decimal? amount = null;
                decimal? cumulative = null;
                if (facts.TryGetValue(concept, out var byContext))
                {
                    foreach (var (contextRef, fact) in byContext)
                    {
                        if (!contexts.TryGetValue(contextRef, out var c) || KindOfContext(c) != fs)
                        {
                            continue;
                        }

                        if (amount is null && Current(c, statement))
                        {
                            amount = fact.Value;
                            currency ??= fact.Currency;
                        }

                        if (statement != "BS" && cumulative is null && Cumulative(c))
                        {
                            cumulative = fact.Value;
                            currency ??= fact.Currency;
                        }
                    }
                }

                if (statement != "BS" && reprtCode == "11013" && amount is not null)
                {
                    cumulative = amount;
                }

                return (amount, cumulative);
            }

            List<Line> ReadRole(List<string> concepts, string statement, ref string? currency)
            {
                var roleLines = new List<Line>(concepts.Count);
                foreach (var concept in concepts)
                {
                    var (amount, cumulative) = ReadFact(concept, statement, ref currency);
                    var (family, local) = SplitKey(concept);
                    roleLines.Add(new Line(
                        statement,
                        family == "entity" ? DartLine.NoStandardId : concept,
                        labels.GetValueOrDefault(concept) ?? local,
                        amount,
                        cumulative));
                }

                return roleLines;
            }

            foreach (var statement in new[] { "BS", "IS", "CIS" })
            {
                var matching = roles.Where(r => r.Kind.Statement == statement && (r.Kind.FsDiv == fs || r.Kind.FsDiv is null))
                    .OrderBy(r => r.Kind.FsDiv is null ? 1 : 0)
                    .ThenBy(r => r.Role, StringComparer.Ordinal)
                    .ToList();
                if (matching.Count == 0)
                {
                    continue;
                }

                List<Line>? chosen = null;
                string? chosenCurrency = null;
                foreach (var role in matching)
                {
                    string? roleCurrency = null;
                    var candidate = ReadRole(role.Concepts, statement, ref roleCurrency);
                    chosen ??= candidate;
                    chosenCurrency ??= roleCurrency;
                    if (candidate.Any(l => l.Amount is not null))
                    {
                        chosen = candidate;
                        chosenCurrency = roleCurrency;
                        break;
                    }
                }

                statementCurrency ??= chosenCurrency;
                lines.AddRange(chosen!);
            }

            // OpenDART's fnlttXbrl.xml ZIP bundles only the company's extension presentation linkbase (entity_*_pre.xml),
            // not the base DART/IFRS taxonomy presentation linkbases. Unextended standard leaf concepts — notably
            // dart_OperatingIncomeLoss (영업이익) and unextended standard BS leaves — are present in the instance's
            // facts but absent from entity_*_pre.xml. Supplement them from facts without duplicating or reordering
            // lines already present in the presentation linkbase.
            var hasOperatingIncome = lines.Any(l =>
                l.Statement is "IS" or "CIS"
                && l.Amount is not null
                && string.Equals(l.AccountId, OperatingIncomeConcept, StringComparison.Ordinal));
            if (!hasOperatingIncome)
            {
                var (amount, cumulative) = ReadFact(OperatingIncomeConcept, "IS", ref statementCurrency);
                if (amount is not null || cumulative is not null)
                {
                    var targetStatement = lines.Any(l => l.Statement == "IS" && l.Amount is not null)
                        ? "IS"
                        : lines.Any(l => l.Statement == "CIS" && l.Amount is not null)
                            ? "CIS"
                            : "IS";
                    lines.Add(new Line(
                        targetStatement,
                        OperatingIncomeConcept,
                        labels.GetValueOrDefault(OperatingIncomeConcept) ?? "영업이익",
                        amount,
                        cumulative));
                }
            }

            var presentBs = lines
                .Where(l => l.Statement == "BS" && l.Amount is not null)
                .Select(l => l.AccountId)
                .ToHashSet(StringComparer.Ordinal);
            foreach (var (concept, fallbackLabel) in StandardBsTopConcepts)
            {
                if (presentBs.Contains(concept))
                {
                    continue;
                }

                var (amount, _) = ReadFact(concept, "BS", ref statementCurrency);
                if (amount is not null)
                {
                    lines.Add(new Line("BS", concept, labels.GetValueOrDefault(concept) ?? fallbackLabel, amount));
                    presentBs.Add(concept);
                }
            }

            foreach (var (headId, headLabel, sectionConcepts) in StandardBsSectionConcepts)
            {
                List<Line>? missing = null;
                foreach (var concept in sectionConcepts)
                {
                    if (presentBs.Contains(concept))
                    {
                        continue;
                    }

                    var (amount, _) = ReadFact(concept, "BS", ref statementCurrency);
                    if (amount is not null)
                    {
                        missing ??= [];
                        var (_, local) = SplitKey(concept);
                        missing.Add(new Line("BS", concept, labels.GetValueOrDefault(concept) ?? local, amount));
                        presentBs.Add(concept);
                    }
                }

                if (missing is { Count: > 0 })
                {
                    lines.Add(new Line("BS", headId, headLabel, null));
                    lines.AddRange(missing);
                    lines.Add(new Line("BS", "ifrs-full_Assets", "자산총계", null));
                }
            }

            return new Statements(fs, lines, statementCurrency ?? "KRW");
        }

        var consolidated = Build("CFS");
        var separate = Build("OFS");
        return Choose(consolidated, separate, null);
    }

    private const string OperatingIncomeConcept = "dart_OperatingIncomeLoss";

    private static readonly (string Concept, string FallbackLabel)[] StandardBsTopConcepts =
    [
        ("ifrs-full_CurrentAssets", "유동자산"),
        ("ifrs-full_CurrentLiabilities", "유동부채"),
        ("ifrs-full_NoncontrollingInterests", "비지배지분")
    ];

    private static readonly (string HeadId, string HeadLabel, string[] Concepts)[] StandardBsSectionConcepts =
    [
        ("ifrs-full_CurrentAssets", "유동자산",
        [
            "ifrs-full_CashAndCashEquivalents",
            "dart_ShortTermDepositsNotClassifiedAsCashEquivalents",
            "ifrs-full_ShorttermDepositsNotClassifiedAsCashEquivalents",
            "ifrs-full_CurrentInvestments",
            "ifrs-full_OtherCurrentFinancialAssets",
            "dart_ShortTermLoans",
            "dart_CurrentDerivativeAsset",
            "ifrs-full_CurrentDerivativeFinancialAssets",
            "ifrs-full_CurrentFinanceLeaseReceivables",
            "ifrs-full_CurrentFinancialAssetsAtFairValueThroughProfitOrLoss",
            "ifrs-full_CurrentFinancialAssetsMeasuredAtFairValueThroughOtherComprehensiveIncome",
            "ifrs-full_CurrentFinancialAssetsAtAmortisedCost",
            "ifrs-full_NoncurrentAssetsOrDisposalGroupsClassifiedAsHeldForSaleOrAsHeldForDistributionToOwners",
            "ifrs-full_NoncurrentAssetsOrDisposalGroupsClassifiedAsHeldForSale"
        ]),
        ("ifrs-full_NoncurrentAssets", "비유동자산",
        [
            "ifrs-full_PropertyPlantAndEquipment",
            "ifrs-full_PropertyPlantAndEquipmentIncludingRightofuseAssets",
            "ifrs-full_NoncurrentReceivables",
            "ifrs-full_TradeAndOtherNoncurrentReceivables",
            "dart_LongTermTradeAndOtherNonCurrentReceivables",
            "dart_OtherNonCurrentAssets",
            "ifrs-full_OtherNoncurrentAssets",
            "ifrs-full_OtherNoncurrentNonfinancialAssets",
            "ifrs-full_RightofuseAssets",
            "ifrs-full_NoncurrentRecognisedAssetsDefinedBenefitPlan",
            "ifrs-full_RecognisedAssetsDefinedBenefitPlan",
            "dart_InvestedAssetForPostemploymentBenefit",
            "ifrs-full_NoncurrentFinanceLeaseReceivables"
        ]),
        ("ifrs-full_CurrentLiabilities", "유동부채",
        [
            "ifrs-full_ShorttermBorrowings",
            "ifrs-full_ShortTermBorrowings",
            "ifrs-full_CurrentBorrowingsAndCurrentPortionOfNoncurrentBorrowings",
            "ifrs-full_CurrentLoansReceivedAndCurrentPortionOfNoncurrentLoansReceived",
            "ifrs-full_CurrentPortionOfLongtermBorrowings",
            "ifrs-full_CurrentBondsIssuedAndCurrentPortionOfNoncurrentBondsIssued",
            "ifrs-full_CurrentPortionOfNoncurrentBondsIssued",
            "dart_CurrentPortionOfConvertibleBonds",
            "ifrs-full_CurrentFinancialLiabilitiesAtFairValueThroughProfitOrLoss",
            "ifrs-full_CurrentFinancialLiabilitiesAtAmortisedCost",
            "ifrs-full_CurrentLeaseLiabilities",
            "dart_CurrentDerivativeLiabilities",
            "ifrs-full_CurrentDerivativeFinancialLiabilities",
            "ifrs-full_OtherCurrentFinancialLiabilities",
            "ifrs-full_LiabilitiesIncludedInDisposalGroupsClassifiedAsHeldForSale"
        ]),
        ("ifrs-full_NoncurrentLiabilities", "비유동부채",
        [
            "dart_BondsIssued",
            "ifrs-full_NoncurrentPortionOfNoncurrentBondsIssued",
            "dart_ConvertibleBonds",
            "dart_BondsWithWarrant",
            "dart_ExchangeableBonds",
            "ifrs-full_LongtermBorrowings",
            "dart_LongTermBorrowingsGross",
            "ifrs-full_NoncurrentFinancialLiabilitiesAtFairValueThroughProfitOrLoss",
            "ifrs-full_NoncurrentFinancialLiabilitiesAtAmortisedCost",
            "ifrs-full_NoncurrentLeaseLiabilities",
            "dart_NonCurrentDerivativeLiabilities",
            "ifrs-full_NoncurrentDerivativeFinancialLiabilities",
            "ifrs-full_OtherNoncurrentFinancialLiabilities",
            "ifrs-full_NoncurrentPayables",
            "ifrs-full_TradeAndOtherNoncurrentPayables",
            "dart_LongTermTradeAndOtherNonCurrentPayables",
            "ifrs-full_NoncurrentProvisionsForEmployeeBenefits",
            "dart_PostemploymentBenefitObligations",
            "ifrs-full_NoncurrentProvisions",
            "ifrs-full_OtherLongtermProvisions",
            "ifrs-full_CurrentTaxLiabilitiesNoncurrent",
            "ifrs-full_NoncurrentContractLiabilities",
            "ifrs-full_OtherNoncurrentLiabilities",
            "dart_OtherNonCurrentLiabilities",
            "ifrs-full_OtherNoncurrentNonfinancialLiabilities"
        ])
    ];

    private static Reading Choose(Statements? consolidated, Statements? separate, long? shares, string? sharesProblem = null, string? sharesHint = null)
    {
        if (consolidated is { Complete: true })
        {
            return new Reading(consolidated, shares, null, sharesProblem, sharesHint);
        }

        if (separate is { Complete: true })
        {
            return new Reading(separate, shares, null, sharesProblem, sharesHint);
        }

        var partial = consolidated is { Lines.Count: > 0 } ? consolidated : separate;
        var problem = partial is null || partial.Lines.Count == 0
            ? "재무상태표·손익계산서를 찾지 못함"
            : !partial.HasBalance ? "재무상태표 금액이 없음" : "손익계산서 금액이 없음";
        return new Reading(null, shares, problem, sharesProblem, sharesHint);
    }

    private static XDocument? LoadXml(byte[] bytes)
    {
        try
        {
            using var stream = new MemoryStream(bytes, writable: false);
            return XDocument.Load(stream);
        }
        catch (XmlException)
        {
            try
            {
                return XDocument.Parse(XmlDeclaration().Replace(DecodeText(bytes), string.Empty, 1));
            }
            catch (XmlException)
            {
                return null;
            }
        }
    }

    [GeneratedRegex(@"^\s*<\?xml[^>]*\?>")]
    private static partial Regex XmlDeclaration();

    /// <summary>ifrs and ifrs-full are one family (the account table uses ifrs-full_), dart its own, any other the company's.</summary>
    private static string Family(string prefix, string namespaceUri = "")
    {
        if (prefix.StartsWith("ifrs", StringComparison.OrdinalIgnoreCase) || namespaceUri.Contains("xbrl.ifrs.org", StringComparison.OrdinalIgnoreCase))
        {
            return "ifrs-full";
        }

        return prefix.Equals("dart", StringComparison.OrdinalIgnoreCase)
            || prefix.StartsWith("dart-", StringComparison.OrdinalIgnoreCase)
            || (namespaceUri.Contains("dart.fss.or.kr", StringComparison.OrdinalIgnoreCase) && !namespaceUri.Contains("entity", StringComparison.OrdinalIgnoreCase))
            ? "dart"
            : "entity";
    }

    private static string ConceptKey(string family, string local) => family + "_" + local;

    private static (string Family, string Local) SplitKey(string key)
    {
        var at = key.IndexOf('_', StringComparison.Ordinal);
        return (key[..at], key[(at + 1)..]);
    }

    /// <summary>The concept key of a linkbase locator's <c>href</c> (<c>…xsd#ifrs_CurrentAssets</c>).</summary>
    private static string? KeyOfHref(string? href)
    {
        if (href is null)
        {
            return null;
        }

        var fragment = href[(href.IndexOf('#', StringComparison.Ordinal) + 1)..];
        var at = fragment.IndexOf('_', StringComparison.Ordinal);
        return at <= 0 ? null : ConceptKey(Family(fragment[..at]), fragment[(at + 1)..]);
    }

    private static readonly XNamespace XLink = "http://www.w3.org/1999/xlink";

    private static Dictionary<string, string> Labels(List<XDocument> docs)
    {
        var result = new Dictionary<string, (string Text, int Rank)>(StringComparer.Ordinal);
        foreach (var link in docs.SelectMany(d => d.Descendants().Where(e => e.Name.LocalName == "labelLink")))
        {
            var locs = link.Elements().Where(e => e.Name.LocalName == "loc")
                .Select(e => ((string?)e.Attribute(XLink + "label"), KeyOfHref((string?)e.Attribute(XLink + "href"))))
                .Where(x => x.Item1 is not null && x.Item2 is not null)
                .GroupBy(x => x.Item1!, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.First().Item2!, StringComparer.Ordinal);
            var resources = link.Elements().Where(e => e.Name.LocalName == "label")
                .Select(e => (Label: (string?)e.Attribute(XLink + "label"), Role: (string?)e.Attribute(XLink + "role") ?? string.Empty,
                    Lang: (string?)e.Attribute(XNamespace.Xml + "lang") ?? string.Empty, Text: e.Value.Trim()))
                .Where(x => x.Label is not null)
                .ToLookup(x => x.Label!, StringComparer.Ordinal);
            foreach (var arc in link.Elements().Where(e => e.Name.LocalName == "labelArc"))
            {
                if ((string?)arc.Attribute(XLink + "from") is not { } from || !locs.TryGetValue(from, out var key))
                {
                    continue;
                }

                foreach (var r in resources[(string?)arc.Attribute(XLink + "to") ?? string.Empty])
                {
                    var rank = (r.Lang.StartsWith("ko", StringComparison.OrdinalIgnoreCase) ? 0 : 2) + (r.Role.EndsWith("/role/label", StringComparison.Ordinal) ? 0 : 1);
                    if (r.Text.Length > 0 && (!result.TryGetValue(key, out var have) || rank < have.Rank))
                    {
                        result[key] = (r.Text, rank);
                    }
                }
            }
        }

        return result.ToDictionary(kv => kv.Key, kv => kv.Value.Text, StringComparer.Ordinal);
    }

    private static Dictionary<string, string> RoleDefinitions(List<XDocument> docs) =>
        docs.SelectMany(d => d.Descendants().Where(e => e.Name.LocalName == "roleType"))
            .Where(e => (string?)e.Attribute("roleURI") is not null)
            .GroupBy(e => (string)e.Attribute("roleURI")!, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First().Elements().FirstOrDefault(x => x.Name.LocalName == "definition")?.Value ?? string.Empty, StringComparer.Ordinal);

    /// <summary>Each presentation role's concepts, depth first in the arcs' order.</summary>
    private static List<(string Role, List<string> Concepts)> PresentationRoles(List<XDocument> docs)
    {
        var result = new List<(string, List<string>)>();
        foreach (var link in docs.SelectMany(d => d.Descendants().Where(e => e.Name.LocalName == "presentationLink")))
        {
            var role = (string?)link.Attribute(XLink + "role") ?? string.Empty;
            var locs = link.Elements().Where(e => e.Name.LocalName == "loc")
                .Select(e => ((string?)e.Attribute(XLink + "label"), KeyOfHref((string?)e.Attribute(XLink + "href"))))
                .Where(x => x.Item1 is not null && x.Item2 is not null)
                .GroupBy(x => x.Item1!, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.First().Item2!, StringComparer.Ordinal);
            var arcs = link.Elements().Where(e => e.Name.LocalName == "presentationArc")
                .Select((e, i) => (From: (string?)e.Attribute(XLink + "from") ?? string.Empty, To: (string?)e.Attribute(XLink + "to") ?? string.Empty,
                    Order: decimal.TryParse((string?)e.Attribute("order"), NumberStyles.Number, CultureInfo.InvariantCulture, out var o) ? o : i, Index: i))
                .ToList();
            var children = arcs.ToLookup(a => a.From, StringComparer.Ordinal);
            var targets = arcs.Select(a => a.To).ToHashSet(StringComparer.Ordinal);
            var roots = arcs.Select(a => a.From).Where(f => !targets.Contains(f)).Distinct(StringComparer.Ordinal).ToList();
            var concepts = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);

            void Walk(string label, int depth)
            {
                if (depth > 50 || !seen.Add(label))
                {
                    return;
                }

                if (locs.TryGetValue(label, out var key))
                {
                    concepts.Add(key);
                }

                foreach (var arc in children[label].OrderBy(a => a.Order).ThenBy(a => a.Index))
                {
                    Walk(arc.To, depth + 1);
                }
            }

            foreach (var r in roots)
            {
                Walk(r, 0);
            }

            if (concepts.Count > 0)
            {
                result.Add((role, concepts));
            }
        }

        return result;
    }

    /// <summary>The statement (BS, IS, CIS) and the consolidated/separate kind of a presentation role, from its code (D210000 …) and definition.</summary>
    public static (string? Statement, string? FsDiv) Classify(string roleUri, string definition)
    {
        var text = roleUri + " " + definition;
        var code = RoleCode().Match(text);
        string? statement = null;
        if (code.Success)
        {
            statement = code.Groups[1].Value[0] switch
            {
                '2' => "BS",
                '3' => "IS",
                '4' => "CIS",
                _ => null
            };
        }
        else
        {
            var plain = WhiteSpace().Replace(text, string.Empty);
            statement = plain.Contains("포괄손익", StringComparison.Ordinal) || text.Contains("comprehensive income", StringComparison.OrdinalIgnoreCase) ? "CIS"
                : plain.Contains("손익계산서", StringComparison.Ordinal) || text.Contains("income statement", StringComparison.OrdinalIgnoreCase) || text.Contains("profit or loss", StringComparison.OrdinalIgnoreCase) ? "IS"
                : plain.Contains("재무상태표", StringComparison.Ordinal) || plain.Contains("대차대조표", StringComparison.Ordinal) || text.Contains("financial position", StringComparison.OrdinalIgnoreCase) ? "BS"
                : null;
        }

        string? fs = text.Contains("별도", StringComparison.Ordinal) || text.Contains("개별", StringComparison.Ordinal) || text.Contains("Separate", StringComparison.OrdinalIgnoreCase) ? "OFS"
            : text.Contains("연결", StringComparison.Ordinal) || text.Contains("Consolidated", StringComparison.OrdinalIgnoreCase) ? "CFS"
            : code.Success ? (code.Groups[1].Value[^1] == '5' ? "OFS" : code.Groups[1].Value[^1] == '0' ? "CFS" : null)
            : null;
        return (statement, fs);
    }

    [GeneratedRegex(@"D(\d{6})")]
    private static partial Regex RoleCode();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhiteSpace();

    // ---- the document ----

    private enum Section
    {
        None,
        Consolidated,
        Separate,
        Summary,
        Notes,
        Other
    }

    private sealed record Token(bool IsTitle, string Text, List<List<string>>? Grid);

    /// <summary>Reads the statements and the common shares issued of one filing's <c>document.xml</c> ZIP (the report first, then its attachments).</summary>
    public static Reading ReadDocument(byte[] zip)
    {
        if (Entries(zip) is not { } entries)
        {
            return new Reading(null, null, "ZIP을 풀 수 없음");
        }

        var files = entries
            .Where(e => e.Name.EndsWith(".xml", StringComparison.OrdinalIgnoreCase) || e.Name.EndsWith(".htm", StringComparison.OrdinalIgnoreCase) || e.Name.EndsWith(".html", StringComparison.OrdinalIgnoreCase))
            .OrderBy(e => e.Name.Contains('_', StringComparison.Ordinal) ? 1 : 0)
            .ThenBy(e => e.Name, StringComparer.Ordinal)
            .ToList();
        if (files.Count == 0)
        {
            return new Reading(null, null, "ZIP 안에 문서가 없음");
        }

        var found = new Dictionary<(string Fs, string Statement), List<Line>>();
        long? shares = null;
        string? sharesProblem = null;
        string? sharesHint = null;
        foreach (var (_, bytes) in files)
        {
            var tokens = Tokens(DecodeText(bytes));
            if (shares is null)
            {
                var (fileShares, why, hint) = CommonShares(tokens);
                shares = fileShares;
                if (fileShares is not null)
                {
                    (sharesProblem, sharesHint) = (null, null);
                }
                else if (why != SharesNoHeading || sharesProblem is null)
                {
                    (sharesProblem, sharesHint) = (why, hint); // an attachment without the table says less than the report
                }
            }

            foreach (var (key, lines) in StatementsOf(tokens))
            {
                found.TryAdd(key, lines);
            }

            // Only complete consolidated statements end the search: 2010's reports carry the separate statements in
            // the body ("XI. 재무제표 등") and the consolidated ones in the attached 연결감사보고서 only.
            if (Complete("CFS"))
            {
                break;
            }
        }

        bool Complete(string fs) => found.ContainsKey((fs, "BS")) && (found.ContainsKey((fs, "IS")) || found.ContainsKey((fs, "CIS")));

        Statements? Of(string fs)
        {
            var lines = new[] { "BS", "IS", "CIS" }.SelectMany(s => found.GetValueOrDefault((fs, s)) ?? []).ToList();
            return lines.Count == 0 ? null : new Statements(fs, lines);
        }

        return Choose(Of("CFS"), Of("OFS"), shares, sharesProblem, sharesHint);
    }

    /// <summary>The headings (TITLE, short paragraphs) and tables of one document, in order; paragraphs inside tables are the table's.</summary>
    private static List<Token> Tokens(string text)
    {
        var tokens = new List<Token>();
        foreach (Match m in Blocks().Matches(text))
        {
            if (m.Groups["table"].Success)
            {
                tokens.Add(new Token(false, CellText(m.Groups["table"].Value), Grid(m.Groups["table"].Value)));
            }
            else
            {
                var clean = CellText(m.Groups["body"].Value);
                if (clean.Length > 0)
                {
                    tokens.Add(new Token(m.Groups["tag"].Value.Equals("TITLE", StringComparison.OrdinalIgnoreCase), clean, null));
                }
            }
        }

        return tokens;
    }

    [GeneratedRegex(@"<TABLE(?=[\s>])[^>]*>(?<table>.*?)</TABLE>|<(?<tag>TITLE|P)(?=[\s>])[^>]*>(?<body>.*?)</\k<tag>>", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex Blocks();

    [GeneratedRegex(@"<TR(?=[\s>])[^>]*>(.*?)</TR>", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex Rows();

    [GeneratedRegex(@"<(?<tag>TD|TH|TE|TU)(?<attrs>(?=[\s>])[^>]*)>(?<body>.*?)</\k<tag>>", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex Cells();

    [GeneratedRegex(@"\b(?<name>COLSPAN|ROWSPAN)\s*=\s*""?(?<n>\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex Span();

    [GeneratedRegex(@"<[^>]+>")]
    private static partial Regex Tag();

    /// <summary>Text with tags and DART's <c>&amp;cr;</c> gone, entities decoded, runs of white space as one space.</summary>
    private static string CellText(string html)
    {
        var t = Tag().Replace(html.Replace("&cr;", " ", StringComparison.OrdinalIgnoreCase), " ");
        t = WebUtility.HtmlDecode(t);
        return WhiteSpace().Replace(t, " ").Trim();
    }

    /// <summary>A table's cells by row and column, a cell spanning columns or rows repeated in each.</summary>
    private static List<List<string>> Grid(string tableHtml)
    {
        var grid = new List<List<string>>();
        var carried = new Dictionary<int, (string Text, int Rows)>();
        foreach (Match tr in Rows().Matches(tableHtml))
        {
            var row = new List<string>();
            var col = 0;

            void Carry()
            {
                while (carried.TryGetValue(col, out var c))
                {
                    row.Add(c.Text);
                    if (c.Rows <= 1)
                    {
                        carried.Remove(col);
                    }
                    else
                    {
                        carried[col] = (c.Text, c.Rows - 1);
                    }

                    col++;
                }
            }

            foreach (Match cell in Cells().Matches(tr.Groups[1].Value))
            {
                Carry();
                var text = CellText(cell.Groups["body"].Value);
                int colspan = 1, rowspan = 1;
                foreach (Match s in Span().Matches(cell.Groups["attrs"].Value))
                {
                    var n = Math.Clamp(int.Parse(s.Groups["n"].Value, CultureInfo.InvariantCulture), 1, 50);
                    if (s.Groups["name"].Value.Equals("COLSPAN", StringComparison.OrdinalIgnoreCase))
                    {
                        colspan = n;
                    }
                    else
                    {
                        rowspan = n;
                    }
                }

                for (var k = 0; k < colspan; k++)
                {
                    row.Add(text);
                    if (rowspan > 1)
                    {
                        carried[col] = (text, rowspan - 1);
                    }

                    col++;
                }
            }

            Carry();
            if (row.Count > 0)
            {
                grid.Add(row);
            }
        }

        return grid;
    }

    /// <summary>Text as compared: no white space (also the full-width space DART indents with).</summary>
    private static string Plain(string text) => WhiteSpace().Replace(text, string.Empty).Replace("　", string.Empty, StringComparison.Ordinal);

    /// <summary>A heading without its numbering (<c>III.</c>, <c>2.</c>, <c>가.</c>, <c>(1)</c>) and parentheses.</summary>
    private static string HeadingText(string text)
    {
        var p = Plain(text);
        p = HeadingNumber().Replace(p, string.Empty);
        return p.Replace("(", string.Empty, StringComparison.Ordinal).Replace(")", string.Empty, StringComparison.Ordinal);
    }

    [GeneratedRegex(@"^(?:[\(（]?(?:[IVXivx]{1,4}|[ⅠⅡⅢⅣⅤⅥⅦⅧⅨⅩⅪⅫ]{1,3}|\d{1,2}|[가나다라마바사아자차카타파하])[\.\)）]+)+")]
    private static partial Regex HeadingNumber();

    /// <summary>The section a heading opens, or null when it opens none (a paragraph that is not a section heading).</summary>
    private static Section? SectionOf(string heading, bool isTitle)
    {
        var h = HeadingText(heading);
        if (h.Length > 30)
        {
            return isTitle ? Section.Other : null;
        }

        if (h.Contains("주석", StringComparison.Ordinal))
        {
            return Section.Notes;
        }

        if (h.StartsWith("요약", StringComparison.Ordinal))
        {
            return Section.Summary;
        }

        return h switch
        {
            "연결재무제표" => Section.Consolidated,
            "재무제표" or "별도재무제표" or "개별재무제표" => Section.Separate,
            _ => isTitle ? Section.Other : null
        };
    }

    /// <summary>
    /// The statement a title names (BS, IS, CIS) and its prefix (연결, 별도, 개별 or none); null when it names none.
    /// The first name counts; a second in parentheses is the old name 2010's template carries
    /// (<c>재무상태표(대차대조표)</c>).
    /// </summary>
    public static (string Statement, string Prefix)? TitleOf(string text)
    {
        var m = StatementTitle().Match(Plain(text));
        if (!m.Success)
        {
            return null;
        }

        var statement = m.Groups["s"].Value switch
        {
            "재무상태표" or "대차대조표" => "BS",
            "손익계산서" => "IS",
            _ => "CIS"
        };
        return (statement, m.Groups["p"].Value);
    }

    [GeneratedRegex(@"^(?:\d{1,2}[\.\)]|[가-하][\.\)])?(?<p>연결|별도|개별)?(?<s>재무상태표|대차대조표|포괄손익계산서|손익계산서)(?:\((?:연결|별도|개별)?(?:재무상태표|대차대조표|포괄손익계산서|손익계산서)\))?(?:\(계속\)|\(요약\))?$")]
    private static partial Regex StatementTitle();

    /// <summary>The multiplier of a unit note (<c>(단위 : 백만원)</c>), or null when the text has none.</summary>
    private static decimal? UnitOf(string text)
    {
        var m = Unit().Match(Plain(text));
        return m.Success
            ? m.Groups[1].Value switch
            {
                "백만원" => 1_000_000m,
                "천원" => 1_000m,
                "억원" => 100_000_000m,
                _ => 1m
            }
            : null;
    }

    [GeneratedRegex(@"단위[:：]?(백만원|천원|억원|원)")]
    private static partial Regex Unit();

    /// <summary>
    /// The statements of one document: each (consolidated/separate, statement) the first time its title and table are
    /// found. A balance sheet whose table has no liabilities goes on into the next table that has them when that one
    /// follows with only short text between, under no title or the same title again ("(계속)"): a balance sheet split
    /// over a page break (assets, then liabilities and equity).
    /// </summary>
    private static List<((string Fs, string Statement) Key, List<Line> Lines)> StatementsOf(List<Token> tokens)
    {
        var result = new List<((string, string), List<Line>)>();
        var section = Section.None;
        (string Statement, string Prefix)? pending = null;
        decimal? pendingUnit = null;
        decimal? lastUnit = null;
        (List<Line> Lines, int Width, List<int> Columns, decimal Unit)? open = null; // a balance sheet without liabilities yet
        foreach (var token in tokens)
        {
            if (token.Grid is null)
            {
                if (SectionOf(token.Text, token.IsTitle) is { } s)
                {
                    section = s;
                    pending = null;
                    open = null;
                }

                if (TitleOf(token.Text) is { } title)
                {
                    pending = title;
                    pendingUnit = null;
                }
                else if (Plain(token.Text).Length > 40)
                {
                    open = null;
                }

                if (UnitOf(token.Text) is { } u)
                {
                    lastUnit = u;
                    pendingUnit = pending is null ? pendingUnit : u;
                }

                continue;
            }

            var grid = token.Grid;
            if (grid.Count <= 6 && grid.SelectMany(r => r).Distinct().Count() <= 12)
            {
                // A small table: a title block (title, periods, unit) or a unit line.
                var title = grid.SelectMany(r => r).Select(TitleOf).FirstOrDefault(t => t is not null);
                var unit = UnitOf(token.Text);
                if (title is not null)
                {
                    pending = title;
                    pendingUnit = unit;
                }
                else if (unit is not null && pending is not null)
                {
                    pendingUnit ??= unit;
                }

                if (unit is not null)
                {
                    lastUnit = unit;
                }

                // Without amounts it is a heading block (periods, the company, the unit: 2010's title stands alone
                // before such a block), so the title waits for the statement's table after it.
                if (title is not null || grid.Count <= 2 || !grid.Any(r => r.Skip(1).Any(c => ParseAmount(c) is not null)))
                {
                    continue;
                }
            }

            if (open is { } o && (pending is null || pending.Value.Statement == "BS") && section is not (Section.Summary or Section.Notes)
                && grid.Any(r => r.Count > 0 && Plain(r[0]).Contains("부채", StringComparison.Ordinal)))
            {
                // The rest of a balance sheet split over a page: the columns of its first part when as wide.
                var rest = TableLines(grid, "BS", pendingUnit ?? UnitOf(token.Text) ?? o.Unit, Width(grid) == o.Width ? o.Columns : null);
                pending = null;
                open = null;
                if (rest is not null)
                {
                    o.Lines.AddRange(rest.Value.Lines);
                    continue;
                }
            }

            open = null;
            if (pending is not { } p || section is Section.Summary or Section.Notes)
            {
                continue;
            }

            var fs = section switch
            {
                Section.Consolidated => "CFS",
                Section.Separate => "OFS",
                _ => p.Prefix == "연결" ? "CFS" : "OFS"
            };
            var tableUnit = pendingUnit ?? UnitOf(token.Text) ?? lastUnit;
            var read = TableLines(grid, p.Statement, tableUnit);
            pending = null;
            if (read is not { } table)
            {
                continue;
            }

            if (!result.Any(r => r.Item1 == (fs, p.Statement)))
            {
                result.Add(((fs, p.Statement), table.Lines));
                if (p.Statement == "BS" && !table.Lines.Any(l => Plain(l.Name).Contains("부채", StringComparison.Ordinal)))
                {
                    open = (table.Lines, Width(grid), table.Columns, tableUnit!.Value);
                }
            }
        }

        return result;
    }

    /// <summary>
    /// The lines of a statement table: the account names in the first column, the amount of the current period's
    /// column (the header's 당기, else the largest 제 N 기; a period split over two columns takes whichever is
    /// filled), times the unit; a table with neither head takes <paramref name="columns"/> when given (the first part of
    /// a split balance sheet), else its first column with amounts. Null when the table has no amounts or no unit was
    /// found; else the lines and the columns read.
    /// </summary>
    private static (List<Line> Lines, List<int> Columns)? TableLines(List<List<string>> grid, string statement, decimal? unit, List<int>? columns = null)
    {
        if (unit is not { } multiplier)
        {
            return null;
        }

        var firstData = grid.FindIndex(r => r.Skip(1).Any(c => ParseAmount(c) is not null));
        if (firstData < 0)
        {
            return null;
        }

        var width = grid.Max(r => r.Count);
        var headers = Enumerable.Range(0, width)
            .Select(c => string.Join(" ", grid.Take(firstData).Select(r => c < r.Count ? r[c] : string.Empty)))
            .ToList();
        var candidates = Enumerable.Range(1, width - 1).Where(c => !Plain(headers[c]).Contains("주석", StringComparison.Ordinal) && !Plain(headers[c]).Contains("비고", StringComparison.Ordinal)).ToList();
        var current = candidates.Where(c => Plain(headers[c]).Contains("당기", StringComparison.Ordinal)).ToList();
        if (current.Count == 0)
        {
            var terms = candidates.Select(c => (c, n: TermNumber().Match(Plain(headers[c])) is { Success: true } m ? int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) : -1)).ToList();
            var max = terms.Count == 0 ? -1 : terms.Max(t => t.n);
            current = max >= 0 ? terms.Where(t => t.n == max).Select(t => t.c).ToList() : [];
        }

        if (current.Count == 0 && columns is not null)
        {
            current = columns; // a balance sheet's second part with no head of its own: its first part's columns
        }

        if (current.Count == 0)
        {
            current = candidates.Where(c => grid.Skip(firstData).Any(r => c < r.Count && ParseAmount(r[c]) is not null)).Take(1).ToList();
        }

        var lines = new List<Line>();
        foreach (var row in grid.Skip(firstData))
        {
            var name = row.Count > 0 ? row[0].Trim() : string.Empty;
            if (name.Length == 0 || ParseAmount(name) is not null)
            {
                continue;
            }

            decimal? amount = null;
            foreach (var c in current)
            {
                if (c < row.Count && ParseAmount(row[c]) is { } v)
                {
                    amount = v * multiplier;
                    break;
                }
            }

            lines.Add(new Line(statement, DartLine.NoStandardId, name, amount));
        }

        return lines.Any(l => l.Amount is not null) ? (lines, current) : null;
    }

    [GeneratedRegex(@"제(\d{1,3})(?:\(당\))?기")]
    private static partial Regex TermNumber();

    /// <summary>A document amount: thousands commas; <c>(1,234)</c>, <c>△1,234</c>, <c>Δ1,234</c> or a minus are negative; empty or <c>-</c> is none.</summary>
    public static decimal? ParseAmount(string text)
    {
        var t = Plain(text).Replace(",", string.Empty, StringComparison.Ordinal);
        if (t.Length == 0 || t is "-" or "−" or "–")
        {
            return null;
        }

        var negative = false;
        if (t.StartsWith('(') && t.EndsWith(')'))
        {
            negative = true;
            t = t[1..^1];
        }

        if (t.Length > 0 && t[0] is '△' or 'Δ' or '▲' or '-' or '−')
        {
            negative = !negative;
            t = t[1..];
        }

        return t.Length > 0 && t.All(ch => char.IsAsciiDigit(ch) || ch == '.')
            && decimal.TryParse(t, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var v)
                ? (negative ? -v : v)
                : null;
    }

    /// <summary>
    /// The common shares issued at the period end, from the tables after "주식의 총수" (docs/magic-formula-history.md,
    /// "보통주 발행주식 수"). The common column (보통주, 보통주식, 기명식 보통주, …; never one naming 우선·종류·전환·상환
    /// shares or a total), or the table turned over when the kinds are its rows; then the line "Ⅳ. 발행주식의 총수"
    /// (also "발행주식총수"), else Ⅱ "현재까지 발행한 주식의 총수" less Ⅲ "현재까지 감소한 주식의 총수", else Ⅵ
    /// "유통주식수" plus Ⅴ "자기주식수" (both lines there). A table without a common column counts only when nothing
    /// after the heading names another kind of share (우선주, 종류주식, 전환·상환주식): then its one count column (or
    /// its 합계) is the common shares. A table without a head after one that had the common column (a table split over
    /// a page) takes that column when it is as wide. Null when not found, with why and what the tables showed.
    /// </summary>
    private static (long? Shares, string? Problem, string? Hint) CommonShares(List<Token> tokens)
    {
        var after = false;
        var heading = false;
        var column = false;
        var tables = 0;
        var otherKinds = false;
        (int Col, int Width)? carried = null;
        var hints = new List<string>();
        foreach (var token in tokens)
        {
            if (token.Grid is null)
            {
                var plain = Plain(token.Text);
                if (plain.Contains("주식의총수", StringComparison.Ordinal))
                {
                    after = heading = true;
                    tables = 0;
                    otherKinds = false;
                    carried = null;
                    hints.Clear();
                }

                otherKinds |= after && NamesOtherKind(plain);
                continue;
            }

            if (!after || ++tables > SharesTablesAfterHeading)
            {
                continue;
            }

            var grid = token.Grid;
            otherKinds |= grid.SelectMany(r => r).Any(c => NamesOtherKind(Plain(c)));
            hints.Add(Hint(grid));
            foreach (var g in new[] { grid, Transpose(grid) })
            {
                var common = CommonColumn(g);
                var viaTotal = false;
                if (common is null && carried is { } c && g == grid && Width(g) == c.Width && !g.Take(HeaderRows).SelectMany(r => r).Any(x => IsCommonHeader(x)))
                {
                    common = c.Col;
                }

                if (common is null && !otherKinds)
                {
                    common = TotalColumn(g);
                    viaTotal = common is not null;
                }

                if (common is not { } col)
                {
                    continue;
                }

                if (!viaTotal)
                {
                    column = true;
                    if (g == grid)
                    {
                        carried = (col, Width(g));
                    }
                }

                if (IssuedOf(g, col) is { } shares)
                {
                    return (shares, null, null);
                }
            }
        }

        return (null, !heading ? SharesNoHeading : !column ? SharesNoColumn : SharesNoRow, hints.Count == 0 ? null : string.Join(" / ", hints));
    }

    private const int SharesTablesAfterHeading = 6;

    /// <summary>Rows (or columns, the table turned over) searched for the kinds' heads.</summary>
    private const int HeaderRows = 8;

    private static int Width(List<List<string>> grid) => grid.Count == 0 ? 0 : grid.Max(r => r.Count);

    private static List<List<string>> Transpose(List<List<string>> grid)
    {
        var width = Width(grid);
        return Enumerable.Range(0, width).Select(c => grid.Select(r => c < r.Count ? r[c] : string.Empty).ToList()).ToList();
    }

    /// <summary>The first column headed as the common shares in the table's head rows; null when none.</summary>
    private static int? CommonColumn(List<List<string>> grid) =>
        grid.Take(HeaderRows).SelectMany(r => r.Select((c, i) => (c, i)).Skip(1)).Where(x => IsCommonHeader(x.c)).Select(x => (int?)x.i).FirstOrDefault();

    /// <summary>
    /// With no other kind of share named: the column headed 합계·계·주식수·발행주식수, else the only column (not the first,
    /// not 비고) with a count on the issued line. Null when there is none or more than one.
    /// </summary>
    private static int? TotalColumn(List<List<string>> grid)
    {
        var width = Width(grid);
        var head = Enumerable.Range(1, Math.Max(0, width - 1))
            .Where(i => grid.Take(HeaderRows).Any(r => i < r.Count && Plain(r[i]).Replace("(주)", string.Empty, StringComparison.Ordinal) is "합계" or "계" or "주식수" or "발행주식수" or "주식수(주)"))
            .ToList();
        if (head.Count >= 1)
        {
            return head[0];
        }

        var issuedRow = grid.FirstOrDefault(r => r.Count > 0 && LabelOf(r, r.Count) is { } l && (IsIssuedLabel(l) || IsTotalIssuedLabel(l)));
        if (issuedRow is null)
        {
            return null;
        }

        var counts = Enumerable.Range(1, issuedRow.Count - 1)
            .Where(i => SharesAmount(issuedRow[i]) is not null && issuedRow[i] != issuedRow[i - 1])
            .Where(i => !grid.Take(HeaderRows).Any(r => i < r.Count && Plain(r[i]).Contains("비고", StringComparison.Ordinal)))
            .ToList();
        return counts.Count == 1 ? counts[0] : null;
    }

    /// <summary>Ⅳ; else Ⅱ − Ⅲ; else Ⅵ + Ⅴ: the shares issued in a column, or null.</summary>
    private static long? IssuedOf(List<List<string>> grid, int col)
    {
        (bool Found, decimal? Value) Row(Func<string, bool> name)
        {
            foreach (var r in grid)
            {
                if (r.Count > col && LabelOf(r, col) is { } label && name(label))
                {
                    return (true, SharesAmount(r[col]));
                }
            }

            return (false, null);
        }

        decimal? issued = Row(IsIssuedLabel).Value;
        if (issued is null && Row(IsTotalIssuedLabel) is { Value: { } total })
        {
            issued = total - (Row(n => n.Contains("감소한주식의총수", StringComparison.Ordinal) || n.Contains("감소한주식총수", StringComparison.Ordinal)).Value ?? 0m);
        }

        if (issued is null && Row(n => n.Contains("유통주식", StringComparison.Ordinal)) is { Value: { } outstanding }
            && Row(n => n.Contains("자기주식", StringComparison.Ordinal) && !n.Contains("유통", StringComparison.Ordinal)) is { Found: true } treasury)
        {
            issued = outstanding + (treasury.Value ?? 0m);
        }

        return issued is { } shares && shares > 0 && shares < 1_000_000_000_000m && shares == decimal.Truncate(shares) ? (long)shares : null;
    }

    /// <summary>A row's label: its cells before the column, as headings (no numbering, spaces or parentheses), joined; null when empty.</summary>
    private static string? LabelOf(List<string> row, int col)
    {
        var label = string.Concat(row.Take(col).Where(c => SharesAmount(c) is null).Distinct().Select(HeadingText));
        return label.Length == 0 ? null : label;
    }

    /// <summary>Ⅳ "발행주식의 총수" or "발행주식총수" (not Ⅰ "발행할 주식의 총수" nor Ⅱ "발행한 주식의 총수").</summary>
    private static bool IsIssuedLabel(string label) =>
        label.Contains("발행주식의총수", StringComparison.Ordinal) || label.Contains("발행주식총수", StringComparison.Ordinal);

    /// <summary>Ⅱ "현재까지 발행한 주식의 총수".</summary>
    private static bool IsTotalIssuedLabel(string label) =>
        label.Contains("발행한주식의총수", StringComparison.Ordinal) || label.Contains("발행한주식총수", StringComparison.Ordinal);

    /// <summary>A share count: an amount with no sign or fraction, a trailing 주 and a footnote mark (<c>(주1)</c>, <c>(*1)</c>, <c>*</c>) allowed.</summary>
    private static decimal? SharesAmount(string cell)
    {
        var t = SharesFootnote().Replace(Plain(cell), string.Empty);
        if (t.EndsWith('주'))
        {
            t = t[..^1];
        }

        return t.Length > 0 && char.IsAsciiDigit(t[0]) && ParseAmount(t) is { } v && v >= 0 ? v : null;
    }

    [GeneratedRegex(@"(?:\(\*?\d*\)|\(주\d+\)|\*\d*|주\d+\))+$")]
    private static partial Regex SharesFootnote();

    /// <summary>
    /// The common shares' column head: 보통주, 보통주식, 보통주(주), 기명식 보통주(식), 의결권 있는 보통주 (spaces
    /// dropped); not one that names 우선주, 종류주식, 전환·상환주식 or a total.
    /// </summary>
    private static bool IsCommonHeader(string cell)
    {
        var p = Plain(cell);
        return p.Contains("보통주", StringComparison.Ordinal) && p.Length <= 12
            && !NamesOtherKind(p) && !p.Contains("합계", StringComparison.Ordinal) && !p.Contains("총계", StringComparison.Ordinal);
    }

    /// <summary>Whether a text names a kind of share other than the common (우선주, 종류주식, 전환·상환주식).</summary>
    private static bool NamesOtherKind(string plain) =>
        plain.Contains("우선", StringComparison.Ordinal) || plain.Contains("종류주", StringComparison.Ordinal)
        || plain.Contains("전환주", StringComparison.Ordinal) || plain.Contains("상환주", StringComparison.Ordinal);

    /// <summary>What a table after the heading showed, for the private list: its first column's labels and its head cells, no numbers.</summary>
    private static string Hint(List<List<string>> grid)
    {
        static string Clean(string c) => Plain(c).Length > 16 ? Plain(c)[..16] : Plain(c);
        var heads = grid.Take(3).SelectMany(r => r).Where(c => SharesAmount(c) is null && ParseAmount(c) is null).Select(Clean).Where(c => c.Length > 0).Distinct().Take(10);
        var labels = grid.Skip(1).Select(r => r.Count > 0 ? Clean(r[0]) : string.Empty).Where(c => c.Length > 0 && SharesAmount(c) is null).Distinct().Take(10);
        return $"[{Width(grid)}칸×{grid.Count}줄] 머리: {string.Join(",", heads)}; 줄: {string.Join(",", labels)}";
    }

    // ---- the answer kept ----

    /// <summary>
    /// The statements as an answer of the 2015-on full-statement API (<c>fnlttSinglAcntAll.json</c>), so
    /// <see cref="DartLine.Parse"/> and the account table read it alike: <c>source</c> (xbrl or document),
    /// <c>fs_div</c>, <c>common_shares</c> and, when the count is another version's of the same period, its receipt
    /// number <c>common_shares_from</c> added at the top.
    /// </summary>
    public static byte[] ToAnswer(string corpCode, string rceptNo, int bsnsYear, string source, Statements statements, long? commonShares, string? commonSharesFrom = null, string reprtCode = "11011")
    {
        var inv = CultureInfo.InvariantCulture;
        var ord = new Dictionary<string, int>(StringComparer.Ordinal);
        var list = statements.Lines.Select(l =>
        {
            ord[l.Statement] = ord.GetValueOrDefault(l.Statement) + 1;
            var row = new Dictionary<string, string>
            {
                ["rcept_no"] = rceptNo,
                ["reprt_code"] = reprtCode,
                ["bsns_year"] = bsnsYear.ToString(inv),
                ["corp_code"] = corpCode,
                ["sj_div"] = l.Statement,
                ["account_id"] = l.AccountId,
                ["account_nm"] = l.Name,
                ["thstrm_amount"] = l.Amount is { } a ? decimal.Round(a, 0).ToString("0", inv) : string.Empty,
                ["ord"] = ord[l.Statement].ToString(inv),
                ["currency"] = statements.Currency
            };
            if (l.CumulativeAmount is { } cum)
            {
                row["thstrm_add_amount"] = decimal.Round(cum, 0).ToString("0", inv);
            }

            return row;
        }).ToList();
        var answer = new Dictionary<string, object?>
        {
            ["status"] = "000",
            ["message"] = "정상",
            ["source"] = source,
            ["fs_div"] = statements.FsDiv,
            ["common_shares"] = commonShares?.ToString(inv),
            ["list"] = list
        };
        if (commonSharesFrom is not null)
        {
            answer["common_shares_from"] = commonSharesFrom;
        }

        return JsonSerializer.SerializeToUtf8Bytes(answer, new JsonSerializerOptions
        {
            WriteIndented = false,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        });
    }
}
