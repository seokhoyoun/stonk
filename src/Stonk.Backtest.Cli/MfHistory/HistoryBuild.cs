using System.Globalization;
using System.Text;
using System.Text.Json;
using Stonk.Backtest;
using Stonk.Core.Feeds;
using Stonk.Core.MarketData;
using Stonk.Screener;
using Stonk.Screener.Formula;
using Stonk.Screener.Publishing;

namespace Stonk.Backtest.Cli.MfHistory;

/// <summary>
/// <c>mf-history build</c> (docs/magic-formula-history.md, 9 step 6): for every trading day D in the range, the
/// ranking today's screener would have made from what was public on D, written as <c>feeds/D.json</c> for
/// <c>--feed-history</c>, with <c>reports/mf-history-D.md</c>. The prices and market caps are D's (data.go.kr), the
/// statements are the periods of <c>derived/filings/</c> whose values were filed on or before D − lag (P3 included,
/// <see cref="PointInTime"/>), and the formula, the exclusions and the ranking are the screener's own code
/// (<see cref="CompanyScreen.Evaluate"/>, <see cref="Ranking.Rank"/>, <see cref="FeedBuilder.Build"/>): the DART
/// figures go in as WiseReport's would, with no Daum and no Yahoo, so the trailing operating income is the four
/// quarters' sum and every balance figure is DART's. Financial companies go out by the screener's own rule on Naver's
/// industry names (<see cref="Exclusions.ByIndustryOrName"/>, the list <c>fetch --dart-companies</c> keeps in
/// <c>raw/naver/</c>); a company Naver does not list (one gone since) by the DART industry code
/// (<see cref="IndustryCodes"/>). A bad day (docs, 3 point 9) writes no feed, like the server keeping the old one.
/// Nothing is called.
/// </summary>
public sealed class HistoryBuild(MfHistoryStore store, int filingLagDays, TextWriter output)
{
    /// <summary>The feed's producer: a rebuilt feed, not the server's (docs, 5).</summary>
    public const string Producer = "stonk-pit";

    /// <summary>Raise when what the build makes from the same inputs changes; it goes into every feed's sourceDocId.</summary>
    public const int ToolVersion = 4;

    public const string ReportPath = "reports/mf-history-build.md";

    /// <summary>Bad day: fewer companies to screen than this (the screener's MinCandidates).</summary>
    public const int MinCandidates = 100;

    /// <summary>Bad day: fewer ranked than this (the screener's MinRanked).</summary>
    public const int MinRanked = 50;

    /// <summary>Bad day: fewer ranked than this share of the previous trading day's feed (the screener's MinShareOfPrevious).</summary>
    public const double MinShareOfPrevious = 0.70;

    /// <summary>Bad day: fewer candidates than this share with all four quarters found in DART.</summary>
    public const double MinFourQuarterShare = 0.90;

    /// <summary>Bad day: the day's KOSPI and KOSDAQ price rows differ from the previous trading day's by more than this.</summary>
    public const double MaxRowChange = 0.05;

    public static readonly TimeOnly GeneratedAtTime = new(23, 59);

    private static readonly JsonSerializerOptions ReadOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    private static readonly IReadOnlyDictionary<string, string> WiseCodeOfKey =
        AccountTable.BuiltIn().Accounts.ToDictionary(a => a.Key, a => a.Wise, StringComparer.Ordinal);

    private static readonly HashSet<string> IncomeKeys =
        AccountTable.BuiltIn().Accounts.Where(a => a.IsIncome).Select(a => a.Key).ToHashSet(StringComparer.Ordinal);

    public static string FeedPath(DateOnly day) => Path.Combine(MfHistoryStore.Feeds, Key(day) + ".json");

    public static string DayReportPath(DateOnly day) => Path.Combine(MfHistoryStore.Reports, $"mf-history-{Key(day)}.md");

    public enum DayStatus
    {
        Written,
        BadDay,
        Closed,
        NoPrices
    }

    /// <summary>
    /// What one day came to: the feed's bytes (a written day) and the day's report; for a day that was built (written
    /// or bad), also the ranking and why every company at or above the line was left out (<c>mf-history compare</c>).
    /// </summary>
    public sealed record DayResult(DateOnly Day, DayStatus Status, byte[]? Feed, string? Report, int Ranked, string? Reason)
    {
        public IReadOnlyList<RankedCompany> Ranking { get; init; } = [];

        public IReadOnlyList<CompanyView> Companies { get; init; } = [];

        /// <summary>Where the day's prices came from: null for data.go.kr, <see cref="MarketDay.SourceKrx"/> for KRX.</summary>
        public string? Source { get; init; }
    }

    /// <summary>One company at or above the line on one day: left out and why, its latest period and industry code.</summary>
    public sealed record CompanyView(string Code, string Name, ExclusionReason? Excluded, string? Detail, DateOnly? LatestEnd, string? FsDiv, string? Industry);

    // ---- the inputs, read once ----

    private sealed record Link(string Code, DateOnly First, DateOnly Last, string CorpCode);

    private List<Link>? _links;
    private Dictionary<string, MarketDay>? _days;
    private readonly Dictionary<string, DartFilings.CompanyFilings?> _filings = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string?> _industry = new(StringComparer.Ordinal);
    private IReadOnlyDictionary<string, string>? _naver;
    private string? _naverFile;

    /// <summary>Where <c>fetch --dart-companies</c> keeps Naver's industries: <c>industries-YYYYMMDD.json</c>, code → name.</summary>
    public static string NaverFolder => Path.Combine(MfHistoryStore.Raw, "naver");

    /// <summary>The newest Naver industry list on disk (relative path), or null.</summary>
    internal static string? NewestNaverFile(MfHistoryStore store)
    {
        var folder = store.PathOf(NaverFolder);
        return Directory.Exists(folder)
            ? Directory.EnumerateFiles(folder, "industries-*.json")
                .Select(Path.GetFileName)
                .Order(StringComparer.Ordinal)
                .Select(f => Path.Combine(NaverFolder, f!))
                .LastOrDefault()
            : null;
    }

    /// <summary>
    /// Why a company goes out as financial, or null: the screener's rule on Naver's industry name when Naver lists the
    /// company (the same list and names the server uses), else the DART industry code table; both with the name's 금융지주.
    /// </summary>
    public static string? FinancialDetail(string? naverIndustry, string? dartCode, string name)
    {
        if (naverIndustry is not null)
        {
            return Exclusions.ByIndustryOrName(naverIndustry, name) != ExclusionReason.FinancialIndustry
                ? null
                : Exclusions.IsFinancialIndustry(naverIndustry) ? $"네이버 업종 {naverIndustry.Trim()}" : "이름의 금융지주";
        }

        return !IndustryCodes.ExcludedAsFinancial(dartCode, name)
            ? null
            : IndustryCodes.Classify(dartCode) == IndustryClass.Financial ? $"업종코드 {dartCode} (네이버에 없음)" : "이름의 금융지주";
    }

    private void Load()
    {
        if (_links is not null)
        {
            return;
        }

        if (!store.Exists(DartCompanies.SymbolMapPath))
        {
            throw new ResearchUsageException(
                "종목코드와 DART 고유번호가 아직 없습니다. 먼저 'stonk-research mf-history fetch --dart-companies'를 돌리십시오.");
        }

        using (var map = JsonDocument.Parse(File.ReadAllBytes(store.PathOf(DartCompanies.SymbolMapPath))))
        {
            _links = map.RootElement.GetProperty("entries").EnumerateArray()
                .Where(e => e.TryGetProperty("corpCode", out var c) && c.ValueKind == JsonValueKind.String)
                .Select(e => new Link(
                    e.GetProperty("code").GetString() ?? string.Empty,
                    DateOf(e, "firstDay") ?? DateOnly.MinValue,
                    DateOf(e, "lastDay") ?? DateOnly.MaxValue,
                    e.GetProperty("corpCode").GetString()!))
                .ToList();
        }

        _naverFile = NewestNaverFile(store);
        _naver = _naverFile is null
            ? null
            : JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllBytes(store.PathOf(_naverFile)));

