using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Stonk.Core.MarketData;
using Stonk.Core.Models;

namespace Stonk.Backtest.LongHistory;

/// <summary>A count under a name (a reason, a year), as the reports list them.</summary>
public sealed record SyntheticCount(string Name, int Count);

/// <summary>The real delisted symbols whose last days are the pattern of the synthetic bars. Counts only.</summary>
/// <param name="From">The first data.go.kr day read.</param>
/// <param name="To">The last data.go.kr day read (never after <see cref="SyntheticDelisted.TemplateTo"/>).</param>
/// <param name="Candidates">Symbols KIND delisted for a failure within the days read.</param>
/// <param name="Used">Of those, the ones that became a template.</param>
/// <param name="Rejected">The others, by why.</param>
/// <param name="FactorsApplied">Base-price factors (splits, merges, capital reductions, rights) taken out of the templates' prices.</param>
/// <param name="VolumesFilled">Template bars without a volume, given the median of the templates.</param>
/// <param name="MedianVolumesOnly">Whether every volume is the median because there are fewer than <see cref="SyntheticDelisted.MinTemplatesForOwnVolume"/> templates.</param>
public sealed record SyntheticTemplates(
    DateOnly From, DateOnly To, int Candidates, int Used, IReadOnlyList<SyntheticCount> Rejected, int FactorsApplied, int VolumesFilled, bool MedianVolumesOnly);

/// <summary>What a synthetic folder holds (<c>synthetic.json</c>). Counts only: codes and days are in the research-PC-only detail file.</summary>
/// <param name="Notice"><see cref="SyntheticDelisted.Notice"/>.</param>
/// <param name="LongDataVersion">The long daily folder it was made for: the gate refuses it next to another one.</param>
/// <param name="Symbols">Synthetic symbols made.</param>
/// <param name="SymbolsByYear">By the year of their delisting.</param>
/// <param name="ListRows">Distinct (code, date) rows of KIND's list delisted within part A.</param>
/// <param name="FailedByReason">Of those, the failures by reason (the ones made and <paramref name="FailedNotMade"/>).</param>
/// <param name="NotFailedByReason">The rows left out because the company did not fail, by reason.</param>
/// <param name="UnknownByReason">The rows left out because the reason does not tell.</param>
/// <param name="FailedNotMade">Failures no bars could be made for, by why.</param>
/// <param name="CutAtStart">Symbols whose first bars would be before part A's first day: those bars are left out.</param>
/// <param name="GapDays">Synthetic bars that open beyond the day's price limit from the last close (the engine waits such a day out).</param>
/// <param name="FailedAfterPartA">Codes KIND delisted for a failure after part A: they may have traded in part A too, and are still missing there.</param>
/// <param name="DataVersion">SHA-256 over the long folder's version, the day files and the delisting list.</param>
public sealed record SyntheticMeta(
    string Format,
    int Version,
    string Notice,
    string Seed,
    string LongDataVersion,
    DateOnly PartAFrom,
    DateOnly PartATo,
    int Symbols,
    IReadOnlyList<SyntheticCount> SymbolsByYear,
    long Bars,
    int Days,
    int ListRows,
    IReadOnlyList<SyntheticCount> FailedByReason,
    IReadOnlyList<SyntheticCount> NotFailedByReason,
    IReadOnlyList<SyntheticCount> UnknownByReason,
    IReadOnlyList<SyntheticCount> FailedNotMade,
    int CutAtStart,
    int GapDays,
    int FailedAfterPartA,
    SyntheticTemplates Templates,
    string DataVersion);

/// <summary>A synthetic folder read and checked, as the gate uses it.</summary>
/// <param name="Bars">The synthetic bars by day.</param>
/// <param name="LastBars">Every synthetic symbol's last bar.</param>
/// <param name="Delistings">Their delistings (KIND's dates).</param>
public sealed record SyntheticData(
    SyntheticMeta Meta,
    IReadOnlyDictionary<DateOnly, IReadOnlyList<DailyBar>> Bars,
    IReadOnlyDictionary<string, DateOnly> LastBars,
    IReadOnlyList<DelistingEvent> Delistings);

