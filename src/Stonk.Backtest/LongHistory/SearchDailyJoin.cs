using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Stonk.Core.MarketData;
using Stonk.Core.Models;

namespace Stonk.Backtest.LongHistory;

/// <summary>One stretch of a search daily folder: which input its days came from and their daily-bar source.</summary>
/// <param name="Input"><see cref="SearchDailyJoin.InputLong"/> or <see cref="SearchDailyJoin.InputNow"/>.</param>
/// <param name="Source">The daily-bar files' <c>source</c>: <c>krx-daily</c> or <c>data-go-kr</c>.</param>
public sealed record SearchDailySegment(string Input, string Source, DateOnly From, DateOnly To, int Days);

/// <summary>What a search daily folder holds (<c>search-daily.json</c>).</summary>
/// <param name="SeamLast">The last day taken from the long daily folder (2022-11-22).</param>
/// <param name="FactorRows">Rows of <c>factors.csv</c>.</param>
/// <param name="ManualFactorRows">Of those, the rows of the manual factor file (flag <c>manual</c>).</param>
/// <param name="CashDividendRows">Of those, the rows with a cash dividend.</param>
/// <param name="CashDividendFrom">The first ex-dividend day in the table: before it holdings get no dividend.</param>
/// <param name="ListedOn">The day <paramref name="Listed"/> was taken (the last day of the Toss history).</param>
/// <param name="Listed">The symbols listed on that day (the long folder's survivors).</param>
/// <param name="DelistingEvents">Rows of <c>delisted.csv</c> (KIND's list, copied from the long folder), or <c>null</c> without one.</param>
/// <param name="LongDataVersion">The long folder's <see cref="LongDailyMeta.DataVersion"/>.</param>
/// <param name="DataVersion">SHA-256 over this folder's day files, factor table and delisting list.</param>
public sealed record SearchDailyMeta(
    string Format,
    int Version,
    DateOnly From,
    DateOnly To,
    DateOnly SeamLast,
    int Days,
    IReadOnlyList<SearchDailySegment> Segments,
    int FactorRows,
    int ManualFactorRows,
    int CashDividendRows,
    DateOnly? CashDividendFrom,
    DateOnly ListedOn,
    IReadOnlyList<string> Listed,
    int? DelistingEvents,
    string LongDataVersion,
    string DataVersion);

/// <summary>The bars of the days both inputs have (all on or before the seam; the long folder's are kept).</summary>
/// <param name="Same">Symbol-days with the same bar in both.</param>
/// <param name="OtherClose">Symbol-days whose closes differ.</param>
/// <param name="OtherFields">Symbol-days with the same close but another open, high, low or volume.</param>
public sealed record SearchDailyBarOverlap(int Days, long Same, int OtherClose, int OtherFields, int OnlyLong, int OnlyNow);

/// <summary>The factor rows on or before the seam that both tables could have (the long folder's are kept, each once).</summary>
/// <param name="Same">Same symbol and day, same factor and dividend: written once.</param>
/// <param name="ManualKept">The long folder's row is a manual one: it is kept, and today's row of that day (if any) left out.</param>
/// <param name="OnlyLongBeforeNow">Rows only the long folder has because today's table starts later (or KRX's days).</param>
/// <param name="NowOnKrxDays">Today's rows on days the long folder has from KRX: left out.</param>
public sealed record SearchDailyFactorOverlap(int Same, int ManualKept, int OnlyLongBeforeNow, int NowOnKrxDays);

/// <summary>What holds across 2022-11-22/23.</summary>
/// <param name="BothDays">Symbols with a bar on both sides' first and last day.</param>
/// <param name="AfterPause">Symbols whose bars stop before the seam's last day or start after its next day (a halt), with bars on both sides.</param>
/// <param name="Ended">Symbols with no bar after the seam.</param>
/// <param name="Started">Symbols with no bar before it.</param>
/// <param name="FactorRows">Rows after the seam whose previous traded day is on or before it.</param>
/// <param name="FactorCloseSame">Of those, the rows whose previous close is the long folder's close of that day.</param>
/// <param name="FactorCloseUnknown">Of those, the rows whose symbol has no bar on that day.</param>
/// <param name="Gaps">Symbols whose first open after the seam is beyond the day's price limit from (last close × factors).</param>
public sealed record SearchDailySeam(
    int BothDays, int AfterPause, int Ended, int Started, int FactorRows, int FactorCloseSame, int FactorCloseUnknown, IReadOnlyList<FactorReviewRow> Gaps);

