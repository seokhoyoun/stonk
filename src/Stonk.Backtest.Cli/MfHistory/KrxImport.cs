using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Stonk.Backtest.Cli.MfHistory;

/// <summary>
/// <c>mf-history fetch --krx</c> (docs/magic-formula-history.md, "KRX 일별매매정보"): reads the KRX Open API daily
/// trading files the operations team keeps on the research PC (stonk#120: 2010–2019, 유가증권 <c>stk_bydd_trd</c> and
/// 코스닥 <c>ksq_bydd_trd</c>) and writes every weekday of the range, both markets together, in data.go.kr's shape
/// into <c>derived/krx/</c>, with the day summaries in <c>derived/krx-days.json</c>. Nothing is called; the folder
/// is only read. data.go.kr stays first from <see cref="PriceDays.DataGoFrom"/> (and on any day it has rows); a day
/// both have is compared and the differences go into <c>reports/krx-import.md</c>, with the counts stonk#120 asks
/// for: days, closed days, shares per market, codes missing on the last day (delisted ones are in), blank and zero
/// <c>MKTCAP</c>/<c>LIST_SHRS</c>, and codes not tied to a DART company.
/// </summary>
public sealed class KrxImport(MfHistoryStore store, string folder, TextWriter output)
{
    public const string ReportPath = "reports/krx-import.md";

    /// <summary>The range the operations team fetched (stonk#120).</summary>
    public static readonly DateOnly DefaultFrom = new(2010, 1, 1);

    public static readonly DateOnly DefaultTo = new(2019, 12, 31);

    private sealed class MarketCounts
    {
        public int Files;
        public int Missing;
        public int Unreadable;
        public int ClosedFiles;
        public long Rows;
        public int SkippedRows;
        public int CapBlank;
        public int CapZero;
        public int SharesBlank;
        public int SharesZero;
        public int CloseBlank;
        public int CloseZero;
        public int Foreign;
        public readonly List<(DateOnly Day, int Rows)> PerDay = [];
        public readonly HashSet<string> Codes = new(StringComparer.Ordinal);
        public readonly SortedSet<string> OuterKeys = new(StringComparer.Ordinal);
        public readonly SortedSet<string> Fields = new(StringComparer.Ordinal);
        public readonly List<string> UnreadableFiles = [];
    }

    private sealed record Overlap(DateOnly Day, int OnlyKrx, int OnlyDataGo, int Both, int CloseDiff, int CapDiff, int SharesDiff);