/// <summary>
/// <c>stonk-research long-daily synthetic</c> (docs/long-history.md 2.6): made-up daily bars for the companies that failed
/// in part A (2000–2009), which the Toss history does not have. KIND's list gives which codes and when; the shape comes
/// from real symbols that failed since 2020 (data.go.kr's daily bars), moved to the delisting date.
/// <code>
/// &lt;out&gt;/synthetic-daily/YYYY-MM-DD.csv     daily-bar files, source <c>synthetic</c>
/// &lt;out&gt;/delisted.csv                       the synthetic symbols' delistings
/// &lt;out&gt;/synthetic.json                     <see cref="SyntheticMeta"/>, written last
/// &lt;out&gt;/reports/synthetic.md              counts only
/// &lt;out&gt;/reports/synthetic-reasons.csv     every reason text and how it was sorted (no codes)
/// &lt;out&gt;/reports/synthetic-detail.csv      codes, days and templates: research PC only
/// </code>
/// <b>These are not prices anybody traded at.</b> Only the gate reads them, next to the real bars and never mixed into
/// them; everything else refuses the source (<see cref="Refuse"/>). Same inputs, same bytes.
/// </summary>
public static class SyntheticDelisted
{
    public const string FormatName = "stonk-synthetic-delisted";
    public const int FormatVersion = 1;
    public const string MetaFile = "synthetic.json";
    public const string DailyFolder = "synthetic-daily";
    public const string ReportFile = "reports/synthetic.md";
    public const string ReasonsFile = "reports/synthetic-reasons.csv";
    public const string DetailFile = "reports/synthetic-detail.csv";

    /// <summary>The daily-bar files' source of a made-up day (docs/daily-bar-format.md).</summary>
    public const string Source = "synthetic";

    public const string Notice = "가상 자료이며 실제 가격이 아님";

    /// <summary>The fixed seed: a constant, not an option, so nobody can try seeds until the gate passes.</summary>
    public const string Seed = "stonk-synthetic-delisted 1";

    /// <summary>The first day of data.go.kr's daily bars.</summary>
    public static readonly DateOnly TemplateFrom = new(2020, 1, 2);

    /// <summary>The last day a template may use: the day before the search's held-back stretch (docs/daily-base-search.md 2.1) begins.</summary>
    public static readonly DateOnly TemplateTo = new(2025, 12, 30);

    /// <summary>The most bars taken from a template: the longest look-back of a daily block (250) and as many days to trade on.</summary>
    public const int MaxBars = 500;

    /// <summary>A template with fewer bars is not used: no 20-day block would ever buy it before the fall.</summary>
    public const int MinBars = 60;

    /// <summary>With fewer templates than this one symbol's volumes would count too much: every volume is the median.</summary>
    public const int MinTemplatesForOwnVolume = 10;

    private const string NoBars = "마지막 기간의 일봉이 없음";
    private const string BarsGoOn = "폐지일이나 그 뒤에도 일봉이 있음 (이전·재상장)";
    private const string TooShort = "일봉이 60개보다 적음";
    private const string UnexplainedGap = "계수로 풀리지 않는 가격제한폭 밖 갭 (계수가 빠졌을 수 있음)";
    private const string AlreadyThere = "같은 종목코드의 진짜 일봉이나 계수가 긴 일봉 폴더에 있음";
    private const string DelistedAgain = "같은 종목코드가 뒤에 또 폐지됨 (이전·재상장)";
    private const string BeforeStart = "폐지일이 구간 A 첫머리라 일봉을 놓을 날이 없음";

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    /// <summary>One bar of a template: how many trading days before the delisting day, in the prices of the template's last bar.</summary>
    private sealed record TemplateBar(int Before, decimal Open, decimal High, decimal Low, decimal Close, long Volume);

    private sealed record Template(string Symbol, DateOnly Delisted, IReadOnlyList<TemplateBar> Bars);

    /// <summary>Stops when real bars were expected and <paramref name="source"/> says synthetic.</summary>
    public static void Refuse(string source, string where)
    {
        if (source == Source)
        {
            throw new InvalidDataException($"{where}: 가상 일봉(source={Source})이 진짜 일봉 자리에 있습니다. 가상 일봉은 gate --synthetic 으로만 읽습니다.");
        }
    }

    public static SyntheticMeta ReadMeta(string folder)
    {
        var path = Path.Combine(folder, MetaFile);
        if (!File.Exists(path))
        {
            throw new InvalidOperationException($"'{folder}'는 가상 일봉 폴더가 아닙니다 ({MetaFile}이 없음. long-daily synthetic으로 만듭니다).");
        }

        var meta = JsonSerializer.Deserialize<SyntheticMeta>(File.ReadAllBytes(path), JsonOptions);
        return meta is { Format: FormatName, Version: FormatVersion }
            ? meta
            : throw new InvalidOperationException($"{path}는 {FormatName} 판 {FormatVersion} 파일이 아닙니다.");
    }