/// <summary>What <see cref="SearchDailyJoin.Join"/> found.</summary>
/// <param name="PreviousCloseUnknown">Factor rows of the whole table whose symbol has no bar on the row's previous day.</param>
public sealed record SearchDailyJoinResult(
    SearchDailyMeta Meta, SearchDailyBarOverlap Bars, SearchDailyFactorOverlap Factors, SearchDailySeam Seam, int PreviousCloseUnknown);

/// <summary>
/// <c>stonk-research long-daily join</c> (docs/daily-base-search.md D2, docs/long-history.md 7.3): joins part B of a long
/// daily folder (2010-01-04 ~ 2022-11-22, KRX then data.go.kr, delisted symbols included) and today's daily bars
/// (2022-11-23 on, data.go.kr) into the one folder the daily-bar search reads:
/// <code>
/// &lt;out&gt;/daily/YYYY-MM-DD.csv       the inputs' files byte for byte; the source of a day is in its first line
/// &lt;out&gt;/factors.csv               one table (v2): the long folder's part B rows (manual ones included) to 2022-11-22, today's after
/// &lt;out&gt;/delisted.csv              KIND's list, when the long folder has one
/// &lt;out&gt;/search-daily.json         <see cref="SearchDailyMeta"/>, written last
/// &lt;out&gt;/reports/search-daily.md   counts only
/// &lt;out&gt;/reports/seam-review.csv   codes and days of the gaps at the seam: research PC only
/// </code>
/// Part A (2000–2009) is left out: only the gate reads it. The gate refuses this folder. A day belongs to one input, and
/// so does its factor row, so no factor is applied twice. An input that is short or does not agree with the other stops
/// the join: nothing is left at &lt;out&gt;, and the codes and days are in <c>&lt;out&gt;.problems.csv</c>.
/// The inputs are only read. Same inputs, same bytes.
/// </summary>
public static class SearchDailyJoin
{
    public const string FormatName = "stonk-search-daily";
    public const int FormatVersion = 1;
    public const string MetaFile = "search-daily.json";
    public const string ReportFile = "reports/search-daily.md";
    public const string SeamReviewFile = "reports/seam-review.csv";
    public const string ProblemsSuffix = ".problems.csv";

    public const string InputLong = "long-daily";
    public const string InputNow = "datago-daily";

    /// <summary>The first day: KRX's daily trading files start here. The days before are the gate's alone.</summary>
    public static readonly DateOnly From = new(2010, 1, 4);

    /// <summary>The last day taken from the long daily folder.</summary>
    public static readonly DateOnly SeamLast = new(2022, 11, 22);

    /// <summary>The first day taken from today's daily bars: the trading day after <see cref="SeamLast"/>.</summary>
    public static readonly DateOnly SeamNext = new(2022, 11, 23);

    /// <summary>More calendar days than this between two trading days is a hole (the longest closure since 2010 is 2017-09-29 → 2017-10-10).</summary>
    public const int MaxClosedDays = 11;

    /// <summary>The whole market never goes this many days without a factor or an ex-dividend day: a table that ends earlier than the bars is an old one.</summary>
    public const int MaxDaysAfterLastFactor = 31;

    private const string SeamPart = "seam";

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    /// <summary>Whether <paramref name="folder"/> is a search daily folder (the gate must not read it).</summary>
    public static bool IsSearchFolder(string folder) => File.Exists(Path.Combine(folder, MetaFile));

    public static SearchDailyMeta ReadMeta(string folder)
    {
        var path = Path.Combine(folder, MetaFile);
        if (!File.Exists(path))
        {
            throw new InvalidOperationException($"'{folder}'는 탐색용 일봉 폴더가 아닙니다 ({MetaFile}이 없음. long-daily join으로 만듭니다).");
        }

        var meta = JsonSerializer.Deserialize<SearchDailyMeta>(File.ReadAllBytes(path), JsonOptions);
        return meta is { Format: FormatName, Version: FormatVersion }
            ? meta
            : throw new InvalidOperationException($"{path}는 {FormatName} 판 {FormatVersion} 파일이 아닙니다.");
    }

