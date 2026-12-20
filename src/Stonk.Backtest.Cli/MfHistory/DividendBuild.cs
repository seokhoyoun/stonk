using System.Globalization;
using System.Text;
using System.Text.Json;
using Stonk.Core.MarketData;

namespace Stonk.Backtest.Cli.MfHistory;

/// <summary>
/// The KRX days the research PC knows: a weekday is open, closed (a holiday), or unknown (not fetched). A record
/// date in a stretch with no fetched days must not be measured against the nearest fetched day years away (stonk#89:
/// a few fetched 2020-10 days and nothing until 2022-11 put 2,609 ex-dates on 2020-10-06).
/// </summary>
public sealed class TradingCalendar
{
    private readonly HashSet<DateOnly> _open;
    private readonly HashSet<DateOnly> _closed;

    public TradingCalendar(IEnumerable<DateOnly> openDays, IEnumerable<DateOnly> closedDays)
    {
        ArgumentNullException.ThrowIfNull(openDays);
        ArgumentNullException.ThrowIfNull(closedDays);
        _open = [.. openDays];
        _closed = [.. closedDays];
        _closed.ExceptWith(_open);
        var known = _open.Concat(_closed).ToList();
        FirstKnown = known.Count == 0 ? null : known.Min();
        LastKnown = known.Count == 0 ? null : known.Max();
    }

    public static TradingCalendar Empty { get; } = new([], []);

    public int OpenDays => _open.Count;

    public int ClosedDays => _closed.Count;

    public DateOnly? FirstKnown { get; }

    public DateOnly? LastKnown { get; }

    /// <summary>True open, false closed (weekends always), null when the weekday was not fetched.</summary>
    public bool? IsOpen(DateOnly day)
    {
        if (day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
        {
            return false;
        }

        if (_open.Contains(day))
        {
            return true;
        }

        return _closed.Contains(day) ? false : null;
    }
}

/// <summary>KRX ex-dividend date calculation from record date (배당기준일) and KRX market trading days (docs/holding-period.md 5.6).</summary>
public static class DividendCalendar
{
    /// <summary>
    /// Computes the KRX ex-dividend date for a record date <paramref name="recordDate"/> under KRX T+2 settlement:
    /// <c>L</c> = largest trading day &lt;= <paramref name="recordDate"/>; <c>ex_date</c> = trading day immediately before <c>L</c>.
    /// Each day on the way back is looked up in <paramref name="calendar"/>; a weekday it does not know is guessed
    /// (open unless a fixed-date public holiday — 1/1, 3/1, 5/5, 6/6, 8/15, 10/3, 10/9, 12/25 — or the year-end closing day) and
    /// <paramref name="estimated"/> is set. Lunar holidays (설날, 추석) and substitute holidays are not guessed.
    /// </summary>
    public static DateOnly ExDateFor(DateOnly recordDate, TradingCalendar calendar, out bool estimated)
    {
        ArgumentNullException.ThrowIfNull(calendar);
        estimated = false;
        var l = PreviousTradingDay(recordDate, inclusive: true, calendar, ref estimated);
        return PreviousTradingDay(l, inclusive: false, calendar, ref estimated);
    }

    private static DateOnly PreviousTradingDay(DateOnly date, bool inclusive, TradingCalendar calendar, ref bool estimated)
    {
        var d = inclusive ? date : date.AddDays(-1);
        while (true)
        {
            var open = calendar.IsOpen(d);
            if (open is null)
            {
                estimated = true;
                open = IsLikelyTradingWeekday(d);
            }

            if (open.Value)
            {
                return d;
            }

            d = d.AddDays(-1);
        }
    }

    /// <summary>
    /// A guess for a weekday the calendar does not know: open unless a fixed-date public holiday or the KRX year-end
    /// closing day, the last weekday of December (12-31, or 12-30/12-29 when the 31st falls on a weekend).
    /// </summary>
    public static bool IsLikelyTradingWeekday(DateOnly day) =>
        day.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday)
        && (day.Month, day.Day) is not ((1, 1) or (3, 1) or (5, 5) or (6, 6) or (8, 15) or (10, 3) or (10, 9) or (12, 25))
        && day != LastWeekdayOfYear(day.Year);

    private static DateOnly LastWeekdayOfYear(int year)
    {
        var d = new DateOnly(year, 12, 31);
        while (d.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
        {
            d = d.AddDays(-1);
        }

        return d;
    }
}

/// <summary>One row of the research PC's cash dividend ledger (<c>derived/adjustments/dividends.csv</c>).</summary>
public sealed record DividendLedgerRow(
    string Symbol,
    string ShareClass,
    DateOnly ExDate,
    DateOnly RecordDate,
    DateOnly? PayDate,
    DateOnly DisclosedDate,
    DateOnly? RevisedDate,
    decimal CashDividend,
    string DividendKind,
    bool Differential,
    string Source,
    string SourceId,
    IReadOnlyList<string> Flags)
{
    public const string ShareClassCommon = "common";
    public const string ShareClassPreferred = "preferred";
    public const string SourceOpenDart = "opendart";

    public bool IsDisclosedAfterExDate => DisclosedDate > ExDate;
}

/// <summary>Reads and writes <c>derived/adjustments/dividends.csv</c> deterministically (UTF-8 without BOM, LF).</summary>
public static class DividendLedgerFile
{
    public const string Header =
        "symbol,share_class,ex_date,record_date,pay_date,disclosed_date,revised_date,cash_dividend,dividend_kind,differential,source,source_id,flags";