    /// <summary>
    /// Reads a synthetic folder for the gate on <paramref name="longMeta"/>'s folder and checks that it was made for that
    /// folder, is what was written, and stays within part A.
    /// </summary>
    public static SyntheticData Load(string folder, LongDailyMeta longMeta)
    {
        ArgumentNullException.ThrowIfNull(longMeta);
        var meta = ReadMeta(folder);
        if (meta.LongDataVersion != longMeta.DataVersion)
        {
            throw Stop("가상 일봉 폴더가 다른 긴 일봉 폴더로 만든 것입니다 (자료의 판이 다름). 이 긴 일봉 폴더로 long-daily synthetic을 다시 돌리십시오.");
        }

        var store = new DailyBarStore(Path.Combine(folder, DailyFolder), Source);
        var bars = new Dictionary<DateOnly, IReadOnlyList<DailyBar>>();
        var last = new Dictionary<string, DateOnly>(StringComparer.Ordinal);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var date in store.ListDates())
        {
            if (date < LongHistoryRules.GateFrom || date > LongHistoryRules.GateTo || date >= longMeta.Boundary)
            {
                throw Stop($"가상 일봉이 구간 A 밖의 날({date:yyyy-MM-dd})에 있습니다.");
            }

            hash.AppendData(File.ReadAllBytes(store.GetPath(date)));
            var day = store.TryRead(date)!.Bars;
            bars[date] = day;
            foreach (var bar in day)
            {
                last[bar.Symbol] = date;
            }
        }

        var list = DelistingList.Load(folder) ?? throw Stop($"가상 일봉 폴더에 {DelistingList.FileName}이 없습니다.");
        if (ComputeDataVersion(meta.LongDataVersion, hash.GetHashAndReset(), list.ToBytes()) != meta.DataVersion)
        {
            throw Stop($"가상 일봉 폴더의 파일이 {MetaFile}의 자료의 판과 다릅니다. 만든 뒤에 바뀌었습니다. long-daily synthetic을 다시 돌리십시오.");
        }