    /// <param name="longDailyFolder">A folder of <c>long-daily build</c> made with KRX's files and data.go.kr's daily bars and factors.</param>
    /// <param name="nowDaily">data.go.kr's daily bars (<c>mf-history daily-bars</c>' <c>derived/daily</c>); its days up to the seam are only compared.</param>
    /// <param name="nowFactors">Today's factor table with dividends (<c>mf-history adjustments</c>, v2), starting before the seam.</param>
    public static SearchDailyJoinResult Join(string longDailyFolder, string nowDaily, string nowFactors, string outFolder, Action<string>? log = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(longDailyFolder);
        ArgumentException.ThrowIfNullOrWhiteSpace(nowDaily);
        ArgumentException.ThrowIfNullOrWhiteSpace(nowFactors);
        ArgumentException.ThrowIfNullOrWhiteSpace(outFolder);
        log ??= _ => { };
        foreach (var input in new[] { longDailyFolder, nowDaily })
        {
            if (Contains(input, outFolder) || Contains(outFolder, input))
            {
                throw Stop($"--out '{outFolder}'가 입력 폴더 '{input}'와 겹칩니다. 입력 폴더 밖의 새 폴더를 주십시오.");
            }
        }

        var existed = Directory.Exists(outFolder);
        if (existed && Directory.EnumerateFileSystemEntries(outFolder).Any())
        {
            throw Stop($"'{outFolder}'가 비어 있지 않습니다. 새 폴더에만 씁니다.");
        }

        try
        {
            return Write(longDailyFolder, nowDaily, nowFactors, outFolder, log);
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

    private static SearchDailyJoinResult Write(string longDailyFolder, string nowDaily, string nowFactors, string outFolder, Action<string> log)
    {
        var longMeta = LongDailyBuild.ReadMeta(longDailyFolder);
        var longStore = new DailyBarStore(Path.Combine(longDailyFolder, LongDailyBuild.DailyFolder), DailyBarFile.SourceDataGoKr);
        var nowStore = new DailyBarStore(nowDaily, DailyBarFile.SourceDataGoKr);
        var segments = longMeta.SegmentsOrDerived();
        var longDays = longStore.ListDates().Where(d => d >= From).ToList();
        if (longMeta.Boundary != From || longDays.Count == 0 || longDays[0] != From)
        {
            throw Stop($"긴 일봉 폴더의 구간 B가 {From:yyyy-MM-dd}에 시작하지 않습니다 (첫날 {Day(longMeta.Boundary)}). --krx-daily를 주어 long-daily build를 다시 돌리십시오.");
        }

        if (longDays[^1] != SeamLast)
        {
            throw Stop($"긴 일봉 폴더가 {SeamLast:yyyy-MM-dd}에 끝나지 않습니다 (끝날 {longDays[^1]:yyyy-MM-dd}). 공공데이터포털 일봉을 그날까지 주어 long-daily build를 다시 돌리십시오.");
        }

        var nowDays = nowStore.ListDates();
        var newDays = nowDays.Where(d => d > SeamLast).ToList();
        if (newDays.Count == 0 || newDays[0] != SeamNext)
        {
            throw Stop($"공공데이터포털 일봉에 경계 다음 거래일 {SeamNext:yyyy-MM-dd}이 없습니다 ({SeamLast:yyyy-MM-dd} 뒤 첫날 {Day(newDays.Count == 0 ? null : newDays[0])}).");
        }

        var days = longDays.Concat(newDays).ToList();
        for (var i = 1; i < days.Count; i++)
        {
            if (days[i].DayNumber - days[i - 1].DayNumber > MaxClosedDays)
            {
                throw Stop($"{days[i - 1]:yyyy-MM-dd}과 {days[i]:yyyy-MM-dd} 사이에 일봉 파일이 없습니다 ({MaxClosedDays}일보다 긴 휴장은 없습니다). 빠진 날을 받아 다시 만드십시오.");
            }
        }

        // The days data.go.kr gave both inputs: the files must agree, or the two sides of the seam come from different data.
        var dataGoFirst = segments.FirstOrDefault(s => s.Part == "B" && s.Source == DailyBarFile.SourceDataGoKr)?.From;
        var longSet = longDays.ToHashSet();
        var nowSet = nowDays.ToHashSet();
        foreach (var day in nowDays.Where(d => d >= dataGoFirst && d <= SeamLast && !longSet.Contains(d)))
        {
            throw Stop($"공공데이터포털 일봉에는 {day:yyyy-MM-dd}이 있는데 긴 일봉 폴더에는 없습니다. 지금의 일봉으로 long-daily build를 다시 돌리십시오.");
        }

        foreach (var day in longDays.Where(d => d >= dataGoFirst && d >= nowDays[0] && !nowSet.Contains(d)))
        {
            throw Stop($"긴 일봉 폴더에는 {day:yyyy-MM-dd}이 있는데 공공데이터포털 일봉에는 없습니다. mf-history daily-bars로 그날을 다시 만드십시오.");
        }

        var problems = new Problems(outFolder);
        var (table, factorOverlap, longFactorBytes) = JoinFactors(longDailyFolder, nowFactors, dataGoFirst, days, problems);

        // One pass over the days, oldest first: copy, compare the overlap, check each factor row's previous close.
        var dailyFolder = Path.Combine(outFolder, LongDailyBuild.DailyFolder);
        Directory.CreateDirectory(dailyFolder);
        var previousCloses = table.ToLookup(r => r.PreviousDate);
        var krxDays = segments.Where(s => s.Part == "B" && s.Source == LongDailyBuild.SourceKrxDaily).Select(s => (s.From, s.To)).ToList();
        using var longHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var allHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var sources = new List<(DateOnly Date, string Input, string Source)>();
        var lastBefore = new Dictionary<string, (DateOnly Date, decimal Close)>(StringComparer.Ordinal);
        var firstAfter = new Dictionary<string, (DateOnly Date, decimal Open)>(StringComparer.Ordinal);
        long same = 0;
        int overlapDays = 0, otherClose = 0, otherFields = 0, onlyLong = 0, onlyNow = 0;
        int closeUnknown = 0, seamRows = 0, seamSame = 0, seamUnknown = 0;
        foreach (var date in days)
        {
            var isLong = date <= SeamLast;
            var path = (isLong ? longStore : nowStore).GetPath(date);
            var bytes = File.ReadAllBytes(path);
            var content = DailyBarFile.Parse(Utf8NoBom.GetString(bytes), path);
            var expected = isLong && krxDays.Any(s => date >= s.From && date <= s.To) ? LongDailyBuild.SourceKrxDaily : DailyBarFile.SourceDataGoKr;
            if (content.Date != date || content.Source != expected)
            {
                throw Stop($"{path}: 파일에는 date={content.Date:yyyy-MM-dd} source={content.Source}인데 자리는 {date:yyyy-MM-dd} {expected}입니다.");
            }

            if (content.Bars.Count == 0)
            {
                throw Stop($"{path}: 종목이 하나도 없습니다.");
            }

            File.WriteAllBytes(Path.Combine(dailyFolder, Path.GetFileName(path)), bytes);
            allHash.AppendData(bytes);
            sources.Add((date, isLong ? InputLong : InputNow, content.Source));
            if (isLong)
            {
                longHash.AppendData(bytes);
                foreach (var bar in content.Bars)
                {
                    lastBefore[bar.Symbol] = (date, bar.Close);
                }

                if (nowSet.Contains(date))
                {
                    overlapDays++;
                    CompareDay(date, content);
                }
            }
            else
            {
                foreach (var bar in content.Bars)
                {
                    firstAfter.TryAdd(bar.Symbol, (date, bar.Open));
                }
            }

            if (previousCloses.Contains(date))
            {
                var closes = content.Bars.ToDictionary(b => b.Symbol, b => b.Close, StringComparer.Ordinal);
                foreach (var row in previousCloses[date])
                {
                    var crosses = isLong && row.Date > SeamLast;
                    seamRows += crosses ? 1 : 0;
                    if (!closes.TryGetValue(row.Symbol, out var close))
                    {
                        closeUnknown++;
                        seamUnknown += crosses ? 1 : 0;
                    }
                    else if (close == row.PreviousClose)
                    {
                        seamSame += crosses ? 1 : 0;
                    }
                    else
                    {
                        problems.Add("계수 표의 앞 종가가 일봉 종가와 다름", "previous-close", row.Symbol, row.Date);
                    }
                }
            }
        }

        void CompareDay(DateOnly date, DailyBarFileContent kept)
        {
            var now = nowStore.TryRead(date)!.Bars.ToDictionary(b => b.Symbol, StringComparer.Ordinal);
            var strict = date >= dataGoFirst; // on KRX's days the two sources may differ: counted only
            void Differ(string key, string symbol)
            {
                if (strict)
                {
                    problems.Add("겹친 날의 공공데이터포털 일봉이 서로 다름", key, symbol, date);
                }
            }

            foreach (var bar in kept.Bars)
            {
                if (!now.Remove(bar.Symbol, out var other))
                {
                    onlyLong++;
                    Differ("bar-only-long", bar.Symbol);
                }
                else if (other == bar)
                {
                    same++;
                }
                else if (other.Close != bar.Close)
                {
                    otherClose++;
                    Differ("bar-other-close", bar.Symbol);
                }
                else
                {
                    otherFields++;
                    Differ("bar-other-fields", bar.Symbol);
                }
            }

            onlyNow += now.Count;
            foreach (var symbol in now.Keys)
            {
                Differ("bar-only-now", symbol);
            }
        }

        // The long folder must still be what long-daily build wrote.
        var delistedPath = Path.Combine(longDailyFolder, DelistingList.FileName);
        var delistedBytes = File.Exists(delistedPath) ? File.ReadAllBytes(delistedPath) : null;
        if (LongDailyBuild.ComputeDataVersion(longMeta.TossBundleSha256, longHash.GetHashAndReset(), longFactorBytes, delistedBytes) != longMeta.DataVersion)
        {
            throw Stop($"긴 일봉 폴더의 파일이 {LongDailyBuild.MetaFile}의 자료의 판과 다릅니다. 만든 뒤에 파일이 바뀌었거나 빠졌습니다. long-daily build를 다시 돌리십시오.");
        }

        problems.ThrowIfAny();

        // The seam: each symbol's first open after it against its last close before it times the factors in between.
        var priceFactors = table.Where(r => r.HasPriceFactor).ToLookup(r => r.Symbol, StringComparer.Ordinal);
        int bothDays = 0, afterPause = 0;
        var gaps = new List<FactorReviewRow>();
        foreach (var (symbol, after) in firstAfter)
        {
            if (!lastBefore.TryGetValue(symbol, out var before))
            {
                continue;
            }

            if (before.Date == SeamLast && after.Date == SeamNext)
            {
                bothDays++;
            }
            else
            {
                afterPause++;
            }

            var factor = priceFactors[symbol].Where(r => r.Date > before.Date && r.Date <= after.Date).Aggregate(1m, (product, r) => product * r.Factor);
            var ratio = after.Open / (before.Close * factor);
            if (Math.Abs(ratio - 1m) > LongHistoryRules.PriceLimitOn(after.Date) + 0.001m)
            {
                gaps.Add(FactorReview.Row(FactorReview.GapTable, SeamPart, symbol, after.Date, ratio));
            }
        }

        var seam = new SearchDailySeam(
            bothDays, afterPause, lastBefore.Keys.Count(s => !firstAfter.ContainsKey(s)), firstAfter.Keys.Count(s => !lastBefore.ContainsKey(s)),
            seamRows, seamSame, seamUnknown, gaps);

        var factorBytes = PriceAdjustmentFile.ToBytes(table, 2);
        File.WriteAllBytes(Path.Combine(outFolder, LongDailyBuild.FactorsFile), factorBytes);
        allHash.AppendData(SHA256.HashData(factorBytes));
        if (delistedBytes is not null)
        {
            File.WriteAllBytes(Path.Combine(outFolder, DelistingList.FileName), delistedBytes);
            allHash.AppendData(SHA256.HashData(delistedBytes));
        }

        var joined = new List<SearchDailySegment>();
        foreach (var (date, input, source) in sources)
        {
            if (joined.Count > 0 && joined[^1].Input == input && joined[^1].Source == source)
            {
                joined[^1] = joined[^1] with { To = date, Days = joined[^1].Days + 1 };
            }
            else
            {
                joined.Add(new SearchDailySegment(input, source, date, date, 1));
            }
        }

        var dividends = table.Where(r => r.HasCashDividend).ToList();
        var meta = new SearchDailyMeta(
            FormatName, FormatVersion, days[0], days[^1], SeamLast, days.Count, joined, table.Count,
            table.Count(r => r.HasFlag(ManualFactorFile.Flag)), dividends.Count, dividends.Count == 0 ? null : dividends.Min(r => r.Date),
            longMeta.TossThrough, longMeta.Survivors, delistedBytes is null ? null : longMeta.DelistingEvents, longMeta.DataVersion,
            Convert.ToHexString(allHash.GetHashAndReset()).ToLowerInvariant());
        var result = new SearchDailyJoinResult(
            meta, new SearchDailyBarOverlap(overlapDays, same, otherClose, otherFields, onlyLong, onlyNow), factorOverlap, seam, closeUnknown);

        Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(outFolder, ReportFile))!);
        File.WriteAllBytes(Path.Combine(outFolder, SeamReviewFile), new FactorReview([], [], gaps, 0, 0).ToCsv());
        File.WriteAllBytes(Path.Combine(outFolder, ReportFile), Utf8NoBom.GetBytes(Report(result, table, days, sources)));
        File.WriteAllBytes(Path.Combine(outFolder, MetaFile), Utf8NoBom.GetBytes(JsonSerializer.Serialize(meta, JsonOptions) + "\n")); // last: without it the folder is not one
        log($"이음: {days.Count}일 ({days[0]:yyyy-MM-dd} ~ {days[^1]:yyyy-MM-dd}), 계수 {table.Count}행 (manual {meta.ManualFactorRows}, 배당 {meta.CashDividendRows})");
        return result;
    }

