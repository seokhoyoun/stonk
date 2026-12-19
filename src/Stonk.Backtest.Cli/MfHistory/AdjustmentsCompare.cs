using System.Globalization;
using System.Text;
using Stonk.Core.MarketData;

namespace Stonk.Backtest.Cli.MfHistory;

/// <summary>
/// <c>mf-history adjustments-compare</c> (docs/holding-period.md 5.4 and H3, docs/price-adjustment-format.md):
/// compares the server's morning base-price estimates brought in by daily archives
/// (<c>&lt;data&gt;/YYYY-MM-DD/base-prices.csv</c>) against the research PC's price adjustment table
/// (<c>derived/adjustments/factors.csv</c>) and, for days present in <c>raw/datago/stock-price/</c>, against
/// every symbol's official exchange base price (<c>clpr − vs</c>). Writes <c>reports/adjustments-compare.md</c>.
/// Reads only local files; makes no network calls; modifies no price files.
/// </summary>
public sealed class AdjustmentsCompare(MfHistoryStore store, TextWriter output)
{
    public static readonly string ReportPath = Path.Combine(MfHistoryStore.Reports, "adjustments-compare.md");

    /// <summary>At most this many examples per table in the report.</summary>
    public const int ReportExamples = 50;

    public sealed record Mismatch(
        DateOnly Date,
        string Symbol,
        decimal EstimatedBase,
        decimal CandidateMin,
        decimal CandidateMax,
        decimal OfficialBase,
        string Flags);

    public sealed record FalseChanged(
        DateOnly Date,
        string Symbol,
        decimal EstimatedBase,
        decimal? PreviousClose,
        decimal? EstimatedFactor,
        string Flags);

    public sealed record MissedAdjustment(
        DateOnly Date,
        string Symbol,
        BasePriceEstimateStatus Status,
        decimal OfficialBase,
        decimal TableFactor,
        string Flags);

    public sealed class CompareResult
    {
        public int Days { get; set; }

        public int EstimateRows { get; set; }

        public int OkRows { get; set; }

        public int FailedRows { get; set; }

        public int NoLimitsRows { get; set; }

        public int UnreadableFiles { get; set; }

        /// <summary>Rows in <c>factors.csv</c> on days where the server also had an estimate for that symbol.</summary>
        public int FactorPairs { get; set; }

        public int FactorExactMatches { get; set; }

        public int FactorWithinCandidates { get; set; }

        public List<Mismatch> FactorMismatches { get; } = [];

        public List<MissedAdjustment> FactorServerSkipped { get; } = [];

        /// <summary>Symbols the server flagged as <c>changed</c> on a day covered by data.go.kr, yet absent from <c>factors.csv</c>.</summary>
        public List<FalseChanged> FalseChangedFlags { get; } = [];

        /// <summary>All symbols compared against official <c>clpr − vs</c> on days where data.go.kr raw prices exist.</summary>
        public int OfficialPairs { get; set; }

        public int OfficialExactMatches { get; set; }

        public int OfficialWithinCandidates { get; set; }

        public List<Mismatch> OfficialMismatches { get; } = [];

        public int NoDataGoDay { get; set; }

        public int NoDataGoRow { get; set; }

        public int TableRowCount { get; set; }

        public bool TablePresent { get; set; }

        public int TotalMismatches => FactorMismatches.Count + OfficialMismatches.Count;
    }

    public CompareResult? LastResult { get; private set; }

