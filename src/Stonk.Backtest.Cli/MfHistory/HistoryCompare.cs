using System.Globalization;
using System.Text;
using System.Text.Json;
using Stonk.Core.Feeds;
using Stonk.Screener.Publishing;

namespace Stonk.Backtest.Cli.MfHistory;

/// <summary>
/// <c>mf-history compare</c> (docs/magic-formula-history.md, 8 and 9 step 7): the server screener's scorecards
/// (<c>magic-formula-YYYY-MM-DD.md</c>, fetched from the Drive's <c>magic-formula/</c> into <c>raw/scorecards/</c>)
/// against the feeds rebuilt for the same days (<c>feeds/D.json</c>). Per day: the overlap of the two top 30s, the
/// Spearman rank correlation over the companies both ranked, each shared company's ROC, EY and market cap difference
/// (%; the scorecard has no more figures), the companies only one top 30 has and why, whether the day is in an
/// earnings season, and how many of the scorecard's companies are foreign. The check (decided): on every recent day
/// outside the earnings seasons, at least 25 of the 30 are the same; the days that fall short go at the very top of
/// <c>reports/mf-history-compare.md</c>. Nothing is called (the scorecards come by rclone before this runs).
/// </summary>
public sealed class HistoryCompare(MfHistoryStore store, int filingLagDays, TextWriter output)
{
    public static readonly string ScorecardFolder = Path.Combine(MfHistoryStore.Raw, "scorecards");

    public const string ScorecardPattern = "magic-formula-*.md";

    public const string ReportPath = "reports/mf-history-compare.md";

    public const int Top = 30;

    /// <summary>The check: at least this many of the two top 30s the same, on every day outside the earnings seasons.</summary>
    public const int MinOverlap = 25;

    /// <summary>The first check is made once this many days outside the seasons can be compared (docs, 8).</summary>
    public const int MinOffSeasonDays = 5;

    public static string DayReportPath(DateOnly day) =>
        Path.Combine(MfHistoryStore.Reports, $"mf-history-compare-{day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}.md");

    // ---- the earnings seasons ----

    /// <summary>
    /// An earnings season: 30 to 50 days after a quarter's end (the quarterly and half-year reports are due 45 days
    /// after it), and 30 to 90 days after December's (the annual report is due 90 days after it). In them the two
    /// lists may stand on different quarters for a few days (docs, 3 point 6), so they count only as numbers.
    /// </summary>
    public static bool InEarningsSeason(DateOnly day)
    {
        foreach (var year in new[] { day.Year - 1, day.Year })
        {
            foreach (var month in new[] { 3, 6, 9, 12 })
            {
                var end = new DateOnly(year, month, DateTime.DaysInMonth(year, month));
                var after = day.DayNumber - end.DayNumber;
                if (after >= 30 && after <= (month == 12 ? 90 : 50))
                {
                    return true;
                }
            }
        }

        return false;
    }

    // ---- the scorecard ----

    public sealed record ScoreRow(int Rank, string Code, string Name, decimal? RocPercent, decimal? EyPercent, decimal? MarketCapEok);

    /// <summary>A scorecard as far as this needs it: the outcome line, and the full ranking (else the top 30).</summary>
    public sealed record Scorecard(DateOnly Day, string Outcome, bool Published, IReadOnlyList<ScoreRow> Ranking);

