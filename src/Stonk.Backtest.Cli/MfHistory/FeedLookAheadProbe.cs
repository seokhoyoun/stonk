using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Stonk.Backtest.Cli.MfHistory;

/// <summary>
/// The look-ahead probe (docs/magic-formula-history.md, 8): the feed of day D is built twice, once from every file
/// in the folder and once from a copy in which everything D could not have known is taken away or changed into
/// nonsense: periods whose values were filed after D − lag are dropped or scrambled (amounts, consolidated or
/// separate, their dates pushed later still), report lines filed after D − lag are dropped, the price days after D
/// are dropped or replaced by scrambled ones, and the day summaries after D are changed. The two feeds, and the two
/// day reports, must be the same to the byte; when they are not, the build read something it must not.
/// </summary>
public static class FeedLookAheadProbe
{
    /// <summary>The scrambled price days written after D (the days further on are simply not there).</summary>
    public const int ScrambledDaysAfter = 14;

    /// <summary>The price days before D copied as they are (the build reads D's and the summary of the day before).</summary>
    public const int CopiedDaysBefore = 14;

    public sealed record Result(HistoryBuild.DayResult Full, HistoryBuild.DayResult Cut, string? Difference)
    {
        public bool Same => Difference is null;
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    /// <summary>
    /// Builds <paramref name="day"/> from <paramref name="store"/> and from a cut copy made in <paramref name="scratch"/>
    /// (an empty folder, left for the caller to remove). <paramref name="cutLagDays"/> is the rule the copy is cut by;
    /// it is the build's own unless a test wants to show the probe catching a build that looks a day ahead.
    /// </summary>
    public static Result Run(MfHistoryStore store, MfHistoryStore scratch, DateOnly day, int filingLagDays, int? cutLagDays = null)
    {
        var cutLag = cutLagDays ?? filingLagDays;
        Cut(store, scratch, day, cutLag);

        var full = new HistoryBuild(store, filingLagDays, TextWriter.Null);
        var cut = new HistoryBuild(scratch, filingLagDays, TextWriter.Null);
        var a = full.BuildDay(day, full.PreviousFeedCount(day));
        var b = cut.BuildDay(day, cut.PreviousFeedCount(day));
        return new Result(a, b, Compare(a, b));
    }

    private static string? Compare(HistoryBuild.DayResult a, HistoryBuild.DayResult b)
    {
        if (a.Status != b.Status)
        {
            return $"결과가 다름: 모든 자료로 {a.Status}, 자른 자료로 {b.Status}";
        }

        if (!(a.Feed ?? []).AsSpan().SequenceEqual(b.Feed ?? []))
        {
            return "피드가 다름: " + FirstDifference(Encoding.UTF8.GetString(a.Feed ?? []), Encoding.UTF8.GetString(b.Feed ?? []));
        }

        return a.Report == b.Report ? null : "보고서가 다름: " + FirstDifference(a.Report ?? string.Empty, b.Report ?? string.Empty);
    }

    private static string FirstDifference(string a, string b)
    {
        var la = a.Split('\n');
        var lb = b.Split('\n');
        for (var i = 0; i < Math.Max(la.Length, lb.Length); i++)
        {
            var x = i < la.Length ? la[i].TrimEnd() : "(없음)";
            var y = i < lb.Length ? lb[i].TrimEnd() : "(없음)";
            if (x != y)
            {
                return string.Create(CultureInfo.InvariantCulture, $"{i + 1}째 줄 '{x}' / '{y}'");
            }
        }

        return "줄은 같고 바이트가 다름";
    }

    // ---- the cut copy ----