    public int Run(string minuteData, DateOnly? from, DateOnly? to)
    {
        var result = new CompareResult();

        var tablePath = store.PathOf(AdjustmentBuild.TablePath);
        var tableByKey = new Dictionary<(DateOnly Date, string Symbol), PriceAdjustment>();
        if (File.Exists(tablePath))
        {
            var verify = PriceAdjustmentFile.VerifyFile(tablePath);
            if (verify.Rows is null)
            {
                throw new InvalidOperationException($"계수 표 '{tablePath}'을(를) 읽을 수 없습니다: {verify.Error}");
            }

            result.TablePresent = true;
            result.TableRowCount = verify.Rows.Count;
            foreach (var row in verify.Rows)
            {
                // Cash-dividend-only rows (factor == 1) do not change the exchange base price.
                if (row.HasPriceFactor)
                {
                    tableByKey[(row.Date, row.Symbol)] = row;
                }
            }
        }

        foreach (var (day, path) in ListBasePriceFiles(minuteData, from, to))
        {
            BasePriceEstimateFileContent content;
            try
            {
                content = BasePriceEstimateFile.Read(path);
                if (content.Date != day)
                {
                    throw new FormatException($"date={content.Date:yyyy-MM-dd} does not match folder {day:yyyy-MM-dd}.");
                }
            }
            catch (Exception ex) when (ex is FormatException or IOException)
            {
                result.UnreadableFiles++;
                output.WriteLine($"  {day:yyyy-MM-dd}: 아침 기준가 추정 파일을 읽지 못함: {ex.Message}");
                continue;
            }

            result.Days++;
            var official = ReadOfficialBasePrices(day);
            if (official is null)
            {
                result.NoDataGoDay++;
            }

            foreach (var est in content.Estimates)
            {
                result.EstimateRows++;
                switch (est.Status)
                {
                    case BasePriceEstimateStatus.Ok:
                        result.OkRows++;
                        break;
                    case BasePriceEstimateStatus.Failed:
                        result.FailedRows++;
                        break;
                    case BasePriceEstimateStatus.NoLimits:
                        result.NoLimitsRows++;
                        break;
                }

                var flags = string.Join(';', est.Flags);
                if (tableByKey.TryGetValue((day, est.Symbol), out var tableRow))
                {
                    result.FactorPairs++;
                    if (est.Status != BasePriceEstimateStatus.Ok || est.BasePrice is not { } estBase
                        || est.CandidateMin is not { } cMin || est.CandidateMax is not { } cMax)
                    {
                        result.FactorServerSkipped.Add(new MissedAdjustment(day, est.Symbol, est.Status, tableRow.BasePrice, tableRow.Factor, flags));
                    }
                    else if (estBase == tableRow.BasePrice)
                    {
                        result.FactorExactMatches++;
                    }
                    else if (tableRow.BasePrice >= cMin && tableRow.BasePrice <= cMax)
                    {
                        result.FactorWithinCandidates++;
                    }
                    else
                    {
                        result.FactorMismatches.Add(new Mismatch(day, est.Symbol, estBase, cMin, cMax, tableRow.BasePrice, flags));
                    }
                }
                else if (est.Status == BasePriceEstimateStatus.Ok && est.HasFlag(BasePriceEstimateFlags.Changed)
                         && (official is not null || result.TablePresent))
                {
                    // Only count false positive when data.go.kr has that day (so the table could know about it).
                    if (official is not null && official.ContainsKey(est.Symbol))
                    {
                        result.FalseChangedFlags.Add(new FalseChanged(day, est.Symbol, est.BasePrice!.Value, est.PreviousClose, est.EstimatedFactor, flags));
                    }
                }

                if (official is not null)
                {
                    if (!official.TryGetValue(est.Symbol, out var officialBase))
                    {
                        result.NoDataGoRow++;
                    }
                    else if (est.Status == BasePriceEstimateStatus.Ok && est.BasePrice is { } estBase
                             && est.CandidateMin is { } cMin && est.CandidateMax is { } cMax)
                    {
                        result.OfficialPairs++;
                        if (estBase == officialBase)
                        {
                            result.OfficialExactMatches++;
                        }
                        else if (officialBase >= cMin && officialBase <= cMax)
                        {
                            result.OfficialWithinCandidates++;
                        }
                        else
                        {
                            result.OfficialMismatches.Add(new Mismatch(day, est.Symbol, estBase, cMin, cMax, officialBase, flags));
                        }
                    }
                }
            }
        }

        store.WriteAtomic(ReportPath, new UTF8Encoding(false).GetBytes(Report(result, minuteData)));
        LastResult = result;

        if (result.Days == 0)
        {
            output.WriteLine($"시세 폴더 '{minuteData}'에 서버의 아침 기준가 추정(하루 묶음 형식 3의 base-prices.csv)이 있는 날이 없습니다. 대조할 것이 없습니다.");
        }
        else
        {
            output.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"아침 기준가 추정 대조: 추정 파일이 있는 날 {result.Days:N0}일, 종목·날 {result.EstimateRows:N0}개 (성공 {result.OkRows:N0}, 실패 {result.FailedRows:N0}, 제한폭 없음 {result.NoLimitsRows:N0})"));
            output.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"  계수 표(factors.csv)와 겹친 기준가 변경 날: {result.FactorPairs:N0}건 (정확 일치 {result.FactorExactMatches:N0}, 호가 경계 후보 안 {result.FactorWithinCandidates:N0}, 어긋남 {result.FactorMismatches.Count:N0}, 서버 미확인 {result.FactorServerSkipped.Count:N0})"));
            output.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"  전체 종목 기준가 대조(공공데이터포털 clpr−vs): {result.OfficialPairs:N0}건 (정확 일치 {result.OfficialExactMatches:N0}, 호가 경계 후보 안 {result.OfficialWithinCandidates:N0}, 어긋남 {result.OfficialMismatches.Count:N0})"));
            output.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"  서버가 변경으로 봤으나 표에 없는 건(오탐): {result.FalseChangedFlags.Count:N0}, 공공데이터포털 없는 날: {result.NoDataGoDay:N0}"));
        }

        output.WriteLine($"보고서: {ReportPath}");
        return BacktestCommandLine.ExitOk;
    }

    private static List<(DateOnly Date, string Path)> ListBasePriceFiles(string minuteData, DateOnly? from, DateOnly? to)
    {
        var list = new List<(DateOnly, string)>();
        if (!Directory.Exists(minuteData))
        {
            return list;
        }

        foreach (var dir in Directory.EnumerateDirectories(minuteData))
        {
            var name = Path.GetFileName(dir);
            if (!DateOnly.TryParseExact(name, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            {
                continue;
            }

            if ((from is not null && day < from) || (to is not null && day > to))
            {
                continue;
            }

            var path = Path.Combine(dir, BasePriceEstimateFile.DayFolderFileName);
            if (File.Exists(path))
            {
                list.Add((day, path));
            }
        }

        list.Sort((a, b) => a.Item1.CompareTo(b.Item1));
        return list;
    }

    private Dictionary<string, decimal>? ReadOfficialBasePrices(DateOnly day)
    {
        var rawPath = DataGoApi.StockPrice.RawPath(day);
        if (!store.Exists(rawPath))
        {
            return null;
        }

        var map = new Dictionary<string, decimal>(StringComparer.Ordinal);
        foreach (var row in DataGoRows.Read(store.ReadGzip(rawPath)))
        {
            var symbol = MarketDay.Normalize(row.GetValueOrDefault("srtnCd"));
            var clpr = ParseNumber(row.GetValueOrDefault("clpr"));
            var vs = ParseNumber(row.GetValueOrDefault("vs"));
            if (!MinuteBarFile.IsValidSymbol(symbol) || clpr is null || vs is null)
            {
                continue;
            }

            var basePrice = clpr.Value - vs.Value;
            if (basePrice > 0m)
            {
                map[symbol] = basePrice;
            }
        }

        return map;
    }

    private static decimal? ParseNumber(string? text)
    {
        text = text?.Replace(",", string.Empty, StringComparison.Ordinal).Trim();
        return decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out var value) ? value : null;
    }

    private static string Report(CompareResult r, string minuteData)
    {
        var text = new StringBuilder();
        text.AppendLine("# 아침 기준가 추정 대조 (서버 추정 ↔ 계수 표 · 공공데이터포털)");
        text.AppendLine();
        text.AppendLine("`stonk-research mf-history adjustments-compare` 가 썼습니다 (docs/holding-period.md 5.4, H3).");
        text.AppendLine(string.Create(CultureInfo.InvariantCulture,
            $"시세 폴더: `{minuteData}`. 추정 파일이 있는 날 {r.Days:N0}일, 종목·날 {r.EstimateRows:N0}개 (성공 {r.OkRows:N0}, 실패 {r.FailedRows:N0}, 제한폭 없음 {r.NoLimitsRows:N0})."));
        text.AppendLine(r.TablePresent
            ? string.Create(CultureInfo.InvariantCulture, $"계수 표(`{AdjustmentBuild.TablePath}`): {r.TableRowCount:N0}행.")
            : $"계수 표(`{AdjustmentBuild.TablePath}`): 없음 (`mf-history adjustments` 를 먼저 돌리십시오).");
        text.AppendLine();
        text.AppendLine("| 대조 | 견준 수 | 정확 일치 | 호가 경계 후보 안 | 어긋난 수 |");
        text.AppendLine("| --- | ---: | ---: | ---: | ---: |");
        text.AppendLine(string.Create(CultureInfo.InvariantCulture,
            $"| 계수 표(`factors.csv`, 기준가 바뀐 날) | {r.FactorPairs:N0} | {r.FactorExactMatches:N0} | {r.FactorWithinCandidates:N0} | {r.FactorMismatches.Count:N0} |"));
        text.AppendLine(string.Create(CultureInfo.InvariantCulture,
            $"| 전체 종목(공공데이터포털 `clpr − vs`) | {r.OfficialPairs:N0} | {r.OfficialExactMatches:N0} | {r.OfficialWithinCandidates:N0} | {r.OfficialMismatches.Count:N0} |"));
        text.AppendLine();
        text.AppendLine(string.Create(CultureInfo.InvariantCulture,
            $"기준가 바뀐 날 서버 미확인(실패·제한폭 없음): {r.FactorServerSkipped.Count:N0}, 서버가 `changed` 표시했으나 표에 없음(오탐): {r.FalseChangedFlags.Count:N0}, 공공데이터포털 없는 날: {r.NoDataGoDay:N0}, 그날 행 없는 종목: {r.NoDataGoRow:N0}, 읽지 못한 파일: {r.UnreadableFiles:N0}."));

        AppendMismatches(text, "계수 표(기준가 바뀐 날)와 어긋난 것", r.FactorMismatches);
        AppendMismatches(text, "공공데이터포털 기준가(`clpr − vs`)와 어긋난 것", r.OfficialMismatches);

        text.AppendLine();
        text.AppendLine("## 기준가 바뀐 날 서버가 미확인으로 건너뛴 것");
        text.AppendLine();
        if (r.FactorServerSkipped.Count == 0)
        {
            text.AppendLine("없음.");
        }
        else
        {
            text.AppendLine("| 날 | 종목 | 상태 | 표 기준가 | 표 계수 | 표시 |");
            text.AppendLine("| --- | --- | --- | ---: | ---: | --- |");
            foreach (var s in r.FactorServerSkipped.Take(ReportExamples))
            {
                text.AppendLine(string.Create(CultureInfo.InvariantCulture,
                    $"| {s.Date:yyyy-MM-dd} | {s.Symbol} | {BasePriceEstimateFile.StatusName(s.Status)} | {s.OfficialBase:0.##} | {s.TableFactor:0.############} | {s.Flags} |"));
            }
        }

        text.AppendLine();
        text.AppendLine("## 서버가 `changed` 표시했으나 계수 표에 없는 것 (오탐)");
        text.AppendLine();
        if (r.FalseChangedFlags.Count == 0)
        {
            text.AppendLine("없음.");
        }
        else
        {
            text.AppendLine("| 날 | 종목 | 추정 기준가 | 서버 앞 종가 | 추정 계수 | 표시 |");
            text.AppendLine("| --- | --- | ---: | ---: | ---: | --- |");
            foreach (var f in r.FalseChangedFlags.Take(ReportExamples))
            {
                text.AppendLine(string.Create(CultureInfo.InvariantCulture,
                    $"| {f.Date:yyyy-MM-dd} | {f.Symbol} | {f.EstimatedBase:0.##} | {(f.PreviousClose?.ToString("0.##", CultureInfo.InvariantCulture) ?? "")} | {(f.EstimatedFactor?.ToString("0.############", CultureInfo.InvariantCulture) ?? "")} | {f.Flags} |"));
            }
        }

        return text.ToString();
    }

    private static void AppendMismatches(StringBuilder text, string heading, List<Mismatch> items)
    {
        text.AppendLine();
        text.AppendLine($"## {heading}");
        text.AppendLine();
        if (items.Count == 0)
        {
            text.AppendLine("어긋난 것 없음.");
            return;
        }

        text.AppendLine("| 날 | 종목 | 추정 기준가 | 후보 범위 | 공식 기준가 | 차이 | 표시 |");
        text.AppendLine("| --- | --- | ---: | --- | ---: | ---: | --- |");
        foreach (var m in items.Take(ReportExamples))
        {
            var range = m.CandidateMin == m.CandidateMax
                ? m.CandidateMin.ToString("0.##", CultureInfo.InvariantCulture)
                : string.Create(CultureInfo.InvariantCulture, $"{m.CandidateMin:0.##}..{m.CandidateMax:0.##}");
            text.AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"| {m.Date:yyyy-MM-dd} | {m.Symbol} | {m.EstimatedBase:0.##} | {range} | {m.OfficialBase:0.##} | {m.EstimatedBase - m.OfficialBase:+0.##;-0.##;0} | {m.Flags} |"));
        }

        if (items.Count > ReportExamples)
        {
            text.AppendLine();
            text.AppendLine(string.Create(CultureInfo.InvariantCulture, $"외 {items.Count - ReportExamples:N0}개."));
        }
    }
}
