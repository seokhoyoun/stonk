using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Stonk.Backtest.Cli.MfHistory;

/// <summary>
/// <c>mf-history fetch --dart-companies</c> (docs/magic-formula-history.md, 4 and 9 step 3): the company side of DART
/// for U, the companies <c>fetch --datago</c> found at or above 500 billion won on some trading day.
/// <list type="number">
/// <item>the list of every DART company (<c>corpCode.xml</c>, a zip, again when the newest one is a week old);</item>
/// <item>each listing of U (share code and the 법인등록번호 <c>crno</c> the day's listed items gave it, with the first and
/// last day seen) is tied to a DART 고유번호: by the share code in that list, checked against the company's 법인등록번호;
/// else (a delisted company has no share code there) by name, among DART companies of the same name whose
/// 법인등록번호 is the listing's; else by name alone, if only one company has it and it filed periodic reports while
/// listed;</item>
/// <item>the company overview (<c>company.json</c>: industry code, fiscal year-end month, 법인등록번호) and the periodic
/// reports from 2015 (<c>list.json</c>, <c>pblntf_ty=A</c>, corrections included) of each company tied, asked in two
/// windows kept apart (<see cref="ListWindows"/>): 2015–2020 in <c>raw/dart/list-2015/</c>, 2021 on in
/// <c>raw/dart/list/</c>.</item>
/// </list>
/// Every answer is kept as received under <c>raw/dart/</c>, so what is there is never asked again and a run stopped
/// anywhere is picked up by the next one. The links go to <c>state/symbol-map.json</c>, and the counts the design
/// asks for (corrections, fiscal years not ending in December, listings not tied, industry codes against Naver's
/// industries) to <c>reports/dart-companies.md</c>.
/// </summary>
public sealed partial class DartCompanies(
    MfHistoryStore store,
    DartClient client,
    DailyBudget budget,
    TextWriter output,
    Func<CancellationToken, Task<IReadOnlyDictionary<string, string>>>? naverIndustries)
{
    public const string ReportPath = "reports/dart-companies.md";
    public const string SymbolMapPath = "state/symbol-map.json";

    /// <summary>
    /// One span of the report list, kept in its own folder under <c>raw/dart/</c>. The list began at 2021-01-01 (the TTM
    /// of 2022-11-23 needs 2021's fourth quarter); the 2015–2020 window came later (stonk#109 L8: the feeds from
    /// 2020-01-02 need fiscal 2018 on, and 2015 is the first year of the statements API, fiscal 2010–2014 being
    /// <c>fetch --dart-old</c>'s), in a folder of its own so the lists kept from 2021 stay valid and are not asked
    /// again. <see cref="To"/> null is "to today".
    /// </summary>
    public sealed record ListWindow(string Folder, DateOnly From, DateOnly? To)
    {
        public string File(string corpCode, int page) =>
            Path.Combine(MfHistoryStore.Raw, "dart", Folder, (page == 1 ? corpCode : $"{corpCode}-p{page}") + ".json.gz");
    }

    /// <summary>The report list's windows, oldest first: together, every report filed from <see cref="ListFrom"/>.</summary>
    public static readonly IReadOnlyList<ListWindow> ListWindows =
    [
        new("list-2015", new DateOnly(2015, 1, 1), new DateOnly(2020, 12, 31)),
        new("list", new DateOnly(2021, 1, 1), null)
    ];

    /// <summary>Reports filed from this day: the 2015 fiscal year onward, the first the statements API has.</summary>
    public static readonly DateOnly ListFrom = ListWindows[0].From;

    /// <summary>The company list is fetched again when the newest copy is this many days old (the design: once a week).</summary>
    public const int CorpCodeMaxAgeDays = 7;

    /// <summary>At most this many same-name DART companies are looked up for one listing (each look-up is a call).</summary>
    public const int MaxNameCandidates = 5;

    public const int ListPageSize = 100;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static readonly string CorpCodeFolder = Path.Combine(MfHistoryStore.Raw, "dart", "corpCode");

    private readonly Dictionary<string, DartCompany?> _companies = new(StringComparer.Ordinal);
    private readonly List<string> _failures = [];
    private DartAnswer? _stop;

    public async Task<int> RunAsync(DateOnly today, CancellationToken ct)
    {
        var inv = CultureInfo.InvariantCulture;
        // data.go.kr's days and, before them, the KRX daily trading files (fetch --krx): delisted companies included.
        var summaries = PriceDays.ReadSummaries(store)
            ?? throw new InvalidOperationException(
                $"'{store.PathOf(MarketFetch.SummaryPath)}' 나 '{store.PathOf(PriceDays.KrxSummaryPath)}'를 읽을 수 없습니다. 'mf-history fetch --datago'(KRX 쪽은 'fetch --krx')를 다시 돌리면 다시 만듭니다.");
        var trading = summaries
            .Where(kv => !kv.Value.Closed)
            .Select(kv => (Day: DateOnly.ParseExact(kv.Key, "yyyy-MM-dd", inv), Summary: kv.Value))
            .OrderBy(x => x.Day)
            .ToList();
        if (trading.Count == 0)
        {
            throw new ResearchUsageException(
                "받아 둔 시세가 없습니다. 먼저 'stonk-research mf-history fetch --datago'를 돌리십시오 (DART를 받을 회사 U를 시세로 정합니다).");
        }

        var u = trading.SelectMany(x => x.Summary.BigCommons).ToHashSet(StringComparer.Ordinal);
        var listings = ReadListings(trading, u);
        var lastDay = trading[^1].Day;
        var lastPriced = MarketDay.PricedCodes(store.ReadGzip(PriceDays.PathOf(DataGoApi.StockPrice, lastDay, trading[^1].Summary)));

        output.WriteLine(string.Create(inv,
            $"DART 회사 쪽 받기: U {u.Count:N0}개 (상장 {listings.Count:N0}건, 받아 둔 시세 {trading[0].Day:yyyy-MM-dd} ~ {lastDay:yyyy-MM-dd}). 오늘 몫 {budget.Remaining(MfApi.Dart):N0}건 남음."));

        var (corps, corpCodeFile) = await CorpCodesAsync(today, ct).ConfigureAwait(false);
        var links = listings.Select(l => new SymbolLink(l, !lastPriced.Contains(l.Code))).ToList();
        var filings = new Dictionary<string, List<Filing>>(StringComparer.Ordinal);
        IReadOnlyDictionary<string, string>? naver = null;
        string? naverProblem = null;

        if (corps is not null)
        {
            var byStock = corps.Where(c => c.StockCode.Length > 0)
                .GroupBy(c => c.StockCode, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
            var byName = corps.GroupBy(c => NormalizeName(c.Name), StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);

            foreach (var link in links)
            {
                if (_stop is not null)
                {
                    break;
                }

                await LinkAsync(link, byStock, byName, ct).ConfigureAwait(false);
            }

            foreach (var corpCode in links.Where(l => l.CorpCode is not null).Select(l => l.CorpCode!).Distinct().Order(StringComparer.Ordinal))
            {
                if (_stop is not null)
                {
                    break;
                }

                if (await CompanyAsync(corpCode, ct).ConfigureAwait(false) is null)
                {
                    continue;
                }

                if (await FilingsAsync(corpCode, today, ct).ConfigureAwait(false) is { } list)
                {
                    filings[corpCode] = list;
                }
            }

            // A link by name alone stands only if that company filed periodic reports while the share was listed.
            foreach (var link in links.Where(l => l.LinkedBy == LinkKind.Name))
            {
                if (filings.TryGetValue(link.CorpCode!, out var list)
                    && !list.Any(f => f.Periodic && f.Filed >= link.Listing.First.AddYears(-1) && f.Filed <= link.Listing.Last.AddDays(120)))
                {
                    link.Unlink("이름만 맞고, 그 회사의 상장 기간에 정기보고서가 없음");
                }
            }

            if (naverIndustries is not null && _stop is null && links.Any(l => l.CorpCode is not null))
            {
                (naver, naverProblem) = await NaverAsync(today, ct).ConfigureAwait(false);
            }
        }

        WriteSymbolMap(links, corpCodeFile);
        var report = Report(u.Count, links, filings, naver, naverProblem, trading[0].Day, lastDay, corpCodeFile, corps is not null);
        store.WriteAtomic(ReportPath, Encoding.UTF8.GetBytes(report.Markdown));
        foreach (var line in report.Console)
        {
            output.WriteLine(line);
        }

        output.WriteLine($"보고서: {store.PathOf(ReportPath)}");
        output.WriteLine($"종목코드와 고유번호: {store.PathOf(SymbolMapPath)}");

        switch (_stop?.Outcome)
        {
            case DartOutcome.NoShareLeft:
                output.WriteLine(string.Create(inv,
                    $"DART: 오늘 몫 {budget.Limit(MfApi.Dart):N0}건을 다 썼습니다. 남은 것은 내일 같은 명령으로 이어 받습니다."));
                return BacktestCommandLine.ExitOk;
            case DartOutcome.LimitReached:
                budget.MarkStoppedByProvider(MfApi.Dart);
                output.WriteLine($"DART가 오늘의 호출 한도로 거절했습니다 ({_stop.Message}). 오늘은 더 부르지 않습니다. 내일 같은 명령으로 이어 받습니다.");
                return BacktestCommandLine.ExitOk;
            case DartOutcome.KeyRefused:
                output.WriteLine($"DART가 키를 받지 않았습니다 ({_stop.Message}). 키 파일의 키(40자)와 OpenDART의 키 상태를 확인하십시오.");
                return BacktestCommandLine.ExitFailed;
            case DartOutcome.GaveUp:
                output.WriteLine($"DART 호출이 {DartClient.GiveUpAfter}번 잇달아 실패해 오늘은 그만둡니다 (마지막: {_stop.Message}).");
                return BacktestCommandLine.ExitFailed;
            case DartOutcome.Unexpected:
                output.WriteLine($"DART가 이 도구가 모르는 답을 했습니다 ({_stop.Message}). 멈춥니다. 받은 것은 그대로 두었습니다.");
                return BacktestCommandLine.ExitFailed;
        }

        if (corps is null || _failures.Count > 0)
        {
            output.WriteLine(string.Create(inv, $"DART: 받지 못한 것 {_failures.Count:N0}건은 다음 실행에서 다시 합니다."));
            return BacktestCommandLine.ExitFailed;
        }

        output.WriteLine("DART: U의 회사 쪽을 다 받았습니다.");
        return BacktestCommandLine.ExitOk;
    }

    // ---- listings of U, from the listed items fetched by --datago ----

    /// <summary>One listing of a share in U: its code and 법인등록번호 as the day's listed items gave them.</summary>
    public sealed class Listing(string code, string crno)
    {
        public string Code { get; } = code;
        public string Crno { get; } = crno;
        public DateOnly First { get; set; } = DateOnly.MaxValue;
        public DateOnly Last { get; set; } = DateOnly.MinValue;
        public SortedSet<string> Names { get; } = new(StringComparer.Ordinal);

        /// <summary>The newest name (the share's name on the last day seen).</summary>
        public string Name { get; set; } = string.Empty;

        /// <summary>Seen on KRX days only (<c>fetch --krx</c>): no 법인등록번호, one listing per unbroken run of days.</summary>
        public bool FromKrx { get; init; }

        /// <summary>A KRX listing still there on the last KRX day: it goes on into data.go.kr's days, so its code was not reused.</summary>
        public bool ReachesEnd { get; set; }
    }

    private List<Listing> ReadListings(IEnumerable<(DateOnly Day, MarketDay Summary)> days, HashSet<string> u)
    {
        var listings = new Dictionary<(string, string), Listing>();
        // KRX days: a code gone for a day and back later may be another company's (codes are reused), so each unbroken
        // run of KRX days is its own listing.
        var lastSeenKrx = new Dictionary<string, DateOnly>(StringComparer.Ordinal);
        var runOf = new Dictionary<string, int>(StringComparer.Ordinal);
        DateOnly? previousKrx = null;
        DateOnly? lastKrx = null;
        foreach (var (day, summary) in days)
        {
            var krx = summary.Source == MarketDay.SourceKrx;
            // A KRX day's listed items have no 법인등록번호: the listing is then tied by share code and name.
            var path = PriceDays.PathOf(DataGoApi.ListedInfo, day, summary);
            if (!store.Exists(path))
            {
                continue;
            }

            foreach (var row in DataGoRows.Read(store.ReadGzip(path)))
            {
                var code = MarketDay.Normalize(row.GetValueOrDefault("srtnCd"));
                if (!u.Contains(code))
                {
                    continue;
                }

                var crno = Digits(row.GetValueOrDefault("crno"));
                var key = (code, crno);
                if (krx && crno.Length == 0)
                {
                    if (!lastSeenKrx.TryGetValue(code, out var seen) || seen != previousKrx)
                    {
                        runOf[code] = runOf.GetValueOrDefault(code) + 1;
                    }

                    lastSeenKrx[code] = day;
                    key = (code, string.Create(CultureInfo.InvariantCulture, $"krx#{runOf[code]}"));
                }

                if (!listings.TryGetValue(key, out var listing))
                {
                    listings[key] = listing = new Listing(code, crno) { FromKrx = krx && crno.Length == 0 };
                }

                listing.First = day < listing.First ? day : listing.First;
                if (day >= listing.Last)
                {
                    listing.Last = day;
                    listing.Name = row.GetValueOrDefault("itmsNm")?.Trim() ?? listing.Name;
                }

                foreach (var field in new[] { "itmsNm", "corpNm" })
                {
                    if (row.GetValueOrDefault(field)?.Trim() is { Length: > 0 } name)
                    {
                        listing.Names.Add(name);
                    }
                }
            }

            if (krx)
            {
                previousKrx = day;
                lastKrx = day;
            }
        }

        foreach (var listing in listings.Values.Where(l => l.FromKrx))
        {
            listing.ReachesEnd = listing.Last == lastKrx;
        }

        // A share of U always came with the day's listed items; kept anyway if one did not (it is then not tied).
        foreach (var code in u.Where(c => !listings.Keys.Any(k => k.Item1 == c)))
        {
            listings[(code, string.Empty)] = new Listing(code, string.Empty);
        }

        return listings.Values.OrderBy(l => l.Code, StringComparer.Ordinal).ThenBy(l => l.First).ToList();
    }

    // ---- corpCode.xml ----

    public sealed record CorpEntry(string CorpCode, string Name, string StockCode);

    private async Task<(List<CorpEntry>? Corps, string? File)> CorpCodesAsync(DateOnly today, CancellationToken ct)
    {
        var folder = store.PathOf(CorpCodeFolder);
        var newest = Directory.Exists(folder)
            ? Directory.EnumerateFiles(folder, "*.zip")
                .Where(f => !AtomicFile.IsTemporary(f))
                .Select(f => (Path: f, Day: ParseDay(Path.GetFileNameWithoutExtension(f))))
                .Where(x => x.Day is not null)
                .OrderBy(x => x.Day)
                .LastOrDefault()
            : default;

        if (newest.Path is null || today.DayNumber - newest.Day!.Value.DayNumber >= CorpCodeMaxAgeDays)
        {
            var answer = await client.GetAsync("corpCode.xml", [], ct).ConfigureAwait(false);
            if (answer.Outcome == DartOutcome.Ok && answer.Body is { } zip && zip.Length >= 2 && zip[0] == (byte)'P')
            {
                var relative = Path.Combine(CorpCodeFolder, DartClient.Day(today) + ".zip");
                store.WriteAtomic(relative, zip);
                return (ParseCorpCodes(zip), relative);
            }

            if (answer.Outcome is DartOutcome.Failed)
            {
                _failures.Add($"corpCode.xml ({answer.Message})");
            }
            else if (answer.Outcome == DartOutcome.Ok)
            {
                var (status, message) = answer.Body is { } body ? DartClient.StatusOf(body) : (null, null);
                _failures.Add($"corpCode.xml (zip이 아닌 답: status={status ?? "없음"} message={message})");
            }
            else
            {
                _stop = answer;
            }

            if (newest.Path is null)
            {
                output.WriteLine("  DART 고유번호 목록을 받지 못해 회사를 이을 수 없습니다.");
                return (null, null);
            }

            output.WriteLine($"  DART 고유번호 목록을 새로 받지 못해 {newest.Day:yyyy-MM-dd}에 받은 것을 씁니다.");
        }

        var file = Path.GetRelativePath(store.Root, newest.Path!);
        return (ParseCorpCodes(File.ReadAllBytes(newest.Path!)), file);
    }

    /// <summary>
    /// The XML inside the zip: <c>&lt;result&gt;&lt;list&gt;&lt;corp_code/&gt;&lt;corp_name/&gt;&lt;stock_code/&gt;…&lt;/list&gt;…</c>.
    /// <c>stock_code</c> is blank (a space) for a company that is not listed.
    /// </summary>
    public static List<CorpEntry> ParseCorpCodes(byte[] zip)
    {
        try
        {
            using var archive = new ZipArchive(new MemoryStream(zip), ZipArchiveMode.Read);
            var entry = archive.Entries.FirstOrDefault(e => e.Name.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException("DART 고유번호 zip에 XML이 없습니다.");
            using var stream = entry.Open();
            using var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            var result = new List<CorpEntry>();
            reader.MoveToContent();
            while (!reader.EOF)
            {
                if (reader.NodeType != XmlNodeType.Element || reader.Name != "list")
                {
                    reader.Read();
                }
                else
                {
                    var list = (XElement)XNode.ReadFrom(reader); // leaves the reader on the node after it
                    var corpCode = list.Element("corp_code")?.Value.Trim() ?? string.Empty;
                    if (corpCode.Length > 0)
                    {
                        result.Add(new CorpEntry(corpCode, list.Element("corp_name")?.Value.Trim() ?? string.Empty,
                            list.Element("stock_code")?.Value.Trim() ?? string.Empty));
                    }
                }
            }

            return result;
        }
        catch (Exception ex) when (ex is InvalidDataException or XmlException)
        {
            throw new InvalidOperationException($"DART 고유번호 zip을 읽을 수 없습니다 ({ex.Message}).", ex);
        }
    }

    // ---- tying a listing to a DART company ----

    public enum LinkKind
    {
        /// <summary>The share code in DART's company list, with the 법인등록번호 matching (or missing on one side).</summary>
        StockCode,

        /// <summary>No share code there (delisted, mostly): a same-name DART company with the listing's 법인등록번호.</summary>
        Crno,

        /// <summary>The only DART company of that name, with no 법인등록번호 to compare, and periodic reports while listed.</summary>
        Name
    }

    public sealed class SymbolLink(Listing listing, bool gone)
    {
        public Listing Listing { get; } = listing;

        /// <summary>No price on the last trading day fetched: delisted (or renumbered) since.</summary>
        public bool Gone { get; } = gone;

        public string? CorpCode { get; private set; }
        public LinkKind? LinkedBy { get; private set; }

        /// <summary>The share code is in DART's list, but under a company with another 법인등록번호.</summary>
        public bool CrnoMismatch { get; set; }

        public string? Problem { get; private set; }

        /// <summary>Not decided: the run stopped (today's share, an error) before this listing was looked at.</summary>
        public bool Pending => CorpCode is null && Problem is null;

        public void Link(string corpCode, LinkKind kind)
        {
            CorpCode = corpCode;
            LinkedBy = kind;
            Problem = null;
        }

        public void Unlink(string problem)
        {
            CorpCode = null;
            LinkedBy = null;
            Problem = problem;
        }
    }

    private async Task LinkAsync(
        SymbolLink link,
        Dictionary<string, List<CorpEntry>> byStock,
        Dictionary<string, List<CorpEntry>> byName,
        CancellationToken ct)
    {
        var listing = link.Listing;
        var crno = listing.Crno;
        var stockCandidates = byStock.GetValueOrDefault(listing.Code) ?? [];
        var looked = new HashSet<string>(StringComparer.Ordinal);

        foreach (var candidate in stockCandidates)
        {
            looked.Add(candidate.CorpCode);
            // A KRX listing that ended before the last KRX day had its code taken back; DART's list gives a code only
            // to a company listed now, so it is the same company only when the name says so.
            if (crno.Length == 0 && stockCandidates.Count == 1
                && (!listing.FromKrx || listing.ReachesEnd || listing.Names.Any(n => NormalizeName(n) == NormalizeName(candidate.Name))))
            {
                link.Link(candidate.CorpCode, LinkKind.StockCode);
                return;
            }

            if (crno.Length == 0 && listing.FromKrx)
            {
                continue; // tried by name below
            }

            if (await CompanyAsync(candidate.CorpCode, ct).ConfigureAwait(false) is not { } company)
            {
                return; // stopped or failed: left pending
            }

            if (company.JurirNo.Length == 0 || company.JurirNo == crno)
            {
                link.Link(candidate.CorpCode, LinkKind.StockCode);
                return;
            }
        }

        link.CrnoMismatch = stockCandidates.Count > 0 && crno.Length > 0;

        // Same name, delisted companies (no share code in DART's list) first.
        var nameCandidates = listing.Names.Select(NormalizeName).Where(n => n.Length > 0).Distinct(StringComparer.Ordinal)
            .SelectMany(n => byName.GetValueOrDefault(n) ?? [])
            .Where(c => !looked.Contains(c.CorpCode))
            .DistinctBy(c => c.CorpCode)
            .OrderBy(c => c.StockCode.Length == 0 ? 0 : 1)
            .ThenBy(c => c.CorpCode, StringComparer.Ordinal)
            .ToList();
        var withoutCrno = new List<string>();
        foreach (var candidate in nameCandidates.Take(MaxNameCandidates))
        {
            if (await CompanyAsync(candidate.CorpCode, ct).ConfigureAwait(false) is not { } company)
            {
                return;
            }

            if (crno.Length > 0 && company.JurirNo == crno)
            {
                link.Link(candidate.CorpCode, LinkKind.Crno);
                return;
            }

            if (company.JurirNo.Length == 0 || crno.Length == 0)
            {
                withoutCrno.Add(candidate.CorpCode);
            }
        }

        if (nameCandidates.Count == 1 && withoutCrno.Count == 1)
        {
            link.Link(withoutCrno[0], LinkKind.Name); // checked against its periodic reports below
            return;
        }

        link.Unlink(stockCandidates.Count == 0 && nameCandidates.Count == 0
            ? "DART 고유번호 목록에 그 종목코드도 그 이름도 없음"
            : nameCandidates.Count > MaxNameCandidates
                ? $"같은 이름의 DART 회사가 {nameCandidates.Count}개라 앞 {MaxNameCandidates}개만 보았고 법인등록번호가 맞는 회사가 없음"
                : "법인등록번호가 맞는 DART 회사가 없음");
    }

    // ---- company.json ----

    public sealed record DartCompany(
        string CorpCode,
        string CorpName,
        string StockCode,
        string CorpCls,
        string JurirNo,
        string IndutyCode,
        string AccMt);

    /// <summary>The company overview, from <c>raw/dart/company/</c> or fetched. Null when the run stopped or the call failed.</summary>
    private async Task<DartCompany?> CompanyAsync(string corpCode, CancellationToken ct)
    {
        if (_companies.TryGetValue(corpCode, out var known))
        {
            return known;
        }

        var body = await RawAsync(
            Path.Combine(MfHistoryStore.Raw, "dart", "company", corpCode + ".json.gz"),
            "company.json",
            [new("corp_code", corpCode)],
            $"기업개황 {corpCode}",
            ct).ConfigureAwait(false);
        if (body is null)
        {
            return null;
        }

        using var json = JsonDocument.Parse(body);
        var root = json.RootElement;
        string Field(string name) => root.TryGetProperty(name, out var v) ? v.ToString().Trim() : string.Empty;
        var company = new DartCompany(corpCode, Field("corp_name"), Field("stock_code"), Field("corp_cls"),
            Digits(Field("jurir_no")), Field("induty_code"), Field("acc_mt"));
        _companies[corpCode] = company;
        return company;
    }

    // ---- list.json ----

    public sealed record Filing(string RceptNo, string ReportName, DateOnly Filed)
    {
        /// <summary>The leading tags of a corrected filing: <c>[기재정정]분기보고서 (2025.09)</c> → 기재정정.</summary>
        public IReadOnlyList<string> Tags { get; } =
            TagPattern().Matches(LeadingTags().Match(ReportName).Value).Select(m => m.Groups[1].Value).ToList();

        public bool Correction => Tags.Count > 0;

        public string Kind { get; } =
            ReportName.Contains("사업보고서", StringComparison.Ordinal) ? "사업보고서"
            : ReportName.Contains("반기보고서", StringComparison.Ordinal) ? "반기보고서"
            : ReportName.Contains("분기보고서", StringComparison.Ordinal) ? "분기보고서"
            : "그 밖의 정기공시";

        public bool Periodic => Kind != "그 밖의 정기공시";

        /// <summary>The period end in the name, <c>(2025.09)</c>; null when the name has none.</summary>
        public (int Year, int Month)? Period { get; } = PeriodPattern().Match(ReportName) is { Success: true } m
            ? (int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture))
            : null;
    }

    /// <summary>The company's periodic reports from <see cref="ListFrom"/>, every window and page, from <c>raw/dart/</c> or fetched.</summary>
    private async Task<List<Filing>?> FilingsAsync(string corpCode, DateOnly today, CancellationToken ct)
    {
        var filings = new List<Filing>();
        foreach (var window in ListWindows)
        {
            for (var page = 1; ; page++)
            {
                var body = await RawAsync(
                    window.File(corpCode, page),
                    "list.json",
                    [
                        new("corp_code", corpCode),
                        new("bgn_de", DartClient.Day(window.From)),
                        new("end_de", DartClient.Day(window.To is { } to && to < today ? to : today)),
                        new("last_reprt_at", "N"),
                        new("pblntf_ty", "A"),
                        new("page_no", page.ToString(CultureInfo.InvariantCulture)),
                        new("page_count", ListPageSize.ToString(CultureInfo.InvariantCulture))
                    ],
                    $"공시검색 {corpCode} {window.From.Year}~ {page}쪽",
                    ct).ConfigureAwait(false);
                if (body is null)
                {
                    return null;
                }

                var (rows, pages) = ParseList(body);
                filings.AddRange(rows);
                if (page >= pages)
                {
                    break;
                }
            }
        }

        return filings;
    }

    /// <summary>The company's report list as kept on disk, every window and page; null when not all of it is there.</summary>
    public static List<Filing>? KeptFilings(MfHistoryStore store, string corpCode)
    {
        var filings = new List<Filing>();
        foreach (var window in ListWindows)
        {
            for (var page = 1; ; page++)
            {
                var relative = window.File(corpCode, page);
                if (!store.Exists(relative))
                {
                    return null;
                }

                var (rows, pages) = ParseList(store.ReadGzip(relative));
                filings.AddRange(rows);
                if (page >= pages)
                {
                    break;
                }
            }
        }

        return filings;
    }

    /// <summary>The filings of one page of a <c>list.json</c> answer (none for 013), and its page count.</summary>
    private static (List<Filing> Rows, int Pages) ParseList(byte[] body)
    {
        var rows = new List<Filing>();
        using var json = JsonDocument.Parse(body);
        var root = json.RootElement;
        if (root.TryGetProperty("list", out var list) && list.ValueKind == JsonValueKind.Array)
        {
            foreach (var row in list.EnumerateArray())
            {
                string Field(string n) => row.TryGetProperty(n, out var v) ? v.ToString().Trim() : string.Empty;
                if (ParseDay(Field("rcept_dt")) is { } filed)
                {
                    rows.Add(new Filing(Field("rcept_no"), Field("report_nm"), filed));
                }
            }
        }

        var pages = root.TryGetProperty("total_page", out var t) && int.TryParse(t.ToString(), out var n) ? n : 1;
        return (rows, pages);
    }

    /// <summary>
    /// The answer kept at <paramref name="relative"/>, or the call made and its answer kept there (000 and 013 alike, so
    /// "no data" is not asked again). Null when the run must stop or this call failed after its retries.
    /// </summary>
    private async Task<byte[]?> RawAsync(
        string relative,
        string operation,
        IReadOnlyList<KeyValuePair<string, string>> query,
        string what,
        CancellationToken ct)
    {
        if (store.Exists(relative))
        {
            return store.ReadGzip(relative);
        }

        if (_stop is not null)
        {
            return null;
        }

        var answer = await client.GetAsync(operation, query, ct).ConfigureAwait(false);
        switch (answer.Outcome)
        {
            case DartOutcome.Ok or DartOutcome.NoData:
                store.WriteGzipAtomic(relative, answer.Body);
                return answer.Body;
            case DartOutcome.Failed:
                _failures.Add($"{what} ({answer.Message})");
                output.WriteLine($"  {what}: 받지 못함 ({answer.Message}). 다음 실행에서 다시 합니다.");
                return null;
            default:
                _stop = answer;
                return null;
        }
    }

    // ---- Naver's industries, to compare the industry codes with ----

    private async Task<(IReadOnlyDictionary<string, string>?, string?)> NaverAsync(DateOnly today, CancellationToken ct)
    {
        var relative = Path.Combine(MfHistoryStore.Raw, "naver", $"industries-{DartClient.Day(today)}.json");
        if (store.Exists(relative))
        {
            return (JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllBytes(store.PathOf(relative))), null);
        }

        try
        {
            var industries = await naverIndustries!(ct).ConfigureAwait(false);
            var sorted = new SortedDictionary<string, string>(industries.ToDictionary(), StringComparer.Ordinal);
            store.WriteAtomic(relative, JsonSerializer.SerializeToUtf8Bytes(sorted, JsonOptions));
            return (industries, null);
        }
        catch (Stonk.Screener.Sources.SourceUnavailableException ex)
        {
            output.WriteLine($"  네이버 업종을 받지 못해 업종코드와 견주지 않습니다 ({ex.Message}).");
            return (null, ex.Message);
        }
    }

    // ---- state/symbol-map.json ----

    private void WriteSymbolMap(List<SymbolLink> links, string? corpCodeFile)
    {
        var map = new
        {
            version = 1,
            corpCodeFile = corpCodeFile?.Replace('\\', '/'),
            entries = links.Select(l => new
            {
                code = l.Listing.Code,
                crno = l.Listing.Crno,
                firstDay = Key(l.Listing.First),
                lastDay = Key(l.Listing.Last),
                name = l.Listing.Name,
                names = l.Listing.Names.ToArray(),
                gone = l.Gone,
                corpCode = l.CorpCode,
                linkedBy = l.LinkedBy switch
                {
                    LinkKind.StockCode => "stock_code",
                    LinkKind.Crno => "crno",
                    LinkKind.Name => "name",
                    _ => null
                },
                crnoMismatch = l.CrnoMismatch ? true : (bool?)null,
                problem = l.Problem,
                pending = l.Pending ? true : (bool?)null
            })
        };
        store.WriteAtomic(SymbolMapPath, JsonSerializer.SerializeToUtf8Bytes(map, JsonOptions));
    }

    // ---- the report ----

    private sealed record ReportText(string Markdown, IReadOnlyList<string> Console);

    private ReportText Report(
        int uCount,
        List<SymbolLink> links,
        Dictionary<string, List<Filing>> filings,
        IReadOnlyDictionary<string, string>? naver,
        string? naverProblem,
        DateOnly firstDay,
        DateOnly lastDay,
        string? corpCodeFile,
        bool haveCorps)
    {
        var inv = CultureInfo.InvariantCulture;
        var linked = links.Where(l => l.CorpCode is not null).ToList();
        var unlinked = links.Where(l => l.Problem is not null).ToList();
        var pending = links.Count(l => l.Pending);
        var gone = links.Where(l => l.Gone).ToList();
        var byKind = (LinkKind k) => linked.Count(l => l.LinkedBy == k);

        // One row per company tied (a company may hold more than one listing of U).
        var companies = linked
            .GroupBy(l => l.CorpCode!, StringComparer.Ordinal)
            .Select(g => (Company: _companies.GetValueOrDefault(g.Key), Link: g.OrderByDescending(l => l.Listing.Last).First()))
            .ToList();
        var withCompany = companies.Where(c => c.Company is not null).ToList();
        var withFilings = companies.Where(c => filings.ContainsKey(c.Link.CorpCode!)).ToList();
        var allFilings = withFilings.SelectMany(c => filings[c.Link.CorpCode!]).ToList();
        var periodic = allFilings.Where(f => f.Periodic).ToList();
        var corrections = periodic.Where(f => f.Correction).ToList();
        var correctedCompanies = withFilings.Count(c => filings[c.Link.CorpCode!].Any(f => f.Periodic && f.Correction));
        var noPeriod = periodic.Where(f => f.Period is null).ToList();
        var noReports = withFilings.Where(c => !filings[c.Link.CorpCode!].Any(f => f.Periodic)).ToList();

        var nonDecember = withCompany
            .Where(c => int.TryParse(c.Company!.AccMt, NumberStyles.None, inv, out var m) && m != 12)
            .ToList();
        var accMtUnknown = withCompany.Count(c => !int.TryParse(c.Company!.AccMt, NumberStyles.None, inv, out _));
        // A business report whose period month is not the company's fiscal year-end month today: it changed its year-end.
        var changedYearEnd = withFilings
            .Where(c => c.Company is not null && int.TryParse(c.Company.AccMt, NumberStyles.None, inv, out _))
            .Select(c => (c.Company, c.Link, Months: filings[c.Link.CorpCode!]
                .Where(f => f.Kind == "사업보고서" && f.Period is not null)
                .Select(f => f.Period!.Value.Month).Distinct().Order().ToList()))
            .Where(x => x.Months.Any(m => m != int.Parse(x.Company!.AccMt, inv)))
            .ToList();

        var classes = withCompany.GroupBy(c => IndustryCodes.Classify(c.Company!.IndutyCode)).ToDictionary(g => g.Key, g => g.Count());
        int Class(IndustryClass k) => classes.GetValueOrDefault(k);

        // Naver against the industry code, for the companies Naver lists today.
        var compared = new List<(DartCompany Company, SymbolLink Link, string Industry, bool NaverFinancial, bool DartFinancial)>();
        foreach (var (company, link) in withCompany)
        {
            if (naver?.GetValueOrDefault(link.Listing.Code) is { } industry)
            {
                var naverFinancial = Stonk.Screener.Formula.Exclusions.ByIndustryOrName(industry, link.Listing.Name)
                    == Stonk.Screener.Formula.ExclusionReason.FinancialIndustry;
                compared.Add((company!, link, industry, naverFinancial, IndustryCodes.ExcludedAsFinancial(company!.IndutyCode, link.Listing.Name)));
            }
        }

        var disagree = compared.Where(c => c.NaverFinancial != c.DartFinancial && IndustryCodes.Classify(c.Company.IndutyCode) != IndustryClass.Ambiguous).ToList();
        var ambiguous = compared.Where(c => IndustryCodes.Classify(c.Company.IndutyCode) == IndustryClass.Ambiguous).ToList();

        var console = new List<string>
        {
            string.Create(inv, $"  이번 실행에서 부른 수: {client.Calls:N0}건. 오늘({budget.Day:yyyy-MM-dd}) {budget.Used(MfApi.Dart):N0} / {budget.Limit(MfApi.Dart):N0}건 씀."),
            string.Create(inv,
                $"  잇기: 상장 {links.Count:N0}건 가운데 이음 {linked.Count:N0} (종목코드 {byKind(LinkKind.StockCode):N0}, 법인등록번호 {byKind(LinkKind.Crno):N0}, 이름 {byKind(LinkKind.Name):N0}), 잇지 못함 {unlinked.Count:N0}, 아직 {pending:N0}"),
            string.Create(inv,
                $"  그사이 시세가 없어진 상장(상장폐지 등) {gone.Count:N0}건 가운데 이음 {gone.Count(l => l.CorpCode is not null):N0}, 잇지 못함 {gone.Count(l => l.Problem is not null):N0}"),
            string.Create(inv,
                $"  정기보고서 {periodic.Count:N0}건 가운데 정정 {corrections.Count:N0}건 (정정이 있는 회사 {correctedCompanies:N0}개), 이름에 (YYYY.MM)이 없는 것 {noPeriod.Count:N0}건"),
            string.Create(inv,
                $"  결산월이 12월이 아닌 회사 {nonDecember.Count:N0}개 (기업개황을 받은 {withCompany.Count:N0}개 가운데), 사업보고서의 달이 결산월과 다른 회사 {changedYearEnd.Count:N0}개"),
            naver is null
                ? $"  업종코드와 네이버 업종: 견주지 않음 ({naverProblem ?? "네이버를 부르지 않음"})"
                : string.Create(inv,
                    $"  업종코드와 네이버 업종: 견준 회사 {compared.Count:N0}개 가운데 금융 여부가 어긋나는 회사 {disagree.Count:N0}개, 업종코드가 짧아 모호한 회사 {ambiguous.Count:N0}개")
        };

        var md = new StringBuilder();
        md.AppendLine("# DART 회사 쪽 받기 보고서");
        md.AppendLine();
        md.AppendLine("> 출처: 금융감독원 전자공시시스템 OpenDART (고유번호, 기업개황, 공시검색), 금융위원회 「금융위원회_KRX상장종목정보」(공공데이터포털, 공공누리 제1유형), 견주기용 네이버 증권 업종. 이 파일과 원본은 연구용 PC에만 둡니다 (docs/magic-formula-history.md, 1).");
        md.AppendLine();
        md.AppendLine(inv, $"- U: {uCount:N0}개 (받아 둔 시세 {Key(firstDay)} ~ {Key(lastDay)}), 상장(종목코드와 법인등록번호의 짝) {links.Count:N0}건");
        md.AppendLine(inv, $"- 고유번호 목록: {(corpCodeFile is null ? "없음" : $"`{corpCodeFile.Replace('\\', '/')}`")}");
        md.AppendLine(inv, $"- 이번 실행에서 부른 수: {client.Calls:N0}건; 오늘({budget.Day:yyyy-MM-dd}, 한국 날짜) {budget.Used(MfApi.Dart):N0} / {budget.Limit(MfApi.Dart):N0}건 씀");
        if (_stop is not null)
        {
            md.AppendLine(inv, $"- 멈춘 까닭: {_stop.Outcome} {_stop.Message}. 아래 수는 받은 데까지만 센 것입니다.");
        }

        if (_failures.Count > 0)
        {
            md.AppendLine(inv, $"- 받지 못한 것 (다음 실행에서 다시): {_failures.Count:N0}건. {string.Join("; ", _failures.Take(10))}");
        }

        md.AppendLine();
        md.AppendLine("## 종목코드와 DART 고유번호 잇기");
        md.AppendLine();
        md.AppendLine("`state/symbol-map.json`에 상장마다 적었습니다. 잇는 차례: DART 고유번호 목록의 종목코드(그 회사의 법인등록번호가 상장종목정보의 `crno`와 맞을 때), 없으면 같은 이름의 DART 회사 가운데 법인등록번호가 맞는 회사, 없으면 같은 이름의 회사가 하나뿐이고 법인등록번호를 견줄 수 없을 때 그 회사(상장 기간에 정기보고서가 있어야 함).");
        md.AppendLine();
        md.AppendLine("| | 수 |");
        md.AppendLine("| --- | --- |");
        md.AppendLine(inv, $"| 상장 | {links.Count:N0} |");
        md.AppendLine(inv, $"| 이음: 종목코드 | {byKind(LinkKind.StockCode):N0} |");
        md.AppendLine(inv, $"| 이음: 법인등록번호 (종목코드가 DART 목록에 없음, 상장폐지 등) | {byKind(LinkKind.Crno):N0} |");
        md.AppendLine(inv, $"| 이음: 이름 | {byKind(LinkKind.Name):N0} |");
        md.AppendLine(inv, $"| **잇지 못함** (그 회사는 그날 \"재무 없음\"으로 빠짐: 생존 편향이 남는 몫) | **{unlinked.Count:N0}** |");
        md.AppendLine(inv, $"| 아직 보지 못함 (멈춰서) | {pending:N0} |");
        md.AppendLine(inv, $"| 종목코드가 DART 목록에 있으나 법인등록번호가 다른 회사의 것 | {links.Count(l => l.CrnoMismatch):N0} |");
        md.AppendLine(inv, $"| 그사이 시세가 없어진 상장 (마지막 거래일 {Key(lastDay)}에 시세 없음) | {gone.Count:N0} |");
        md.AppendLine(inv, $"| 그 가운데 이음 / 잇지 못함 | {gone.Count(l => l.CorpCode is not null):N0} / {gone.Count(l => l.Problem is not null):N0} |");
        md.AppendLine();
        if (unlinked.Count > 0)
        {
            md.AppendLine("잇지 못한 상장:");
            md.AppendLine();
            md.AppendLine("| 종목코드 | 이름 | 법인등록번호 있음 | 상장 기간 (받은 날) | 지금 시세 | 까닭 |");
            md.AppendLine("| --- | --- | --- | --- | --- | --- |");
            foreach (var l in unlinked)
            {
                md.AppendLine(inv,
                    $"| {l.Listing.Code} | {Cell(l.Listing.Name)} | {(l.Listing.Crno.Length > 0 ? "예" : "아니오")} | {Key(l.Listing.First)} ~ {Key(l.Listing.Last)} | {(l.Gone ? "없음" : "있음")} | {Cell(l.Problem!)} |");
            }

            md.AppendLine();
        }

        md.AppendLine("## 정기보고서 (공시검색)");
        md.AppendLine();
        md.AppendLine(inv, $"{Key(ListFrom)}부터 접수된 정기공시(`pblntf_ty=A`, `last_reprt_at=N`: 정정 전의 보고서도 모두). 정정은 보고서명 앞에 `[기재정정]` 같은 꼴이 붙은 것입니다. 정정 가운데 재무 숫자가 실제로 바뀐 수(재무제표 API가 정정본의 값을 주는 수)는 재무제표 받기(4단계)에서 셉니다.");
        md.AppendLine();
        md.AppendLine("| | 수 |");
        md.AppendLine("| --- | --- |");
        md.AppendLine(inv, $"| 공시검색을 받은 회사 | {withFilings.Count:N0} / {companies.Count:N0} |");
        md.AppendLine(inv, $"| 정기보고서 (사업·반기·분기) | {periodic.Count:N0} |");
        foreach (var kind in new[] { "사업보고서", "반기보고서", "분기보고서" })
        {
            md.AppendLine(inv, $"| — {kind} | {periodic.Count(f => f.Kind == kind):N0} |");
        }

        md.AppendLine(inv, $"| **정정** | **{corrections.Count:N0}** |");
        foreach (var tag in corrections.SelectMany(f => f.Tags).GroupBy(t => t, StringComparer.Ordinal).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal))
        {
            md.AppendLine(inv, $"| — [{Cell(tag.Key)}] | {tag.Count():N0} |");
        }

        md.AppendLine(inv, $"| 정정이 있는 회사 | {correctedCompanies:N0} |");
        md.AppendLine(inv, $"| 보고서명에 회계기간 `(YYYY.MM)`이 없는 정기보고서 (주요계정 API로 기간을 읽어야 함) | {noPeriod.Count:N0} |");
        md.AppendLine(inv, $"| 그 밖의 정기공시 (사업·반기·분기보고서가 아님, 쓰지 않음) | {allFilings.Count(f => !f.Periodic):N0} |");
        md.AppendLine(inv, $"| {Key(ListFrom)}부터 정기보고서가 하나도 없는 회사 | {noReports.Count:N0} |");
        md.AppendLine();
        if (noPeriod.Count > 0)
        {
            md.AppendLine("회계기간이 이름에 없는 보고서명 (앞 10개): " + string.Join(", ", noPeriod.Take(10).Select(f => $"`{Cell(f.ReportName)}`")));
            md.AppendLine();
        }

        md.AppendLine("## 결산월");
        md.AppendLine();
        md.AppendLine("기업개황의 `acc_mt`는 지금의 값 하나입니다. 지난날 결산월을 바꾼 회사는 사업보고서 이름의 `(YYYY.MM)` 달로 찾습니다.");
        md.AppendLine();
        md.AppendLine("| | 수 |");
        md.AppendLine("| --- | --- |");
        md.AppendLine(inv, $"| 기업개황을 받은 회사 | {withCompany.Count:N0} / {companies.Count:N0} |");
        md.AppendLine(inv, $"| **결산월이 12월이 아닌 회사** | **{nonDecember.Count:N0}** |");
        md.AppendLine(inv, $"| 결산월을 읽을 수 없는 회사 | {accMtUnknown:N0} |");
        md.AppendLine(inv, $"| 사업보고서의 달이 지금 결산월과 다른 회사 (결산월을 바꿨을 수 있음) | {changedYearEnd.Count:N0} |");
        md.AppendLine();
        if (nonDecember.Count > 0)
        {
            md.AppendLine("| 종목코드 | 이름 | 고유번호 | 결산월 |");
            md.AppendLine("| --- | --- | --- | --- |");
            foreach (var (company, link) in nonDecember.OrderBy(c => c.Link.Listing.Code, StringComparer.Ordinal))
            {
                md.AppendLine(inv, $"| {link.Listing.Code} | {Cell(link.Listing.Name)} | {company!.CorpCode} | {company.AccMt} |");
            }

            md.AppendLine();
        }

        if (changedYearEnd.Count > 0)
        {
            md.AppendLine("| 종목코드 | 이름 | 지금 결산월 | 사업보고서의 달 |");
            md.AppendLine("| --- | --- | --- | --- |");
            foreach (var x in changedYearEnd.OrderBy(c => c.Link.Listing.Code, StringComparer.Ordinal))
            {
                md.AppendLine(inv, $"| {x.Link.Listing.Code} | {Cell(x.Link.Listing.Name)} | {x.Company!.AccMt} | {string.Join(", ", x.Months)} |");
            }

            md.AppendLine();
        }

        md.AppendLine("## 금융 업종코드 표");
        md.AppendLine();
        md.AppendLine("기업개황의 업종코드(`induty_code`, 한국표준산업분류)로 금융을 뺍니다: 대분류 K(64 금융업, 65 보험 및 연금업, 66 금융 및 보험 관련 서비스업)는 빼고, 그 안의 지주회사(`64992`)는 남기며, 회사 이름의 `금융지주`는 지금 스크리너처럼 뺍니다. 이 표(`IndustryCodes`)는 첫 판이고, 아래의 네이버와 어긋나는 회사를 보고 고칩니다.");
        md.AppendLine();
        md.AppendLine("| 분류 | 회사 수 |");
        md.AppendLine("| --- | --- |");
        md.AppendLine(inv, $"| 금융 (뺌) | {Class(IndustryClass.Financial):N0} |");
        md.AppendLine(inv, $"| 지주회사 (남김) | {Class(IndustryClass.Holding):N0} |");
        md.AppendLine(inv, $"| 모호 (코드가 짧아 지주회사인지 모름) | {Class(IndustryClass.Ambiguous):N0} |");
        md.AppendLine(inv, $"| 금융 아님 | {Class(IndustryClass.NonFinancial):N0} |");
        md.AppendLine(inv, $"| 업종코드 없음 | {Class(IndustryClass.Unknown):N0} |");
        md.AppendLine();
        md.AppendLine("대분류 K의 업종코드마다 (코드의 자릿수와 지주회사 코드를 정하는 데 씀):");
        md.AppendLine();
        md.AppendLine("| 업종코드 | 분류 | 회사 수 | 네이버 업종 (회사 수) |");
        md.AppendLine("| --- | --- | --- | --- |");
        var sectionK = withCompany
            .Where(c => IndustryCodes.Classify(c.Company!.IndutyCode) is IndustryClass.Financial or IndustryClass.Holding or IndustryClass.Ambiguous)
            .GroupBy(c => c.Company!.IndutyCode, StringComparer.Ordinal)
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .ToList();
        foreach (var g in sectionK)
        {
            var naverNames = naver is null
                ? "-"
                : string.Join(", ", g.GroupBy(c => naver.GetValueOrDefault(c.Link.Listing.Code) ?? "없음", StringComparer.Ordinal)
                    .OrderByDescending(x => x.Count()).Select(x => $"{x.Key} ({x.Count()})"));
            md.AppendLine(inv, $"| {g.Key} | {ClassName(IndustryCodes.Classify(g.Key))} | {g.Count():N0} | {Cell(naverNames)} |");
        }

        if (sectionK.Count == 0)
        {
            md.AppendLine("| - | - | 0 | - |");
        }

        md.AppendLine();
        md.AppendLine("## 업종코드와 네이버 업종이 어긋나는 회사");
        md.AppendLine();
        if (naver is null)
        {
            md.AppendLine($"견주지 않았습니다 ({naverProblem ?? "네이버를 부르지 않음 (--no-naver)"}).");
        }
        else
        {
            md.AppendLine(inv, $"오늘 네이버가 업종을 주는 회사 {compared.Count:N0}개 (그사이 상장폐지된 회사는 네이버에 없어 견줄 수 없음)를, 지금 스크리너가 금융으로 빼는지(네이버 업종 {string.Join("·", Stonk.Screener.Formula.Exclusions.FinancialIndustries.Order(StringComparer.Ordinal))}, 또는 이름의 `금융지주`)와 업종코드 표가 빼는지로 견줍니다.");
            md.AppendLine();
            md.AppendLine("| | 수 |");
            md.AppendLine("| --- | --- |");
            md.AppendLine(inv, $"| 둘 다 금융 | {compared.Count(c => c.NaverFinancial && c.DartFinancial):N0} |");
            md.AppendLine(inv, $"| 둘 다 금융 아님 | {compared.Count(c => !c.NaverFinancial && !c.DartFinancial):N0} |");
            md.AppendLine(inv, $"| **어긋남**: 네이버만 금융 | **{disagree.Count(c => c.NaverFinancial):N0}** |");
            md.AppendLine(inv, $"| **어긋남**: 업종코드만 금융 | **{disagree.Count(c => c.DartFinancial):N0}** |");
            md.AppendLine(inv, $"| 업종코드가 모호 | {ambiguous.Count:N0} |");
            md.AppendLine();
            if (disagree.Count + ambiguous.Count > 0)
            {
                md.AppendLine("| 종목코드 | 이름 | 네이버 업종 | 업종코드 | 업종코드 분류 | 지금 스크리너 | 업종코드 표 |");
                md.AppendLine("| --- | --- | --- | --- | --- | --- | --- |");
                foreach (var c in disagree.Concat(ambiguous).OrderBy(c => c.Link.Listing.Code, StringComparer.Ordinal))
                {
                    md.AppendLine(inv,
                        $"| {c.Link.Listing.Code} | {Cell(c.Link.Listing.Name)} | {Cell(c.Industry)} | {c.Company.IndutyCode} | {ClassName(IndustryCodes.Classify(c.Company.IndutyCode))} | {(c.NaverFinancial ? "뺌" : "남김")} | {(c.DartFinancial ? "뺌" : "남김")} |");
                }

                md.AppendLine();
            }
        }

        if (!haveCorps)
        {
            md.AppendLine();
            md.AppendLine("DART 고유번호 목록이 없어 아무 회사도 잇지 못했습니다.");
        }

        return new ReportText(md.ToString(), console);
    }

    private static string ClassName(IndustryClass k) => k switch
    {
        IndustryClass.Financial => "금융",
        IndustryClass.Holding => "지주회사",
        IndustryClass.Ambiguous => "모호",
        IndustryClass.NonFinancial => "금융 아님",
        _ => "없음"
    };

    // ---- small helpers ----

    /// <summary>A company name to compare: without (주), ㈜, 주식회사 and spaces, upper case.</summary>
    public static string NormalizeName(string? name) =>
        (name ?? string.Empty)
            .Replace("(주)", string.Empty, StringComparison.Ordinal)
            .Replace("㈜", string.Empty, StringComparison.Ordinal)
            .Replace("주식회사", string.Empty, StringComparison.Ordinal)
            .Replace(" ", string.Empty, StringComparison.Ordinal)
            .Trim()
            .ToUpperInvariant();

    private static string Digits(string? text) => new((text ?? string.Empty).Where(char.IsAsciiDigit).ToArray());

    private static DateOnly? ParseDay(string? text) =>
        DateOnly.TryParseExact(text, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) ? day : null;

    private static string Key(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static string Cell(string text) => text.Replace("|", "/", StringComparison.Ordinal).ReplaceLineEndings(" ");

    [GeneratedRegex(@"^\s*(\[[^\]]*\]\s*)+", RegexOptions.CultureInvariant)]
    private static partial Regex LeadingTags();

    [GeneratedRegex(@"\[([^\]]*)\]", RegexOptions.CultureInvariant)]
    private static partial Regex TagPattern();

    [GeneratedRegex(@"\((\d{4})\.(\d{2})\)", RegexOptions.CultureInvariant)]
    private static partial Regex PeriodPattern();
}