    public int Run(DateOnly from, DateOnly to)
    {
        var inv = CultureInfo.InvariantCulture;
        if (!Directory.Exists(folder))
        {
            throw new ResearchUsageException("KRX 일별매매정보 폴더가 없습니다. 설정의 \"mfHistoryKrxDaily\" 나 --krx-dir 를 확인하십시오.");
        }

        if (KrxMarket.All.All(m => !Directory.Exists(Path.Combine(folder, m.Service))))
        {
            throw new ResearchUsageException(
                $"KRX 일별매매정보 폴더에 {string.Join(", ", KrxMarket.All.Select(m => m.Service))} 폴더가 없습니다 (<폴더>/<서비스>/YYYYMMDD.json).");
        }

        var weekdays = Weekdays(from, to).ToList();
        output.WriteLine(string.Create(inv, $"KRX 일별매매정보 읽기: {from:yyyy-MM-dd} ~ {to:yyyy-MM-dd}, 평일 {weekdays.Count:N0}일 (부르는 곳 없음)."));

        var counts = KrxMarket.All.ToDictionary(m => m, _ => new MarketCounts());
        var summaries = PriceDays.ReadKrxSummaries(store) ?? [];
        foreach (var key in summaries.Keys.Where(k => Day(k) >= from && Day(k) <= to).ToList())
        {
            summaries.Remove(key);
        }

        var dataGo = MarketFetch.ReadSummaries(store) ?? [];
        var overlaps = new List<Overlap>();
        var trading = new List<DateOnly>();
        var closed = new List<DateOnly>();
        var oneSided = new List<(DateOnly Day, string Note)>();
        var notImported = new List<DateOnly>();
        var big = new SortedSet<string>(StringComparer.Ordinal);
        var bigFirst = new Dictionary<string, DateOnly>(StringComparer.Ordinal);
        var bigLast = new Dictionary<string, DateOnly>(StringComparer.Ordinal);
        var codesOnLast = new HashSet<string>(StringComparer.Ordinal);
        var allCodes = new Dictionary<string, KrxMarket>(StringComparer.Ordinal);
        var commonCodes = new HashSet<string>(StringComparer.Ordinal);

        foreach (var day in weekdays)
        {
            var rows = new List<(KrxMarket Market, KrxRow Row)>();
            var dayFailed = false;
            var perMarket = new Dictionary<KrxMarket, int>();
            foreach (var market in KrxMarket.All)
            {
                var c = counts[market];
                var file = market.FileOf(folder, day);
                if (!File.Exists(file))
                {
                    c.Missing++;
                    dayFailed = true;
                    continue;
                }

                c.Files++;
                KrxFile read;
                try
                {
                    read = KrxDailyFile.Read(File.ReadAllBytes(file));
                }
                catch (JsonException)
                {
                    c.Unreadable++;
                    c.UnreadableFiles.Add($"{market.Service}/{day:yyyyMMdd}.json");
                    dayFailed = true;
                    continue;
                }

                if (read.OuterKey is { } outer)
                {
                    c.OuterKeys.Add(outer);
                }

                c.Fields.UnionWith(read.Fields);
                c.SkippedRows += read.Skipped;
                perMarket[market] = read.Rows.Count;
                if (read.Rows.Count == 0)
                {
                    c.ClosedFiles++;
                    continue;
                }

                c.PerDay.Add((day, read.Rows.Count));
                foreach (var row in read.Rows)
                {
                    c.Rows++;
                    c.Codes.Add(row.Code);
                    allCodes.TryAdd(row.Code, market);
                    if (row.Code[5] == '0' && !row.Foreign)
                    {
                        commonCodes.Add(row.Code);
                    }

                    if (row.Foreign)
                    {
                        c.Foreign++;
                    }

                    (c.CapBlank, c.CapZero) = Tally(row.MarketCap, c.CapBlank, c.CapZero);
                    (c.SharesBlank, c.SharesZero) = Tally(row.ListedShares, c.SharesBlank, c.SharesZero);
                    (c.CloseBlank, c.CloseZero) = Tally(row.Close, c.CloseBlank, c.CloseZero);
                    rows.Add((market, row));
                }
            }

            if (dayFailed)
            {
                notImported.Add(day);
                continue;
            }

            var key = Key(day);
            if (rows.Count == 0)
            {
                closed.Add(day);
                summaries[key] = new MarketDay { Closed = true, Source = MarketDay.SourceKrx };
                continue;
            }

            if (perMarket.Values.Any(n => n == 0))
            {
                oneSided.Add((day, string.Join(", ", perMarket.Select(kv => string.Create(inv, $"{kv.Key.Market} {kv.Value:N0}")))));
            }

            trading.Add(day);
            var (prices, listed) = KrxDailyFile.ToDataGo(day, rows);
            store.WriteGzipAtomic(PriceDays.KrxPath(DataGoApi.StockPrice, day), prices);
            store.WriteGzipAtomic(PriceDays.KrxPath(DataGoApi.ListedInfo, day), listed);
            var summary = MarketDay.Read(prices, listed);
            summaries[key] = new MarketDay
            {
                Source = MarketDay.SourceKrx,
                KospiRows = summary.KospiRows,
                KosdaqRows = summary.KosdaqRows,
                ListedRows = summary.ListedRows,
                NotListed = summary.NotListed,
                BigCommons = summary.BigCommons,
                BigForeign = summary.BigForeign,
                BigUnknown = summary.BigUnknown,
                RawBytes = prices.Length + listed.Length
            };
            foreach (var code in summary.BigCommons)
            {
                big.Add(code);
                bigFirst.TryAdd(code, day);
                bigLast[code] = day;
            }

            codesOnLast = rows.Select(r => r.Row.Code).ToHashSet(StringComparer.Ordinal);

            // A day data.go.kr has too: compare share by share.
            if (dataGo.TryGetValue(key, out var d) && !d.Closed && store.Exists(DataGoApi.StockPrice.RawPath(day)))
            {
                overlaps.Add(Compare(day, rows, store.ReadGzip(DataGoApi.StockPrice.RawPath(day))));
            }
        }

        PriceDays.WriteKrxSummaries(store, summaries);

        var lastDay = trading.Count > 0 ? trading[^1] : (DateOnly?)null;
        var goneByMarket = KrxMarket.All.ToDictionary(m => m, m => counts[m].Codes.Count(c => !codesOnLast.Contains(c)));
        var goneCommons = commonCodes.Count(c => !codesOnLast.Contains(c));
        var goneBig = big.Count(c => !codesOnLast.Contains(c));

        // Against data.go.kr's newest trading day (today's listing, as stonk#120 point 3 asks).
        var newestDataGo = dataGo.Where(kv => !kv.Value.Closed).Select(kv => Day(kv.Key)).DefaultIfEmpty().Max();
        int? notListedToday = null;
        if (newestDataGo != default && store.Exists(DataGoApi.StockPrice.RawPath(newestDataGo)))
        {
            var today = MarketDay.PricedCodes(store.ReadGzip(DataGoApi.StockPrice.RawPath(newestDataGo)));
            notListedToday = allCodes.Keys.Count(c => !today.Contains(c));
        }

        var links = Links(big, bigFirst, bigLast);
        var dartStock = DartStockCodes();

        var markdown = Report(from, to, weekdays.Count, trading, closed, notImported, oneSided, counts, goneByMarket, goneCommons, goneBig,
            big.Count, lastDay, newestDataGo, notListedToday, commonCodes, links, dartStock, overlaps);
        store.WriteAtomic(ReportPath, Encoding.UTF8.GetBytes(markdown));

        output.WriteLine(string.Create(inv,
            $"  거래일 {trading.Count:N0}, 휴장일 {closed.Count:N0}, 넣지 못한 날 {notImported.Count:N0} (파일 없음·못 읽음), 한 시장만 빈 날 {oneSided.Count:N0}"));
        foreach (var m in KrxMarket.All)
        {
            var c = counts[m];
            output.WriteLine(string.Create(inv,
                $"  {m.Market}: 파일 {c.Files:N0} (빈 것 {c.ClosedFiles:N0}, 없음 {c.Missing:N0}, 못 읽음 {c.Unreadable:N0}), 종목 {c.Codes.Count:N0}, 마지막 날에 없는 종목 {goneByMarket[m]:N0}, MKTCAP 빈칸/0 {c.CapBlank:N0}/{c.CapZero:N0}, LIST_SHRS 빈칸/0 {c.SharesBlank:N0}/{c.SharesZero:N0}"));
        }

        output.WriteLine(string.Create(inv,
            $"  U (5,000억 원 이상 보통주): {big.Count:N0}, 그 가운데 마지막 날에 없는 회사 {goneBig:N0}; DART에 잇지 못함 {links.Unlinked:N0}, 아직 잇기 전 {links.NotYet:N0}"));
        if (overlaps.Count > 0)
        {
            output.WriteLine(string.Create(inv, $"  data.go.kr와 겹친 날 {overlaps.Count:N0}일 (data.go.kr를 씀). 차이는 보고서에."));
        }

        output.WriteLine($"보고서: {store.PathOf(ReportPath)}");
        if (links.NotYet > 0)
        {
            output.WriteLine("다음: 'mf-history fetch --dart-companies' 가 이 날들의 U도 DART에 잇습니다. 그다음 fetch --dart-old, filings, build.");
        }

        if (trading.Count == 0)
        {
            output.WriteLine("넣은 거래일이 없습니다. 폴더와 날짜 범위, 보고서의 칸 이름을 보십시오.");
            return BacktestCommandLine.ExitFailed;
        }

        return notImported.Count > 0 ? BacktestCommandLine.ExitFailed : BacktestCommandLine.ExitOk;
    }

