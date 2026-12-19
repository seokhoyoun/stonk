using System.Globalization;
using System.Text;
using Stonk.Core.MarketData;

namespace Stonk.Backtest.Cli.MfHistory;

/// <summary>
/// <c>mf-history adjustments</c> (docs/holding-period.md 5.3 and H1, docs/price-adjustment-format.md): reads the
/// data.go.kr stock prices already in <c>raw/datago/stock-price/</c> once, in date order, and writes the days whose
/// price adjustment factor <c>r_t = (clpr_t − vs_t) / clpr_{t−1}</c> is not 1 to <c>derived/adjustments/factors.csv</c>,
/// with the checks and marks in <c>reports/adjustments.md</c>. With a price folder it also checks the minute bars
/// against the table (no gap beyond ±30% once the factors are applied). Reads only; calls nothing; changes no price file.
/// </summary>
public sealed class AdjustmentBuild(MfHistoryStore store, MinuteBarStore? bars, TextWriter output)
{
    public static readonly string TablePath = Path.Combine(MfHistoryStore.Derived, "adjustments", "factors.csv");
    public static readonly string ReportPath = Path.Combine(MfHistoryStore.Reports, "adjustments.md");

    /// <summary>Daily price limit of KOSPI and KOSDAQ: an open further than this from the base price means a factor is missing or wrong.</summary>
    public const decimal GapLimit = 0.30m;

    /// <summary>Listed shares must match <c>1 / r</c> this closely for a day to count as a split or merge.</summary>
    public const decimal ShareRatioTolerance = 0.01m;

    /// <summary>How far the published <c>fltRt</c> may be from <c>vs / base × 100</c>, in percentage points.</summary>
    public const decimal ChangeRateTolerance = 0.05m;

    /// <summary>More trading days than this without a trade marks the row <c>long-gap</c>.</summary>
    public const int LongGapDays = 30;

    /// <summary>At most this many examples per list in the report.</summary>
    public const int ReportExamples = 50;

    /// <summary>Known days checked in the report when the period covers them (docs/holding-period.md 5.3, "검증하는 법").</summary>
    public static readonly IReadOnlyList<KnownCase> KnownCases =
    [
        new("086520", "에코프로", new DateOnly(2024, 4, 25), 0.2m, "액면분할 5:1 (앞 거래일 2024-04-08 종가 517,000원, 기준가 103,400원)")
    ];

    public sealed record KnownCase(string Symbol, string Name, DateOnly Date, decimal Factor, string What);

    /// <summary>A day the open was more than <see cref="GapLimit"/> from the base price.</summary>
    public sealed record Gap(string Symbol, DateOnly Date, decimal Open, decimal Base, decimal Ratio, string Source);

    public sealed record Note(string Symbol, DateOnly Date, string What);

    /// <summary>What the last run found (tests read it).</summary>
    public sealed class Result
    {
        public List<PriceAdjustment> Rows { get; } = [];

        public int Days { get; set; }

        public int PriceRows { get; set; }

        public int HaltedRows { get; set; }

        public int UnreadableRows { get; set; }

        public List<Note> ChangeRateMismatches { get; } = [];

        public List<Gap> DailyGaps { get; } = [];

        public int DailyGapsRelisting { get; set; }

        public List<Gap> MinuteGaps { get; } = [];

        public int MinuteGapsRelisting { get; set; }

        public int MinutePairsChecked { get; set; }

        public List<Note> IsinChanges { get; } = [];

        public List<Note> LongGaps { get; } = [];

        public DateOnly? First { get; set; }

        public DateOnly? Last { get; set; }

        public bool DividendsLoaded { get; set; }

        public int CashDividendRows { get; set; }

        public int CashDividendMergedWithPriceFactor { get; set; }

        public int UnmatchedDividends { get; set; }

        public List<Note> DividendWarnings { get; } = [];

        public TopNDividendCoverage? TopNDividendCoverage { get; set; }
    }

    public Result? LastResult { get; private set; }

    private sealed class Last
    {
        public required DateOnly Date { get; set; }

        public required int DayIndex { get; set; }

        public required decimal Close { get; set; }

        public required decimal? Shares { get; set; }

        public required string Isin { get; set; }
    }