    private const int Columns = 13;

    public static string Format(IEnumerable<DividendLedgerRow> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        var sb = new StringBuilder();
        sb.Append(Header).Append('\n');
        foreach (var row in rows
                     .OrderBy(r => r.Symbol, StringComparer.Ordinal)
                     .ThenBy(r => r.ExDate)
                     .ThenBy(r => r.RecordDate)
                     .ThenBy(r => r.ShareClass, StringComparer.Ordinal)
                     .ThenBy(r => r.DividendKind, StringComparer.Ordinal))
        {
            sb.Append(row.Symbol).Append(',')
                .Append(row.ShareClass).Append(',')
                .Append(FmtDate(row.ExDate)).Append(',')
                .Append(FmtDate(row.RecordDate)).Append(',')
                .Append(row.PayDate is { } p ? FmtDate(p) : string.Empty).Append(',')
                .Append(FmtDate(row.DisclosedDate)).Append(',')
                .Append(row.RevisedDate is { } rev ? FmtDate(rev) : string.Empty).Append(',')
                .Append(row.CashDividend.ToString("0.############################", CultureInfo.InvariantCulture)).Append(',')
                .Append(row.DividendKind).Append(',')
                .Append(row.Differential ? "true" : "false").Append(',')
                .Append(row.Source).Append(',')
                .Append(row.SourceId).Append(',')
                .Append(string.Join(';', row.Flags))
                .Append('\n');
        }

        return sb.ToString();
    }

    public static byte[] ToBytes(IEnumerable<DividendLedgerRow> rows) => new UTF8Encoding(false).GetBytes(Format(rows));

    public static IReadOnlyList<DividendLedgerRow> Read(string path)
    {
        using var reader = new StreamReader(path, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: true);
        return Read(reader, path);
    }

    public static IReadOnlyList<DividendLedgerRow> Read(TextReader reader, string source)
    {
        ArgumentNullException.ThrowIfNull(reader);
        var header = reader.ReadLine()?.TrimEnd('\r');
        if (header != Header)
        {
            throw new FormatException($"{source}:1: expected header '{Header}'.");
        }

        var rows = new List<DividendLedgerRow>();
        var lineNumber = 1;
        while (reader.ReadLine() is { } raw)
        {
            lineNumber++;
            var line = raw.TrimEnd('\r');
            if (line.Length == 0)
            {
                continue;
            }

            var cells = line.Split(',');
            if (cells.Length != Columns)
            {
                throw new FormatException($"{source}:{lineNumber}: expected {Columns} columns, found {cells.Length}.");
            }

            var symbol = cells[0];
            var shareClass = cells[1];
            var exDate = ParseDate(cells[2], "ex_date", source, lineNumber);
            var recordDate = ParseDate(cells[3], "record_date", source, lineNumber);
            DateOnly? payDate = cells[4].Length == 0 ? null : ParseDate(cells[4], "pay_date", source, lineNumber);
            var disclosedDate = ParseDate(cells[5], "disclosed_date", source, lineNumber);
            DateOnly? revisedDate = cells[6].Length == 0 ? null : ParseDate(cells[6], "revised_date", source, lineNumber);
            if (!decimal.TryParse(cells[7], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var cash) || cash <= 0m)
            {
                throw new FormatException($"{source}:{lineNumber}: invalid cash_dividend '{cells[7]}'.");
            }

            var dividendKind = cells[8];
            var differential = cells[9] switch
            {
                "true" => true,
                "false" => false,
                _ => throw new FormatException($"{source}:{lineNumber}: invalid differential '{cells[9]}'.")
            };
            var src = cells[10];
            var srcId = cells[11];
            var flags = cells[12].Length == 0 ? [] : cells[12].Split(';');

            rows.Add(new DividendLedgerRow(
                symbol, shareClass, exDate, recordDate, payDate, disclosedDate, revisedDate,
                cash, dividendKind, differential, src, srcId, flags));
        }

        return rows;
    }

    private static string FmtDate(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static DateOnly ParseDate(string text, string col, string source, int line) =>
        DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)
            ? d
            : throw new FormatException($"{source}:{line}: invalid {col} '{text}'.");
}

/// <summary>One document <c>mf-history dividends</c> could not read: its receipt number, stock, disclosure day and why.</summary>
public sealed record DividendParseError(string RceptNo, string StockCode, DateOnly DisclosedDate, string Message);

/// <summary>Magic Formula Top-N ex-dividend coverage summary (docs/holding-period.md 5.6, H6: compare against 30~50/year estimate).</summary>
public sealed record TopNDividendCoverage(
    int TopN,
    int FeedDays,
    DateOnly? FirstFeedDate,
    DateOnly? LastFeedDate,
    int TotalSymbolDays,
    int DisclosedAfterExDateSymbolDays,
    IReadOnlyDictionary<int, int> ByYear,
    IReadOnlyDictionary<int, int> LateByYear)
{
    public decimal AnnualAverage => ByYear.Count == 0 ? 0m : (decimal)TotalSymbolDays / ByYear.Count;
}

/// <summary>
/// <c>mf-history dividends</c> (docs/holding-period.md 5.6, H6): offline builder that parses fetched OpenDART
/// <c>현금ㆍ현물배당결정</c> disclosures under <c>raw/dart/dividends/</c>, computes KRX ex-dividend dates from
/// the fetched trading calendar, merges <c>[기재정정]</c> revisions while preserving the first disclosure date,
/// writes <c>derived/adjustments/dividends.csv</c>, and writes <c>reports/dividends.md</c> (including Magic Formula
/// Top-N annual ex-dividend symbol-day counts when <c>feeds/</c> exists). Makes no network calls.
/// </summary>
public sealed class DividendBuild(MfHistoryStore store, TextWriter output)
{
    public static readonly string LedgerPath = Path.Combine(MfHistoryStore.Derived, "adjustments", "dividends.csv");
    public static readonly string ReportPath = Path.Combine(MfHistoryStore.Reports, "dividends.md");