    private static (int Blank, int Zero) Tally(long? value, int blank, int zero) =>
        value switch
        {
            null => (blank + 1, zero),
            0 => (blank, zero + 1),
            _ => (blank, zero)
        };

    private static Overlap Compare(DateOnly day, List<(KrxMarket Market, KrxRow Row)> krx, byte[] dataGoPrices)
    {
        var theirs = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        foreach (var r in DataGoRows.Read(dataGoPrices))
        {
            if (r.GetValueOrDefault("mrktCtg")?.Trim() is "KOSPI" or "KOSDAQ")
            {
                theirs.TryAdd(MarketDay.Normalize(r.GetValueOrDefault("srtnCd")), r);
            }
        }

        var ours = krx.Select(x => x.Row).GroupBy(r => r.Code, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        int both = 0, close = 0, cap = 0, shares = 0;
        foreach (var (code, row) in ours)
        {
            if (!theirs.TryGetValue(code, out var t))
            {
                continue;
            }

            both++;
            close += Differs(row.Close, t.GetValueOrDefault("clpr")) ? 1 : 0;
            cap += Differs(row.MarketCap, t.GetValueOrDefault("mrktTotAmt")) ? 1 : 0;
            shares += Differs(row.ListedShares, t.GetValueOrDefault("lstgStCnt")) ? 1 : 0;
        }

        return new Overlap(day, ours.Keys.Count(c => !theirs.ContainsKey(c)), theirs.Keys.Count(c => !ours.ContainsKey(c)), both, close, cap, shares);
    }

    private static bool Differs(long? ours, string? theirs)
    {
        var t = KrxDailyFile.Number(theirs);
        return (ours, t) switch
        {
            (null, null) => false,
            ({ } a, { } b) => a != (long)Math.Round(b),
            _ => true
        };
    }

    private sealed record LinkCounts(bool HasMap, int Linked, int Unlinked, int NotYet);

    /// <summary>U's codes against <c>state/symbol-map.json</c>: tied for a listing covering its days, tied to none, or not looked at yet.</summary>
    private LinkCounts Links(SortedSet<string> big, Dictionary<string, DateOnly> first, Dictionary<string, DateOnly> last)
    {
        if (!store.Exists(DartCompanies.SymbolMapPath))
        {
            return new LinkCounts(false, 0, 0, big.Count);
        }

        using var map = JsonDocument.Parse(File.ReadAllBytes(store.PathOf(DartCompanies.SymbolMapPath)));
        var entries = map.RootElement.GetProperty("entries").EnumerateArray()
            .Select(e => (
                Code: e.GetProperty("code").GetString() ?? string.Empty,
                First: Date(e, "firstDay") ?? DateOnly.MinValue,
                Last: Date(e, "lastDay") ?? DateOnly.MaxValue,
                Corp: e.TryGetProperty("corpCode", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null))
            .ToLookup(e => e.Code, StringComparer.Ordinal);
        int linked = 0, unlinked = 0, notYet = 0;
        foreach (var code in big)
        {
            var mine = entries[code].Where(e => e.First <= last[code] && first[code] <= e.Last).ToList();
            if (mine.Count == 0)
            {
                notYet++;
            }
            else if (mine.Any(e => e.Corp is not null))
            {
                linked++;
            }
            else
            {
                unlinked++;
            }
        }

        return new LinkCounts(true, linked, unlinked, notYet);
    }

    private static DateOnly? Date(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
        && DateOnly.TryParseExact(v.GetString(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)
            ? d
            : null;

    /// <summary>The share codes of DART's newest company list kept by <c>fetch --dart-companies</c>, or null.</summary>
    private HashSet<string>? DartStockCodes()
    {
        var folder = store.PathOf(Path.Combine(MfHistoryStore.Raw, "dart", "corpCode"));
        var newest = Directory.Exists(folder)
            ? Directory.EnumerateFiles(folder, "*.zip").Where(f => !AtomicFile.IsTemporary(f)).Order(StringComparer.Ordinal).LastOrDefault()
            : null;
        if (newest is null)
        {
            return null;
        }

        try
        {
            return DartCompanies.ParseCorpCodes(File.ReadAllBytes(newest))
                .Where(c => c.StockCode.Length > 0)
                .Select(c => c.StockCode)
                .ToHashSet(StringComparer.Ordinal);
        }
        catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or System.Xml.XmlException)
        {
            return null;
        }
    }

    private string Report(
        DateOnly from,
        DateOnly to,
        int weekdayCount,
        List<DateOnly> trading,
        List<DateOnly> closed,
        List<DateOnly> notImported,
        List<(DateOnly Day, string Note)> oneSided,
        Dictionary<KrxMarket, MarketCounts> counts,
        Dictionary<KrxMarket, int> goneByMarket,
        int goneCommons,
        int goneBig,
        int bigCount,
        DateOnly? lastDay,
        DateOnly newestDataGo,
        int? notListedToday,
        HashSet<string> commonCodes,
        LinkCounts links,
        HashSet<string>? dartStock,
        List<Overlap> overlaps)
    {
        var inv = CultureInfo.InvariantCulture;
        var md = new StringBuilder();
        md.AppendLine("# KRX 일별매매정보 넣기 보고서 (`mf-history fetch --krx`)");
        md.AppendLine();
        md.AppendLine("> 출처: 한국거래소 KRX Open API 유가증권·코스닥 일별매매정보 (연구용 PC에 받아 둔 원본, stonk#120). 이 파일과 `derived/krx/`는 연구용 PC에만 둡니다. 시세 값은 적지 않고 수만 적습니다.");
        md.AppendLine();
        md.AppendLine(inv, $"- 범위: {from:yyyy-MM-dd} ~ {to:yyyy-MM-dd}, 평일 {weekdayCount:N0}일");
        md.AppendLine(inv, $"- 넣은 날: 거래일 {trading.Count:N0}, 휴장일(두 시장 다 빈 결과) {closed.Count:N0}. 넣지 못한 날 (한 시장이라도 파일이 없거나 못 읽음) {notImported.Count:N0}");
        if (lastDay is { } last)
        {
            md.AppendLine(inv, $"- 첫 거래일 {trading[0]:yyyy-MM-dd}, 마지막 거래일 {last:yyyy-MM-dd}");
        }

        md.AppendLine(inv, $"- 시세를 쓰는 차례: data.go.kr가 {PriceDays.DataGoFrom:yyyy-MM-dd}부터, 또 그 앞이라도 행이 있는 날에는 먼저입니다. 나머지 날을 KRX로 채웁니다.");
        md.AppendLine();

        md.AppendLine("## 시장별");
        md.AppendLine();
        md.AppendLine("| | " + string.Join(" | ", KrxMarket.All.Select(m => $"{m.Market} (`{m.Service}`)")) + " |");
        md.AppendLine("| --- |" + string.Concat(KrxMarket.All.Select(_ => " --- |")));
        void Line(string label, Func<MarketCounts, KrxMarket, string> value) =>
            md.AppendLine($"| {label} | " + string.Join(" | ", KrxMarket.All.Select(m => value(counts[m], m))) + " |");
        Line("파일", (c, _) => c.Files.ToString("N0", inv));
        Line("빈 결과 파일 (휴장일)", (c, _) => c.ClosedFiles.ToString("N0", inv));
        Line("없는 파일 (평일인데)", (c, _) => c.Missing.ToString("N0", inv));
        Line("못 읽은 파일", (c, _) => c.Unreadable.ToString("N0", inv));
        Line("종목 수 (범위 안 한 번이라도)", (c, _) => c.Codes.Count.ToString("N0", inv));
        Line("거래일 하루 종목 수: 평균", (c, _) => c.PerDay.Count == 0 ? "-" : c.PerDay.Average(x => x.Rows).ToString("N0", inv));
        Line("가장 적은 날", (c, _) => c.PerDay.Count == 0 ? "-" : Fewest(c, inv));
        Line("가장 많은 날", (c, _) => c.PerDay.Count == 0 ? "-" : Most(c, inv));
        Line("마지막 날에 없는 종목 (그사이 상장폐지 등)", (_, m) => goneByMarket[m].ToString("N0", inv));
        Line("행 수", (c, _) => c.Rows.ToString("N0", inv));
        Line("`MKTCAP` 빈칸 / 0", (c, _) => string.Create(inv, $"{c.CapBlank:N0} / {c.CapZero:N0}"));
        Line("`LIST_SHRS` 빈칸 / 0", (c, _) => string.Create(inv, $"{c.SharesBlank:N0} / {c.SharesZero:N0}"));
        Line("`TDD_CLSPRC` 빈칸 / 0", (c, _) => string.Create(inv, $"{c.CloseBlank:N0} / {c.CloseZero:N0}"));
        Line("외국 회사 행 (ISIN이 `KR`가 아니거나, ISIN이 없으면 코드가 9로 시작)", (c, _) => c.Foreign.ToString("N0", inv));
        Line("종목코드를 읽지 못해 뺀 행", (c, _) => c.SkippedRows.ToString("N0", inv));
        Line("바깥 키", (c, _) => c.OuterKeys.Count == 0 ? "-" : string.Join(", ", c.OuterKeys.Select(k => $"`{k}`")));
        md.AppendLine();
        md.AppendLine("칸 이름 (값은 적지 않음):");
        md.AppendLine();
        foreach (var m in KrxMarket.All)
        {
            md.AppendLine($"- {m.Market}: " + (counts[m].Fields.Count == 0 ? "-" : string.Join(", ", counts[m].Fields.Select(f => $"`{f}`"))));
        }

        md.AppendLine();
        md.AppendLine("## 상장폐지 회사가 들어 있는지");
        md.AppendLine();
        md.AppendLine("범위 안에 시세가 있었지만 마지막 거래일에는 없는 종목입니다. 0이면 지난날에도 그날 살아 있는 종목만 준다는 뜻이라 살펴볼 것입니다.");
        md.AppendLine();
        md.AppendLine("| | 수 |");
        md.AppendLine("| --- | --- |");
        md.AppendLine(inv, $"| 마지막 거래일에 없는 종목 (두 시장) | {goneByMarket.Values.Sum():N0} |");
        md.AppendLine(inv, $"| 그 가운데 보통주 (코드가 0으로 끝나는 한국 회사) | {goneCommons:N0} / {commonCodes.Count:N0} |");
        md.AppendLine(inv, $"| U (어느 거래일에라도 보통주 시가총액 5,000억 원 이상) | {bigCount:N0} |");
        md.AppendLine(inv, $"| U 가운데 마지막 거래일에 없는 회사 | {goneBig:N0} |");
        if (notListedToday is { } n)
        {
            md.AppendLine(inv, $"| data.go.kr의 가장 새 거래일({newestDataGo:yyyy-MM-dd}) 시세에 없는 종목 (범위 안 한 번이라도 있던 것) | {n:N0} |");
        }

        md.AppendLine();
        md.AppendLine("## DART 회사와 잇기");
        md.AppendLine();
        if (!links.HasMap)
        {
            md.AppendLine("`state/symbol-map.json`이 아직 없습니다. `fetch --dart-companies`를 돌린 뒤 이 명령을 다시 돌리면 셉니다.");
        }
        else
        {
            md.AppendLine("U의 종목코드를 `state/symbol-map.json`(`fetch --dart-companies`)에 견준 수입니다. 잇지 못한 회사는 그날 \"재무 없음\"으로 빠집니다 (생존 편향이 그만큼 남음).");
            md.AppendLine();
            md.AppendLine("| | 수 |");
            md.AppendLine("| --- | --- |");
            md.AppendLine(inv, $"| 이음 | {links.Linked:N0} |");
            md.AppendLine(inv, $"| **잇지 못함** | **{links.Unlinked:N0}** |");
            md.AppendLine(inv, $"| 아직 보지 않음 (`fetch --dart-companies`를 다시 돌릴 것) | {links.NotYet:N0} |");
        }

        if (dartStock is not null)
        {
            md.AppendLine();
            md.AppendLine(inv, $"DART 고유번호 목록(가장 새 `corpCode.xml`)에 종목코드가 없는 보통주: {commonCodes.Count(c => !dartStock.Contains(c)):N0} / {commonCodes.Count:N0} (상장폐지 회사는 목록에 종목코드가 없어 이름으로 잇습니다).");
        }

        md.AppendLine();
        md.AppendLine("## data.go.kr와 겹치는 날");
        md.AppendLine();
        if (overlaps.Count == 0)
        {
            md.AppendLine("없음.");
        }
        else
        {
            md.AppendLine("두 곳 다 행이 있는 날입니다. `build`는 data.go.kr를 씁니다. 수는 종목 수입니다.");
            md.AppendLine();
            md.AppendLine("| 날 | KRX에만 | data.go.kr에만 | 둘 다 | 종가 다름 | 시가총액 다름 | 상장주식수 다름 |");
            md.AppendLine("| --- | --- | --- | --- | --- | --- | --- |");
            foreach (var o in overlaps)
            {
                md.AppendLine(inv, $"| {o.Day:yyyy-MM-dd} | {o.OnlyKrx:N0} | {o.OnlyDataGo:N0} | {o.Both:N0} | {o.CloseDiff:N0} | {o.CapDiff:N0} | {o.SharesDiff:N0} |");
            }
        }

        md.AppendLine();
        md.AppendLine("## 살펴볼 날");
        md.AppendLine();
        var odd = notImported.Select(d => $"- {d:yyyy-MM-dd}: 넣지 못함 (한 시장이라도 파일이 없거나 못 읽음)")
            .Concat(oneSided.Select(x => $"- {x.Day:yyyy-MM-dd}: 한 시장만 빈 결과 ({x.Note})"))
            .Concat(counts.SelectMany(kv => kv.Value.UnreadableFiles.Select(f => $"- 못 읽은 파일 `{f}`")))
            .ToList();
        md.AppendLine(odd.Count == 0 ? "없음." : string.Join(Environment.NewLine, odd.Take(50)));
        if (odd.Count > 50)
        {
            md.AppendLine(inv, $"- … 그 밖에 {odd.Count - 50}개");
        }

        return md.ToString();
    }

    private static string Fewest(MarketCounts c, CultureInfo inv)
    {
        var x = c.PerDay.MinBy(p => p.Rows);
        return string.Create(inv, $"{x.Rows:N0} ({x.Day:yyyy-MM-dd})");
    }

    private static string Most(MarketCounts c, CultureInfo inv)
    {
        var x = c.PerDay.MaxBy(p => p.Rows);
        return string.Create(inv, $"{x.Rows:N0} ({x.Day:yyyy-MM-dd})");
    }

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

    private static string Key(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static DateOnly Day(string key) => DateOnly.ParseExact(key, "yyyy-MM-dd", CultureInfo.InvariantCulture);
}