    private static void Cut(MfHistoryStore store, MfHistoryStore scratch, DateOnly day, int lag)
    {
        Copy(store, scratch, DartCompanies.SymbolMapPath);

        // Today's industry codes and fiscal months: one value, the design accepts it (docs, 3 point 7).
        var companies = store.PathOf(Path.Combine(MfHistoryStore.Raw, "dart", "company"));
        if (Directory.Exists(companies))
        {
            foreach (var file in Directory.EnumerateFiles(companies, "*.json.gz"))
            {
                Copy(store, scratch, Path.Combine(MfHistoryStore.Raw, "dart", "company", Path.GetFileName(file)));
            }
        }

        // Naver's industries of the day they were fetched: also one value today (the financial exclusion).
        var naver = store.PathOf(HistoryBuild.NaverFolder);
        if (Directory.Exists(naver))
        {
            foreach (var file in Directory.EnumerateFiles(naver, "industries-*.json"))
            {
                Copy(store, scratch, Path.Combine(HistoryBuild.NaverFolder, Path.GetFileName(file)));
            }
        }

        var filings = store.PathOf(Path.Combine(MfHistoryStore.Derived, "filings"));
        if (Directory.Exists(filings))
        {
            foreach (var file in Directory.EnumerateFiles(filings, "*.json").Order(StringComparer.Ordinal))
            {
                var company = JsonSerializer.Deserialize<DartFilings.CompanyFilings>(File.ReadAllBytes(file), JsonOptions)!;
                var cut = company with { Periods = CutPeriods(company.Periods, day, lag) };
                scratch.WriteAtomic(DartFilings.FilingsPath(company.CorpCode), JsonSerializer.SerializeToUtf8Bytes(cut, JsonOptions));
            }
        }

        // Day summaries: the days after D turned upside down.
        // data.go.kr's and KRX's merged (the build reads them so); written back as data.go.kr's file, each day keeping its source.
        var summaries = PriceDays.ReadSummaries(store) ?? [];
        var cutSummaries = new SortedDictionary<string, MarketDay>(StringComparer.Ordinal);
        foreach (var (key, summary) in summaries)
        {
            var d = DateOnly.ParseExact(key, "yyyy-MM-dd", CultureInfo.InvariantCulture);
            cutSummaries[key] = d <= day
                ? summary
                : new MarketDay
                {
                    Closed = !summary.Closed,
                    KospiRows = summary.KospiRows * 3 + 7,
                    KosdaqRows = 1,
                    BigCommons = ["999990"],
                    RawBytes = 1,
                    Source = summary.Source
                };
        }

        scratch.WriteAtomic(MarketFetch.SummaryPath, JsonSerializer.SerializeToUtf8Bytes(cutSummaries, JsonOptions));

        // Prices: the days before D as they are, D itself, nonsense for the days after (data.go.kr's and KRX's files).
        foreach (var api in DataGoApi.All)
        {
            foreach (var pathOf in new Func<DateOnly, string>[] { api.RawPath, d => PriceDays.KrxPath(api, d) })
            {
                for (var d = day.AddDays(-CopiedDaysBefore); d <= day; d = d.AddDays(1))
                {
                    if (store.Exists(pathOf(d)))
                    {
                        Copy(store, scratch, pathOf(d));
                    }
                }

                if (store.Exists(pathOf(day)))
                {
                    var scrambled = Scramble(store.ReadGzip(pathOf(day)));
                    for (var d = day.AddDays(1); d <= day.AddDays(ScrambledDaysAfter); d = d.AddDays(1))
                    {
                        scratch.WriteGzipAtomic(pathOf(d), scrambled);
                    }
                }
            }
        }

        // The newest feed before D (the build compares its count with the day's).
        var feeds = store.PathOf(MfHistoryStore.Feeds);
        if (Directory.Exists(feeds))
        {
            var before = Directory.EnumerateFiles(feeds, "*.json")
                .Where(f => string.CompareOrdinal(Path.GetFileNameWithoutExtension(f), day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)) < 0)
                .Order(StringComparer.Ordinal)
                .LastOrDefault();
            if (before is not null)
            {
                Copy(store, scratch, Path.Combine(MfHistoryStore.Feeds, Path.GetFileName(before)));
            }
        }
    }

