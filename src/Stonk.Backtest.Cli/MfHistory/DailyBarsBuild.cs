using System.Globalization;
using System.Text;
using Stonk.Backtest.Data;
using Stonk.Core.MarketData;
using Stonk.Core.Models;

namespace Stonk.Backtest.Cli.MfHistory;

/// <summary>
/// The research PC's daily bars (docs/holding-period.md 5.7 and H2, docs/daily-bar-format.md):
/// <list type="bullet">
/// <item><c>mf-history daily-bars</c> (<see cref="Build"/>): the data.go.kr stock prices already in
/// <c>raw/datago/stock-price/</c> become one daily-bar file per day in <c>derived/daily/</c> (source
/// <c>data-go-kr</c>, delisted symbols included). These fill every day the server did not fetch.</item>
/// <item><c>mf-history daily-compare</c> (<see cref="Compare"/>): on every day the server's archive brought Toss
/// daily bars for, the Toss daily bar, the data.go.kr daily bar and the last minute bar's close are compared, and
/// <c>reports/daily-compare.md</c> lists what does not agree.</item>
/// </list>
/// Reads only what is already on this PC; calls nothing; changes no price file.
/// </summary>
public sealed class DailyBarsBuild(MfHistoryStore store, TextWriter output)
{
    public static readonly string DailyFolder = Path.Combine(MfHistoryStore.Derived, "daily");
    public static readonly string ReportPath = Path.Combine(MfHistoryStore.Reports, "daily-compare.md");

    /// <summary>At most this many examples per list in the report.</summary>
    public const int ReportExamples = 50;

    public string DailyDirectory => store.PathOf(DailyFolder);

    /// <summary>What one data.go.kr day held.</summary>
    public sealed record DayRead(IReadOnlyList<DailyBar> Bars, int Halted, int Unreadable);

    /// <summary>One comparison: how many pairs, and the ones that differ.</summary>
    public sealed class Comparison(string name)
    {
        public string Name { get; } = name;

        public int Pairs { get; set; }

        public List<(DateOnly Date, string Symbol, decimal Left, decimal Right)> Differences { get; } = [];
    }

    /// <summary>What the last <see cref="Compare"/> found (tests read it).</summary>
    public sealed class CompareResult
    {
        public int Days { get; set; }

        public int TossRows { get; set; }

        public Comparison TossVsDataGo { get; } = new("토스 일봉 종가 ↔ 공공데이터포털 종가(clpr)");

        public Comparison TossVsMinute { get; } = new("토스 일봉 종가 ↔ 분봉 마지막 봉 종가");

        public Comparison DataGoVsMinute { get; } = new("공공데이터포털 종가 ↔ 분봉 마지막 봉 종가");

        /// <summary>Open, high or low differ between Toss and data.go.kr (close is in <see cref="TossVsDataGo"/>).</summary>
        public Comparison TossVsDataGoRange { get; } = new("토스 일봉 시가·고가·저가 ↔ 공공데이터포털");

        public int NoDataGoDay { get; set; }

        public int NoDataGoRow { get; set; }

        public int NoMinuteFile { get; set; }

        public int Unreadable { get; set; }

        /// <summary>What tells the causes of a difference apart (issue #85).</summary>
        public DailyCompareDiagnosis Diagnosis { get; } = new();

        public int Mismatches => TossVsDataGo.Differences.Count + TossVsMinute.Differences.Count + DataGoVsMinute.Differences.Count;
    }

    public CompareResult? LastCompare { get; private set; }