    /// <summary>
    /// One factor table: the long folder's rows from <see cref="From"/> to the seam, today's rows after it. A row on or
    /// before the seam is never taken from today's table, so a factor both have is applied once; the two must agree
    /// (a manual row of the long folder stands over today's).
    /// </summary>
    private static (List<PriceAdjustment> Table, SearchDailyFactorOverlap Overlap, byte[] LongBytes) JoinFactors(
        string longDailyFolder, string nowFactors, DateOnly? dataGoFirst, List<DateOnly> days, Problems problems)
    {
        var longPath = Path.Combine(longDailyFolder, LongDailyBuild.FactorsFile);
        var longBytes = File.ReadAllBytes(longPath);
        var kept = PriceAdjustmentFile.Read(longPath).Where(r => r.Date >= From && r.Date <= SeamLast).ToList();
        string? header;
        using (var reader = new StreamReader(nowFactors, Utf8NoBom))
        {
            header = reader.ReadLine()?.TrimEnd('\r');
        }

        if (header == PriceAdjustmentFile.Header)
        {
            throw Stop("--datago-factors가 배당이 없는 v1 계수 표입니다. mf-history dividends 뒤에 mf-history adjustments를 돌려 v2로 만드십시오.");
        }

        var now = PriceAdjustmentFile.Read(nowFactors);
        if (now.Count == 0 || now.Min(r => r.Date) > SeamLast)
        {
            throw Stop($"--datago-factors에 {SeamLast:yyyy-MM-dd}까지의 행이 하나도 없습니다. 경계 뒤에 시작한 표는 {SeamNext:yyyy-MM-dd}의 계수를 모릅니다. mf-history adjustments를 앞 날짜(예: --from 2020-01-02)부터 다시 돌리십시오.");
        }

        var lastRow = now.Max(r => r.Date);
        if (days[^1].DayNumber - lastRow.DayNumber > MaxDaysAfterLastFactor)
        {
            throw Stop($"일봉은 {days[^1]:yyyy-MM-dd}까지인데 계수 표의 마지막 행은 {lastRow:yyyy-MM-dd}입니다. 일봉과 같은 날까지 mf-history adjustments를 다시 돌리십시오.");
        }

        var firstRow = now.Min(r => r.Date);
        var earlier = now.Where(r => r.Date <= SeamLast).ToDictionary(r => (r.Symbol, r.Date));
        int same = 0, manual = 0, before = 0;
        foreach (var row in kept)
        {
            earlier.Remove((row.Symbol, row.Date), out var other);
            if (row.HasFlag(ManualFactorFile.Flag))
            {
                manual++;
                if (other is { HasCashDividend: true })
                {
                    problems.Add("보정 행이 있는 날에 지금 계수 표에는 배당이 있음", "manual-dividend", row.Symbol, row.Date);
                }
            }
            else if (dataGoFirst is null || row.Date < dataGoFirst)
            {
                before++;
            }
            else if (other is null)
            {
                // Today's table may start later than the long folder's: it cannot know a factor whose previous day is before its start.
                if (row.Date <= firstRow || row.PreviousDate < firstRow)
                {
                    before++;
                }
                else
                {
                    problems.Add("같은 기간의 두 계수 표가 다름", "factor-only-long", row.Symbol, row.Date);
                }
            }
            else if ((row.Factor, row.CashDividend, row.DividendFactor, row.PayDate, row.DisclosedDate)
                     == (other.Factor, other.CashDividend, other.DividendFactor, other.PayDate, other.DisclosedDate))
            {
                same++;
            }
            else
            {
                problems.Add("같은 기간의 두 계수 표가 다름", "factor-differs", row.Symbol, row.Date);
            }
        }

        var onKrx = 0;
        foreach (var row in earlier.Values)
        {
            if (dataGoFirst is null || row.Date < dataGoFirst)
            {
                onKrx++;
            }
            else
            {
                problems.Add("같은 기간의 두 계수 표가 다름", "factor-only-now", row.Symbol, row.Date);
            }
        }

        var after = now.Where(r => r.Date > SeamLast).ToList();
        var manualNear = kept.Where(r => r.HasFlag(ManualFactorFile.Flag) && SeamNext.DayNumber - r.Date.DayNumber <= FactorReview.NearDays).ToList();
        foreach (var row in after.Where(r => r.HasPriceFactor && manualNear.Any(m => m.Symbol == r.Symbol
                     && r.Date.DayNumber - m.Date.DayNumber <= FactorReview.NearDays && Math.Abs(r.Factor / m.Factor - 1m) <= LongDailyBuild.SnapTolerance)))
        {
            problems.Add($"경계 앞 보정 행과 같은 비의 계수가 경계 뒤 {FactorReview.NearDays}일 안에 또 있음 (두 번 곱해짐)", "manual-twice", row.Symbol, row.Date);
        }

        var table = kept.Concat(after).ToList();
        var daySet = days.ToHashSet();
        foreach (var row in table.Where(r => !daySet.Contains(r.Date) || !daySet.Contains(r.PreviousDate)))
        {
            problems.Add("계수 표의 날이나 앞 거래일의 일봉 파일이 없음", "day-missing", row.Symbol, row.Date);
        }

        return (table, new SearchDailyFactorOverlap(same, manual, before, onKrx), longBytes);
    }