    public const int DefaultTopN = 30;
    public const int ReportExamples = 50;

    public sealed class Result
    {
        public List<DividendLedgerRow> Rows { get; } = [];

        public int ListFilesRead { get; set; }

        public int FilingsMatched { get; set; }

        public int DocsParsed { get; set; }

        public int DocsMissingZip { get; set; }

        public int DocsUnparseable { get; set; }

        public int InKindOnlySkipped { get; set; }

        public int WithdrawnSkipped { get; set; }

        public int RevisionsMerged { get; set; }

        public List<DividendParseError> ParseErrors { get; } = [];

        /// <summary>Filings by disclosure year (<c>rcept_dt</c>).</summary>
        public SortedDictionary<int, YearCount> ByYear { get; } = [];

        /// <summary>Parsed documents by <c>declared → read</c> encoding.</summary>
        public SortedDictionary<string, EncodingCount> ByEncoding { get; } = new(StringComparer.Ordinal);

        public TradingCalendar Calendar { get; set; } = TradingCalendar.Empty;

        public TopNDividendCoverage? TopNCoverage { get; set; }

        public YearCount Year(int year)
        {
            if (!ByYear.TryGetValue(year, out var count))
            {
                count = new YearCount();
                ByYear[year] = count;
            }

            return count;
        }

        public EncodingCount Encoding(string label)
        {
            if (!ByEncoding.TryGetValue(label, out var count))
            {
                count = new EncodingCount();
                ByEncoding[label] = count;
            }

            return count;
        }
    }

    public sealed class YearCount
    {
        public int Filings { get; set; }

        public int Parsed { get; set; }

        public int MissingZip { get; set; }

        public int Errors { get; set; }
    }

    public sealed class EncodingCount
    {
        public int Parsed { get; set; }

        public int Errors { get; set; }
    }

    public Result? LastResult { get; private set; }