    /// <summary>The scorecard's file name day, or null for another file.</summary>
    public static DateOnly? ScorecardDay(string fileName)
    {
        const string prefix = "magic-formula-";
        if (!fileName.StartsWith(prefix, StringComparison.Ordinal) || !fileName.EndsWith(".md", StringComparison.Ordinal))
        {
            return null;
        }

        var text = fileName[prefix.Length..^3];
        return DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) ? day : null;
    }

    /// <summary>
    /// Reads the scorecard the server's <see cref="ReportWriter"/> writes. Columns are found by their header, so a
    /// column added later does not break it. The "전체 순위" table is read; without it, the top table.
    /// </summary>
    public static Scorecard ParseScorecard(DateOnly day, string text)
    {
        var lines = text.ReplaceLineEndings("\n").Split('\n');
        var outcome = lines.Select(l => l.Trim())
            .FirstOrDefault(l => l.StartsWith("- 결과:", StringComparison.Ordinal))?["- 결과:".Length..].Trim() ?? string.Empty;

        var start = Array.FindIndex(lines, l => l.Trim() == "## 전체 순위");
        if (start < 0)
        {
            start = Array.FindIndex(lines, l => l.Trim().StartsWith("## 상위", StringComparison.Ordinal));
        }

        var rows = new List<ScoreRow>();
        if (start >= 0)
        {
            Dictionary<string, int>? columns = null;
            for (var i = start + 1; i < lines.Length; i++)
            {
                var line = lines[i].Trim();
                if (line.Length == 0)
                {
                    if (columns is null)
                    {
                        continue;
                    }

                    break;
                }

                if (!line.StartsWith('|'))
                {
                    break;
                }

                var cells = line.Trim('|').Split('|').Select(c => c.Trim()).ToArray();
                if (columns is null)
                {
                    columns = cells.Select((c, n) => (c, n)).GroupBy(x => x.c, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First().n, StringComparer.Ordinal);
                    foreach (var needed in new[] { "순위", "코드" })
                    {
                        if (!columns.ContainsKey(needed))
                        {
                            throw new FormatException($"성적표 {day:yyyy-MM-dd}의 순위 표에 '{needed}' 칸이 없습니다.");
                        }
                    }

                    continue;
                }

                if (cells.All(c => c.Length > 0 && c.Trim(':', '-').Length == 0))
                {
                    continue; // | --- | ---: |
                }

                string? Cell(string name) => columns.TryGetValue(name, out var n) && n < cells.Length ? cells[n] : null;
                if (!int.TryParse(Cell("순위"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var rank) || Cell("코드") is not { Length: > 0 } code)
                {
                    throw new FormatException($"성적표 {day:yyyy-MM-dd}의 순위 표에 읽을 수 없는 줄이 있습니다: {line}");
                }

                rows.Add(new ScoreRow(rank, code, Cell("이름") ?? code, Number(Cell("ROC %")), Number(Cell("EY %")), Number(Cell("시가총액 (억 원)"))));
            }
        }

        return new Scorecard(day, outcome, outcome.StartsWith("피드를 새로 씀", StringComparison.Ordinal), rows);
    }

    private static decimal? Number(string? text)
    {
        text = text?.Replace(",", string.Empty, StringComparison.Ordinal).Trim();
        return decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out var value) ? value : null;
    }

    // ---- Spearman ----

    /// <summary>
    /// Spearman's rank correlation of paired values (both sides' ranks of the same companies, re-ranked among
    /// themselves; equal values share the mean rank). Null under three pairs or when one side does not vary.
    /// </summary>
    public static double? Spearman(IReadOnlyList<(double A, double B)> pairs)
    {
        if (pairs.Count < 3)
        {
            return null;
        }

        var a = Ranks(pairs.Select(p => p.A).ToList());
        var b = Ranks(pairs.Select(p => p.B).ToList());
        var meanA = a.Average();
        var meanB = b.Average();
        double cov = 0, varA = 0, varB = 0;
        for (var i = 0; i < a.Length; i++)
        {
            cov += (a[i] - meanA) * (b[i] - meanB);
            varA += (a[i] - meanA) * (a[i] - meanA);
            varB += (b[i] - meanB) * (b[i] - meanB);
        }

        return varA == 0 || varB == 0 ? null : cov / Math.Sqrt(varA * varB);
    }

    private static double[] Ranks(List<double> values)
    {
        var order = values.Select((v, i) => (v, i)).OrderBy(x => x.v).ToList();
        var ranks = new double[values.Count];
        for (var start = 0; start < order.Count;)
        {
            var end = start;
            while (end + 1 < order.Count && order[end + 1].v == order[start].v)
            {
                end++;
            }

            var mean = (start + end) / 2.0 + 1;
            for (var k = start; k <= end; k++)
            {
                ranks[order[k].i] = mean;
            }

            start = end + 1;
        }

        return ranks;
    }

    // ---- one day ----

    public enum DayStatus
    {
        Compared,
        ServerKeptFeed,
        NoServerRanking,
        NoRebuiltFeed
    }

    public sealed record OneSided(string Code, string Name, int Rank, string Why);

    public sealed record ValueDiff(string Code, string Name, int ServerRank, int OurRank, decimal? ServerRoc, decimal OurRoc, decimal? ServerEy, decimal OurEy, decimal? ServerCapEok, decimal OurCapEok)
    {
        public decimal? RocDiff => Percent(OurRoc, ServerRoc);
        public decimal? EyDiff => Percent(OurEy, ServerEy);
        public decimal? CapDiff => Percent(OurCapEok, ServerCapEok);
    }

    public sealed record DayCompare(
        DateOnly Day,
        DayStatus Status,
        string? Note,
        bool InSeason,
        int ServerRanked,
        int OurRanked,
        int? Overlap,
        double? Spearman,
        int Common,
        IReadOnlyList<OneSided> ServerOnly,
        IReadOnlyList<OneSided> OursOnly,
        IReadOnlyList<ValueDiff> Diffs,
        int? Foreign,
        int? ForeignInTop,
        IReadOnlyList<string> ForeignCodes,
        int? OverlapLagZero)
    {
        public bool CountsForCheck => Status == DayStatus.Compared && !InSeason;

        public bool FallsShort => CountsForCheck && Overlap < MinOverlap;
    }

    private static decimal? Percent(decimal ours, decimal? server) =>
        server is { } s && s != 0 ? Math.Round((ours - s) / Math.Abs(s) * 100m, 2) : null;

    private Dictionary<string, MarketDay>? _summaries;
    private HistoryBuild? _build;
    private HistoryBuild? _buildLagZero;
    private bool _canBuild;
    private bool _loaded;

    private void Load()
    {
        if (_loaded)
        {
            return;
        }

        _loaded = true;
        _summaries = MarketFetch.ReadSummaries(store);
        _canBuild = _summaries is not null
                    && store.Exists(DartCompanies.SymbolMapPath)
                    && Directory.Exists(store.PathOf(Path.Combine(MfHistoryStore.Derived, "filings")));
        if (_canBuild)
        {
            _build = new HistoryBuild(store, filingLagDays, TextWriter.Null);
            _buildLagZero = filingLagDays == 0 ? _build : new HistoryBuild(store, 0, TextWriter.Null);
        }
    }

    private static HistoryBuild.DayResult? TryBuild(HistoryBuild? build, DateOnly day)
    {
        if (build is null)
        {
            return null;
        }

        try
        {
            var result = build.BuildDay(day, null);
            return result.Status is HistoryBuild.DayStatus.Written or HistoryBuild.DayStatus.BadDay ? result : null;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or JsonException or ResearchUsageException)
        {
            return null;
        }
    }

    private MagicFormulaFeed? ReadFeed(DateOnly day)
    {
        var path = store.PathOf(HistoryBuild.FeedPath(day));
        return File.Exists(path) ? JsonSerializer.Deserialize<MagicFormulaFeed>(File.ReadAllBytes(path), FeedPublisher.JsonOptions) : null;
    }

    public DayCompare CompareDay(Scorecard card)
    {
        Load();
        var day = card.Day;
        var season = InEarningsSeason(day);
        DayCompare Skip(DayStatus status, string note, int ours = 0) =>
            new(day, status, note, season, card.Ranking.Count, ours, null, null, 0, [], [], [], null, null, [], null);

        if (!card.Published)
        {
            return Skip(DayStatus.ServerKeptFeed, "서버가 그날 피드를 쓰지 않음: " + (card.Outcome.Length > 0 ? card.Outcome : "결과 줄 없음"));
        }

        if (card.Ranking.Count == 0)
        {
            return Skip(DayStatus.NoServerRanking, "성적표에 순위 표가 없음");
        }

        var feed = ReadFeed(day);
        if (feed is null)
        {
            var why = File.Exists(store.PathOf(HistoryBuild.DayReportPath(day)))
                ? "다시 만든 피드 없음 (그날 보고서가 있으니 나쁜 날: reports/mf-history-" + day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".md)"
                : "다시 만든 피드 없음 (mf-history build 를 그날까지 돌리십시오)";
            return Skip(DayStatus.NoRebuiltFeed, why);
        }

        var server = card.Ranking.GroupBy(r => r.Code, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var ours = feed.Items.GroupBy(i => i.Symbol, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var serverTop = card.Ranking.OrderBy(r => r.Rank).Take(Top).ToList();
        var ourTop = feed.Items.OrderBy(i => i.Rank).Take(Top).ToList();
        var ourTopCodes = ourTop.Select(i => i.Symbol).ToHashSet(StringComparer.Ordinal);
        var serverTopCodes = serverTop.Select(r => r.Code).ToHashSet(StringComparer.Ordinal);
        var overlap = serverTop.Count(r => ourTopCodes.Contains(r.Code));

        var common = card.Ranking.Where(r => ours.ContainsKey(r.Code)).ToList();
        var spearman = Spearman(common.Select(r => ((double)r.Rank, (double)ours[r.Code].Rank)).ToList());

        MarketDay? market = null;
        _summaries?.TryGetValue(day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), out market);
        var rebuilt = TryBuild(_build, day);
        var companies = rebuilt?.Companies.GroupBy(c => c.Code, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

        var serverOnly = serverTop.Where(r => !ourTopCodes.Contains(r.Code))
            .Select(r => new OneSided(r.Code, r.Name, r.Rank, WhyNotOurs(r.Code, ours, market, companies, rebuilt is not null)))
            .ToList();
        var oursOnly = ourTop.Where(i => !serverTopCodes.Contains(i.Symbol))
            .Select(i => new OneSided(i.Symbol, i.Name, i.Rank, WhyNotServers(i.Symbol, server, companies)))
            .ToList();

        var diffs = common
            .Select(r =>
            {
                var o = ours[r.Code];
                return new ValueDiff(r.Code, r.Name, r.Rank, o.Rank, r.RocPercent, o.RocPercent, r.EyPercent, o.EyPercent, r.MarketCapEok, o.MarketCapKrw / 100_000_000m);
            })
            .ToList();

        int? foreign = null, foreignTop = null;
        IReadOnlyList<string> foreignCodes = [];
        if (market is { Closed: false })
        {
            var set = market.BigForeign.ToHashSet(StringComparer.Ordinal);
            foreignCodes = card.Ranking.Where(r => set.Contains(r.Code)).Select(r => r.Code).ToList();
            foreign = foreignCodes.Count;
            foreignTop = serverTop.Count(r => set.Contains(r.Code));
        }

        int? overlapLagZero = null;
        if (season && TryBuild(_buildLagZero, day) is { } lagZero)
        {
            var codes = lagZero.Ranking.Take(Top).Select(r => r.Company.Stock.Code).ToHashSet(StringComparer.Ordinal);
            overlapLagZero = serverTop.Count(r => codes.Contains(r.Code));
        }

        return new DayCompare(day, DayStatus.Compared, null, season, card.Ranking.Count, feed.Items.Count, overlap, spearman, common.Count,
            serverOnly, oursOnly, diffs, foreign, foreignTop, foreignCodes, overlapLagZero);
    }

    private static string WhyNotOurs(
        string code,
        Dictionary<string, MagicFormulaFeedItem> ours,
        MarketDay? market,
        Dictionary<string, HistoryBuild.CompanyView>? companies,
        bool rebuilt)
    {
        if (ours.TryGetValue(code, out var item))
        {
            return string.Create(CultureInfo.InvariantCulture, $"다시 만든 순위 {item.Rank}위");
        }

        if (market is not null)
        {
            if (market.BigForeign.Contains(code, StringComparer.Ordinal))
            {
                return "외국 회사 (다시 만든 목록에 넣지 않음)";
            }

            if (market.BigUnknown.Contains(code, StringComparer.Ordinal))
            {
                return "종류를 모르는 코드 (상장종목정보에 없음, 넣지 않음)";
            }

            if (!market.BigCommons.Contains(code, StringComparer.Ordinal))
            {
                return "그날 data.go.kr에서 5,000억 원 미만이거나 시세 없음";
            }
        }

        if (companies is not null && companies.TryGetValue(code, out var c))
        {
            if (c.Excluded is { } reason)
            {
                var detail = string.IsNullOrEmpty(c.Detail) ? string.Empty : $" ({c.Detail})";
                return $"다시 만든 쪽에서 뺌: {HistoryBuild.ReasonText(reason)}{detail}";
            }

            return "다시 만든 순위에는 있으나 피드에는 없음 (피드가 예전 것: mf-history build 를 다시)";
        }

        return rebuilt ? "다시 만든 판의 대상에 없음" : "까닭 모름 (raw/·derived/가 없어 그날을 다시 만들어 보지 못함)";
    }

    private static string WhyNotServers(string code, Dictionary<string, ScoreRow> server, Dictionary<string, HistoryBuild.CompanyView>? companies)
    {
        if (server.TryGetValue(code, out var row))
        {
            return string.Create(CultureInfo.InvariantCulture, $"서버 순위 {row.Rank}위");
        }

        var ours = companies is not null && companies.TryGetValue(code, out var c) && c.LatestEnd is { } end
            ? string.Create(CultureInfo.InvariantCulture, $"; 다시 만든 쪽 기준 분기 {end:yyyy.MM} {c.FsDiv}, 업종코드 {c.Industry}")
            : string.Empty;
        return "서버 순위에 없음 (서버가 뺐거나 대상이 아님; 성적표는 뺀 회사를 회사마다 적지 않음)" + ours;
    }

    // ---- the run ----

    public int Run(DateOnly? from, DateOnly? to)
    {
        var inv = CultureInfo.InvariantCulture;
        var folder = store.PathOf(ScorecardFolder);
        var cards = Directory.Exists(folder)
            ? Directory.EnumerateFiles(folder, ScorecardPattern)
                .Select(f => (Path: f, Day: ScorecardDay(System.IO.Path.GetFileName(f))))
                .Where(f => f.Day is { } d && (from is null || d >= from) && (to is null || d <= to))
                .OrderBy(f => f.Day)
                .ToList()
            : [];
        if (cards.Count == 0)
        {
            output.WriteLine($"견줄 성적표가 없습니다 ('{folder}'에 magic-formula-YYYY-MM-DD.md). 서버의 성적표 업로드가 켜져 있는지, 받기가 됐는지 보십시오.");
            return BacktestCommandLine.ExitFailed;
        }

        Load();
        var days = new List<DayCompare>();
        foreach (var (path, day) in cards)
        {
            var card = ParseScorecard(day!.Value, File.ReadAllText(path, Encoding.UTF8));
            var result = CompareDay(card);
            days.Add(result);
            store.WriteAtomic(DayReportPath(result.Day), Encoding.UTF8.GetBytes(DayReport(result)));
        }

        var compared = days.Where(d => d.Status == DayStatus.Compared).ToList();
        var counted = days.Where(d => d.CountsForCheck).ToList();
        var short_ = counted.Where(d => d.FallsShort).ToList();
        var verdict = short_.Count > 0 ? Verdict.Short : counted.Count >= MinOffSeasonDays ? Verdict.Passed : Verdict.NotYet;

        store.WriteAtomic(ReportPath, Encoding.UTF8.GetBytes(Summary(days, counted, short_, verdict, from, to)));

        output.WriteLine(string.Create(inv,
            $"견주기: 성적표 {cards.Count:N0}개, 견준 날 {compared.Count:N0} (실적 시즌 밖 {counted.Count:N0}), --filing-lag-days {filingLagDays}"));
        foreach (var d in days)
        {
            output.WriteLine("  " + ConsoleLine(d));
        }

        output.WriteLine(verdict switch
        {
            Verdict.Short => string.Create(inv, $"못 미침: 실적 시즌 밖의 {short_.Count:N0}일이 상위 {Top} 가운데 {MinOverlap}개 미만 ({string.Join(", ", short_.Select(d => d.Day.ToString("yyyy-MM-dd", inv)))}). 계정 표나 규칙을 고친 뒤 다시 견줍니다."),
            Verdict.Passed => string.Create(inv, $"통과: 실적 시즌 밖의 {counted.Count:N0}일 모두 상위 {Top} 가운데 {MinOverlap}개 이상."),
            _ => string.Create(inv, $"아직 판단 못함: 실적 시즌 밖의 견준 날이 {counted.Count:N0}일 (적어도 {MinOffSeasonDays}일). 못 미친 날은 없습니다.")
        });
        var foreignDays = compared.Where(d => d.Foreign is not null).ToList();
        output.WriteLine(foreignDays.Count == 0
            ? "성적표의 외국 회사: 모름 (그날의 시세 요약이 없음)"
            : string.Create(inv, $"성적표의 외국 회사: 견준 날 가운데 {foreignDays.Count(d => d.Foreign > 0):N0}일에 있음, 많은 날 {foreignDays.Max(d => d.Foreign):N0}개 (상위 {Top} 안 {foreignDays.Max(d => d.ForeignInTop):N0}개)"));
        output.WriteLine($"보고서: {store.PathOf(ReportPath)}");
        return verdict == Verdict.Short || compared.Count == 0 ? BacktestCommandLine.ExitFailed : BacktestCommandLine.ExitOk;
    }

    private enum Verdict
    {
        Passed,
        Short,
        NotYet
    }

    private static string ConsoleLine(DayCompare d)
    {
        var inv = CultureInfo.InvariantCulture;
        var key = d.Day.ToString("yyyy-MM-dd", inv);
        if (d.Status != DayStatus.Compared)
        {
            return $"{key}: 견주지 않음 ({d.Note})";
        }

        var line = string.Create(inv, $"{key}: 상위 {Top} 겹침 {d.Overlap}/{Top}, 스피어만 {Rho(d.Spearman)} ({d.Common:N0}개)");
        line += d.InSeason
            ? " [실적 시즌, 기준 밖]" + (d.OverlapLagZero is { } z ? string.Create(inv, $" --filing-lag-days 0 이면 {z}/{Top}") : string.Empty)
            : d.FallsShort ? " [못 미침]" : string.Empty;
        return line;
    }

    private static string Rho(double? rho) => rho is { } r ? r.ToString("0.000", CultureInfo.InvariantCulture) : "-";

    private static string Pct(decimal? value) => value is { } v ? v.ToString("+0.00;-0.00;0.00", CultureInfo.InvariantCulture) : "-";

    private static string Cell(string text) => text.Replace("|", "/", StringComparison.Ordinal).ReplaceLineEndings(" ");

    private static decimal? Median(IEnumerable<decimal?> values)
    {
        var list = values.OfType<decimal>().Select(Math.Abs).Order().ToList();
        if (list.Count == 0)
        {
            return null;
        }

        return list.Count % 2 == 1 ? list[list.Count / 2] : (list[list.Count / 2 - 1] + list[list.Count / 2]) / 2;
    }

    private string Summary(List<DayCompare> days, List<DayCompare> counted, List<DayCompare> short_, Verdict verdict, DateOnly? from, DateOnly? to)
    {
        var inv = CultureInfo.InvariantCulture;
        var md = new StringBuilder();
        md.AppendLine("# 다시 만든 목록과 서버 스크리너의 목록 견주기 (`mf-history compare`)");
        md.AppendLine();

        // The days that fall short come first (decided: at the very top).
        md.AppendLine(inv, $"## 못 미친 날 (실적 시즌 밖, 상위 {Top} 겹침 {MinOverlap}개 미만)");
        md.AppendLine();
        if (short_.Count == 0)
        {
            md.AppendLine("없음.");
        }
        else
        {
            md.AppendLine("| 날 | 겹침 | 스피어만 | 서버에만 (까닭) | 다시 만든 쪽에만 (까닭) |");
            md.AppendLine("| --- | --- | --- | --- | --- |");
            foreach (var d in short_)
            {
                md.AppendLine(inv,
                    $"| {d.Day:yyyy-MM-dd} | {d.Overlap}/{Top} | {Rho(d.Spearman)} | {Cell(string.Join("; ", d.ServerOnly.Select(s => $"{s.Code} {s.Name}: {s.Why}")))} | {Cell(string.Join("; ", d.OursOnly.Select(s => $"{s.Code} {s.Name}: {s.Why}")))} |");
            }
        }

        md.AppendLine();
        md.AppendLine("## 판정");
        md.AppendLine();
        md.AppendLine(verdict switch
        {
            Verdict.Short => string.Create(inv, $"- **못 미침.** 실적 시즌 밖의 견준 {counted.Count:N0}일 가운데 {short_.Count:N0}일이 {MinOverlap}/{Top} 미만입니다. 계정 표나 규칙을 고친 뒤(9의 5단계) 다시 견줍니다."),
            Verdict.Passed => string.Create(inv, $"- **통과.** 실적 시즌 밖의 견준 {counted.Count:N0}일 모두 {MinOverlap}/{Top} 이상입니다."),
            _ => string.Create(inv, $"- **아직 판단 못함.** 실적 시즌 밖의 견준 날이 {counted.Count:N0}일입니다 (첫 확인은 {MinOffSeasonDays}일부터). 못 미친 날은 없습니다.")
        });
        md.AppendLine(inv, $"- 기준 (정함): 실적 시즌 밖의 날마다 두 목록의 상위 {Top}이 {MinOverlap}개 이상 겹침. 실적 시즌(분기 끝 뒤 30~50일, 12월 끝 뒤 30~90일)의 날은 수만 적음");
        md.AppendLine(inv, $"- 범위: {(from is { } f ? f.ToString("yyyy-MM-dd", inv) : "처음")} ~ {(to is { } t ? t.ToString("yyyy-MM-dd", inv) : "끝")}, 다시 만든 쪽의 까닭은 `--filing-lag-days {filingLagDays}`로 그날을 다시 만들어 읽음");
        md.AppendLine("- 서버 성적표에는 ROC, EY, 시가총액만 있어 회사마다의 값 차이는 이 셋입니다 (TTM 영업이익, NWC, 순고정자산, EV는 성적표에 없음).");
        md.AppendLine();

        md.AppendLine("## 성적표의 외국 회사 (다시 만든 목록은 넣지 않음)");
        md.AppendLine();
        var compared = days.Where(d => d.Status == DayStatus.Compared).ToList();
        var known = compared.Where(d => d.Foreign is not null).ToList();
        if (known.Count == 0)
        {
            md.AppendLine("모름: 견준 날의 시세 요약(`derived/market-days.json`)이 없습니다.");
        }
        else
        {
            var codes = known.SelectMany(d => d.ForeignCodes).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
            md.AppendLine(inv, $"- 서버 순위에 외국 회사(그날 상장종목정보의 ISIN이 `KR`이 아닌 5,000억 원 이상 종목)가 있던 날: {known.Count(d => d.Foreign > 0):N0} / {known.Count:N0}일");
            md.AppendLine(inv, $"- 한 날의 가장 많은 수: 순위 전체 {known.Max(d => d.Foreign):N0}, 상위 {Top} 안 {known.Max(d => d.ForeignInTop):N0}");
            md.AppendLine(inv, $"- 종목코드: {(codes.Count == 0 ? "없음" : string.Join(", ", codes))}");
            md.AppendLine(codes.Count == 0
                ? "- 서버 순위에 외국 회사가 없으므로, 다시 만든 목록에서 빼는 지금의 규칙이 서버와 같습니다."
                : "- 서버 순위에 외국 회사가 있으므로, 다시 만든 목록에 외국 회사를 넣을지 정해야 합니다 (6단계에서 남긴 것).");
        }

        md.AppendLine();
        md.AppendLine("## 날마다");
        md.AppendLine();
        md.AppendLine("| 날 | 실적 시즌 | 상위 30 겹침 | 스피어만 (둘 다 든 회사 수) | 서버 순위 / 다시 만든 순위 | 시가총액 차이 중앙값 % | EY 차이 중앙값 % | ROC 차이 중앙값 % | 외국 회사 (상위 30) | `--filing-lag-days 0` 겹침 |");
        md.AppendLine("| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |");
        foreach (var d in compared)
        {
            md.AppendLine(inv,
                $"| {d.Day:yyyy-MM-dd} | {(d.InSeason ? "예" : "아니오")} | {d.Overlap}/{Top}{(d.FallsShort ? " **못 미침**" : string.Empty)} | {Rho(d.Spearman)} ({d.Common:N0}) | {d.ServerRanked:N0} / {d.OurRanked:N0} | {Pct(Median(d.Diffs.Select(x => x.CapDiff)))} | {Pct(Median(d.Diffs.Select(x => x.EyDiff)))} | {Pct(Median(d.Diffs.Select(x => x.RocDiff)))} | {(d.Foreign is { } n ? $"{n} ({d.ForeignInTop})" : "모름")} | {(d.OverlapLagZero is { } z ? $"{z}/{Top}" : "-")} |");
        }

        md.AppendLine();
        md.AppendLine("## 견주지 못한 날");
        md.AppendLine();
        var skipped = days.Where(d => d.Status != DayStatus.Compared).ToList();
        if (skipped.Count == 0)
        {
            md.AppendLine("없음.");
        }
        else
        {
            md.AppendLine("| 날 | 까닭 |");
            md.AppendLine("| --- | --- |");
            foreach (var d in skipped)
            {
                md.AppendLine(inv, $"| {d.Day:yyyy-MM-dd} | {Cell(d.Note ?? string.Empty)} |");
            }
        }

        md.AppendLine();
        md.AppendLine("날마다의 자세한 것: `reports/mf-history-compare-YYYY-MM-DD.md`.");
        return md.ToString();
    }

    private static string DayReport(DayCompare d)
    {
        var inv = CultureInfo.InvariantCulture;
        var md = new StringBuilder();
        md.AppendLine(inv, $"# 견주기 {d.Day:yyyy-MM-dd}: 서버 성적표와 다시 만든 피드");
        md.AppendLine();
        if (d.Status != DayStatus.Compared)
        {
            md.AppendLine(inv, $"- 견주지 않음: {d.Note}");
            return md.ToString();
        }

        md.AppendLine(string.Create(inv, $"- 상위 {Top} 겹침: **{d.Overlap}/{Top}**") + (d.InSeason ? " (실적 시즌: 기준 밖, 수만 적음)" : d.FallsShort ? string.Create(inv, $" (**못 미침**, 기준 {MinOverlap})") : string.Create(inv, $" (기준 {MinOverlap} 이상)")));
        if (d.OverlapLagZero is { } z)
        {
            md.AppendLine(inv, $"- `--filing-lag-days 0`으로 다시 만든 판의 겹침: {z}/{Top} (차이가 기준 분기의 어긋남 때문인지 봄)");
        }

        md.AppendLine(inv, $"- 스피어만 순위 상관 (둘 다 순위에 든 {d.Common:N0}개): {Rho(d.Spearman)}");
        md.AppendLine(inv, $"- 순위에 든 회사: 서버 {d.ServerRanked:N0}, 다시 만든 피드 {d.OurRanked:N0}");
        md.AppendLine(d.Foreign is { } n
            ? string.Create(inv, $"- 성적표의 외국 회사: {n} (상위 {Top} 안 {d.ForeignInTop}){(d.ForeignCodes.Count > 0 ? ": " + string.Join(", ", d.ForeignCodes) : string.Empty)}")
            : "- 성적표의 외국 회사: 모름 (그날의 시세 요약 없음)");
        md.AppendLine(inv, $"- 값 차이 중앙값 (절댓값, %): 시가총액 {Pct(Median(d.Diffs.Select(x => x.CapDiff)))}, EY {Pct(Median(d.Diffs.Select(x => x.EyDiff)))}, ROC {Pct(Median(d.Diffs.Select(x => x.RocDiff)))}. 시가총액이 1% 넘게 다른 회사 {d.Diffs.Count(x => x.CapDiff is { } c && Math.Abs(c) > 1):N0}");
        md.AppendLine();

        md.AppendLine(inv, $"## 서버의 상위 {Top}에만 있는 회사");
        md.AppendLine();
        OneSidedTable(md, d.ServerOnly, "서버 순위");
        md.AppendLine(inv, $"## 다시 만든 상위 {Top}에만 있는 회사");
        md.AppendLine();
        OneSidedTable(md, d.OursOnly, "다시 만든 순위");

        md.AppendLine(inv, $"## 회사마다 값 차이 (어느 한쪽 상위 {Top}에 들고 둘 다 순위에 든 회사, 차이 % = (다시 만든 값 − 서버 값) / 서버 값)");
        md.AppendLine();
        md.AppendLine("| 종목코드 | 이름 | 서버 순위 | 다시 만든 순위 | ROC % 서버 | ROC % 다시 | ROC 차이 % | EY % 서버 | EY % 다시 | EY 차이 % | 시가총액 (억 원) 서버 | 다시 | 차이 % |");
        md.AppendLine("| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |");
        foreach (var x in d.Diffs.Where(x => x.ServerRank <= Top || x.OurRank <= Top).OrderBy(x => x.ServerRank))
        {
            md.AppendLine(inv,
                $"| {x.Code} | {Cell(x.Name)} | {x.ServerRank} | {x.OurRank} | {x.ServerRoc:0.00} | {x.OurRoc:0.00} | {Pct(x.RocDiff)} | {x.ServerEy:0.00} | {x.OurEy:0.00} | {Pct(x.EyDiff)} | {x.ServerCapEok:N0} | {x.OurCapEok:N0} | {Pct(x.CapDiff)} |");
        }

        md.AppendLine();
        return md.ToString();
    }

    private static void OneSidedTable(StringBuilder md, IReadOnlyList<OneSided> rows, string rankLabel)
    {
        if (rows.Count == 0)
        {
            md.AppendLine("없음.");
            md.AppendLine();
            return;
        }

        md.AppendLine(CultureInfo.InvariantCulture, $"| {rankLabel} | 종목코드 | 이름 | 까닭 |");
        md.AppendLine("| --- | --- | --- | --- |");
        foreach (var r in rows)
        {
            md.AppendLine(CultureInfo.InvariantCulture, $"| {r.Rank} | {r.Code} | {Cell(r.Name)} | {Cell(r.Why)} |");
        }

        md.AppendLine();
    }
}