    /// <summary>
    /// A company's periods as D saw them, plus nonsense: a period whose values D could not know is kept with scrambled
    /// amounts and its dates pushed later, or, when none of its reports was filed by D − lag either, dropped (every
    /// other one); a quarter D could not know is scrambled; report lines filed after D − lag are dropped.
    /// </summary>
    public static List<DartFilings.FilingPeriod> CutPeriods(IReadOnlyList<DartFilings.FilingPeriod> periods, DateOnly day, int lag)
    {
        bool Known(DateOnly? filed) => filed is { } f && PointInTime.InFeedOf(f, day, lag);

        var result = new List<DartFilings.FilingPeriod>();
        var unknown = 0;
        foreach (var p in periods)
        {
            var reports = p.Reports.Where(r => PointInTime.InFeedOf(r.Filed, day, lag)).ToList();
            if (!Known(p.ValuesFiled))
            {
                // A period with a report filed by D − lag was public that day (its existence and dates, not its
                // values: P3), so it stays; only a period nobody had filed yet may vanish.
                if (reports.Count == 0 && unknown++ % 2 == 0)
                {
                    continue;
                }

                result.Add(p with
                {
                    Reports = reports,
                    FsDiv = p.FsDiv == "CFS" ? "OFS" : "CFS",
                    ValuesFiled = p.ValuesFiled?.AddDays(30),
                    QuarterKnownFrom = p.QuarterKnownFrom?.AddDays(30),
                    BalanceSheetSplit = !(p.BalanceSheetSplit ?? false),
                    Balance = Nonsense(p.Balance),
                    Income = Nonsense(p.Income),
                    Cumulative = Nonsense(p.Cumulative),
                    Quarter = Nonsense(p.Quarter) ?? new SortedDictionary<string, decimal>(StringComparer.Ordinal) { ["OperatingIncome"] = 9_999_999_999m }
                });
                continue;
            }

            result.Add((p.Quarter is null && p.QuarterKnownFrom is null) || Known(p.QuarterKnownFrom)
                ? p with { Reports = reports }
                : p with
                {
                    Reports = reports,
                    QuarterKnownFrom = p.QuarterKnownFrom?.AddDays(30),
                    Quarter = Nonsense(p.Quarter) ?? new SortedDictionary<string, decimal>(StringComparer.Ordinal) { ["OperatingIncome"] = 7_777_777_777m }
                });
        }

        return result;
    }

    private static SortedDictionary<string, decimal>? Nonsense(SortedDictionary<string, decimal>? amounts) =>
        amounts is null
            ? null
            : new SortedDictionary<string, decimal>(amounts.ToDictionary(kv => kv.Key, kv => -3m * kv.Value + 123_456_789m), StringComparer.Ordinal);

    /// <summary>A data.go.kr answer with every price, cap, change and share count turned into nonsense.</summary>
    private static byte[] Scramble(byte[] body)
    {
        var root = JsonNode.Parse(body)!;
        if (root["response"]?["body"]?["items"]?["item"] is JsonArray items)
        {
            var i = 0;
            foreach (var item in items.OfType<JsonObject>())
            {
                foreach (var field in new[] { "clpr", "mrktTotAmt", "fltRt", "lstgStCnt" })
                {
                    if (item[field] is not null)
                    {
                        item[field] = (i % 3 == 0 ? "1" : (7_000_000_000_000L + i).ToString(CultureInfo.InvariantCulture));
                    }
                }

                if (item["itmsNm"] is not null)
                {
                    item["itmsNm"] = "엉뚱한스팩" + i.ToString(CultureInfo.InvariantCulture);
                }

                i++;
            }
        }

        return Encoding.UTF8.GetBytes(root.ToJsonString());
    }

    private static void Copy(MfHistoryStore from, MfHistoryStore to, string relative)
    {
        if (from.Exists(relative))
        {
            to.WriteAtomic(relative, File.ReadAllBytes(from.PathOf(relative)));
        }
    }
}