    private static string Report(
        SearchDailyJoinResult result, List<PriceAdjustment> table, List<DateOnly> days, List<(DateOnly Date, string Input, string Source)> sources)
    {
        var m = result.Meta;
        var b = new StringBuilder();
        b.Append("# 탐색용 일봉 폴더 (long-daily join)\n\n");
        b.Append("docs/daily-base-search.md D2, docs/long-history.md 7.3. 시세 값과 종목코드는 이 보고서에 없다.\n\n");
        b.Append("| 항목 | 값 |\n| --- | --- |\n");
        b.Append($"| 기간 | {Day(m.From)} ~ {Day(m.To)}, {m.Days}일 |\n");
        foreach (var s in m.Segments)
        {
            b.Append($"| {InputName(s.Input)} (`{s.Source}`) | {Day(s.From)} ~ {Day(s.To)}, {s.Days}일 |\n");
        }

        b.Append($"| 계수 표 (v2) | {m.FactorRows}행: {Day(m.SeamLast)}까지 {table.Count(r => r.Date <= SeamLast)}, 그 뒤 {table.Count(r => r.Date > SeamLast)}. 보정 행(`{ManualFactorFile.Flag}`) {m.ManualFactorRows} |\n");
        b.Append($"| 현금 배당 | {m.CashDividendRows}행, 첫 배당락일 {Day(m.CashDividendFrom)}. 그 앞은 **배당 빠짐**(오래 드는 후보에게 불리한 쪽) |\n");
        b.Append($"| 상장폐지 목록 (KIND) | {(m.DelistingEvents is { } events ? $"{events}건" : "없음")} |\n");
        b.Append($"| 지금 상장 목록 | {m.Listed.Count}종목 ({Day(m.ListedOn)} 기준) |\n");
        b.Append($"| 긴 일봉 폴더의 자료의 판 | `{m.LongDataVersion}` |\n");
        b.Append($"| 이 폴더의 자료의 판 | `{m.DataVersion}` |\n\n");
        b.Append("2000~2009년(구간 A)은 넣지 않았다. 관문만 읽는다. 관문은 이 폴더를 거절한다.\n\n");

        var o = result.Bars;
        b.Append("## 두 입력이 겹치는 날의 대조\n\n");
        b.Append($"겹친 날 {o.Days}일. 긴 일봉 폴더의 일봉을 썼다. 공공데이터포털끼리 하나라도 다르면 폴더를 만들지 않으므로, 아래의 다른 수는 KRX 날의 것이다.\n\n");
        b.Append("| 같음 | 종가 다름 | 종가는 같고 다른 값이 다름 | 긴 일봉 폴더에만 | 지금의 일봉에만 |\n| --- | --- | --- | --- | --- |\n");
        b.Append(CultureInfo.InvariantCulture, $"| {o.Same:N0} | {o.OtherClose:N0} | {o.OtherFields:N0} | {o.OnlyLong:N0} | {o.OnlyNow:N0} |\n\n");
        var f = result.Factors;
        b.Append("| 계수: 두 표에 같은 행 (한 번만 씀) | 보정 행 (지금 표보다 먼저) | 긴 일봉 폴더에만 (KRX 날, 지금 표의 시작 앞) | 지금 표의 KRX 날 행 (쓰지 않음) |\n| --- | --- | --- | --- |\n");
        b.Append($"| {f.Same} | {f.ManualKept} | {f.OnlyLongBeforeNow} | {f.NowOnKrxDays} |\n\n");

        var seam = result.Seam;
        b.Append($"## 경계 {Day(SeamLast)} / {Day(SeamNext)}\n\n");
        b.Append("| 항목 | 수 |\n| --- | --- |\n");
        b.Append($"| 두 날 모두 일봉이 있는 종목 | {seam.BothDays} |\n");
        b.Append($"| 거래 정지 등으로 며칠 비고 이어지는 종목 | {seam.AfterPause} |\n");
        b.Append($"| 경계 뒤 일봉이 없는 종목 (경계 앞에 끝남) | {seam.Ended} |\n");
        b.Append($"| 경계 뒤에 처음 나온 종목 | {seam.Started} |\n");
        b.Append($"| 앞 거래일이 경계 앞인 계수 | {seam.FactorRows} |\n");
        b.Append($"| 그 가운데 앞 종가가 긴 일봉 폴더의 종가와 같음 | {seam.FactorCloseSame} |\n");
        b.Append($"| 그 가운데 그날 일봉이 없어 확인 못 함 | {seam.FactorCloseUnknown} |\n");
        b.Append($"| 경계 뒤 첫 시가가 (경계 앞 종가 × 계수)에서 가격제한폭 밖 | {seam.Gaps.Count} ({FactorReview.CountsByClass(seam.Gaps)}) |\n\n");
        b.Append($"가격제한폭 밖이면 계수가 빠졌을 수 있다. 종목과 날은 `{SeamReviewFile}`에만 있다. **그 파일은 연구용 PC에만 두고 이슈에 붙이지 않는다.**\n\n");
        b.Append($"계수 표 전체에서 앞 종가를 일봉과 맞춰 본 행: {table.Count - result.PreviousCloseUnknown}행 모두 같음, 그날 일봉이 없어 확인 못 함 {result.PreviousCloseUnknown}행.\n\n");

        b.Append("## 해마다의 날 수\n\n파일 없는 평일은 공휴일이어야 한다. 다른 해보다 많으면 빠진 날이 있는지 본다.\n\n");
        b.Append("| 해 | 거래일 | KRX | 공공데이터포털 | 파일 없는 평일 | 계수 | 현금 배당 |\n| --- | --- | --- | --- | --- | --- | --- |\n");
        foreach (var year in sources.GroupBy(s => s.Date.Year))
        {
            var start = year.Key == From.Year ? From : new DateOnly(year.Key, 1, 1);
            var end = year.Key == days[^1].Year ? days[^1] : new DateOnly(year.Key, 12, 31);
            var weekdays = Enumerable.Range(start.DayNumber, end.DayNumber - start.DayNumber + 1)
                .Count(n => DateOnly.FromDayNumber(n).DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday));
            var traded = year.Count(s => s.Date.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday));
            var krx = year.Count(s => s.Source == LongDailyBuild.SourceKrxDaily);
            b.Append($"| {year.Key} | {year.Count()} | {krx} | {year.Count() - krx} | {weekdays - traded} | {table.Count(r => r.Date.Year == year.Key && r.HasPriceFactor)} | {table.Count(r => r.Date.Year == year.Key && r.HasCashDividend)} |\n");
        }

        return b.ToString();
    }

    private static string InputName(string input) => input == InputLong ? "긴 일봉 폴더의 구간 B" : "지금의 일봉";

    private static string Day(DateOnly? day) => day is null ? "없음" : day.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static InvalidDataException Stop(string message) => new(message);

    internal static bool Contains(string parent, string child)
    {
        static string Full(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)) + Path.DirectorySeparatorChar;
        return Full(child).StartsWith(Full(parent), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Where the two inputs do not agree: counts for the message, codes and days for a file next to the output folder.</summary>
    private sealed class Problems(string outFolder)
    {
        private readonly List<(string What, string Key, string Symbol, DateOnly Date)> _rows = [];

        public void Add(string what, string key, string symbol, DateOnly date) => _rows.Add((what, key, symbol, date));

        public void ThrowIfAny()
        {
            if (_rows.Count == 0)
            {
                return;
            }

            var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(outFolder)) + ProblemsSuffix;
            var text = new StringBuilder("problem,symbol,date\n");
            foreach (var row in _rows.OrderBy(r => r.Key, StringComparer.Ordinal).ThenBy(r => r.Date).ThenBy(r => r.Symbol, StringComparer.Ordinal))
            {
                text.Append(CultureInfo.InvariantCulture, $"{row.Key},{row.Symbol},{row.Date:yyyy-MM-dd}\n");
            }

            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, Utf8NoBom.GetBytes(text.ToString()));
            throw Stop(
                "두 입력이 맞지 않아 폴더를 만들지 않았습니다. "
                + string.Join("; ", _rows.GroupBy(r => r.What).Select(g => $"{g.Key}: {g.Count()}건 ({string.Join(", ", g.GroupBy(r => r.Key).OrderBy(k => k.Key, StringComparer.Ordinal).Select(k => $"{k.Key} {k.Count()}"))})"))
                + $". 종목과 날은 {path}에 있습니다 (연구용 PC에만). 긴 일봉 폴더를 지금의 일봉과 계수 표로 다시 만든 뒤 돌리십시오.");
        }
    }
}