    public int Run(DateOnly? from, DateOnly? to, int topN = DefaultTopN)
    {
        var listFolder = store.PathOf(DartDividends.ListFolder);
        if (!Directory.Exists(listFolder))
        {
            output.WriteLine("raw/dart/dividends/list/ 에 받아 둔 공시 목록이 없습니다. 먼저 'mf-history fetch --dart-dividends'를 돌리십시오.");
            return BacktestCommandLine.ExitFailed;
        }

        var result = new Result();
        var filings = new Dictionary<string, DividendFilingMeta>(StringComparer.Ordinal);
        foreach (var file in Directory.EnumerateFiles(listFolder, "*.json.gz", SearchOption.AllDirectories)
                     .Order(StringComparer.Ordinal))
        {
            if (AtomicFile.IsTemporary(file))
            {
                continue;
            }

            result.ListFilesRead++;
            var rel = Path.GetRelativePath(store.Root, file);
            DartDividends.ReadListPage(store.ReadGzip(rel), filings);
        }

        result.FilingsMatched = filings.Count;
        var calendar = LoadTradingCalendar(store);
        result.Calendar = calendar;
        if (calendar.OpenDays == 0)
        {
            output.WriteLine("경고: 받아 둔 거래일 달력(raw/datago/stock-price 또는 derived/market-days.json)이 없어 평일 기준으로 배당락일을 추정합니다.");
        }

        var rawEntries = new List<RawDividendEntry>();
        foreach (var filing in filings.Values
                     .OrderBy(f => f.DisclosedDate)
                     .ThenBy(f => f.RceptNo, StringComparer.Ordinal))
        {
            var year = result.Year(filing.DisclosedDate.Year);
            year.Filings++;
            var docRel = DartDividends.DocPath(filing.RceptNo);
            if (!store.Exists(docRel))
            {
                result.DocsMissingZip++;
                year.MissingZip++;
                continue;
            }

            var bytes = File.ReadAllBytes(store.PathOf(docRel));
            var parsed = DartDividendParser.ParseZip(bytes, out var error, out var encoding);
            var encodingCount = result.Encoding(encoding ?? "(문서 없음)");
            if (parsed is null)
            {
                result.DocsUnparseable++;
                year.Errors++;
                encodingCount.Errors++;
                result.ParseErrors.Add(new DividendParseError(filing.RceptNo, filing.StockCode, filing.DisclosedDate, error ?? "알 수 없는 오류"));
                continue;
            }

            result.DocsParsed++;
            year.Parsed++;
            encodingCount.Parsed++;
            if (parsed.IsInKindOnly)
            {
                result.InKindOnlySkipped++;
                continue;
            }

            if (parsed.IsWithdrawn)
            {
                result.WithdrawnSkipped++;
                rawEntries.Add(new RawDividendEntry(
                    filing, DividendLedgerRow.ShareClassCommon, parsed.DividendKind,
                    parsed.RecordDate, parsed.PayDate, 0m, parsed.Differential, IsWithdrawn: true));
                continue;
            }

            if (parsed.RecordDate is null)
            {
                // Parsed, but no record date (cannot happen today: the parser reports it as an error). Counted as an error.
                result.DocsParsed--;
                year.Parsed--;
                encodingCount.Parsed--;
                result.DocsUnparseable++;
                year.Errors++;
                encodingCount.Errors++;
                result.ParseErrors.Add(new DividendParseError(filing.RceptNo, filing.StockCode, filing.DisclosedDate, "배당기준일 없음"));
                continue;
            }

            if (parsed.CommonCashDividend is > 0m)
            {
                rawEntries.Add(new RawDividendEntry(
                    filing, DividendLedgerRow.ShareClassCommon, parsed.DividendKind,
                    parsed.RecordDate.Value, parsed.PayDate, parsed.CommonCashDividend.Value, parsed.Differential, IsWithdrawn: false));
            }

            if (parsed.PreferredCashDividend is > 0m)
            {
                rawEntries.Add(new RawDividendEntry(
                    filing, DividendLedgerRow.ShareClassPreferred, parsed.DividendKind,
                    parsed.RecordDate.Value, parsed.PayDate, parsed.PreferredCashDividend.Value, parsed.Differential, IsWithdrawn: false));
            }
        }

        // Merge original + [기재정정] filings in chronological order.
        var merged = MergeRevisions(rawEntries, result);

        foreach (var entry in merged)
        {
            if (entry.IsWithdrawn || entry.CashDividend <= 0m || entry.RecordDate is not { } recordDate)
            {
                continue;
            }

            var exDate = DividendCalendar.ExDateFor(recordDate, calendar, out var estimated);
            if ((from is not null && exDate < from.Value) || (to is not null && exDate > to.Value))
            {
                continue;
            }

            var flags = new List<string>();
            if (entry.DisclosedDate > exDate)
            {
                flags.Add(PriceAdjustmentFlags.DisclosedAfterExDate);
            }

            if (entry.PayDate is null)
            {
                flags.Add(PriceAdjustmentFlags.PayDateMissing);
            }

            if (entry.AmountOrRecordDateRevised)
            {
                flags.Add(PriceAdjustmentFlags.RevisedAmount);
            }

            if (entry.Differential)
            {
                flags.Add(PriceAdjustmentFlags.DifferentialDividend);
                flags.Add(PriceAdjustmentFlags.Review);
            }

            if (estimated)
            {
                flags.Add(PriceAdjustmentFlags.ExDateEstimated);
            }

            result.Rows.Add(new DividendLedgerRow(
                entry.Symbol,
                entry.ShareClass,
                exDate,
                recordDate,
                entry.PayDate,
                entry.DisclosedDate,
                entry.RevisedDate,
                entry.CashDividend,
                entry.DividendKind,
                entry.Differential,
                DividendLedgerRow.SourceOpenDart,
                entry.LatestRceptNo,
                flags));
        }

        result.TopNCoverage = ComputeTopNCoverage(
            store,
            result.Rows.Where(r => r.ShareClass == DividendLedgerRow.ShareClassCommon)
                .Select(r => (r.Symbol, r.ExDate, r.IsDisclosedAfterExDate)),
            topN);

        store.WriteAtomic(LedgerPath, DividendLedgerFile.ToBytes(result.Rows));
        store.WriteAtomic(ReportPath, new UTF8Encoding(false).GetBytes(BuildReport(result)));
        LastResult = result;

        var commonRows = result.Rows.Where(r => r.ShareClass == DividendLedgerRow.ShareClassCommon).ToList();
        var lateCount = commonRows.Count(r => r.IsDisclosedAfterExDate);
        var payMissing = commonRows.Count(r => r.PayDate is null);
        output.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"현금 배당 원장: 공시 {result.FilingsMatched:N0}건 (ZIP 파싱 {result.DocsParsed:N0}, 누락 {result.DocsMissingZip:N0}, 오류 {result.DocsUnparseable:N0}), " +
            $"원장 {result.Rows.Count:N0}행 (보통주 {commonRows.Count:N0}, 우선주 {result.Rows.Count - commonRows.Count:N0}) → {LedgerPath}"));
        output.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"  보통주: 배당락일 뒤 공시(깜깜이) {lateCount:N0}건, 지급일 미기재(+30일 대체) {payMissing:N0}건, 정정 병합 {result.RevisionsMerged:N0}건"));
        var estimatedCount = result.Rows.Count(r => r.Flags.Contains(PriceAdjustmentFlags.ExDateEstimated));
        if (estimatedCount > 0)
        {
            output.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"  배당락일 추정(받아 둔 거래일 달력 밖) {estimatedCount:N0}행 — 보고서의 '날짜 분포'를 보십시오."));
        }

        foreach (var (message, count) in ErrorCounts(result).Take(5))
        {
            output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"  파싱 오류 {count:N0}건: {message}"));
        }
        if (result.TopNCoverage is { } cov)
        {
            output.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"  마법공식 상위 {cov.TopN} 배당락 종목·일: 총 {cov.TotalSymbolDays:N0}건 (연평균 {cov.AnnualAverage:0.1}건, 설계 어림 30~50건/년, 그중 배당락일 뒤 공시 {cov.DisclosedAfterExDateSymbolDays:N0}건)"));
        }

        output.WriteLine($"보고서: {ReportPath}");
        return BacktestCommandLine.ExitOk;
    }

    /// <summary>
    /// Counts how many common-stock cash ex-dividend events fall inside the Magic Formula Top-N watchlist across
    /// <c>feeds/YYYY-MM-DD.json</c> (docs/holding-period.md 5.6 and H6).
    /// </summary>
    public static TopNDividendCoverage? ComputeTopNCoverage(
        MfHistoryStore store,
        IEnumerable<(string Symbol, DateOnly ExDate, bool Late)> commonDividends,
        int topN = DefaultTopN)
    {
        var feedsDir = store.PathOf(MfHistoryStore.Feeds);
        if (!Directory.Exists(feedsDir))
        {
            return null;
        }

        var files = Directory.EnumerateFiles(feedsDir, "????-??-??.json")
            .Where(f => !AtomicFile.IsTemporary(f))
            .Order(StringComparer.Ordinal)
            .ToList();
        if (files.Count == 0)
        {
            return null;
        }

        // Key dividends by ex_date -> symbol -> late.
        var divByDate = new Dictionary<DateOnly, Dictionary<string, bool>>();
        foreach (var (symbol, exDate, late) in commonDividends)
        {
            if (!divByDate.TryGetValue(exDate, out var map))
            {
                map = new Dictionary<string, bool>(StringComparer.Ordinal);
                divByDate[exDate] = map;
            }

            map[symbol] = map.TryGetValue(symbol, out var prev) ? prev || late : late;
        }

        var feedDays = new List<(DateOnly FeedDate, string Path)>();
        foreach (var path in files)
        {
            var stem = Path.GetFileNameWithoutExtension(path);
            if (DateOnly.TryParseExact(stem, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
            {
                feedDays.Add((d, path));
            }
        }

        if (feedDays.Count == 0)
        {
            return null;
        }

        // feeds/D.json is generated at D 23:59 and used as the watchlist on the NEXT trading day.
        var byYear = new SortedDictionary<int, int>();
        var lateByYear = new SortedDictionary<int, int>();
        var total = 0;
        var lateTotal = 0;

        for (var i = 0; i < feedDays.Count; i++)
        {
            // Next trading day in the feed sequence (when the feed built on feedDays[i] is actually traded).
            var tradeDay = i + 1 < feedDays.Count ? feedDays[i + 1].FeedDate : feedDays[i].FeedDate;
            byYear.TryAdd(tradeDay.Year, 0);
            lateByYear.TryAdd(tradeDay.Year, 0);

            if (i + 1 >= feedDays.Count || !divByDate.TryGetValue(tradeDay, out var exSymbols))
            {
                continue;
            }

            IReadOnlyList<string> topSymbols;
            try
            {
                topSymbols = ReadTopSymbolsFromFeed(feedDays[i].Path, topN);
            }
            catch (Exception ex) when (ex is IOException or JsonException)
            {
                continue;
            }

            foreach (var symbol in topSymbols)
            {
                if (exSymbols.TryGetValue(symbol, out var isLate))
                {
                    total++;
                    byYear[tradeDay.Year]++;
                    if (isLate)
                    {
                        lateTotal++;
                        lateByYear[tradeDay.Year]++;
                    }
                }
            }
        }

        return new TopNDividendCoverage(
            topN,
            feedDays.Count,
            feedDays[0].FeedDate,
            feedDays[^1].FeedDate,
            total,
            lateTotal,
            byYear,
            lateByYear);
    }

    private static IReadOnlyList<string> ReadTopSymbolsFromFeed(string path, int topN)
    {
        using var stream = File.OpenRead(path);
        using var doc = JsonDocument.Parse(stream);
        if (!doc.RootElement.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var list = new List<(int Rank, string Symbol)>();
        foreach (var item in items.EnumerateArray())
        {
            if (item.TryGetProperty("symbol", out var symProp) && symProp.ValueKind == JsonValueKind.String
                && symProp.GetString() is { Length: > 0 } sym)
            {
                var rank = item.TryGetProperty("rank", out var rProp) && rProp.TryGetInt32(out var r) ? r : int.MaxValue;
                list.Add((rank, sym));
            }
        }

        return list.OrderBy(x => x.Rank).Take(topN).Select(x => x.Symbol).ToList();
    }

    /// <summary>
    /// The KRX calendar from <c>derived/market-days.json</c> (open and closed days), else from
    /// <c>raw/datago/stock-price/</c> (a day with rows is open, a day with none is closed).
    /// </summary>
    public static TradingCalendar LoadTradingCalendar(MfHistoryStore store)
    {
        var summaries = MarketFetch.ReadSummaries(store);
        if (summaries is { Count: > 0 })
        {
            var open = new List<DateOnly>();
            var closed = new List<DateOnly>();
            foreach (var (key, day) in summaries)
            {
                if (DateOnly.TryParseExact(key, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
                {
                    (day.Closed ? closed : open).Add(d);
                }
            }

            if (open.Count > 0)
            {
                return new TradingCalendar(open, closed);
            }
        }

        var folder = store.PathOf(Path.Combine(MfHistoryStore.Raw, "datago", DataGoApi.StockPrice.Name));
        if (!Directory.Exists(folder))
        {
            return TradingCalendar.Empty;
        }

        var foundOpen = new List<DateOnly>();
        var foundClosed = new List<DateOnly>();
        foreach (var file in Directory.EnumerateFiles(folder, "*.json.gz", SearchOption.AllDirectories))
        {
            if (AtomicFile.IsTemporary(file))
            {
                continue;
            }

            var name = Path.GetFileName(file)[..^".json.gz".Length];
            if (DateOnly.TryParseExact(name, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            {
                var rel = Path.GetRelativePath(store.Root, file);
                (DataGoRows.Read(store.ReadGzip(rel)).Count > 0 ? foundOpen : foundClosed).Add(day);
            }
        }

        return new TradingCalendar(foundOpen, foundClosed);
    }

    private sealed record RawDividendEntry(
        DividendFilingMeta Meta,
        string ShareClass,
        string DividendKind,
        DateOnly? RecordDate,
        DateOnly? PayDate,
        decimal CashDividend,
        bool Differential,
        bool IsWithdrawn);

    private sealed class MergedEntry
    {
        public required string CorpCode { get; init; }
        public required string Symbol { get; init; }
        public required string ShareClass { get; init; }
        public required string DividendKind { get; set; }
        public required DateOnly? RecordDate { get; set; }
        public required DateOnly? PayDate { get; set; }
        public required DateOnly DisclosedDate { get; init; }
        public DateOnly? RevisedDate { get; set; }
        public required decimal CashDividend { get; set; }
        public required bool Differential { get; set; }
        public required string LatestRceptNo { get; set; }
        public bool AmountOrRecordDateRevised { get; set; }
        public bool IsWithdrawn { get; set; }
    }

    private static List<MergedEntry> MergeRevisions(List<RawDividendEntry> raw, Result result)
    {
        var merged = new List<MergedEntry>();
        foreach (var entry in raw
                     .OrderBy(e => e.Meta.DisclosedDate)
                     .ThenBy(e => e.Meta.RceptNo, StringComparer.Ordinal))
        {
            var existing = FindMatchingEvent(merged, entry);
            if (existing is null)
            {
                merged.Add(new MergedEntry
                {
                    CorpCode = entry.Meta.CorpCode,
                    Symbol = entry.Meta.StockCode,
                    ShareClass = entry.ShareClass,
                    DividendKind = entry.DividendKind,
                    RecordDate = entry.RecordDate,
                    PayDate = entry.PayDate,
                    DisclosedDate = entry.Meta.DisclosedDate,
                    CashDividend = entry.CashDividend,
                    Differential = entry.Differential,
                    LatestRceptNo = entry.Meta.RceptNo,
                    IsWithdrawn = entry.IsWithdrawn
                });
                continue;
            }

            result.RevisionsMerged++;
            if (entry.IsWithdrawn)
            {
                existing.IsWithdrawn = true;
                existing.CashDividend = 0m;
                existing.RevisedDate = entry.Meta.DisclosedDate;
                existing.LatestRceptNo = entry.Meta.RceptNo;
                existing.AmountOrRecordDateRevised = true;
                continue;
            }

            if (existing.CashDividend != entry.CashDividend
                || (entry.RecordDate is not null && existing.RecordDate != entry.RecordDate))
            {
                existing.AmountOrRecordDateRevised = true;
            }

            existing.CashDividend = entry.CashDividend;
            if (entry.RecordDate is not null)
            {
                existing.RecordDate = entry.RecordDate;
            }

            if (entry.PayDate is not null)
            {
                existing.PayDate = entry.PayDate;
            }

            existing.Differential = entry.Differential;
            existing.RevisedDate = entry.Meta.DisclosedDate;
            existing.LatestRceptNo = entry.Meta.RceptNo;
            existing.IsWithdrawn = false;
        }

        return merged;
    }

    private static MergedEntry? FindMatchingEvent(List<MergedEntry> merged, RawDividendEntry incoming)
    {
        // First try exact (symbol, shareClass, recordDate, dividendKind).
        for (var i = merged.Count - 1; i >= 0; i--)
        {
            var m = merged[i];
            if (m.Symbol == incoming.Meta.StockCode
                && m.ShareClass == incoming.ShareClass
                && m.DividendKind == incoming.DividendKind
                && m.RecordDate == incoming.RecordDate
                && incoming.RecordDate is not null)
            {
                return m;
            }
        }

        // If this is a [기재정정] (or withdrawal) that changed record_date or omitted it, match the most recent
        // entry for the same symbol/shareClass/kind within 120 days of disclosure.
        if (incoming.Meta.IsCorrection || incoming.IsWithdrawn)
        {
            for (var i = merged.Count - 1; i >= 0; i--)
            {
                var m = merged[i];
                if (m.Symbol == incoming.Meta.StockCode
                    && m.ShareClass == incoming.ShareClass
                    && m.DividendKind == incoming.DividendKind
                    && (incoming.Meta.DisclosedDate.DayNumber - m.DisclosedDate.DayNumber) is >= 0 and <= 180)
                {
                    return m;
                }
            }
        }

        return null;
    }

    private static string BuildReport(Result result)
    {
        var b = new StringBuilder();
        var common = result.Rows.Where(r => r.ShareClass == DividendLedgerRow.ShareClassCommon).ToList();
        var preferred = result.Rows.Where(r => r.ShareClass == DividendLedgerRow.ShareClassPreferred).ToList();

        b.AppendLine("# 현금 배당 원장 보고서");
        b.AppendLine();
        b.AppendLine($"`mf-history dividends`가 OpenDART `현금ㆍ현물배당결정` 공시에서 만든 원장 (`{LedgerPath.Replace('\\', '/')}`).");
        b.AppendLine();
        b.AppendLine("## 요약");
        b.AppendLine();
        b.AppendLine($"- 목록 파일: {result.ListFilesRead:N0}개, 매칭 공시: {result.FilingsMatched:N0}건");
        b.AppendLine($"- 원문 ZIP 파싱 성공: {result.DocsParsed:N0}건 (ZIP 없음/014: {result.DocsMissingZip:N0}건, 파싱 오류: {result.DocsUnparseable:N0}건)");
        b.AppendLine($"- 현물배당만 있어 제외: {result.InKindOnlySkipped:N0}건, 철회 제외: {result.WithdrawnSkipped:N0}건, 정정 병합: {result.RevisionsMerged:N0}건");
        b.AppendLine($"- **원장 행 수: {result.Rows.Count:N0}행** (보통주 {common.Count:N0}행, 우선주 {preferred.Count:N0}행)");
        b.AppendLine($"- 보통주 배당락일 전/당일 공시 (`disclosed_date <= ex_date`, 선배당): {common.Count(r => !r.IsDisclosedAfterExDate):N0}건");
        b.AppendLine($"- 보통주 배당락일 뒤 공시 (`disclosed_date > ex_date`, 깜깜이 배당): **{common.Count(r => r.IsDisclosedAfterExDate):N0}건**");
        b.AppendLine($"- 보통주 지급일 미기재 (엔진이 배당락일 + 30일 대체): {common.Count(r => r.PayDate is null):N0}건");
        b.AppendLine($"- 보통주 차등배당(`differential-dividend`): {common.Count(r => r.Differential):N0}건");
        b.AppendLine();

        var years = common.Select(r => r.ExDate.Year).Distinct().Order().ToList();
        if (years.Count > 0)
        {
            b.AppendLine("## 연도별 보통주 현금 배당 (선배당 vs 배당락일 뒤 공시)");
            b.AppendLine();
            b.AppendLine("| 연도 | 전체 | 선배당 (`disclosed <= ex`) | 배당락일 뒤 공시 (`disclosed > ex`) | 지급일 미기재 |");
            b.AppendLine("| --- | ---: | ---: | ---: | ---: |");
            foreach (var y in years)
            {
                var yr = common.Where(r => r.ExDate.Year == y).ToList();
                b.AppendLine(string.Create(CultureInfo.InvariantCulture,
                    $"| {y} | {yr.Count:N0} | {yr.Count(r => !r.IsDisclosedAfterExDate):N0} | {yr.Count(r => r.IsDisclosedAfterExDate):N0} | {yr.Count(r => r.PayDate is null):N0} |"));
            }

            b.AppendLine();
        }

        b.AppendLine("## 마법공식 상위 종목 배당락 빈도 (`docs/holding-period.md` 5.6 어림 30~50 종목·일/년과 대조)");
        b.AppendLine();
        if (result.TopNCoverage is { } cov)
        {
            b.AppendLine($"- 대상 피드: {cov.FirstFeedDate:yyyy-MM-dd} ~ {cov.LastFeedDate:yyyy-MM-dd} ({cov.FeedDays:N0}거래일, 상위 {cov.TopN}종목)");
            b.AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"- 총 배당락 종목·일: **{cov.TotalSymbolDays:N0}건** (연평균 **{cov.AnnualAverage:0.1}건/년**, 설계 어림 30~50건/년)"));
            b.AppendLine($"- 그중 배당락일 뒤 공시(`disclosed_date > ex_date`): {cov.DisclosedAfterExDateSymbolDays:N0}건");
            b.AppendLine();
            b.AppendLine("| 연도 | 상위 N 배당락 종목·일 | 그중 배당락일 뒤 공시 |");
            b.AppendLine("| --- | ---: | ---: |");
            foreach (var (y, count) in cov.ByYear)
            {
                b.AppendLine($"| {y} | {count:N0} | {cov.LateByYear.GetValueOrDefault(y):N0} |");
            }

            b.AppendLine();
        }
        else
        {
            b.AppendLine("피드 폴더(`feeds/`)가 없어 집계하지 않았습니다. `mf-history build` 뒤에 다시 돌리면 상위 30 배당락 종목·일 수가 나옵니다.");
            b.AppendLine();
        }

        AppendYearTable(b, result);
        AppendDateDistribution(b, result);
        AppendEncodingTable(b, result);

        if (result.ParseErrors.Count > 0)
        {
            b.AppendLine("## 파싱 오류 문구별 건수 (전체)");
            b.AppendLine();
            b.AppendLine("| 오류 문구 | 건수 | 공시 연도별 |");
            b.AppendLine("| --- | ---: | --- |");
            foreach (var (message, count) in ErrorCounts(result))
            {
                var byYear = result.ParseErrors.Where(e => e.Message == message)
                    .GroupBy(e => e.DisclosedDate.Year).OrderBy(g => g.Key)
                    .Select(g => string.Create(CultureInfo.InvariantCulture, $"{g.Key}: {g.Count():N0}"));
                b.AppendLine(string.Create(CultureInfo.InvariantCulture, $"| {EscapeCell(message)} | {count:N0} | {string.Join(", ", byYear)} |"));
            }

            b.AppendLine();
            b.AppendLine($"## 파싱 오류 (공시일 순 앞 {ReportExamples}건, 전체 {result.ParseErrors.Count:N0}건)");
            b.AppendLine();
            b.AppendLine("| rcept_no | 연도 | 종목 | 공시일 | 오류 |");
            b.AppendLine("| --- | --- | --- | --- | --- |");
            foreach (var e in result.ParseErrors.Take(ReportExamples))
            {
                b.AppendLine($"| {e.RceptNo} | {e.DisclosedDate.Year} | {e.StockCode} | {e.DisclosedDate:yyyy-MM-dd} | {EscapeCell(e.Message)} |");
            }

            b.AppendLine();
        }

        return b.ToString();
    }

    /// <summary>Parse errors by message, most first (ties by message).</summary>
    public static IReadOnlyList<(string Message, int Count)> ErrorCounts(Result result) =>
        result.ParseErrors.GroupBy(e => e.Message, StringComparer.Ordinal)
            .Select(g => (g.Key, g.Count()))
            .OrderByDescending(x => x.Item2)
            .ThenBy(x => x.Key, StringComparer.Ordinal)
            .ToList();

    private static void AppendYearTable(StringBuilder b, Result result)
    {
        if (result.ByYear.Count == 0)
        {
            return;
        }

        b.AppendLine("## 공시 연도별 파싱 (`rcept_dt` 기준)");
        b.AppendLine();
        b.AppendLine("| 공시 연도 | 공시 | 파싱 성공 | ZIP 없음/014 | 파싱 오류 |");
        b.AppendLine("| --- | ---: | ---: | ---: | ---: |");
        foreach (var (year, c) in result.ByYear)
        {
            b.AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"| {year} | {c.Filings:N0} | {c.Parsed:N0} | {c.MissingZip:N0} | {c.Errors:N0} |"));
        }

        b.AppendLine();
    }

    private static void AppendDateDistribution(StringBuilder b, Result result)
    {
        b.AppendLine("## 원장 날짜 분포 (전체 행, 보통주·우선주)");
        b.AppendLine();
        var cal = result.Calendar;
        b.AppendLine(cal.FirstKnown is { } first && cal.LastKnown is { } last
            ? string.Create(CultureInfo.InvariantCulture,
                $"- 받아 둔 거래일 달력: {first:yyyy-MM-dd} ~ {last:yyyy-MM-dd} (개장 {cal.OpenDays:N0}일, 휴장 {cal.ClosedDays:N0}일). 달력이 모르는 평일을 거친 배당락일은 평일·고정 공휴일로 추정하고 `{PriceAdjustmentFlags.ExDateEstimated}`를 붙입니다 (설날·추석·대체공휴일은 모름).")
            : $"- 받아 둔 거래일 달력이 없습니다. 모든 배당락일을 평일·고정 공휴일로 추정하고 `{PriceAdjustmentFlags.ExDateEstimated}`를 붙입니다.");
        var estimated = result.Rows.Count(r => r.Flags.Contains(PriceAdjustmentFlags.ExDateEstimated));
        b.AppendLine(string.Create(CultureInfo.InvariantCulture, $"- 배당락일 추정(`{PriceAdjustmentFlags.ExDateEstimated}`): {estimated:N0}행 / {result.Rows.Count:N0}행"));
        b.AppendLine();
        if (result.Rows.Count == 0)
        {
            return;
        }

        var years = result.Rows.Select(r => r.ExDate.Year)
            .Concat(result.Rows.Select(r => r.DisclosedDate.Year))
            .Concat(result.Rows.Select(r => r.RecordDate.Year))
            .Distinct().Order().ToList();
        b.AppendLine("| 연도 | `ex_date` 행 | 그중 추정 | `record_date` 행 | `disclosed_date` 행 |");
        b.AppendLine("| --- | ---: | ---: | ---: | ---: |");
        foreach (var y in years)
        {
            var ex = result.Rows.Where(r => r.ExDate.Year == y).ToList();
            b.AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"| {y} | {ex.Count:N0} | {ex.Count(r => r.Flags.Contains(PriceAdjustmentFlags.ExDateEstimated)):N0} | {result.Rows.Count(r => r.RecordDate.Year == y):N0} | {result.Rows.Count(r => r.DisclosedDate.Year == y):N0} |"));
        }

        b.AppendLine();
        b.AppendLine("가장 많은 `ex_date` 5개 (한 날짜에 몰리면 달력이나 기준일 읽기를 의심할 것. 12월 결산 배당은 해마다 한 날짜에 모이는 것이 정상):");
        b.AppendLine();
        foreach (var g in result.Rows.GroupBy(r => r.ExDate).OrderByDescending(g => g.Count()).ThenBy(g => g.Key).Take(5))
        {
            b.AppendLine(string.Create(CultureInfo.InvariantCulture, $"- {g.Key:yyyy-MM-dd}: {g.Count():N0}행"));
        }

        b.AppendLine();
    }

    private static void AppendEncodingTable(StringBuilder b, Result result)
    {
        if (result.ByEncoding.Count == 0)
        {
            return;
        }

        b.AppendLine("## 원문 인코딩 (선언 → 읽은 것)");
        b.AppendLine();
        b.AppendLine("| 인코딩 | 파싱 성공 | 파싱 오류 |");
        b.AppendLine("| --- | ---: | ---: |");
        foreach (var (label, c) in result.ByEncoding)
        {
            b.AppendLine(string.Create(CultureInfo.InvariantCulture, $"| `{label}` | {c.Parsed:N0} | {c.Errors:N0} |"));
        }

        b.AppendLine();
    }

    private static string EscapeCell(string text) => text.Replace("|", "\\|", StringComparison.Ordinal).Replace('\n', ' ');
}