    /// <summary>
    /// Writes <c>derived/daily/YYYY-MM-DD.csv</c> for every day of the data.go.kr prices in the range. A day whose
    /// file is newer than its raw file is left as it is unless <paramref name="force"/>.
    /// </summary>
    public int Build(DateOnly? from, DateOnly? to, bool force)
    {
        var days = DataGoDays(from, to);
        if (days.Count == 0)
        {
            output.WriteLine("raw/datago/stock-price/ 에 읽을 날이 없습니다. 먼저 'mf-history fetch --datago' 로 시세를 받으십시오.");
            return BacktestCommandLine.ExitFailed;
        }

        var daily = new DailyBarStore(DailyDirectory, DailyBarFile.SourceDataGoKr);
        int written = 0, skipped = 0, closed = 0, halted = 0, unreadable = 0;
        DateOnly? first = null, last = null;
        foreach (var day in days)
        {
            var raw = store.PathOf(DataGoApi.StockPrice.RawPath(day));
            var target = daily.GetPath(day);
            if (!force && File.Exists(target) && File.GetLastWriteTimeUtc(target) >= File.GetLastWriteTimeUtc(raw))
            {
                skipped++;
                continue;
            }

            var read = ReadDataGo(day);
            halted += read.Halted;
            unreadable += read.Unreadable;
            if (read.Bars.Count == 0)
            {
                closed++;
                continue; // a closed day: no file
            }

            daily.Write(day, read.Bars);
            written++;
            first ??= day;
            last = day;
        }

        output.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"공공데이터포털 일봉: {days[0]:yyyy-MM-dd} ~ {days[^1]:yyyy-MM-dd}, 쓴 날 {written:N0}, 이미 최신 {skipped:N0}, 행 없는 날 {closed:N0} → {DailyFolder}"));
        output.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"  거래정지 등으로 뺀 행(가격 0): {halted:N0}, 읽지 못한 행: {unreadable:N0}. 값은 그날 실제 가격 그대로입니다 (수정주가 아님)."));
        return BacktestCommandLine.ExitOk;
    }

    /// <summary>
    /// The three-way check of every day in <paramref name="minuteData"/> that has the server's daily bars. Writes the
    /// report; returns <see cref="BacktestCommandLine.ExitOk"/> whatever it finds (differences are for a person to read).
    /// </summary>
    public int Compare(string minuteData, DateOnly? from, DateOnly? to)
    {
        var sources = new DailyBarSources(minuteData, Directory.Exists(DailyDirectory) ? DailyDirectory : null);
        var minutes = new MinuteBarStore(minuteData);
        var result = new CompareResult();
        var tradingDays = minutes.ListDates().OrderBy(d => d).ToList();
        var tossDays = new List<(DateOnly Day, IReadOnlyList<DailyBar> Bars)>();
        foreach (var day in tradingDays)
        {
            if ((from is not null && day < from) || (to is not null && day > to))
            {
                continue;
            }

            DailyBarFileContent? toss;
            try
            {
                toss = sources.Toss(day);
            }
            catch (Exception ex) when (ex is FormatException or IOException)
            {
                result.Unreadable++;
                output.WriteLine($"  {day:yyyy-MM-dd}: 토스 일봉 파일을 읽지 못함: {ex.Message}");
                continue;
            }

            if (toss is null)
            {
                continue;
            }

            result.Days++;
            tossDays.Add((day, toss.Bars));
            var dataGo = DataGoBars(day, sources);
            if (dataGo is null)
            {
                result.NoDataGoDay++;
            }

            foreach (var bar in toss.Bars)
            {
                result.TossRows++;
                var official = dataGo?.GetValueOrDefault(bar.Symbol);
                if (dataGo is not null && official is null)
                {
                    result.NoDataGoRow++;
                }

                var dayMinutes = MinuteBars(minutes, day, bar.Symbol, result);
                var lastBar = dayMinutes?[^1];
                var lastClose = lastBar?.Close;
                if (dayMinutes is not null)
                {
                    result.Diagnosis.NoteMinutes(bar, dayMinutes);
                }

                if (official is not null)
                {
                    Note(result.TossVsDataGo, day, bar.Symbol, bar.Close, official.Close);
                    result.Diagnosis.NoteSameDay(bar, official);
                    result.Diagnosis.NoteShift(0, bar.Close, official.Close);
                    // Counted only: the list in the report is of closes.
                    result.TossVsDataGoRange.Pairs++;
                    if (bar.Open != official.Open || bar.High != official.High || bar.Low != official.Low)
                    {
                        result.TossVsDataGoRange.Differences.Add((day, bar.Symbol, bar.High, official.High));
                    }
                }

                if (lastClose is not null)
                {
                    Note(result.TossVsMinute, day, bar.Symbol, bar.Close, lastClose.Value);
                    if (official is not null)
                    {
                        Note(result.DataGoVsMinute, day, bar.Symbol, official.Close, lastClose.Value);
                        if (official.Close != lastClose.Value && lastBar!.Time != DailyCompareDiagnosis.LastRegularMinute(day))
                        {
                            result.Diagnosis.DataGoVsMinuteNotAtClose++;
                        }
                    }
                }
            }
        }

        // The Toss day against the trading day before and after it (a date read in the wrong time zone).
        var dataGoCache = new Dictionary<DateOnly, Dictionary<string, DailyBar>?>();
        foreach (var (day, bars) in tossDays)
        {
            var index = tradingDays.BinarySearch(day);
            foreach (var offset in new[] { -1, 1 })
            {
                var other = index + offset;
                if (other < 0 || other >= tradingDays.Count)
                {
                    continue;
                }

                var otherDay = tradingDays[other];
                if (!dataGoCache.TryGetValue(otherDay, out var otherBars))
                {
                    otherBars = DataGoBars(otherDay, sources);
                    dataGoCache[otherDay] = otherBars;
                }

                foreach (var bar in bars)
                {
                    if (otherBars?.GetValueOrDefault(bar.Symbol) is { } official)
                    {
                        result.Diagnosis.NoteShift(offset, bar.Close, official.Close);
                    }
                }
            }
        }

        store.WriteAtomic(ReportPath, new UTF8Encoding(false).GetBytes(Report(result, minuteData)));
        LastCompare = result;

        if (result.Days == 0)
        {
            output.WriteLine($"시세 폴더 '{minuteData}'에 서버의 토스 일봉(하루 묶음 형식 3의 daily.csv)이 있는 날이 없습니다. 대조할 것이 없습니다.");
        }
        else
        {
            output.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"일봉 대조: 토스 일봉이 있는 날 {result.Days:N0}일, 종목·날 {result.TossRows:N0}개"));
            foreach (var c in new[] { result.TossVsDataGo, result.TossVsMinute, result.DataGoVsMinute })
            {
                output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"  {c.Name}: 견준 {c.Pairs:N0}, 어긋남 {c.Differences.Count:N0}"));
            }

            output.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"  공공데이터포털 일봉이 없는 날 {result.NoDataGoDay:N0}, 그날 행이 없는 종목 {result.NoDataGoRow:N0}, 분봉 파일이 없는 종목·날 {result.NoMinuteFile:N0}"));
            output.WriteLine("  까닭 가르기 (수와 비율만, 가격 없음):");
            foreach (var line in result.Diagnosis.Lines(result))
            {
                output.WriteLine("    " + line);
            }

            output.WriteLine(result.Mismatches == 0
                ? "  어긋난 수 0."
                : "  어긋난 수가 0이 아닙니다: 보고서의 종목·날을 살펴보십시오 (토스 일봉 종가는 정규장 뒤 체결까지 반영한 통합 종가라 정규장 종가와 다를 수 있음, 이슈 #85).");
        }

        output.WriteLine($"보고서: {ReportPath}");
        return BacktestCommandLine.ExitOk;
    }

    private static void Note(Comparison comparison, DateOnly day, string symbol, decimal left, decimal right)
    {
        comparison.Pairs++;
        if (left != right)
        {
            comparison.Differences.Add((day, symbol, left, right));
        }
    }

    /// <summary>The data.go.kr bars of the day: from <c>derived/daily/</c>, or read from the raw prices when that has none.</summary>
    private Dictionary<string, DailyBar>? DataGoBars(DateOnly day, DailyBarSources sources)
    {
        IReadOnlyList<DailyBar>? bars = null;
        try
        {
            bars = sources.DataGo(day)?.Bars;
        }
        catch (Exception ex) when (ex is FormatException or IOException)
        {
            bars = null;
        }

        if (bars is null && store.Exists(DataGoApi.StockPrice.RawPath(day)))
        {
            bars = ReadDataGo(day).Bars;
        }

        return bars is null or { Count: 0 } ? null : bars.ToDictionary(b => b.Symbol, StringComparer.Ordinal);
    }

    /// <summary>The symbol's minute bars of the day (at least one), or <c>null</c>.</summary>
    private static IReadOnlyList<MinuteBar>? MinuteBars(MinuteBarStore minutes, DateOnly day, string symbol, CompareResult result)
    {
        try
        {
            var content = minutes.TryRead(day, symbol);
            if (content is null || content.Bars.Count == 0)
            {
                result.NoMinuteFile++;
                return null;
            }

            return content.Bars;
        }
        catch (Exception ex) when (ex is MinuteBarFormatException or IOException)
        {
            result.Unreadable++;
            return null;
        }
    }

    /// <summary>
    /// One day of data.go.kr prices as daily bars: <c>mkp</c>, <c>hipr</c>, <c>lopr</c>, <c>clpr</c>, <c>trqu</c>.
    /// A row without a positive price (a halted day: no open) is left out; so is one that is unreadable.
    /// </summary>
    public DayRead ReadDataGo(DateOnly day)
    {
        var bars = new Dictionary<string, DailyBar>(StringComparer.Ordinal);
        int halted = 0, unreadable = 0;
        foreach (var row in DataGoRows.Read(store.ReadGzip(DataGoApi.StockPrice.RawPath(day))))
        {
            var symbol = MarketDay.Normalize(row.GetValueOrDefault("srtnCd"));
            var open = Number(row.GetValueOrDefault("mkp"));
            var high = Number(row.GetValueOrDefault("hipr"));
            var low = Number(row.GetValueOrDefault("lopr"));
            var close = Number(row.GetValueOrDefault("clpr"));
            var volume = Number(row.GetValueOrDefault("trqu"));
            if (!MinuteBarFile.IsValidSymbol(symbol) || close is null || volume is null || volume < 0m || bars.ContainsKey(symbol))
            {
                unreadable++;
                continue;
            }

            if (open is not > 0m || high is not > 0m || low is not > 0m)
            {
                halted++;
                continue;
            }

            var shares = (long)decimal.Truncate(volume.Value);
            if (DailyBarFile.DescribeProblem(open.Value, high.Value, low.Value, close.Value, shares) is not null)
            {
                unreadable++;
                continue;
            }

            bars[symbol] = new DailyBar(symbol, day, open.Value, high.Value, low.Value, close.Value, shares);
        }

        return new DayRead(bars.Values.ToList(), halted, unreadable);
    }

    private List<DateOnly> DataGoDays(DateOnly? from, DateOnly? to)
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
                && Path.GetFullPath(file) == store.PathOf(DataGoApi.StockPrice.RawPath(day)))
            {
                days.Add(day);
            }
        }

        days.Sort();
        return days;
    }

    private static decimal? Number(string? text)
    {
        text = text?.Replace(",", string.Empty, StringComparison.Ordinal).Trim();
        return decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out var value) ? value : null;
    }

    private static string Report(CompareResult r, string minuteData)
    {
        var text = new StringBuilder();
        text.AppendLine("# 일봉 대조 (토스 일봉 · 공공데이터포털 일봉 · 분봉 마지막 종가)");
        text.AppendLine();
        text.AppendLine("`stonk-research mf-history daily-compare` 가 썼습니다 (docs/holding-period.md H2, docs/daily-bar-format.md).");
        text.AppendLine(string.Create(CultureInfo.InvariantCulture, $"시세 폴더: `{minuteData}`. 토스 일봉이 있는 날 {r.Days:N0}일, 종목·날 {r.TossRows:N0}개."));
        text.AppendLine();
        text.AppendLine("| 대조 | 견준 수 | 어긋난 수 |");
        text.AppendLine("| --- | ---: | ---: |");
        foreach (var c in new[] { r.TossVsDataGo, r.TossVsMinute, r.DataGoVsMinute, r.TossVsDataGoRange })
        {
            text.AppendLine(string.Create(CultureInfo.InvariantCulture, $"| {c.Name} | {c.Pairs:N0} | {c.Differences.Count:N0} |"));
        }

        text.AppendLine();
        text.AppendLine(string.Create(CultureInfo.InvariantCulture,
            $"공공데이터포털 일봉이 없는 날 {r.NoDataGoDay:N0} (아직 받지 않음: 다음 날 13시 뒤에 나옴), 그날 공공데이터포털에 행이 없는 종목 {r.NoDataGoRow:N0}, 분봉 파일이 없는 종목·날 {r.NoMinuteFile:N0}, 읽지 못한 파일 {r.Unreadable:N0}."));
        text.AppendLine();
        text.AppendLine("읽는 법:");
        text.AppendLine();
        text.AppendLine("- 공공데이터포털의 종가(`clpr`)는 KRX 정규장 종가입니다. 분봉 파일은 정규장(보통 09:00~15:30, 장 시간이 다른 날은 docs/market-data.md의 표)만 담으므로 마지막 봉의 종가는 보통 이것과 같아야 합니다. 단 서버는 15:30까지만 받으므로 수능 날(16:30 마감)의 분봉은 마감 봉이 없어 다를 수 있습니다.");
        text.AppendLine("- 결론(이슈 #85): 토스의 국내 일봉 \"종가\"는 정규장 종가가 아니라 정규장 뒤 체결(KRX 시간외 단일가, NXT 애프터마켓)까지 반영한 KRX·NXT 통합 마지막 체결가입니다. 서버의 받기 버그가 아닙니다. 그래서 연구용 도구의 일봉은 정규장 종가(공공데이터포털 일봉, 없는 날은 그날 정규장 분봉으로 만든 값)를 쓰고, 토스 일봉 종가는 정규장 종가 자리에 쓰지 않습니다. 이 보고서의 토스 종가는 \"통합 종가\"로 읽으십시오.");
        text.AppendLine("- 거래량은 견주지 않습니다 (토스 일봉은 모든 매매 구분의 합, 분봉 합과 다름).");
        text.AppendLine("- 위의 까닭으로 설명되지 않는 어긋남(특히 공공데이터포털 ↔ 분봉)은 그 종목·날을 살펴보십시오.");
        text.AppendLine();
        text.AppendLine("## 까닭 가르기");
        text.AppendLine();
        foreach (var line in r.Diagnosis.Lines(r))
        {
            text.AppendLine("- " + line);
        }

        text.AppendLine();
        DailyCompareDiagnosis.AppendReading(text);
        foreach (var c in new[] { r.TossVsDataGo, r.TossVsMinute, r.DataGoVsMinute })
        {
            text.AppendLine();
            text.AppendLine($"## {c.Name}");
            text.AppendLine();
            if (c.Differences.Count == 0)
            {
                text.AppendLine("어긋난 것 없음.");
                continue;
            }

            text.AppendLine("| 날 | 종목 | 왼쪽 | 오른쪽 | 차이 |");
            text.AppendLine("| --- | --- | ---: | ---: | ---: |");
            foreach (var (date, symbol, left, right) in c.Differences.Take(ReportExamples))
            {
                text.AppendLine(string.Create(CultureInfo.InvariantCulture,
                    $"| {date:yyyy-MM-dd} | {symbol} | {left:0.##} | {right:0.##} | {left - right:+0.##;-0.##;0} |"));
            }

            if (c.Differences.Count > ReportExamples)
            {
                text.AppendLine();
                text.AppendLine(string.Create(CultureInfo.InvariantCulture, $"외 {c.Differences.Count - ReportExamples:N0}개."));
            }
        }

        return text.ToString();
    }
}