        return new SyntheticData(meta, bars, last, list.Events);
    }

    /// <param name="longDailyFolder">The folder of <c>long-daily build</c> the gate reads. Only read.</param>
    /// <param name="kindDelisted">KIND's 상장폐지현황 downloads (one per market), with their reasons.</param>
    /// <param name="dataGoDaily">data.go.kr's daily bars (<c>derived/daily</c>); days after <see cref="TemplateTo"/> are not read.</param>
    /// <param name="dataGoFactors">data.go.kr's factor table.</param>
    public static SyntheticMeta Build(
        string longDailyFolder, IReadOnlyList<string> kindDelisted, string dataGoDaily, string dataGoFactors, string outFolder, Action<string>? log = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(longDailyFolder);
        ArgumentNullException.ThrowIfNull(kindDelisted);
        ArgumentException.ThrowIfNullOrWhiteSpace(dataGoDaily);
        ArgumentException.ThrowIfNullOrWhiteSpace(dataGoFactors);
        ArgumentException.ThrowIfNullOrWhiteSpace(outFolder);
        if (kindDelisted.Count == 0)
        {
            throw Stop("KIND 상장폐지현황 파일이 하나 이상 필요합니다.");
        }

        log ??= _ => { };
        foreach (var input in new[] { longDailyFolder, dataGoDaily })
        {
            if (SearchDailyJoin.Contains(input, outFolder) || SearchDailyJoin.Contains(outFolder, input))
            {
                throw Stop($"--out '{outFolder}'가 입력 폴더 '{input}'와 겹칩니다. 가상 일봉은 진짜 일봉과 다른 폴더에 두어야 합니다.");
            }
        }

        var existed = Directory.Exists(outFolder);
        if (existed && Directory.EnumerateFileSystemEntries(outFolder).Any())
        {
            throw Stop($"'{outFolder}'가 비어 있지 않습니다. 새 폴더에만 씁니다.");
        }

        try
        {
            return Write(longDailyFolder, kindDelisted, dataGoDaily, dataGoFactors, outFolder, log);
        }
        catch
        {
            // Everything in it is this run's: the folder was new or empty.
            if (Directory.Exists(outFolder))
            {
                Directory.Delete(outFolder, recursive: true);
                if (existed)
                {
                    Directory.CreateDirectory(outFolder);
                }
            }

            throw;
        }
    }

    private static SyntheticMeta Write(
        string longDailyFolder, IReadOnlyList<string> kindDelisted, string dataGoDaily, string dataGoFactors, string outFolder, Action<string> log)
    {
        var longMeta = LongDailyBuild.ReadMeta(longDailyFolder);
        var longStore = new DailyBarStore(Path.Combine(longDailyFolder, LongDailyBuild.DailyFolder), DailyBarFile.SourceTossDaily);
        var longDays = longStore.ListDates();
        var partA = longDays.Where(d => d >= LongHistoryRules.GateFrom && d <= LongHistoryRules.GateTo && (longMeta.Boundary is null || d < longMeta.Boundary)).ToArray();
        if (partA.Length == 0)
        {
            throw Stop("긴 일봉 폴더에 구간 A(토스 일봉)의 날이 없습니다. 채울 곳이 없습니다.");
        }

        // KIND's list. A code's last row is when it really left (stonk#135: a code in both markets moved).
        var rows = kindDelisted.SelectMany(file => DelistingList.ReadKindRows(File.ReadAllBytes(file)).Read).DistinctBy(r => (r.Symbol, r.Date)).ToList();
        if (rows.Any(r => r.Reason is null))
        {
            throw Stop("KIND 목록에 '폐지사유' 열이 없습니다. 상장폐지현황에서 받은 파일을 그대로 주십시오.");
        }

        var sorted = rows
            .Select(r => (Row: r, Result: DelistingReasons.Classify(r.Symbol, r.CompanyName, r.Reason!)))
            .OrderBy(x => x.Row.Date).ThenBy(x => x.Row.Symbol, StringComparer.Ordinal).ToList();
        var lastRow = rows.GroupBy(r => r.Symbol, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Max(r => r.Date), StringComparer.Ordinal);

        // Part A ends at the closure before part B (2009-12-30 → 2010-01-04): a delisting on 12-31 traded to 12-30.
        bool InPartA(DateOnly d) => d >= LongHistoryRules.GateFrom && (d <= partA[^1]
            || (longMeta.Boundary is { } b && d < b && d.DayNumber - partA[^1].DayNumber <= SearchDailyJoin.MaxClosedDays));
        var inA = sorted.Where(x => InPartA(x.Row.Date)).ToList();
        var failed = inA.Where(x => x.Result.Outcome == DelistingOutcome.Failed).Select(x => x.Row).ToList();

        var (templates, templateReport, templateRejected) = ReadTemplates(
            sorted.Where(x => x.Result.Outcome == DelistingOutcome.Failed && lastRow[x.Row.Symbol] == x.Row.Date).Select(x => x.Row).ToList(), dataGoDaily, dataGoFactors);
        log($"본: 후보 {templateReport.Candidates}, 쓴 것 {templateReport.Used} ({templateReport.From:yyyy-MM-dd} ~ {templateReport.To:yyyy-MM-dd})");
        if (templates.Count == 0)
        {
            throw Stop($"본으로 쓸 실제 상장폐지 종목이 없습니다 (후보 {templateReport.Candidates}: {Join(templateReport.Rejected)}).");
        }

        // A code with real bars or factors anywhere in the long folder cannot also be a synthetic one.
        var real = longMeta.Survivors.ToHashSet(StringComparer.Ordinal);
        foreach (var date in longDays.Where(d => d >= longMeta.Boundary))
        {
            var path = longStore.GetPath(date);
            var content = DailyBarFile.Read(path);
            Refuse(content.Source, path);
            real.UnionWith(content.Bars.Select(b => b.Symbol));
        }

        var longFactors = Path.Combine(longDailyFolder, LongDailyBuild.FactorsFile);
        if (File.Exists(longFactors))
        {
            real.UnionWith(PriceAdjustmentFile.Read(longFactors).Select(r => r.Symbol));
        }

        var notMade = new List<string>();
        var targets = new List<KindDelistingRow>();
        foreach (var row in failed)
        {
            if (lastRow[row.Symbol] != row.Date)
            {
                notMade.Add(DelistedAgain);
            }
            else if (real.Contains(row.Symbol))
            {
                notMade.Add(AlreadyThere);
            }
            else
            {
                targets.Add(row);
            }
        }

        // Every template once in a seeded order, then every one again in another order: none counts more than one time extra.
        var days = new SortedDictionary<DateOnly, List<DailyBar>>();
        var made = new List<(KindDelistingRow Row, Template Template, int Bars, DateOnly First, DateOnly Last, bool Cut)>();
        var gapDays = 0;
        IReadOnlyList<Template> deck = [];
        for (var i = 0; i < targets.Count; i++)
        {
            if (i % templates.Count == 0)
            {
                var round = i / templates.Count;
                deck = [.. templates.OrderBy(t => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{Seed}|{round}|{t.Symbol}"))), StringComparer.Ordinal)];
            }

            var (row, template) = (targets[i], deck[i % templates.Count]);
            var found = Array.BinarySearch(partA, row.Date);
            var delistingDay = found >= 0 ? found : ~found; // the first trading day on or after the delisting date
            var bars = template.Bars.Where(b => delistingDay - b.Before >= 0).Select(b => ToBar(row.Symbol, partA[delistingDay - b.Before], b)).ToList();
            if (bars.Count == 0)
            {
                notMade.Add(BeforeStart);
                continue;
            }

            for (var k = 0; k < bars.Count; k++)
            {
                (days.TryGetValue(bars[k].Date, out var day) ? day : days[bars[k].Date] = []).Add(bars[k]);
                gapDays += k > 0 && Math.Abs(bars[k].Open / bars[k - 1].Close - 1m) > LongHistoryRules.PriceLimitOn(bars[k].Date) ? 1 : 0;
            }

            made.Add((row, template, bars.Count, bars[0].Date, bars[^1].Date, bars.Count < template.Bars.Count));
        }

        if (made.Count == 0)
        {
            throw Stop($"만들 종목이 없습니다 (구간 A의 폐지 {inA.Count}건, 망해서 폐지된 것 {failed.Count}건).");
        }

        var store = new DailyBarStore(Path.Combine(outFolder, DailyFolder), Source);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var (date, bars) in days)
        {
            store.Write(date, bars);
            hash.AppendData(File.ReadAllBytes(store.GetPath(date)));
        }

        var delisted = new DelistingList(made.Select(m => new DelistingEvent(m.Row.Symbol, m.Row.Date))).ToBytes();
        File.WriteAllBytes(Path.Combine(outFolder, DelistingList.FileName), delisted);
        IReadOnlyList<SyntheticCount> ByReason(DelistingOutcome outcome) => Count(inA.Where(x => x.Result.Outcome == outcome).Select(x => x.Result.Name));
        var meta = new SyntheticMeta(
            FormatName, FormatVersion, Notice, Seed, longMeta.DataVersion, partA[0], partA[^1], made.Count,
            [.. made.GroupBy(m => m.Row.Date.Year).OrderBy(g => g.Key).Select(g => new SyntheticCount(g.Key.ToString(CultureInfo.InvariantCulture), g.Count()))],
            days.Values.Sum(d => (long)d.Count), days.Count, inA.Count,
            ByReason(DelistingOutcome.Failed), ByReason(DelistingOutcome.NotFailed), ByReason(DelistingOutcome.Unknown), Count(notMade),
            made.Count(m => m.Cut), gapDays,
            sorted.Where(x => x.Result.Outcome == DelistingOutcome.Failed && x.Row.Date > partA[^1] && !InPartA(x.Row.Date))
                .Select(x => x.Row.Symbol).Distinct(StringComparer.Ordinal).Count(),
            templateReport, ComputeDataVersion(longMeta.DataVersion, hash.GetHashAndReset(), delisted));

        Directory.CreateDirectory(Path.Combine(outFolder, "reports"));
        File.WriteAllBytes(Path.Combine(outFolder, ReportFile), Utf8NoBom.GetBytes(Report(meta)));
        var reasons = new StringBuilder("outcome,name,rows,reason\n");
        foreach (var g in inA.GroupBy(x => (x.Result.Outcome, x.Result.Name, Reason: string.Join(' ', x.Row.Reason!.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))))
                     .OrderBy(g => g.Key.Outcome).ThenByDescending(g => g.Count()).ThenBy(g => g.Key.Name, StringComparer.Ordinal).ThenBy(g => g.Key.Reason, StringComparer.Ordinal))
        {
            reasons.Append(CultureInfo.InvariantCulture, $"{g.Key.Outcome},{Quote(g.Key.Name)},{g.Count()},{Quote(g.Key.Reason)}\n");
        }

        File.WriteAllBytes(Path.Combine(outFolder, ReasonsFile), Utf8NoBom.GetBytes(reasons.ToString()));
        var detail = new StringBuilder("kind,symbol,delisted,template,template_delisted,bars,first,last,note\n");
        foreach (var m in made)
        {
            detail.Append(CultureInfo.InvariantCulture, $"synthetic,{m.Row.Symbol},{m.Row.Date:yyyy-MM-dd},{m.Template.Symbol},{m.Template.Delisted:yyyy-MM-dd},{m.Bars},{m.First:yyyy-MM-dd},{m.Last:yyyy-MM-dd},{(m.Cut ? "cut-at-start" : string.Empty)}\n");
        }

        foreach (var (row, why) in templateRejected)
        {
            detail.Append(CultureInfo.InvariantCulture, $"template-rejected,{row.Symbol},{row.Date:yyyy-MM-dd},,,,,,{Quote(why)}\n");
        }

        File.WriteAllBytes(Path.Combine(outFolder, DetailFile), Utf8NoBom.GetBytes(detail.ToString()));
        File.WriteAllBytes(Path.Combine(outFolder, MetaFile), Utf8NoBom.GetBytes(JsonSerializer.Serialize(meta, JsonOptions) + "\n"));
        return meta;
    }

    /// <summary>
    /// The last bars of the real failures, as shapes: each bar's trading days before the delisting day (so halts stay
    /// where they were) and its prices in the terms of the last bar, every split, merge, reduction and rights issue in
    /// between taken out. A volume moves the other way, so the money traded stays.
    /// </summary>
    private static (IReadOnlyList<Template> Templates, SyntheticTemplates Report, IReadOnlyList<(KindDelistingRow Row, string Why)> Rejected) ReadTemplates(
        IReadOnlyList<KindDelistingRow> failed, string dataGoDaily, string dataGoFactors)
    {
        var store = new DailyBarStore(dataGoDaily, DailyBarFile.SourceDataGoKr);
        var days = store.ListDates().Where(d => d >= TemplateFrom && d <= TemplateTo).ToArray();
        if (days.Length == 0)
        {
            throw Stop($"공공데이터포털 일봉에 {TemplateFrom:yyyy-MM-dd} ~ {TemplateTo:yyyy-MM-dd}의 날이 없습니다. 본을 만들 수 없습니다.");
        }

        var table = PriceAdjustmentFile.Read(dataGoFactors);
        if (table.Count == 0
            || table.Min(r => r.Date).DayNumber - days[0].DayNumber > SearchDailyJoin.MaxDaysAfterLastFactor
            || days[^1].DayNumber - table.Max(r => r.Date).DayNumber > SearchDailyJoin.MaxDaysAfterLastFactor)
        {
            throw Stop("공공데이터포털 계수 표가 일봉의 기간을 덮지 않습니다. 분할·병합·감자가 가짜 등락으로 옮겨질 수 있습니다. mf-history adjustments를 일봉과 같은 기간으로 다시 돌리십시오.");
        }

        var candidates = failed.Where(r => r.Date > days[0] && r.Date <= days[^1]).OrderBy(r => r.Symbol, StringComparer.Ordinal).ToList();
        var wanted = candidates.ToDictionary(r => r.Symbol, _ => new List<(int Day, DailyBar Bar)>(), StringComparer.Ordinal);
        for (var i = 0; i < days.Length; i++)
        {
            foreach (var bar in store.TryRead(days[i])!.Bars) // the store refuses any source but data-go-kr
            {
                if (wanted.TryGetValue(bar.Symbol, out var list))
                {
                    list.Add((i, bar));
                }
            }
        }

        var factors = table.Where(r => r.HasPriceFactor && wanted.ContainsKey(r.Symbol)).ToLookup(r => r.Symbol, StringComparer.Ordinal);
        var templates = new List<Template>();
        var rejected = new List<(KindDelistingRow, string)>();
        var applied = 0;
        foreach (var row in candidates)
        {
            var bars = wanted[row.Symbol];
            if (bars.Count == 0)
            {
                rejected.Add((row, NoBars));
                continue;
            }

            if (bars[^1].Bar.Date >= row.Date)
            {
                rejected.Add((row, BarsGoOn));
                continue;
            }

            if (bars.Count < MinBars)
            {
                rejected.Add((row, TooShort));
                continue;
            }

            var found = Array.BinarySearch(days, row.Date);
            var delistingDay = found >= 0 ? found : ~found;
            bars = bars.TakeLast(MaxBars).ToList();
            var shape = new TemplateBar[bars.Count];
            var scale = 1m;
            var used = 0;
            var gap = false;
            for (var i = bars.Count - 1; i >= 0; i--)
            {
                var (day, bar) = bars[i];
                shape[i] = new TemplateBar(
                    delistingDay - day, bar.Open * scale, bar.High * scale, bar.Low * scale, bar.Close * scale,
                    (long)Math.Round(bar.Volume / scale, MidpointRounding.AwayFromZero));
                if (i == 0)
                {
                    break;
                }

                // A factor may be dated on a day without a bar (a halt): take every one since the bar before.
                var before = bars[i - 1].Bar;
                var factor = 1m;
                foreach (var f in factors[row.Symbol].Where(f => f.Date > before.Date && f.Date <= bar.Date))
                {
                    factor *= f.Factor;
                    used++;
                }

                // Outside 정리매매 (no price limit) such a move is a missing factor, not a fall to copy.
                var basePrice = before.Close * factor;
                var limit = LongHistoryRules.PriceLimitOn(bar.Date) + 0.001m;
                gap |= bars[^1].Bar.Date.DayNumber - bar.Date.DayNumber > FactorReview.LastDays
                       && (Math.Abs(bar.Open / basePrice - 1m) > limit || Math.Abs(bar.Close / basePrice - 1m) > limit);
                scale *= factor;
            }

            if (gap)
            {
                rejected.Add((row, UnexplainedGap));
                continue;
            }

            applied += used;
            templates.Add(new Template(row.Symbol, row.Date, shape));
        }

        var medianOnly = templates.Count is > 0 and < MinTemplatesForOwnVolume;
        var (filled, filledCount) = FillVolumes(templates, medianOnly);
        return (filled,
            new SyntheticTemplates(days[0], days[^1], candidates.Count, filled.Count, Count(rejected.Select(r => r.Item2)), applied, filledCount, medianOnly),
            rejected);
    }

    /// <summary>A missing volume becomes the median of the templates at the same number of bars from the end, or of all their bars.</summary>
    private static (IReadOnlyList<Template> Templates, int Filled) FillVolumes(IReadOnlyList<Template> templates, bool medianOnly)
    {
        var missing = templates.Sum(t => t.Bars.Count(b => b.Volume == 0));
        if (templates.Count == 0 || (missing == 0 && !medianOnly))
        {
            return (templates, 0);
        }

        static long? Median(IEnumerable<long> volumes)
        {
            var known = volumes.Where(v => v > 0).Order().ToList();
            return known.Count == 0 ? null : known[(known.Count - 1) / 2];
        }

        var overall = Median(templates.SelectMany(t => t.Bars).Select(b => b.Volume)) ?? throw Stop("본의 일봉에 거래량이 하나도 없습니다.");
        var byPosition = Enumerable.Range(1, templates.Max(t => t.Bars.Count))
            .Select(p => Median(templates.Where(t => t.Bars.Count >= p).Select(t => t.Bars[^p].Volume)) ?? overall).ToList();
        return ([.. templates.Select(t => t with
        {
            Bars = [.. t.Bars.Select((b, i) => medianOnly || b.Volume == 0 ? b with { Volume = byPosition[t.Bars.Count - 1 - i] } : b)]
        })], missing);
    }

    private static DailyBar ToBar(string symbol, DateOnly date, TemplateBar b) =>
        new(symbol, date, ToTick(b.Open), ToTick(b.High), ToTick(b.Low), ToTick(b.Close), b.Volume);

    /// <summary>The nearest price on today's tick table (the gate's cost model uses the same one), never below one won. Keeps the order of prices.</summary>
    private static decimal ToTick(decimal price)
    {
        if (price <= 1m)
        {
            return 1m;
        }

        var (down, up) = (KrxTickSize.AlignDown(price), KrxTickSize.AlignUp(price));
        return price - down < up - price ? down : up;
    }

    private static string ComputeDataVersion(string longVersion, byte[] days, byte[] delisted) =>
        Convert.ToHexStringLower(SHA256.HashData([.. Encoding.ASCII.GetBytes(longVersion), .. days, .. SHA256.HashData(delisted)]));

    private static IReadOnlyList<SyntheticCount> Count(IEnumerable<string> names) =>
        [.. names.GroupBy(n => n, StringComparer.Ordinal).Select(g => new SyntheticCount(g.Key, g.Count())).OrderByDescending(c => c.Count).ThenBy(c => c.Name, StringComparer.Ordinal)];

    public static string Join(IReadOnlyList<SyntheticCount> counts)
    {
        ArgumentNullException.ThrowIfNull(counts);
        return counts.Count == 0 ? "없음" : string.Join(", ", counts.Select(c => $"{c.Name} {c.Count}"));
    }

    private static string Quote(string text) => $"\"{text.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";

    private static InvalidDataException Stop(string message) => new(message);

    /// <summary>The counts as a table, for this folder's report and the gate's.</summary>
    internal static void AppendCounts(StringBuilder b, SyntheticMeta m)
    {
        b.Append("| 항목 | 수 |\n| --- | --- |\n");
        b.Append($"| 만든 가상 종목 | {m.Symbols} (일봉 {m.Bars:N0}개) |\n");
        b.Append($"| 폐지된 해마다 | {Join(m.SymbolsByYear)} |\n");
        b.Append($"| 구간 A({m.PartAFrom:yyyy-MM-dd} ~ {m.PartATo:yyyy-MM-dd})의 폐지 기록 | {m.ListRows} |\n");
        b.Append($"| 망해서 폐지된 것 | {m.FailedByReason.Sum(c => c.Count)}: {Join(m.FailedByReason)} |\n");
        b.Append($"| 뺀 것: 망한 것이 아님 | {m.NotFailedByReason.Sum(c => c.Count)}: {Join(m.NotFailedByReason)} |\n");
        b.Append($"| 뺀 것: 사유만으로 모름 | {m.UnknownByReason.Sum(c => c.Count)}: {Join(m.UnknownByReason)} |\n");
        b.Append($"| 망했지만 만들지 못한 것 | {m.FailedNotMade.Sum(c => c.Count)}: {Join(m.FailedNotMade)} |\n");
        b.Append($"| 구간 A 첫날에서 앞이 잘린 종목 | {m.CutAtStart} |\n");
        b.Append($"| 시가가 그날 가격제한폭 밖인 가상 일봉 | {m.GapDays} |\n");
        b.Append($"| 구간 A 뒤에 망해서 폐지된 종목 (구간 A 때 상장돼 있었어도 여전히 없음) | {m.FailedAfterPartA} |\n");
        var t = m.Templates;
        b.Append($"| 본 (실제 상장폐지 종목, {t.From:yyyy-MM-dd} ~ {t.To:yyyy-MM-dd}) | 쓴 것 {t.Used} / 후보 {t.Candidates}. 뺀 까닭: {Join(t.Rejected)} |\n");
        b.Append($"| 본에서 걷어 낸 분할·병합·감자·권리락 계수 | {t.FactorsApplied} |\n");
        b.Append($"| 거래량 | {(t.MedianVolumesOnly ? $"본이 {MinTemplatesForOwnVolume}개보다 적어 모두 본들의 중간값" : $"본의 거래량. 비어 있어 중간값으로 채운 본 일봉 {t.VolumesFilled}")} |\n\n");
    }

    private static string Report(SyntheticMeta m)
    {
        var b = new StringBuilder();
        b.Append("# 가상 상장폐지 종목 (long-daily synthetic)\n\n");
        b.Append($"**{Notice}.** docs/long-history.md 2.6. 관문이 구간 A를 한 번 더 잴 때만 쓴다. 이 보고서에는 수만 있다.\n\n");
        AppendCounts(b, m);
        b.Append($"자료의 판 `{m.DataVersion}`, 긴 일봉 폴더의 판 `{m.LongDataVersion}`, 씨앗 `{m.Seed}`.\n\n");
        b.Append($"사유 글마다의 분류와 수는 `{ReasonsFile}`에, 종목코드·날·본은 `{DetailFile}`에 있다. **`{DetailFile}`은 연구용 PC에만 두고 이슈에 붙이지 않는다.**\n");
        return b.ToString();
    }
}