        _days = PriceDays.ReadSummaries(store)
            ?? throw new InvalidOperationException(
                $"'{store.PathOf(MarketFetch.SummaryPath)}' 나 '{store.PathOf(PriceDays.KrxSummaryPath)}'를 읽을 수 없습니다. 'mf-history fetch --datago'(KRX 쪽은 'fetch --krx')를 다시 돌리면 다시 만듭니다.");
        if (!Directory.Exists(store.PathOf(Path.Combine(MfHistoryStore.Derived, "filings"))))
        {
            throw new ResearchUsageException("derived/filings 가 아직 없습니다. 먼저 'stonk-research mf-history filings'를 돌리십시오.");
        }
    }

    private static DateOnly? DateOf(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
        && DateOnly.TryParseExact(v.GetString(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)
            ? d
            : null;

    private DartFilings.CompanyFilings? FilingsOf(string corpCode)
    {
        if (_filings.TryGetValue(corpCode, out var known))
        {
            return known;
        }

        var relative = DartFilings.FilingsPath(corpCode);
        var filings = store.Exists(relative)
            ? JsonSerializer.Deserialize<DartFilings.CompanyFilings>(File.ReadAllBytes(store.PathOf(relative)), ReadOptions)
            : null;
        _filings[corpCode] = filings;
        return filings;
    }

    private string? IndustryOf(string corpCode)
    {
        if (_industry.TryGetValue(corpCode, out var known))
        {
            return known;
        }

        var relative = Path.Combine(MfHistoryStore.Raw, "dart", "company", corpCode + ".json.gz");
        string? code = null;
        if (store.Exists(relative))
        {
            using var json = JsonDocument.Parse(store.ReadGzip(relative));
            code = json.RootElement.TryGetProperty("induty_code", out var v) ? v.ToString().Trim() : null;
        }

        _industry[corpCode] = code;
        return code;
    }

    /// <summary>The DART company a share code was on <paramref name="day"/>: the listing that covers the day, else none.</summary>
    private string? CorpCodeOn(string code, DateOnly day) =>
        _links!.Where(l => l.Code == code && l.First <= day && day <= l.Last)
            .OrderByDescending(l => l.First)
            .Select(l => l.CorpCode)
            .FirstOrDefault();

    // ---- the run ----

    public async Task<int> RunAsync(DateOnly from, DateOnly to, CancellationToken ct)
    {
        Load();
        var inv = CultureInfo.InvariantCulture;
        var weekdays = Weekdays(from, to).ToList();
        output.WriteLine(string.Create(inv,
            $"만들기: {from:yyyy-MM-dd} ~ {to:yyyy-MM-dd}, 평일 {weekdays.Count:N0}일, --filing-lag-days {filingLagDays}"));

        var results = new List<DayResult>();
        var replacedSurvivors = 0;
        var previous = PreviousFeedCount(from);
        foreach (var day in weekdays)
        {
            ct.ThrowIfCancellationRequested();
            var result = BuildDay(day, previous);
            results.Add(result);
            switch (result.Status)
            {
                case DayStatus.Written:
                    if (HasSurvivorsMark(FeedPath(day)))
                    {
                        replacedSurvivors++;
                    }

                    await store.WriteFeedAsync(FeedPath(day), result.Feed!, ct).ConfigureAwait(false);
                    store.WriteAtomic(DayReportPath(day), Encoding.UTF8.GetBytes(result.Report!));
                    previous = result.Ranked;
                    break;
                case DayStatus.BadDay:
                    // A feed left from an earlier run must not stand for a day that is now bad.
                    if (HasSurvivorsMark(FeedPath(day)))
                    {
                        replacedSurvivors++;
                    }

                    var stale = store.PathOf(FeedPath(day));
                    if (File.Exists(stale))
                    {
                        File.Delete(stale);
                    }

                    store.WriteAtomic(DayReportPath(day), Encoding.UTF8.GetBytes(result.Report!));
                    output.WriteLine($"  {day:yyyy-MM-dd}: 나쁜 날, 피드를 쓰지 않음 ({result.Reason})");
                    break;
            }

            if (result.Status is DayStatus.Written && results.Count(r => r.Status == DayStatus.Written) % 50 == 0)
            {
                output.WriteLine(string.Create(inv, $"  {day:yyyy-MM-dd}까지 피드 {results.Count(r => r.Status == DayStatus.Written):N0}개"));
            }
        }

        // The feeds must load as --feed-history loads them: the same loader and checks as the worker.
        var feedsFolder = store.PathOf(MfHistoryStore.Feeds);
        int loaded = 0;
        long bytesUsed = 0;
        if (Directory.Exists(feedsFolder))
        {
            var before = GC.GetTotalMemory(forceFullCollection: true);
            var watchlist = await DatedFeedWatchlist.LoadAsync(feedsFolder, 30, null, MarketTimeZone.Seoul, new TimeOnly(9, 0), ct)
                .ConfigureAwait(false);
            bytesUsed = Math.Max(0, GC.GetTotalMemory(forceFullCollection: true) - before);
            loaded = watchlist.FeedCount;
            GC.KeepAlive(watchlist);
        }

        var summary = Summary(from, to, results, loaded, bytesUsed, replacedSurvivors, SurvivorsFeedsLeft(from, to));
        store.WriteAtomic(ReportPath, Encoding.UTF8.GetBytes(summary.Markdown));
        foreach (var line in summary.Console)
        {
            output.WriteLine(line);
        }

        output.WriteLine($"피드: {feedsFolder}");
        output.WriteLine($"보고서: {store.PathOf(ReportPath)}");
        if (results.All(r => r.Status != DayStatus.Written))
        {
            output.WriteLine("쓴 피드가 없습니다. 시세(fetch --datago), 재무(fetch --dart-fs, filings)를 받았는지와 위의 나쁜 날 까닭을 보십시오.");
            return BacktestCommandLine.ExitFailed;
        }

        return BacktestCommandLine.ExitOk;
    }

    private bool HasSurvivorsMark(string relative)
    {
        var path = store.PathOf(relative);
        if (!File.Exists(path))
        {
            return false;
        }

        try
        {
            using var json = JsonDocument.Parse(File.ReadAllBytes(path));
            return json.RootElement.TryGetProperty("sourceDocId", out var id) && id.ValueKind == JsonValueKind.String
                && id.GetString()!.Contains(SurvivorsMark, StringComparison.Ordinal);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>Feeds in the range still carrying the survivorship mark after the run (days KRX did not fill).</summary>
    private int SurvivorsFeedsLeft(DateOnly from, DateOnly to)
    {
        var folder = store.PathOf(MfHistoryStore.Feeds);
        return !Directory.Exists(folder)
            ? 0
            : Directory.EnumerateFiles(folder, "*.json")
                .Where(f => DateOnly.TryParseExact(Path.GetFileNameWithoutExtension(f), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)
                            && d >= from && d <= to)
                .Count(f => HasSurvivorsMark(Path.Combine(MfHistoryStore.Feeds, Path.GetFileName(f))));
    }

    /// <summary>The ranked count of the newest feed in <c>feeds/</c> before <paramref name="day"/>, for the 70% check.</summary>
    public int? PreviousFeedCount(DateOnly day)
    {
        var folder = store.PathOf(MfHistoryStore.Feeds);
        if (!Directory.Exists(folder))
        {
            return null;
        }

        var newest = Directory.EnumerateFiles(folder, "*.json")
            .Select(f => (Path: f, Name: Path.GetFileNameWithoutExtension(f)))
            .Where(f => DateOnly.TryParseExact(f.Name, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) && d < day)
            .OrderBy(f => f.Name, StringComparer.Ordinal)
            .LastOrDefault();
        if (newest.Path is null)
        {
            return null;
        }

        using var json = JsonDocument.Parse(File.ReadAllBytes(newest.Path));
        return json.RootElement.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array ? items.GetArrayLength() : null;
    }

    // ---- one day ----

    private sealed record Row(string Code, string Name, string Market, long Close, decimal? ChangePercent, long MarketCap);

    /// <summary>Why a company left, in the day's report: the screener's reasons and the history's own detail.</summary>
    private sealed record Outcome(CompanyOutcome Company, string? Corp, string? Industry, DartFilings.FilingPeriod? Latest, bool FourQuarters, bool Adjusted, int BlankAccounts)
    {
        public Figures? Figures { get; init; }

        /// <summary>The DART lines the holding-company adjustment took over the four quarters ("account_id 이름").</summary>
        public IReadOnlyList<string> HoldingLines { get; init; } = [];

        /// <summary>Months the latest stands behind the newest public period (P3).</summary>
        public int Behind { get; init; }

        /// <summary>The annual report whose one-year amounts stood as the TTM (fiscal years to 2014); null when four quarters did.</summary>
        public DartFilings.FilingPeriod? AnnualTtm { get; init; }
    }

    /// <summary>The formula's figures of one company on one day, in KRW (ROC and EY in %).</summary>
    private sealed record Figures(
        decimal Ttm,
        decimal Adjustment,
        decimal Ebit,
        decimal NetWorkingCapital,
        decimal NetFixedAssets,
        decimal Capital,
        decimal NetDebt,
        decimal NonControllingInterest,
        decimal EnterpriseValue,
        decimal Roc,
        decimal Ey);

    /// <summary>
    /// The feed and report of <paramref name="day"/>, made only from what was public on it. Nothing is written; the
    /// look-ahead probe builds the same day from a copy with the future taken away and compares the bytes.
    /// </summary>
    public DayResult BuildDay(DateOnly day, int? previousRanked)
    {
        Load();
        var key = Key(day);
        // data.go.kr answers every day before its first empty: that is no price, not a closed market.
        var emptyBeforeDataGo = day < PriceDays.DataGoFrom;
        if (_days!.TryGetValue(key, out var summary) && summary.Closed)
        {
            return summary.Source != MarketDay.SourceKrx && emptyBeforeDataGo
                ? new DayResult(day, DayStatus.NoPrices, null, null, 0, NoKrxReason)
                : new DayResult(day, DayStatus.Closed, null, null, 0, null) { Source = summary.Source };
        }

        var source = summary?.Source;
        var pricePath = PriceDays.PathOf(DataGoApi.StockPrice, day, summary);
        var listedPath = PriceDays.PathOf(DataGoApi.ListedInfo, day, summary);
        if (!store.Exists(pricePath))
        {
            return new DayResult(day, DayStatus.NoPrices, null, null, 0,
                day < PriceDays.DataGoFrom ? NoKrxReason : "시세 원본 없음");
        }

        var prices = store.ReadGzip(pricePath);
        if (DataGoRows.Count(prices) == 0)
        {
            return source != MarketDay.SourceKrx && emptyBeforeDataGo
                ? new DayResult(day, DayStatus.NoPrices, null, null, 0, NoKrxReason)
                : new DayResult(day, DayStatus.Closed, null, null, 0, null) { Source = source };
        }

        if (!store.Exists(listedPath))
        {
            return new DayResult(day, DayStatus.NoPrices, null, null, 0, "상장종목정보 원본 없음") { Source = source };
        }

        var market = MarketDay.Read(prices, store.ReadGzip(listedPath));
        var rows = ReadRows(prices);
        var commons = market.BigCommons.ToHashSet(StringComparer.Ordinal);
        var problems = new List<string>();

        // The previous trading day's rows (the summary only, never a later day).
        var previousDay = _days.Where(kv => string.CompareOrdinal(kv.Key, key) < 0 && !kv.Value.Closed)
            .OrderBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => kv.Value)
            .LastOrDefault();
        if (previousDay is { Rows: > 0 } p && Math.Abs(market.Rows - p.Rows) > p.Rows * MaxRowChange)
        {
            problems.Add(string.Create(CultureInfo.InvariantCulture,
                $"코스피·코스닥 시세 종목 수 {market.Rows:N0}가 앞 거래일 {p.Rows:N0}에서 {MaxRowChange:P0} 넘게 바뀜"));
        }

        // Preferred shares' caps go onto their common share (the screener's code rule).
        var preferredCaps = rows.Values
            .Where(r => new ListedStock(r.Code, r.Name, r.Market, r.MarketCap, r.Close, null, day).IsPreferred && !commons.Contains(r.Code))
            .GroupBy(r => r.Code[..5] + "0", StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Sum(r => r.MarketCap), StringComparer.Ordinal);

        var outcomes = new List<Outcome>();
        var candidates = 0;
        foreach (var code in market.BigCommons)
        {
            if (!rows.TryGetValue(code, out var row))
            {
                continue;
            }

            var stock = new ListedStock(row.Code, row.Name, row.Market, row.MarketCap, row.Close, row.ChangePercent, day);
            var corp = CorpCodeOn(code, day);
            var industry = corp is null ? null : IndustryOf(corp);
            var sector = string.IsNullOrEmpty(industry) ? null : "KSIC " + industry;

            if (FinancialDetail(_naver?.GetValueOrDefault(code), industry, row.Name) is { } financial)
            {
                outcomes.Add(new Outcome(new CompanyOutcome(stock, null, ExclusionReason.FinancialIndustry, financial), corp, industry, null, false, false, 0));
                continue;
            }

            if (Exclusions.ByIndustryOrName(null, row.Name) is { } early)
            {
                outcomes.Add(new Outcome(new CompanyOutcome(stock, null, early), corp, industry, null, false, false, 0));
                continue;
            }

            candidates++;
            outcomes.Add(Screen(stock, corp, industry, sector, preferredCaps.GetValueOrDefault(code), day));
        }

        var ranked = Ranking.Rank(outcomes.Where(o => o.Company.Screened is not null).Select(o => o.Company.Screened!).ToList());

        if (candidates < MinCandidates)
        {
            problems.Add(string.Create(CultureInfo.InvariantCulture, $"계산 대상 {candidates}개 (적어도 {MinCandidates}개)"));
        }

        var four = outcomes.Count(o => o.FourQuarters);
        if (candidates > 0 && four < candidates * MinFourQuarterShare)
        {
            problems.Add(string.Create(CultureInfo.InvariantCulture,
                $"대상 {candidates}개 가운데 DART에서 4분기를 다 찾은 회사 {four}개 ({(double)four / candidates:P0}, 적어도 {MinFourQuarterShare:P0})"));
        }

        if (ranked.Count < MinRanked)
        {
            problems.Add(string.Create(CultureInfo.InvariantCulture, $"순위에 든 회사 {ranked.Count}개 (적어도 {MinRanked}개)"));
        }

        if (previousRanked is { } prev && ranked.Count < prev * MinShareOfPrevious)
        {
            problems.Add(string.Create(CultureInfo.InvariantCulture,
                $"순위에 든 회사 {ranked.Count}개가 앞 거래일 피드의 {prev}개보다 크게 적음 (적어도 {MinShareOfPrevious:P0})"));
        }

        var version = AccountTableVersion(outcomes);
        var reason = problems.Count == 0 ? null : string.Join("; ", problems);
        var report = DayReport(day, market, candidates, outcomes, ranked, previousRanked, reason, version, source);
        var companies = outcomes
            .Select(o => new CompanyView(o.Company.Stock.Code, o.Company.Stock.Name, o.Company.Excluded, o.Company.Detail, o.Latest?.End, o.Latest?.FsDiv, o.Industry))
            .ToList();
        if (reason is not null)
        {
            return new DayResult(day, DayStatus.BadDay, null, report, ranked.Count, reason) { Ranking = ranked, Companies = companies, Source = source };
        }

        var feed = MakeFeed(ranked, day, version, source);
        return new DayResult(day, DayStatus.Written, JsonSerializer.SerializeToUtf8Bytes(feed, FeedPublisher.JsonOptions), report, ranked.Count, null)
        {
            Ranking = ranked,
            Companies = companies,
            Source = source
        };
    }

    /// <summary>
    /// The screener's feed, marked as rebuilt: producer, sourceDocId with the tool's and the account table's versions,
    /// and <c>-krx</c> when the day's prices came from the KRX daily trading files (every share of the day, delisted
    /// ones included: no survivorship mark). A data.go.kr day's sourceDocId is as before.
    /// </summary>
    public static MagicFormulaFeed MakeFeed(IReadOnlyList<RankedCompany> ranked, DateOnly day, string accountTableVersion, string? priceSource = null)
    {
        var generatedAt = new DateTimeOffset(day.ToDateTime(GeneratedAtTime), TimeSpan.FromHours(9));
        var feed = FeedBuilder.Build(ranked, day, generatedAt, MarketDay.MinMarketCapKrw);
        var suffix = priceSource == MarketDay.SourceKrx ? "-krx" : string.Empty;
        return feed with
        {
            Producer = Producer,
            SourceDocId = string.Create(CultureInfo.InvariantCulture, $"stonk-mf-history-{day:yyyyMMdd}-build{ToolVersion}-{accountTableVersion}{suffix}")
        };
    }

    /// <summary>The survivorship mark of a feed made from today's listed shares only (docs, "생존 편향 표시").</summary>
    public const string SurvivorsMark = "-survivors";

    /// <summary>Why a day before data.go.kr's first has no feed: no KRX file either, so only the survivors' path is left.</summary>
    public const string NoKrxReason = "시세 없음: KRX 일별매매정보도 data.go.kr도 없는 날 (생존 편향 있음: 지금 상장 종목만으로 만드는 길만 남음)";

    private string AccountTableVersion(List<Outcome> outcomes)
    {
        var versions = outcomes.Where(o => o.Corp is not null)
            .Select(o => FilingsOf(o.Corp!)?.AccountTable)
            .OfType<string>()
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();
        if (versions.Count > 1)
        {
            throw new InvalidOperationException(
                $"derived/filings 의 계정 표 판이 섞여 있습니다 ({string.Join(", ", versions)}). 'mf-history filings'를 다시 돌리십시오.");
        }

        return versions.FirstOrDefault() ?? "none";
    }

    /// <summary>
    /// One company on one day: the periods whose values were public, the latest of them as WiseReport's latest
    /// confirmed quarter, and the screener's own evaluation over them.
    /// </summary>
    private Outcome Screen(ListedStock stock, string? corp, string? industry, string? sector, long preferredCap, DateOnly day)
    {
        Outcome Out(ExclusionReason reason, string detail, DartFilings.FilingPeriod? latest = null) =>
            new(new CompanyOutcome(stock, null, reason, detail), corp, industry, latest, false, false, latest?.Blank?.Count ?? 0);

        if (corp is null)
        {
            return Out(ExclusionReason.NoStatements, "DART 고유번호에 잇지 못함");
        }

        if (FilingsOf(corp) is not { } filings)
        {
            return Out(ExclusionReason.NoStatements, "derived/filings 없음");
        }

        // Periods whose values were filed by D − lag (P3: a correction's values count from the correction).
        var allKnown = PointInTime.KnownOn(
                filings.Periods.Where(p => p.Status == DartFilings.Status.Ok),
                p => p.ValuesFiled,
                p => p.End,
                day,
                filingLagDays)
            .GroupBy(p => p.End)
            .Select(g => g.Last())
            .ToList();
        var pick = PickLatest(filings.Periods, allKnown, day);
        if (pick.Latest is not { } latest)
        {
            return Out(ExclusionReason.NoStatements, pick.Problem ?? "그날 쓸 수 있는 재무제표 없음", pick.Stale);
        }

        var known = allKnown.Where(p => p.End <= latest.End).ToList();

        // The quarters' three months, each only when it was known (a fourth quarter waits for both its reports) and
        // of the same consolidated/separate kind as the latest; a missing one leaves the four short.
        var quarters = known.TakeLast(8).ToList();
        var ends = quarters.Select(p => new QuarterEnd(p.End.Year, p.End.Month)).ToList();
        var income = new Dictionary<string, decimal?[]>(StringComparer.Ordinal);
        foreach (var k in IncomeKeys)
        {
            income[WiseCodeOfKey[k]] = new decimal?[quarters.Count];
        }

        for (var i = 0; i < quarters.Count; i++)
        {
            var q = quarters[i];
            if (q.Quarter is null || q.FsDiv != latest.FsDiv
                || q.QuarterKnownFrom is not { } from || !PointInTime.InFeedOf(from, day, filingLagDays))
            {
                continue;
            }

            foreach (var (k, value) in q.Quarter)
            {
                if (WiseCodeOfKey.TryGetValue(k, out var wise) && income.TryGetValue(wise, out var values))
                {
                    values[i] = value;
                }
            }
        }

        var balance = new Dictionary<string, decimal?[]>(StringComparer.Ordinal);
        foreach (var (k, value) in latest.Balance ?? [])
        {
            if (WiseCodeOfKey.TryGetValue(k, out var wise))
            {
                balance[wise] = [value];
            }
        }

        var latestEnd = ends[^1];
        var series = ends.Select((q, i) => (q, v: income[WiseReportAccounts.OperatingIncome][i]))
            .Where(x => x.v is not null)
            .Select(x => new QuarterValue(x.q, x.v!.Value))
            .ToList();
        var fourQuarters = CrossCheck.TrailingFour(series, latestEnd) is not null;

        // Before the quarterly statements (fiscal years to 2014, annual reports only): the annual amount as TTM.
        var annualTtm = fourQuarters ? null : AnnualTtmFor(allKnown, latest, latestEnd, series, filings.AccMt);
        if (annualTtm is not null)
        {
            ends = [latestEnd.Previous().Previous().Previous(), latestEnd.Previous().Previous(), latestEnd.Previous(), latestEnd];
            foreach (var k in IncomeKeys)
            {
                var values = new decimal?[4];
                if (annualTtm.Income!.TryGetValue(k, out var amount))
                {
                    values[0] = values[1] = values[2] = 0m;
                    values[3] = amount;
                }

                income[WiseCodeOfKey[k]] = values;
            }

            series = ends.Select((q, i) => new QuarterValue(q, income[WiseReportAccounts.OperatingIncome][i] ?? 0m)).ToList();
            fourQuarters = true;
        }

        var wiseReport = new WiseReportFinancials(
            new WiseReportStatement(ends, income),
            new WiseReportStatement([latestEnd], balance));
        var outcome = CompanyScreen.Evaluate(new CompanySources(stock, wiseReport, null, null, null, null), sector, preferredCap);
        if (outcome.Excluded == ExclusionReason.MissingQuarters)
        {
            outcome = outcome with { Detail = MissingDetail(quarters, latest, day) };
        }

        var adjusted = outcome.Screened is { HoldingAdjustmentKrw: not 0 };
        var figures = FiguresOf(outcome, wiseReport, series, latestEnd, stock, preferredCap);
        var holdingLines = (annualTtm is null ? quarters.TakeLast(4) : [annualTtm])
            .SelectMany(q => q.Lines ?? [])
            .Where(kv => HoldingKeys.Contains(kv.Key))
            .SelectMany(kv => kv.Value)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();
        return new Outcome(outcome, corp, industry, latest, fourQuarters, adjusted, latest.Blank?.Count ?? 0)
        {
            Figures = figures,
            HoldingLines = holdingLines,
            Behind = pick.Behind,
            AnnualTtm = annualTtm
        };
    }

    /// <summary>The last fiscal year whose four quarters may stand on an annual report alone (OpenDART fnlttSinglAcntAll starts at FY2015 annual reports, with no FY2015 Q1–Q3).</summary>
    public const int LastAnnualOnlyFiscalYear = 2015;

    /// <summary>
    /// The annual report whose one-year amounts stand as the TTM when the four quarters ending at the latest are short
    /// only by quarters of fiscal years up to <see cref="LastAnnualOnlyFiscalYear"/> (2009–2015 have annual reports
    /// only, and 2016's first three quarters lack the 2015 quarters before them): the latest known annual report of
    /// such a fiscal year, of the latest's consolidated/separate kind, ending inside those four quarters, from its own
    /// filing date. Null otherwise, so nothing from fiscal 2016's own quarters onward changes.
    /// </summary>
    public static DartFilings.FilingPeriod? AnnualTtmFor(
        IReadOnlyList<DartFilings.FilingPeriod> known,
        DartFilings.FilingPeriod latest,
        QuarterEnd latestEnd,
        IReadOnlyList<QuarterValue> series,
        int accMt)
    {
        var window = new List<QuarterEnd> { latestEnd };
        for (var i = 0; i < 3; i++)
        {
            window.Insert(0, window[0].Previous());
        }

        var missing = window.Where(q => !series.Any(v => v.Quarter == q)).ToList();
        if (missing.Count == 0 || missing.Any(q => FiscalYearOf(q, accMt) > LastAnnualOnlyFiscalYear))
        {
            return null;
        }

        var first = window[0];
        return known
            .Where(p => p.ReprtCode == "11011" && p.Status == DartFilings.Status.Ok && p.FsDiv == latest.FsDiv
                && p.Income is not null && p.Income.ContainsKey("OperatingIncome")
                && p.End.Year <= LastAnnualOnlyFiscalYear && p.End <= latest.End
                && new QuarterEnd(p.End.Year, p.End.Month).CompareTo(first) >= 0)
            .OrderBy(p => p.End)
            .LastOrDefault();
    }

    /// <summary>The year a quarter's fiscal year ends in, for a fiscal year ending in month <paramref name="accMt"/>.</summary>
    public static int FiscalYearOf(QuarterEnd quarter, int accMt)
    {
        var toYearEnd = ((accMt - quarter.Month) % 12 + 12) % 12;
        return new DateOnly(quarter.Year, quarter.Month, 1).AddMonths(toYearEnd).Year;
    }

    /// <summary>The three income accounts of the holding-company adjustment.</summary>
    private static readonly HashSet<string> HoldingKeys = new(StringComparer.Ordinal)
    {
        "EquityMethodIncomeInRevenue", "FinancialIncomeInRevenue", "EquityMethodLossInCost"
    };

    /// <summary>How far behind the newest public period the latest may stand (P3 can leave a company a few quarters behind).</summary>
    public const int MaxMonthsBehind = 12;

    /// <summary>The latest period chosen for a day, or why there is none; how many months it stands behind the newest public one.</summary>
    internal sealed record LatestPick(DartFilings.FilingPeriod? Latest, string? Problem, DartFilings.FilingPeriod? Stale, int Behind);

    /// <summary>
    /// The period that stands as WiseReport's latest confirmed quarter on <paramref name="day"/> (docs, 2 "P3"):
    /// <list type="bullet">
    /// <item>A period is public once one of its reports (original or correction) was filed by D − lag; its existence
    /// and filing dates are known that day even when its values are not.</item>
    /// <item>If the newest public period's statements are not in won, the company is left out: the old won periods
    /// would stand for a company that no longer reports in won (stonk#56: a 2023.09 figure in a 2026 ranking).</item>
    /// <item>The latest is the newest known period whose four quarters have no period still waiting for a
    /// correction's values (P3): while one waits, the company stands a quarter behind instead of dropping out for a
    /// gap in its four quarters (stonk#56: the bad days after the first-quarter reports).</item>
    /// <item>It may not stand more than <see cref="MaxMonthsBehind"/> months behind the newest public period.</item>
    /// </list>
    /// </summary>
    internal LatestPick PickLatest(IReadOnlyList<DartFilings.FilingPeriod> periods, IReadOnlyList<DartFilings.FilingPeriod> known, DateOnly day)
    {
        bool InFeed(DateOnly? filed) => filed is { } f && PointInTime.InFeedOf(f, day, filingLagDays);

        var publicPeriods = periods
            .Where(p => p.Reports.Any(r => InFeed(r.Filed)))
            .GroupBy(p => p.End)
            .Select(g => g.Last())
            .OrderBy(p => p.End)
            .ToList();
        if (publicPeriods.Count == 0 || known.Count == 0)
        {
            return new LatestPick(null, null, null, 0);
        }

        var newest = publicPeriods[^1];
        if (newest.Status == DartFilings.Status.NotKrw)
        {
            return new LatestPick(null, $"{newest.End:yyyy.MM} {newest.Kind} 재무제표가 원화가 아님 (원화로 바꿀 환율이 없음)", newest, 0);
        }

        // Ok, filed, but its values (or a fourth quarter's) still wait for a correction filed after D − lag.
        bool Waiting(DartFilings.FilingPeriod p) =>
            p.Status == DartFilings.Status.Ok
            && (!InFeed(p.ValuesFiled) || (p.Quarter is not null && p.QuarterKnownFrom is not null && !InFeed(p.QuarterKnownFrom)));

        var oldest = newest.End.AddMonths(-MaxMonthsBehind);
        foreach (var candidate in known.Reverse())
        {
            if (candidate.End < oldest)
            {
                break;
            }

            var from = candidate.End.AddMonths(-12);
            if (!publicPeriods.Any(p => p.End > from && p.End <= candidate.End && Waiting(p)))
            {
                return new LatestPick(candidate, null, null, MonthsBetween(candidate.End, newest.End));
            }
        }

        var stale = known[^1];
        if (stale.End >= oldest)
        {
            // Every candidate waits on a correction: the newest known, its four quarters short (as before).
            return new LatestPick(stale, null, null, MonthsBetween(stale.End, newest.End));
        }

        return new LatestPick(null, $"최근 기간 {newest.End:yyyy.MM} {newest.Kind}의 값을 쓸 수 없고, 쓸 수 있는 값은 {stale.End:yyyy.MM}까지 ({MaxMonthsBehind}개월 넘게 묵음)", stale, 0);
    }

    private static int MonthsBetween(DateOnly older, DateOnly newer) => (newer.Year - older.Year) * 12 + newer.Month - older.Month;

    /// <summary>
    /// The formula's figures for the day's report, also for a company left out for EBIT, capital or EV, made with the
    /// screener's own functions from the same statements <see cref="CompanyScreen.Evaluate"/> was given.
    /// </summary>
    private static Figures? FiguresOf(CompanyOutcome outcome, WiseReportFinancials wise, IReadOnlyList<QuarterValue> series, QuarterEnd latestEnd, ListedStock stock, long preferredCap)
    {
        if (outcome.Screened is { } s)
        {
            return new Figures(s.OperatingIncome.MedianKrw, s.HoldingAdjustmentKrw, s.AdjustedEbitKrw, s.NetWorkingCapitalKrw, s.NetFixedAssetsKrw,
                s.InvestedTangibleCapitalKrw, s.NetInterestBearingDebtKrw, s.NonControllingInterestKrw, s.EnterpriseValueKrw, s.RocPercent, s.EyPercent);
        }

        if (outcome.Excluded is not (ExclusionReason.NonPositiveEbit or ExclusionReason.NonPositiveCapital or ExclusionReason.NonPositiveEnterpriseValue))
        {
            return null;
        }

        var balance = WiseReportBalance.From(wise.BalanceSheet);
        if (balance is null || CrossCheck.TrailingFour(series, latestEnd) is not { } ttm)
        {
            return null;
        }

        decimal LastFour(string code)
        {
            var income = wise.IncomeStatement;
            decimal sum = 0;
            for (var i = Math.Max(0, income.Quarters.Count - 4); i < income.Quarters.Count; i++)
            {
                sum += income.Get(code, i) ?? 0m;
            }

            return sum;
        }

        var adjustment = MagicFormula.HoldingCompanyAdjustment(
            LastFour(WiseReportAccounts.EquityMethodIncomeInRevenue),
            LastFour(WiseReportAccounts.FinancialIncomeInRevenue),
            LastFour(WiseReportAccounts.EquityMethodLossInCost));
        var ebit = ttm + adjustment;
        var nfa = MagicFormula.NetFixedAssets(balance.PropertyPlantAndEquipment, balance.LongTermReceivables, balance.OtherNonCurrentAssets,
            balance.NonInterestBearingNonCurrentLiabilities);
        var capital = MagicFormula.InvestedTangibleCapital(balance.NetWorkingCapital, nfa);
        var ev = MagicFormula.EnterpriseValue(stock.MarketCapKrw, preferredCap, balance.NonControllingInterest, balance.NetInterestBearingDebt);
        return new Figures(ttm, adjustment, ebit, balance.NetWorkingCapital, nfa, capital, balance.NetInterestBearingDebt, balance.NonControllingInterest, ev,
            MagicFormula.ReturnOnCapitalPercent(ebit, capital), MagicFormula.EarningsYieldPercent(ebit, ev));
    }

    private string MissingDetail(List<DartFilings.FilingPeriod> quarters, DartFilings.FilingPeriod latest, DateOnly day)
    {
        if (latest.Quarter is null)
        {
            return $"{latest.End:yyyy.MM} 분기 영업이익 없음" + (latest.QuarterProblem is { } p ? $" ({p})" : string.Empty);
        }

        if (latest.QuarterKnownFrom is { } from && !PointInTime.InFeedOf(from, day, filingLagDays))
        {
            return $"{latest.End:yyyy.MM} 4분기는 {from:yyyy-MM-dd} 접수분이 있어야 함";
        }

        if (quarters.Any(q => q.FsDiv != latest.FsDiv))
        {
            return "4분기에 연결·별도가 섞임";
        }

        return "연속한 4개 분기가 없음";
    }

    private static Dictionary<string, Row> ReadRows(byte[] prices)
    {
        var rows = new Dictionary<string, Row>(StringComparer.Ordinal);
        foreach (var r in DataGoRows.Read(prices))
        {
            var market = r.GetValueOrDefault("mrktCtg")?.Trim();
            if (market is not ("KOSPI" or "KOSDAQ"))
            {
                continue;
            }

            var code = MarketDay.Normalize(r.GetValueOrDefault("srtnCd"));
            if (code.Length != 6 || Long(r.GetValueOrDefault("mrktTotAmt")) is not { } cap || Long(r.GetValueOrDefault("clpr")) is not { } close)
            {
                continue;
            }

            rows.TryAdd(code, new Row(code, r.GetValueOrDefault("itmsNm")?.Trim() ?? code, market, close, Decimal(r.GetValueOrDefault("fltRt")), cap));
        }

        return rows;
    }

    private static decimal? Decimal(string? text)
    {
        text = text?.Replace(",", string.Empty, StringComparison.Ordinal).Trim();
        return decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out var value) ? value : null;
    }

    private static long? Long(string? text) => Decimal(text) is { } d ? (long)Math.Round(d) : null;

    private static string Key(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static IEnumerable<DateOnly> Weekdays(DateOnly from, DateOnly to)
    {
        for (var d = from; d <= to; d = d.AddDays(1))
        {
            if (d.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday))
            {
                yield return d;
            }
        }
    }

    // ---- reports ----

    internal static string ReasonText(ExclusionReason reason) => reason switch
    {
        ExclusionReason.FinancialIndustry => "금융 (네이버 업종, 네이버에 없으면 DART 업종코드; 이름의 금융지주)",
        ExclusionReason.SpecialVehicle => "스팩·리츠·인프라·신탁 (그날의 종목명)",
        ExclusionReason.NoStatements => "재무 없음",
        ExclusionReason.UnsplitBalanceSheet => "유동/비유동 미구분 재무상태표",
        ExclusionReason.MissingQuarters => "최근 4개 분기 실적 누락",
        ExclusionReason.PriceUnresolved => "주가 결정 못함",
        ExclusionReason.NonPositiveEbit => "조정 EBIT <= 0",
        ExclusionReason.NonPositiveCapital => "투입유형자본 <= 0",
        ExclusionReason.NonPositiveEnterpriseValue => "EV <= 0",
        _ => reason.ToString()
    };

    private string DayReport(
        DateOnly day,
        MarketDay market,
        int candidates,
        List<Outcome> outcomes,
        IReadOnlyList<RankedCompany> ranked,
        int? previousRanked,
        string? badDay,
        string accountTableVersion,
        string? source)
    {
        var inv = CultureInfo.InvariantCulture;
        var md = new StringBuilder();
        md.AppendLine(inv, $"# 다시 만든 마법공식 순위 {day:yyyy-MM-dd}");
        md.AppendLine();
        md.AppendLine(source == MarketDay.SourceKrx
            ? "> 출처: 한국거래소 KRX Open API 유가증권·코스닥 일별매매정보(받아 둔 원본), 금융감독원 OpenDART. 연구용 PC에만 둡니다 (docs/magic-formula-history.md)."
            : "> 출처: 금융위원회 주식시세정보·KRX상장종목정보(공공데이터포털), 금융감독원 OpenDART. 연구용 PC에만 둡니다 (docs/magic-formula-history.md).");
        md.AppendLine();
        md.AppendLine(source == MarketDay.SourceKrx
            ? "- 시세: KRX 일별매매정보 (그날의 전 종목, 상장폐지 회사 포함: 생존 편향 표시 없음). 보통주는 코드가 0으로 끝나는 것, 법인등록번호 없음"
            : "- 시세: data.go.kr (그날의 전 종목)");
        string head = badDay is null
            ? $"- 피드: `feeds/{day:yyyy-MM-dd}.json` (generatedAt {day:yyyy-MM-dd}T23:59:00+09:00, 다음 거래일 장 시작 때 쓰임)"
            : $"- **나쁜 날: 피드를 쓰지 않음.** {badDay}";
        md.AppendLine(head);
        md.AppendLine(_naverFile is null
            ? "- 금융 업종: 네이버 업종 목록이 없어 DART 업종코드로만 뺌 (`fetch --dart-companies`가 `raw/naver/`에 둠)"
            : $"- 금융 업종: 네이버 업종 `{_naverFile.Replace('\\', '/')}` (서버와 같은 규칙), 네이버에 없는 회사는 DART 업종코드");
        md.AppendLine(inv, $"- 규칙: 접수일 ≤ {day.AddDays(-filingLagDays):yyyy-MM-dd} (`--filing-lag-days {filingLagDays}`), 정정은 P3. 계정 표 `{accountTableVersion}`, 만들기 {ToolVersion}");
        md.AppendLine(inv, $"- 시세 종목 (코스피·코스닥): {market.Rows:N0}. 5,000억 원 이상 보통주 {market.BigCommons.Length:N0}, 외국 회사 {market.BigForeign.Length:N0}(넣지 않음), 종류 모름 {market.BigUnknown.Length:N0}(넣지 않음)");
        md.AppendLine(inv, $"- 계산 대상 (금융·스팩 등을 뺀 뒤): {candidates:N0}. DART에서 4분기를 다 찾은 회사: {outcomes.Count(o => o.FourQuarters):N0}");
        md.AppendLine(string.Create(inv, $"- 순위에 든 회사: {ranked.Count:N0}") + (previousRanked is { } p ? string.Create(inv, $" (앞 거래일 피드 {p:N0})") : string.Empty));
        md.AppendLine(inv, $"- 지주사 조정이 들어간 회사: {outcomes.Count(o => o.Adjusted):N0}");
        md.AppendLine(inv, $"- 최근 기간의 값이 정정본의 것인 회사 (P3): {outcomes.Count(o => o.Latest?.ValuesFromCorrection == true):N0}");
        md.AppendLine();

        md.AppendLine("## 뺀 까닭");
        md.AppendLine();
        md.AppendLine("| 까닭 | 회사 수 |");
        md.AppendLine("| --- | --- |");
        foreach (var g in outcomes.Where(o => o.Company.Excluded is not null).GroupBy(o => o.Company.Excluded!.Value).OrderBy(g => g.Key))
        {
            md.AppendLine(inv, $"| {ReasonText(g.Key)} | {g.Count():N0} |");
        }

        md.AppendLine();
        md.AppendLine("## 기준 분기 (계산 대상의 최근 기간)");
        md.AppendLine();
        md.AppendLine("| 회계기간 끝 | 회사 수 |");
        md.AppendLine("| --- | --- |");
        foreach (var g in outcomes.Where(o => o.Latest is not null).GroupBy(o => o.Latest!.End).OrderByDescending(g => g.Key))
        {
            md.AppendLine(inv, $"| {g.Key:yyyy.MM} | {g.Count():N0} |");
        }

        md.AppendLine();
        md.AppendLine("## 상위 30");
        md.AppendLine();
        md.AppendLine("| 순위 | 종목코드 | 이름 | ROC % | EY % | 시가총액 (억 원) | 기준 분기 | 연결·별도 | 업종코드 |");
        md.AppendLine("| --- | --- | --- | --- | --- | --- | --- | --- | --- |");
        var byCode = outcomes.ToDictionary(o => o.Company.Stock.Code, StringComparer.Ordinal);
        foreach (var r in ranked.Take(30))
        {
            var o = byCode[r.Company.Stock.Code];
            md.AppendLine(inv,
                $"| {r.Rank} | {r.Company.Stock.Code} | {Cell(r.Company.Stock.Name)} | {r.Company.RocPercent:0.00} | {r.Company.EyPercent:0.00} | {r.Company.MarketCapKrw / 100_000_000:N0} | {o.Latest?.End:yyyy.MM} | {o.Latest?.FsDiv} | {o.Industry} |");
        }

        md.AppendLine();
        md.AppendLine("## 뺀 회사 (모두)");
        md.AppendLine();
        md.AppendLine("뺀 회사마다 까닭을 적습니다. 조정 EBIT·투입유형자본·EV로 빠진 회사는 아래 \"회사마다의 숫자\"에 그 숫자가 있습니다.");
        md.AppendLine();
        md.AppendLine("| 종목코드 | 이름 | 까닭 | 자세히 | 최근 기간 | 계정 표 빈칸 |");
        md.AppendLine("| --- | --- | --- | --- | --- | --- |");
        foreach (var o in outcomes.Where(o => o.Company.Excluded is not null).OrderBy(o => o.Company.Stock.Code, StringComparer.Ordinal))
        {
            md.AppendLine(inv,
                $"| {o.Company.Stock.Code} | {Cell(o.Company.Stock.Name)} | {ReasonText(o.Company.Excluded!.Value)} | {Cell(o.Company.Detail ?? ExcludedDetail(o))} | {o.Latest?.End:yyyy.MM} | {o.BlankAccounts} |");
        }

        md.AppendLine();
        var behind = outcomes.Where(o => o.Behind > 0 && o.Latest is not null).OrderBy(o => o.Company.Stock.Code, StringComparer.Ordinal).ToList();
        md.AppendLine("## 앞 분기에 선 회사 (P3, 정정을 기다림)");
        md.AppendLine();
        if (behind.Count == 0)
        {
            md.AppendLine("없음.");
        }
        else
        {
            md.AppendLine("가장 새 보고서는 냈지만 그 4분기 가운데 값이 정정본의 것이라 정정 접수일 전에는 쓸 수 없는 기간이 있어, 그 앞 기간을 기준 분기로 쓴 회사.");
            md.AppendLine();
            md.AppendLine("| 종목코드 | 이름 | 기준 분기 | 묵은 달 수 |");
            md.AppendLine("| --- | --- | --- | --- |");
            foreach (var o in behind)
            {
                md.AppendLine(inv, $"| {o.Company.Stock.Code} | {Cell(o.Company.Stock.Name)} | {o.Latest!.End:yyyy.MM} | {o.Behind} |");
            }
        }

        md.AppendLine();
        var annualTtm = outcomes.Where(o => o.AnnualTtm is not null).OrderBy(o => o.Company.Stock.Code, StringComparer.Ordinal).ToList();
        md.AppendLine(inv, $"## 연간 영업이익을 TTM으로 쓴 회사 ({LastAnnualOnlyFiscalYear} 사업연도까지)");
        md.AppendLine();
        if (annualTtm.Count == 0)
        {
            md.AppendLine("없음.");
        }
        else
        {
            md.AppendLine(inv, $"{annualTtm.Count:N0}개. 2009~{LastAnnualOnlyFiscalYear} 사업연도는 사업보고서만 있으므로(2009~2014는 분기·반기 미수집, 2015는 OpenDART API가 사업보고서부터만 제공), 4분기 가운데 빈 분기가 모두 {LastAnnualOnlyFiscalYear} 사업연도까지의 것이면 그날 알려진 가장 새 사업보고서의 1년 영업이익을 TTM으로 씁니다.");
            md.AppendLine();
            md.AppendLine("| 종목코드 | 이름 | 기준 분기 | TTM의 사업보고서 | 접수일 | 읽은 곳 |");
            md.AppendLine("| --- | --- | --- | --- | --- | --- |");
            foreach (var o in annualTtm)
            {
                md.AppendLine(inv, $"| {o.Company.Stock.Code} | {Cell(o.Company.Stock.Name)} | {o.Latest!.End:yyyy.MM} | {o.AnnualTtm!.End:yyyy.MM} | {o.AnnualTtm.ValuesFiled:yyyy-MM-dd} | {o.AnnualTtm.Source ?? "api"} |");
            }
        }

        md.AppendLine();
        md.AppendLine("## 지주사 조정이 들어간 회사");
        md.AppendLine();
        var adjusted = outcomes.Where(o => o.Figures is { Adjustment: not 0 }).OrderBy(o => o.Company.Stock.Code, StringComparer.Ordinal).ToList();
        if (adjusted.Count == 0)
        {
            md.AppendLine("없음.");
        }
        else
        {
            md.AppendLine("4분기의 (매출액 안의 지분법이익 + 금융수익) − 매출원가 안의 지분법손실을 영업이익에서 뺀 회사. 계정 표가 가져간 DART 줄을 함께 적습니다 (서버는 WiseReport의 같은 계정).");
            md.AppendLine();
            md.AppendLine("| 종목코드 | 이름 | 업종코드 | 영업이익 4분기 (억 원) | 조정 (억 원) | 조정 EBIT (억 원) | 까닭 | 가져간 DART 줄 |");
            md.AppendLine("| --- | --- | --- | --- | --- | --- | --- | --- |");
            foreach (var o in adjusted)
            {
                var f = o.Figures!;
                md.AppendLine(inv,
                    $"| {o.Company.Stock.Code} | {Cell(o.Company.Stock.Name)} | {o.Industry} | {Eok(f.Ttm)} | {Eok(f.Adjustment)} | {Eok(f.Ebit)} | {(o.Company.Excluded is { } r ? ReasonText(r) : "순위에 듦")} | {Cell(string.Join("; ", o.HoldingLines))} |");
            }
        }

        md.AppendLine();
        md.AppendLine("## 회사마다의 숫자 (억 원)");
        md.AppendLine();
        md.AppendLine("식의 조각마다의 값입니다. 서버 성적표와 ROC·EY가 다른 회사는 여기서 어느 조각이 다른지 봅니다 (NWC = max(0, 영업유동자산 − 영업유동부채), 투입자본 = NWC + 순고정자산, EV = 시가총액 + 우선주 + 비지배 + 순부채).");
        md.AppendLine();
        md.AppendLine("| 순위 | 종목코드 | 이름 | 기준 분기 | 연결·별도 | 영업이익 4분기 | 지주사 조정 | 조정 EBIT | NWC | 순고정자산 | 투입자본 | 순부채 | 비지배 | 시가총액 | EV | ROC % | EY % | 까닭 |");
        md.AppendLine("| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |");
        var rankOf = ranked.ToDictionary(r => r.Company.Stock.Code, r => r.Rank, StringComparer.Ordinal);
        foreach (var o in outcomes.Where(o => o.Figures is not null)
                     .OrderBy(o => rankOf.TryGetValue(o.Company.Stock.Code, out var r) ? r : int.MaxValue)
                     .ThenBy(o => o.Company.Stock.Code, StringComparer.Ordinal))
        {
            var f = o.Figures!;
            var code = o.Company.Stock.Code;
            md.AppendLine(inv,
                $"| {(rankOf.TryGetValue(code, out var rank) ? rank.ToString(inv) : "-")} | {code} | {Cell(o.Company.Stock.Name)} | {o.Latest?.End:yyyy.MM} | {o.Latest?.FsDiv} | {Eok(f.Ttm)} | {Eok(f.Adjustment)} | {Eok(f.Ebit)} | {Eok(f.NetWorkingCapital)} | {Eok(f.NetFixedAssets)} | {Eok(f.Capital)} | {Eok(f.NetDebt)} | {Eok(f.NonControllingInterest)} | {Eok(o.Company.Stock.MarketCapKrw)} | {Eok(f.EnterpriseValue)} | {f.Roc:0.00} | {f.Ey:0.00} | {(o.Company.Excluded is { } why ? ReasonText(why) : string.Empty)} |");
        }

        md.AppendLine();
        return md.ToString();
    }

    private static string Eok(decimal krw) => (krw / 100_000_000m).ToString("#,0", CultureInfo.InvariantCulture);

    /// <summary>A short detail for a company the screener left out without one: the figure that went to zero or below.</summary>
    private static string ExcludedDetail(Outcome o) => (o.Company.Excluded, o.Figures) switch
    {
        (ExclusionReason.NonPositiveEbit, { } f) => $"영업이익 4분기 {Eok(f.Ttm)}억 + 지주사 조정 {Eok(f.Adjustment)}억 = {Eok(f.Ebit)}억",
        (ExclusionReason.NonPositiveCapital, { } f) => $"NWC {Eok(f.NetWorkingCapital)}억 + 순고정자산 {Eok(f.NetFixedAssets)}억 = {Eok(f.Capital)}억",
        (ExclusionReason.NonPositiveEnterpriseValue, { } f) => $"EV {Eok(f.EnterpriseValue)}억 (순부채 {Eok(f.NetDebt)}억)",
        (ExclusionReason.FinancialIndustry, _) => o.Industry is { Length: > 0 } i ? $"업종코드 {i}" : "이름",
        _ => string.Empty
    };

    private sealed record SummaryText(string Markdown, IReadOnlyList<string> Console);

    private SummaryText Summary(DateOnly from, DateOnly to, List<DayResult> results, int loaded, long bytesUsed, int replacedSurvivors, int survivorsLeft)
    {
        var inv = CultureInfo.InvariantCulture;
        var written = results.Where(r => r.Status == DayStatus.Written).ToList();
        var bad = results.Where(r => r.Status == DayStatus.BadDay).ToList();
        var noPrices = results.Where(r => r.Status == DayStatus.NoPrices).ToList();
        var console = new List<string>
        {
            string.Create(inv, $"만들기: 피드 {written.Count:N0}개, 나쁜 날 {bad.Count:N0}일, 휴장 {results.Count(r => r.Status == DayStatus.Closed):N0}일, 시세 없음 {noPrices.Count:N0}일"),
            string.Create(inv, $"  --feed-history 로 읽은 피드 {loaded:N0}개 (워커와 같은 로더·검증), 읽는 데 든 메모리 약 {bytesUsed / 1_048_576.0:N0}MB")
        };

        var md = new StringBuilder();
        md.AppendLine("# 지난날 마법공식 피드 만들기 (`mf-history build`)");
        md.AppendLine();
        md.AppendLine(results.Any(r => r.Source == MarketDay.SourceKrx)
            ? "> 출처: 금융위원회 주식시세정보·KRX상장종목정보(공공데이터포털, 공공누리 제1유형), 한국거래소 KRX Open API 일별매매정보(받아 둔 원본), 금융감독원 OpenDART. 연구용 PC에만 둡니다."
            : "> 출처: 금융위원회 주식시세정보·KRX상장종목정보(공공데이터포털, 공공누리 제1유형), 금융감독원 OpenDART. 연구용 PC에만 둡니다.");
        md.AppendLine();
        md.AppendLine(inv, $"- 범위: {from:yyyy-MM-dd} ~ {to:yyyy-MM-dd}, `--filing-lag-days {filingLagDays}`, 만들기 {ToolVersion}");
        md.AppendLine(inv, $"- 쓴 피드: {written.Count:N0}. 순위에 든 회사 수: 가장 적은 날 {(written.Count == 0 ? 0 : written.Min(r => r.Ranked)):N0}, 가장 많은 날 {(written.Count == 0 ? 0 : written.Max(r => r.Ranked)):N0}");
        md.AppendLine(inv, $"- `--feed-history`로 읽은 피드: {loaded:N0}개 (`feeds/` 전부, 워커와 같은 로더·검증). 읽는 데 든 메모리 약 {bytesUsed / 1_048_576.0:N0}MB");
        var closedLine = string.Create(inv, $"- 휴장일: {results.Count(r => r.Status == DayStatus.Closed):N0}. 시세 원본이 없는 날: {noPrices.Count:N0}") +
            (noPrices.Count > 0 ? " (" + string.Join(", ", noPrices.Take(20).Select(r => r.Day.ToString("yyyy-MM-dd", inv))) + (noPrices.Count > 20 ? " …" : string.Empty) + ")" : string.Empty);
        md.AppendLine(closedLine);
        var krxWritten = written.Count(r => r.Source == MarketDay.SourceKrx);
        var noKrx = noPrices.Count(r => r.Day < PriceDays.DataGoFrom);
        md.AppendLine(inv, $"- 시세 출처: 쓴 피드 가운데 data.go.kr {written.Count - krxWritten:N0}, KRX 일별매매정보 {krxWritten:N0} (그날의 전 종목, 상장폐지 회사 포함: `sourceDocId` 끝 `-krx`, 생존 편향 표시 없음)");
        if (from < PriceDays.DataGoFrom)
        {
            md.AppendLine(inv, $"- **생존 편향 있음**: {PriceDays.DataGoFrom:yyyy-MM-dd} 앞의 날 가운데 KRX로 채우지 못한 날 {noKrx:N0}일 (시세 없음, 피드 없음), 남은 `{SurvivorsMark}` 피드 {survivorsLeft:N0}개. 이번에 KRX로 다시 만들어 `{SurvivorsMark}` 표시가 떨어진 날 {replacedSurvivors:N0}일");
            console.Add(string.Create(inv, $"  KRX로 만든 피드 {krxWritten:N0}개; {PriceDays.DataGoFrom:yyyy-MM-dd} 앞에서 KRX로 채우지 못한 날 {noKrx:N0}일 (생존 편향 있음)"));
        }

        md.AppendLine();
        md.AppendLine("## 나쁜 날 (피드를 쓰지 않음)");
        md.AppendLine();
        if (bad.Count == 0)
        {
            md.AppendLine("없음.");
        }
        else
        {
            md.AppendLine("| 날 | 까닭 |");
            md.AppendLine("| --- | --- |");
            foreach (var r in bad)
            {
                md.AppendLine(inv, $"| {r.Day:yyyy-MM-dd} | {Cell(r.Reason ?? string.Empty)} |");
            }
        }

        md.AppendLine();
        return new SummaryText(md.ToString(), console);
    }

    private static string Cell(string text) => text.Replace("|", "/", StringComparison.Ordinal).ReplaceLineEndings(" ");
}