    public int Run(DateOnly? from, DateOnly? to, int topN = DividendBuild.DefaultTopN)
    {
        var days = ListDays(from, to);
        if (days.Count == 0)
        {
            output.WriteLine("raw/datago/stock-price/ 에 읽을 날이 없습니다. 먼저 'mf-history fetch --datago' 로 시세를 받으십시오.");
            return BacktestCommandLine.ExitFailed;
        }

        var result = new Result();
        var dividendsByKey = LoadCommonDividends(from, to, result);
        var matchedDividendKeys = new HashSet<(string Symbol, DateOnly ExDate)>();

        var last = new Dictionary<string, Last>(StringComparer.Ordinal);
        var dayIndex = 0;
        foreach (var day in days)
        {
            var rows = DataGoRows.Read(store.ReadGzip(DataGoApi.StockPrice.RawPath(day)));
            if (rows.Count == 0)
            {
                continue; // a closed day
            }

            result.Days++;
            result.First ??= day;
            result.Last = day;
            dayIndex++;
            var seenToday = new HashSet<string>(StringComparer.Ordinal);
            foreach (var row in rows)
            {
                ReadRow(day, dayIndex, row, last, seenToday, dividendsByKey, matchedDividendKeys, result);
            }

            // Attach cash dividends for symbols that had a prior close but did not trade (e.g. halted) on ex-date.
            if (dividendsByKey.Count > 0)
            {
                foreach (var ((symbol, exDate), div) in dividendsByKey)
                {
                    if (exDate != day || matchedDividendKeys.Contains((symbol, exDate)))
                    {
                        continue;
                    }

                    if (last.TryGetValue(symbol, out var before))
                    {
                        AttachCashDividendOnly(symbol, day, before, div, result);
                        matchedDividendKeys.Add((symbol, exDate));
                    }
                }
            }
        }

        result.UnmatchedDividends = dividendsByKey.Count - matchedDividendKeys.Count;
        if (result.DividendsLoaded)
        {
            result.TopNDividendCoverage = DividendBuild.ComputeTopNCoverage(
                store,
                result.Rows.Where(r => r.HasCashDividend).Select(r => (r.Symbol, r.Date, r.IsDisclosedAfterExDate)),
                topN);
        }

        if (bars is not null)
        {
            CheckMinuteBars(result);
        }

        store.WriteAtomic(TablePath, PriceAdjustmentFile.ToBytes(result.Rows));
        store.WriteAtomic(ReportPath, new UTF8Encoding(false).GetBytes(Report(result)));
        LastResult = result;

        var priceFactorCount = result.Rows.Count(r => r.HasPriceFactor);
        var divPart = result.DividendsLoaded
            ? string.Create(CultureInfo.InvariantCulture,
                $", 현금 배당 {result.CashDividendRows:N0}행(동시 발생 {result.CashDividendMergedWithPriceFactor:N0}건), 총 {result.Rows.Count:N0}행")
            : string.Empty;
        output.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"가격 조정 계수: {result.First:yyyy-MM-dd} ~ {result.Last:yyyy-MM-dd}, 거래일 {result.Days:N0}일, 1이 아닌 날 {priceFactorCount:N0}행{divPart} → {TablePath}"));
        foreach (var kind in Enum.GetValues<PriceAdjustmentKind>())
        {
            if (kind == PriceAdjustmentKind.CashDividend && !result.DividendsLoaded)
            {
                continue;
            }

            output.WriteLine($"  {PriceAdjustmentFile.KindName(kind)}: {result.Rows.Count(r => r.Kind == kind):N0}");
        }

        if (result.TopNDividendCoverage is { } cov)
        {
            output.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"  마법공식 상위 {cov.TopN} 배당락 종목·일: 총 {cov.TotalSymbolDays:N0}건 (연평균 {cov.AnnualAverage:0.1}건/년, 설계 어림 30~50건/년)"));
        }

        output.WriteLine($"  사람이 볼 표시(review): {result.Rows.Count(r => r.HasFlag(PriceAdjustmentFlags.Review)):N0}");
        output.WriteLine($"  일봉 시가 ±30% 밖 (재상장 뺌): {result.DailyGaps.Count:N0}, 등락률 어긋남: {result.ChangeRateMismatches.Count:N0}");
        output.WriteLine(bars is null
            ? "  분봉 갭 검사: 시세 폴더가 없어 하지 않음 (--data <시세 폴더>)"
            : $"  분봉 갭 검사: 이어진 {result.MinutePairsChecked:N0}쌍, ±30% 밖 (재상장 뺌) {result.MinuteGaps.Count:N0}");
        foreach (var line in KnownLines(result))
        {
            output.WriteLine("  " + line);
        }

        output.WriteLine($"보고서: {ReportPath}");
        return BacktestCommandLine.ExitOk;
    }

    private sealed record CombinedDividend(
        decimal CashDividend,
        DateOnly RecordDate,
        DateOnly? PayDate,
        DateOnly DisclosedDate,
        IReadOnlyList<string> Flags);

    private Dictionary<(string Symbol, DateOnly ExDate), CombinedDividend> LoadCommonDividends(DateOnly? from, DateOnly? to, Result result)
    {
        var map = new Dictionary<(string Symbol, DateOnly ExDate), CombinedDividend>();
        if (!store.Exists(DividendBuild.LedgerPath))
        {
            return map;
        }

        result.DividendsLoaded = true;
        var ledgerRows = DividendLedgerFile.Read(store.PathOf(DividendBuild.LedgerPath));
        foreach (var row in ledgerRows)
        {
            if (row.ShareClass != DividendLedgerRow.ShareClassCommon || row.CashDividend <= 0m)
            {
                continue;
            }

            if ((from is not null && row.ExDate < from.Value) || (to is not null && row.ExDate > to.Value))
            {
                continue;
            }

            var key = (row.Symbol, row.ExDate);
            if (!map.TryGetValue(key, out var existing))
            {
                map[key] = new CombinedDividend(row.CashDividend, row.RecordDate, row.PayDate, row.DisclosedDate, row.Flags);
            }
            else
            {
                var mergedFlags = existing.Flags.Concat(row.Flags).Distinct(StringComparer.Ordinal).ToList();
                var payDate = existing.PayDate is not null && row.PayDate is not null
                    ? (existing.PayDate.Value >= row.PayDate.Value ? existing.PayDate : row.PayDate)
                    : null;
                var disclosed = existing.DisclosedDate <= row.DisclosedDate ? existing.DisclosedDate : row.DisclosedDate;
                map[key] = new CombinedDividend(
                    existing.CashDividend + row.CashDividend,
                    existing.RecordDate,
                    payDate,
                    disclosed,
                    mergedFlags);
            }
        }

        return map;
    }

    private static void AttachCashDividendOnly(
        string symbol,
        DateOnly day,
        Last before,
        CombinedDividend div,
        Result result)
    {
        if (div.CashDividend >= before.Close)
        {
            result.DividendWarnings.Add(new Note(symbol, day,
                $"주당 현금배당({Plain(div.CashDividend)}원)이 앞 종가({Plain(before.Close)}원) 이상이라 배당 계수를 만들지 않았습니다."));
            return;
        }

        var dividendFactor = PriceAdjustmentFile.ComputeDividendFactor(before.Close, div.CashDividend);
        result.Rows.Add(new PriceAdjustment(
            symbol, day, before.Date, before.Close, before.Close, 1m, null, div.CashDividend,
            PriceAdjustmentKind.CashDividend, div.Flags)
        {
            DividendFactor = dividendFactor,
            RecordDate = div.RecordDate,
            PayDate = div.PayDate,
            DisclosedDate = div.DisclosedDate
        });
        result.CashDividendRows++;
    }

    private List<DateOnly> ListDays(DateOnly? from, DateOnly? to)
    {
        var folder = store.PathOf(Path.Combine(MfHistoryStore.Raw, "datago", DataGoApi.StockPrice.Name));
        if (!Directory.Exists(folder))
        {
            return [];
        }

        var days = new List<DateOnly>();
        foreach (var file in Directory.EnumerateFiles(folder, "*.json.gz", SearchOption.AllDirectories))
        {
            if (AtomicFile.IsTemporary(file))
            {
                continue;
            }

            var name = Path.GetFileName(file)[..^".json.gz".Length];
            if (DateOnly.TryParseExact(name, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
                && (from is null || day >= from) && (to is null || day <= to)
                && DataGoApi.StockPrice.RawPath(day) is var expected
                && Path.GetFullPath(file) == store.PathOf(expected))
            {
                days.Add(day);
            }
        }

        days.Sort();
        return days;
    }

    private static void ReadRow(
        DateOnly day,
        int dayIndex,
        Dictionary<string, string> row,
        Dictionary<string, Last> last,
        HashSet<string> seenToday,
        Dictionary<(string Symbol, DateOnly ExDate), CombinedDividend> dividendsByKey,
        HashSet<(string Symbol, DateOnly ExDate)> matchedDividendKeys,
        Result result)
    {
        var symbol = MarketDay.Normalize(row.GetValueOrDefault("srtnCd"));
        if (symbol.Length != 6 || !seenToday.Add(symbol))
        {
            result.UnreadableRows++;
            return;
        }

        result.PriceRows++;
        var close = Number(row.GetValueOrDefault("clpr"));
        var change = Number(row.GetValueOrDefault("vs"));
        var volume = Number(row.GetValueOrDefault("trqu"));
        var open = Number(row.GetValueOrDefault("mkp"));
        var shares = Number(row.GetValueOrDefault("lstgStCnt"));
        var rate = Number(row.GetValueOrDefault("fltRt"));
        var isin = row.GetValueOrDefault("isinCd")?.Trim() ?? string.Empty;
        if (close is not > 0m || change is null)
        {
            result.UnreadableRows++;
            return;
        }

        if (volume is null or 0m)
        {
            // A halted day: the close is carried over. Skip it and compare the first traded day with the last one.
            result.HaltedRows++;
            return;
        }

        var basePrice = close.Value - change.Value;
        if (!last.TryGetValue(symbol, out var before))
        {
            last[symbol] = new Last { Date = day, DayIndex = dayIndex, Close = close.Value, Shares = shares is > 0m ? shares : null, Isin = isin };
            return;
        }

        var skipped = dayIndex - before.DayIndex - 1;
        var isinChanged = isin.Length > 0 && before.Isin.Length > 0 && isin != before.Isin;
        var longGap = skipped > LongGapDays;

        if (basePrice > 0m && rate is { } published
            && Math.Abs(change.Value / basePrice * 100m - published) > ChangeRateTolerance)
        {
            result.ChangeRateMismatches.Add(new Note(symbol, day, string.Create(CultureInfo.InvariantCulture,
                $"fltRt {published} / vs ÷ 기준가 × 100 = {Math.Round(change.Value / basePrice * 100m, 4)}")));
        }

        var relistOpen = skipped > 0 && open is { } o && o == basePrice;
        decimal? gap = basePrice > 0m && open is > 0m ? open.Value / basePrice - 1m : null;

        if (basePrice > 0m && basePrice != before.Close)
        {
            var factor = basePrice / before.Close;
            decimal? shareRatio = shares is > 0m && before.Shares is { } s ? shares.Value / s : null;
            var splitMerge = shareRatio is { } ratio && Math.Abs(ratio * factor - 1m) <= ShareRatioTolerance;
            var kind = splitMerge ? PriceAdjustmentKind.SplitMerge
                : relistOpen ? PriceAdjustmentKind.Relisting
                : factor < 1m ? PriceAdjustmentKind.Rights
                : PriceAdjustmentKind.Other;

            var flags = new List<string>();
            if (relistOpen)
            {
                flags.Add(PriceAdjustmentFlags.RelistOpen);
            }

            if (kind == PriceAdjustmentKind.Relisting && factor < 1m)
            {
                flags.Add(PriceAdjustmentFlags.SpinOffSuspect);
            }

            if (isinChanged)
            {
                flags.Add(PriceAdjustmentFlags.IsinChanged);
            }

            if (longGap)
            {
                flags.Add(PriceAdjustmentFlags.LongGap);
            }

            if (result.ChangeRateMismatches.Count > 0 && result.ChangeRateMismatches[^1] is { } m && m.Symbol == symbol && m.Date == day)
            {
                flags.Add(PriceAdjustmentFlags.ChangeRateMismatch);
            }

            if (gap is { } g && Math.Abs(g) > GapLimit)
            {
                flags.Add(PriceAdjustmentFlags.GapOver30);
            }

            if (kind is PriceAdjustmentKind.Relisting or PriceAdjustmentKind.Other || isinChanged || longGap
                || flags.Contains(PriceAdjustmentFlags.ChangeRateMismatch) || flags.Contains(PriceAdjustmentFlags.GapOver30))
            {
                flags.Add(PriceAdjustmentFlags.Review);
            }

            var created = new PriceAdjustment(
                symbol, day, before.Date, before.Close, basePrice, PriceAdjustmentFile.RoundFactor(factor), shareRatio, null, kind, flags);
            if (dividendsByKey.TryGetValue((symbol, day), out var sameDayDiv))
            {
                matchedDividendKeys.Add((symbol, day));
                if (sameDayDiv.CashDividend >= before.Close)
                {
                    result.DividendWarnings.Add(new Note(symbol, day,
                        $"주당 현금배당({Plain(sameDayDiv.CashDividend)}원)이 앞 종가({Plain(before.Close)}원) 이상이라 배당 계수를 붙이지 않았습니다."));
                }
                else
                {
                    var mergedFlags = flags.Concat(sameDayDiv.Flags).Distinct(StringComparer.Ordinal).ToList();
                    created = created with
                    {
                        CashDividend = sameDayDiv.CashDividend,
                        DividendFactor = PriceAdjustmentFile.ComputeDividendFactor(before.Close, sameDayDiv.CashDividend),
                        RecordDate = sameDayDiv.RecordDate,
                        PayDate = sameDayDiv.PayDate,
                        DisclosedDate = sameDayDiv.DisclosedDate,
                        Flags = mergedFlags
                    };
                    result.CashDividendRows++;
                    result.CashDividendMergedWithPriceFactor++;
                }
            }

            result.Rows.Add(created);
        }
        else
        {
            if (dividendsByKey.TryGetValue((symbol, day), out var div))
            {
                matchedDividendKeys.Add((symbol, day));
                AttachCashDividendOnly(symbol, day, before, div, result);
            }

            if (isinChanged)
            {
                result.IsinChanges.Add(new Note(symbol, day, $"{before.Isin} → {isin} (계수 1)"));
            }

            if (longGap)
            {
                result.LongGaps.Add(new Note(symbol, day, $"{skipped}거래일 비고 {before.Date:yyyy-MM-dd} 뒤 처음 (계수 1)"));
            }
        }

        if (gap is { } dayGap && Math.Abs(dayGap) > GapLimit)
        {
            if (relistOpen)
            {
                result.DailyGapsRelisting++;
            }
            else
            {
                result.DailyGaps.Add(new Gap(symbol, day, open!.Value, basePrice, dayGap, "data.go.kr 일봉"));
            }
        }

        before.Date = day;
        before.DayIndex = dayIndex;
        before.Close = close.Value;
        before.Shares = shares is > 0m ? shares : before.Shares;
        before.Isin = isin.Length > 0 ? isin : before.Isin;
    }

    /// <summary>
    /// For every symbol in the price folder, each pair of recorded days next to each other: the first open of the
    /// later day against the last close of the earlier one in that day's terms (the view of the later morning).
    /// </summary>
    private void CheckMinuteBars(Result result)
    {
        var table = new PriceAdjustments(result.Rows);
        var lastClose = new Dictionary<string, (DateOnly Date, decimal Close)>(StringComparer.Ordinal);
        foreach (var day in bars!.ListDates())
        {
            if ((result.First is { } first && day < first) || (result.Last is { } lastDay && day > lastDay))
            {
                continue;
            }

            var view = table.AsOf(day);
            foreach (var symbol in bars.ListSymbols(day))
            {
                var content = bars.TryRead(day, symbol);
                if (content is null || content.Bars.Count == 0)
                {
                    continue;
                }

                if (lastClose.TryGetValue(symbol, out var before))
                {
                    result.MinutePairsChecked++;
                    var basePrice = view.BasePrice(symbol, before.Date, before.Close);
                    var open = content.Bars[0].Open;
                    var gap = open / basePrice - 1m;
                    if (Math.Abs(gap) > GapLimit)
                    {
                        if (view.Since(symbol, before.Date).Any(r => r.Kind == PriceAdjustmentKind.Relisting || r.HasFlag(PriceAdjustmentFlags.RelistOpen)))
                        {
                            result.MinuteGapsRelisting++;
                        }
                        else
                        {
                            result.MinuteGaps.Add(new Gap(symbol, day, open, basePrice, gap, $"분봉 (앞 기록일 {before.Date:yyyy-MM-dd})"));
                        }
                    }
                }

                lastClose[symbol] = (day, content.Bars[^1].Close);
            }
        }
    }

    private static IEnumerable<string> KnownLines(Result result)
    {
        foreach (var known in KnownCases)
        {
            if (result.First is not { } first || result.Last is not { } last || known.Date < first || known.Date > last)
            {
                yield return $"알려진 일 {known.Name}({known.Symbol}) {known.Date:yyyy-MM-dd}: 기간 밖이라 보지 않음";
                continue;
            }

            var row = result.Rows.FirstOrDefault(r => r.Symbol == known.Symbol && r.Date == known.Date);
            yield return row is null
                ? $"알려진 일 {known.Name}({known.Symbol}) {known.Date:yyyy-MM-dd}: 틀림 — 표에 없음 (기대 r = {Plain(known.Factor)})"
                : row.Factor == known.Factor
                    ? $"알려진 일 {known.Name}({known.Symbol}) {known.Date:yyyy-MM-dd}: 맞음 r = {Plain(row.Factor)}, 종류 {PriceAdjustmentFile.KindName(row.Kind)}, 상장주식수 비 {(row.ShareRatio is { } s ? Plain(Math.Round(s, 4)) : "모름")}"
                    : $"알려진 일 {known.Name}({known.Symbol}) {known.Date:yyyy-MM-dd}: 틀림 — r = {Plain(row.Factor)} (기대 {Plain(known.Factor)})";
        }
    }

    private string Report(Result result)
    {
        var text = new StringBuilder();
        void Line(string line = "") => text.Append(line).Append('\n');

        Line("# 가격 조정 계수 표 보고서");
        Line();
        Line($"`mf-history adjustments`가 만든 것. 표: `{TablePath.Replace('\\', '/')}` (형식: docs/price-adjustment-format.md). 원본 시세 파일은 고치지 않았다.");
        Line();
        Line("## 요약");
        Line();
        Line($"- 기간: {result.First:yyyy-MM-dd} ~ {result.Last:yyyy-MM-dd}, 거래일 {result.Days:N0}일, 시세 줄 {result.PriceRows:N0} (거래 정지 줄 {result.HaltedRows:N0}, 읽지 못한 줄 {result.UnreadableRows:N0})");
        var priceFactorCount = result.Rows.Count(r => r.HasPriceFactor);
        Line($"- **표의 행 수 (계수가 1이 아닌 종목·날): {priceFactorCount:N0}**");
        if (result.DividendsLoaded)
        {
            Line($"- **현금 배당이 든 행: {result.CashDividendRows:N0}** (현금 배당만 {result.Rows.Count(r => r.Kind == PriceAdjustmentKind.CashDividend):N0}, 기준가 변경과 동시 {result.CashDividendMergedWithPriceFactor:N0}, 표 전체 행 수 {result.Rows.Count:N0})");
        }

        foreach (var kind in Enum.GetValues<PriceAdjustmentKind>())
        {
            if (kind == PriceAdjustmentKind.CashDividend && !result.DividendsLoaded)
            {
                continue;
            }

            Line($"  - {PriceAdjustmentFile.KindName(kind)}: {result.Rows.Count(r => r.Kind == kind):N0}");
        }

        Line($"- 사람이 볼 표시(`review`)가 붙은 행: {result.Rows.Count(r => r.HasFlag(PriceAdjustmentFlags.Review)):N0}");
        Line($"- 등락률 검산(`fltRt` ≈ `vs ÷ 기준가 × 100`, ±{ChangeRateTolerance}%p) 어긋남: {result.ChangeRateMismatches.Count:N0}");
        Line($"- 일봉 시가가 기준가에서 ±30% 밖 (재상장 뺌): **{result.DailyGaps.Count:N0}** (재상장이라 뺀 것 {result.DailyGapsRelisting:N0})");
        Line(bars is null
            ? "- 분봉 갭 검사: 하지 않음 (시세 폴더 없음. `--data <시세 폴더>`)"
            : $"- 분봉 갭 검사: 이어진 기록일 {result.MinutePairsChecked:N0}쌍, 첫 봉 시가가 고친 앞 종가에서 ±30% 밖 (재상장 뺌): **{result.MinuteGaps.Count:N0}** (재상장이라 뺀 것 {result.MinuteGapsRelisting:N0})");
        Line();
        Line("±30% 밖이 0이 아니면 계수가 빠졌거나 틀렸을 수 있다. 정리매매(상장폐지 전)는 가격제한폭이 없어 여기에 나올 수 있으므로 종목을 보고 판단한다.");
        Line();
        Line("## 알려진 일과 대조");
        Line();
        foreach (var line in KnownLines(result))
        {
            Line("- " + line);
        }

        Line();
        Line("## 권리락 (무상·유상증자, 주식배당) — DART 배정 비율과 대조할 것");
        Line();
        Line("`r = 1 / (1 + 배정 비율)`이면 무상증자. 호가 단위 반올림 안에서 맞아야 한다.");
        Line();
        Rows(result.Rows.Where(r => r.Kind == PriceAdjustmentKind.Rights), Line, withImplied: true);
        Line("## 분할·병합");
        Line();
        Rows(result.Rows.Where(r => r.Kind == PriceAdjustmentKind.SplitMerge), Line, withImplied: false);
        Line("## 재상장 (시가 기준가) — 인적분할 의심 포함");
        Line();
        Line("인적분할은 존속 회사의 값만 내려가고 새 회사 주식을 따로 받으므로 가격 비만으로는 수익률이 틀린다. 검증은 그 보유를 그날 판 것으로 본다 (docs/holding-period.md 5.3).");
        Line();
        Rows(result.Rows.Where(r => r.Kind == PriceAdjustmentKind.Relisting), Line, withImplied: false);
        Line("## 그 밖 (r > 1인데 상장주식수가 맞지 않음 등)");
        Line();
        Rows(result.Rows.Where(r => r.Kind == PriceAdjustmentKind.Other), Line, withImplied: false);
        Line("## ±30% 밖 갭");
        Line();
        Gaps(result.DailyGaps.Concat(result.MinuteGaps), Line);
        Line("## ISIN이 바뀐 날, 30거래일 넘게 빈 뒤의 첫날 (계수 1인 날)");
        Line();
        Notes(result.IsinChanges.Concat(result.LongGaps), Line);
        Line("## 등락률 검산 어긋남");
        Line();
        Notes(result.ChangeRateMismatches, Line);
        if (result.DividendsLoaded)
        {
            Line("## 현금 배당 (H6, OpenDART 현금ㆍ현물배당결정)");
            Line();
            var divRows = result.Rows.Where(r => r.HasCashDividend).ToList();
            Line($"- 원장(`{DividendBuild.LedgerPath.Replace('\\', '/')}`)에서 합친 현금 배당 행: {divRows.Count:N0}건 (기준가 변경과 동시 {result.CashDividendMergedWithPriceFactor:N0}건, 시세 앞 종가 없음으로 못 합친 건 {result.UnmatchedDividends:N0}건)");
            Line($"- 배당락일 뒤 공시(`disclosed-after-ex-date`): {divRows.Count(r => r.IsDisclosedAfterExDate):N0}건, 지급일 미기재(`pay-date-missing`): {divRows.Count(r => r.PayDate is null):N0}건");
            if (result.TopNDividendCoverage is { } cov)
            {
                Line(string.Create(CultureInfo.InvariantCulture,
                    $"- 마법공식 상위 {cov.TopN} 배당락 종목·일: 총 {cov.TotalSymbolDays:N0}건 (연평균 **{cov.AnnualAverage:0.1}건/년**, 설계 어림 30~50건/년, 그중 배당락일 뒤 공시 {cov.DisclosedAfterExDateSymbolDays:N0}건)"));
            }

            if (result.DividendWarnings.Count > 0)
            {
                Line();
                Notes(result.DividendWarnings, Line);
            }
            else
            {
                Line();
            }
        }

        return text.ToString();
    }

    private static void Rows(IEnumerable<PriceAdjustment> rows, Action<string> line, bool withImplied)
    {
        var list = rows.ToList();
        if (list.Count == 0)
        {
            line("없음.");
            line(string.Empty);
            return;
        }

        line(withImplied
            ? "| 종목 | 날짜 | 앞 거래일 | 앞 종가 | 기준가 | r | 1/r − 1 (배정 비율 어림) | 상장주식수 비 | 표시 |"
            : "| 종목 | 날짜 | 앞 거래일 | 앞 종가 | 기준가 | r | 상장주식수 비 | 표시 |");
        line(withImplied ? "| --- | --- | --- | ---: | ---: | ---: | ---: | ---: | --- |" : "| --- | --- | --- | ---: | ---: | ---: | ---: | --- |");
        foreach (var r in list.Take(ReportExamples))
        {
            var ratio = r.ShareRatio is { } s ? Plain(Math.Round(s, 4)) : "모름";
            var flags = r.Flags.Count == 0 ? string.Empty : string.Join(", ", r.Flags);
            line(withImplied
                ? $"| {r.Symbol} | {r.Date:yyyy-MM-dd} | {r.PreviousDate:yyyy-MM-dd} | {Plain(r.PreviousClose)} | {Plain(r.BasePrice)} | {Plain(Math.Round(r.Factor, 6))} | {Plain(Math.Round(1m / r.Factor - 1m, 4))} | {ratio} | {flags} |"
                : $"| {r.Symbol} | {r.Date:yyyy-MM-dd} | {r.PreviousDate:yyyy-MM-dd} | {Plain(r.PreviousClose)} | {Plain(r.BasePrice)} | {Plain(Math.Round(r.Factor, 6))} | {ratio} | {flags} |");
        }

        if (list.Count > ReportExamples)
        {
            line($"| … {list.Count - ReportExamples:N0}개 더 (표 파일에 모두 있음) |");
        }

        line(string.Empty);
    }

    private static void Gaps(IEnumerable<Gap> gaps, Action<string> line)
    {
        var list = gaps.ToList();
        if (list.Count == 0)
        {
            line("없음.");
            line(string.Empty);
            return;
        }

        line("| 종목 | 날짜 | 시가 | 기준가 (고친 앞 종가) | 갭 | 어디서 |");
        line("| --- | --- | ---: | ---: | ---: | --- |");
        foreach (var g in list.Take(ReportExamples))
        {
            line($"| {g.Symbol} | {g.Date:yyyy-MM-dd} | {Plain(g.Open)} | {Plain(Math.Round(g.Base, 2))} | {Plain(Math.Round(g.Ratio * 100m, 2))}% | {g.Source} |");
        }

        if (list.Count > ReportExamples)
        {
            line($"| … {list.Count - ReportExamples:N0}개 더 |");
        }

        line(string.Empty);
    }

    private static void Notes(IEnumerable<Note> notes, Action<string> line)
    {
        var list = notes.ToList();
        if (list.Count == 0)
        {
            line("없음.");
            line(string.Empty);
            return;
        }

        foreach (var n in list.Take(ReportExamples))
        {
            line($"- {n.Symbol} {n.Date:yyyy-MM-dd}: {n.What}");
        }

        if (list.Count > ReportExamples)
        {
            line($"- … {list.Count - ReportExamples:N0}개 더");
        }

        line(string.Empty);
    }

    private static string Plain(decimal value) => value.ToString("#,0.######", CultureInfo.InvariantCulture);

    /// <summary>Numbers may come as text or JSON numbers, maybe with commas; empty or <c>-</c> means none.</summary>
    private static decimal? Number(string? text)
    {
        text = text?.Replace(",", string.Empty, StringComparison.Ordinal).Trim();
        return decimal.TryParse(text, NumberStyles.Number | NumberStyles.AllowExponent, CultureInfo.InvariantCulture, out var value)
            ? value
            : null;
    }
}
