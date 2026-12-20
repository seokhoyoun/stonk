using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Stonk.Core.MarketData;
using Stonk.Core.Models;

namespace Stonk.Backtest.LongHistory;

/// <summary>What a long daily folder holds (<c>long-daily.json</c>).</summary>
/// <param name="Boundary">The first part B day (data.go.kr, every symbol), or <c>null</c> when the folder has no part B.</param>
/// <param name="Survivors">The symbols of the Toss history: listed on the day it was fetched (part A has no other).</param>
/// <param name="DataVersion">SHA-256 over the Toss bundle, the part B files and the factor table: the gate's ledger key.</param>
public sealed record LongDailyMeta(
    string Format,
    int Version,
    DateOnly From,
    DateOnly To,
    DateOnly? Boundary,
    int PartADays,
    int PartBDays,
    string TossBundleSha256,
    DateOnly TossThrough,
    IReadOnlyList<string> Survivors,
    int EstimatedFactorRows,
    int DataGoFactorRows,
    string DataVersion);

/// <summary>What <see cref="LongDailyBuild.Build"/> found, for the report and the tests.</summary>
public sealed record LongDailyBuildResult(
    LongDailyMeta Meta,
    int PartBMissingSymbolDays,
    long PartBSymbolDays,
    LongDailyOverlap Overlap,
    IReadOnlyList<(string Symbol, DateOnly Date)> GapsOverLimit,
    int GapsOverLimitCount);

/// <summary>Part A factors from the Toss ratio against data.go.kr's on the part B days both have (docs/long-history.md 5.1).</summary>
/// <param name="DataGoRows">Base-price rows of data.go.kr for the Toss symbols on part B days (cash dividends not counted).</param>
/// <param name="EstimatedRows">Rows the Toss ratio gives on the same days.</param>
/// <param name="Matched">Same symbol and day, factors within 2%.</param>
public sealed record LongDailyOverlap(int DataGoRows, int EstimatedRows, int Matched)
{
    public int OnlyDataGo => DataGoRows - Matched;

    public int OnlyEstimated => EstimatedRows - Matched;
}

/// <summary>
/// <c>stonk-research long-daily build</c> (docs/long-history.md L4, L5): turns the server's long Toss history bundle (L3)
/// and data.go.kr's daily bars (part B, every symbol) into one folder the gate reads:
/// <code>
/// &lt;out&gt;/toss/                    the unpacked bundle (checked against its manifest)
/// &lt;out&gt;/daily/YYYY-MM-DD.csv     daily-bar files: part A from Toss (source toss-daily), part B from data.go.kr (data-go-kr)
/// &lt;out&gt;/factors.csv             part A factors estimated from the Toss ratio (flag estimated), part B data.go.kr's
/// &lt;out&gt;/long-daily.json         <see cref="LongDailyMeta"/>
/// &lt;out&gt;/reports/long-daily.md    rows, survivor counts, the overlap comparison, gaps beyond the day's price limit
/// </code>
/// Nothing after <see cref="LongHistoryRules.GateTo"/> goes in: the gate cannot read the common period because the folder
/// does not have it. Same inputs, same bytes.
/// </summary>
public static class LongDailyBuild
{
    public const string FormatName = "stonk-long-daily";
    public const int FormatVersion = 1;
    public const string MetaFile = "long-daily.json";
    public const string DailyFolder = "daily";
    public const string TossFolder = "toss";
    public const string FactorsFile = "factors.csv";
    public const string ReportFile = "reports/long-daily.md";

    /// <summary>A Toss ratio change within this share (or the adjusted prices' rounding, when larger) is no factor (5.1, 초안 0.5%).</summary>
    public const decimal RatioTolerance = 0.005m;

    /// <summary>A factor this close to a common split or merge ratio is taken as that ratio.</summary>
    public const decimal SnapTolerance = 0.02m;

    public const string EstimatedFlag = "estimated";

    private static readonly decimal[] CommonRatios =
        [0.01m, 0.02m, 0.04m, 0.05m, 0.1m, 0.2m, 0.25m, 0.5m, 2m, 4m, 5m, 10m, 20m, 25m, 50m, 100m];

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    public static LongDailyMeta ReadMeta(string folder)
    {
        var path = Path.Combine(folder, MetaFile);
        if (!File.Exists(path))
        {
            throw new InvalidOperationException($"'{folder}' is not a long daily folder ({MetaFile} is missing; make it with long-daily build).");
        }

        var meta = JsonSerializer.Deserialize<LongDailyMeta>(File.ReadAllBytes(path), JsonOptions);
        return meta is { Format: FormatName, Version: FormatVersion }
            ? meta
            : throw new InvalidOperationException($"{path} is not a {FormatName} version {FormatVersion} file.");
    }

    /// <param name="tossBundle">The bundle of <c>Stonk.Worker market-data daily-history pack</c>.</param>
    /// <param name="dataGoDaily">data.go.kr daily-bar files (<c>mf-history daily-bars</c>' <c>derived/daily</c>), or <c>null</c> for none.</param>
    /// <param name="dataGoFactors">data.go.kr's factor table (<c>mf-history adjustments</c>), or <c>null</c> for none.</param>
    public static LongDailyBuildResult Build(string tossBundle, string? dataGoDaily, string? dataGoFactors, string outFolder, Action<string>? log = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tossBundle);
        ArgumentException.ThrowIfNullOrWhiteSpace(outFolder);
        log ??= _ => { };
        if (Directory.Exists(outFolder) && Directory.EnumerateFileSystemEntries(outFolder).Any())
        {
            throw new InvalidOperationException($"'{outFolder}' is not empty; long-daily build writes a new folder.");
        }

        if (dataGoDaily is not null && !Directory.Exists(dataGoDaily))
        {
            throw new InvalidOperationException($"data.go.kr daily folder '{dataGoDaily}' does not exist.");
        }

        var tossFolder = Path.Combine(outFolder, TossFolder);
        var manifest = DailyHistoryBundle.Extract(tossBundle, tossFolder);
        string tossSha;
        using (var stream = File.OpenRead(tossBundle))
        {
            tossSha = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
        }

        log($"토스 묶음: {manifest.Files.Count / 2}종목 (404 {manifest.NotFound.Count}, 남은 것 {manifest.Unfinished.Count}), {manifest.From:yyyy-MM-dd} ~ {manifest.Through:yyyy-MM-dd}");
        var survivors = manifest.Files.Where(f => !f.Adjusted).Select(f => f.Symbol).Order(StringComparer.Ordinal).ToList();
        var survivorSet = survivors.ToHashSet(StringComparer.Ordinal);

        // Part B: data.go.kr's days up to the gate's last day.
        var dailyFolder = Path.Combine(outFolder, DailyFolder);
        Directory.CreateDirectory(dailyFolder);
        var bDays = new List<DateOnly>();
        long bSymbolDays = 0;
        var bMissing = 0;
        using var bHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        if (dataGoDaily is not null)
        {
            var store = new DailyBarStore(dataGoDaily, DailyBarFile.SourceDataGoKr);
            foreach (var date in store.ListDates().Where(d => d >= LongHistoryRules.GateFrom && d <= LongHistoryRules.GateTo))
            {
                var source = store.GetPath(date);
                var bytes = File.ReadAllBytes(source);
                var content = DailyBarFile.Parse(Utf8NoBom.GetString(bytes), source);
                if (content.Date != date || content.Source != DailyBarFile.SourceDataGoKr)
                {
                    throw new InvalidDataException($"{source} is not a data-go-kr daily file of {date:yyyy-MM-dd}.");
                }

                File.WriteAllBytes(Path.Combine(dailyFolder, Path.GetFileName(source)), bytes);
                bHash.AppendData(bytes);
                bDays.Add(date);
                bSymbolDays += content.Bars.Count;
                bMissing += content.Bars.Count(b => !survivorSet.Contains(b.Symbol));
            }
        }

        DateOnly? boundary = bDays.Count == 0 ? null : bDays.Min();
        var aEnd = boundary is { } first ? first.AddDays(-1) : LongHistoryRules.GateTo;

        // Part A: the Toss raw history before the boundary, turned into day files year by year (one symbol's whole
        // history is read once; a year's rows wait in a temporary file).
        var temporary = Path.Combine(outFolder, ".years");
        Directory.CreateDirectory(temporary);
        var writers = new SortedDictionary<int, StreamWriter>();
        var estimated = new List<PriceAdjustment>();
        var overlapCandidates = new List<PriceAdjustment>();
        var gaps = new List<(string Symbol, DateOnly Date)>();
        var gapCount = 0;
        try
        {
            foreach (var symbol in survivors)
            {
                var raw = DailyHistoryFile.Read(Path.Combine(tossFolder, DailyHistoryFile.RawFolder, symbol + DailyHistoryFile.FileExtension)).Bars;
                var adjusted = DailyHistoryFile.Read(Path.Combine(tossFolder, DailyHistoryFile.AdjustedFolder, symbol + DailyHistoryFile.FileExtension)).Bars;
                var factors = EstimateFactors(raw, adjusted);
                estimated.AddRange(factors.Where(f => f.Date >= LongHistoryRules.GateFrom && f.Date <= aEnd));
                overlapCandidates.AddRange(factors.Where(f => boundary is { } b && f.Date >= b && f.Date <= LongHistoryRules.GateTo));
                var byDate = factors.ToDictionary(f => f.Date, f => f.Factor);
                for (var i = 0; i < raw.Count; i++)
                {
                    var bar = raw[i];
                    if (bar.Date < LongHistoryRules.GateFrom || bar.Date > aEnd)
                    {
                        continue;
                    }

                    if (i > 0)
                    {
                        var basePrice = raw[i - 1].Close * byDate.GetValueOrDefault(bar.Date, 1m);
                        if (Math.Abs(bar.Open / basePrice - 1m) > LongHistoryRules.PriceLimitOn(bar.Date) + 0.001m)
                        {
                            gapCount++;
                            if (gaps.Count < 20)
                            {
                                gaps.Add((symbol, bar.Date));
                            }
                        }
                    }

                    if (!writers.TryGetValue(bar.Date.Year, out var writer))
                    {
                        writer = new StreamWriter(Path.Combine(temporary, $"{bar.Date.Year}.csv"), append: false, Utf8NoBom);
                        writers[bar.Date.Year] = writer;
                    }

                    writer.Write(string.Create(CultureInfo.InvariantCulture,
                        $"{bar.Date:yyyy-MM-dd},{bar.Symbol},{bar.Open},{bar.High},{bar.Low},{bar.Close},{bar.Volume}\n"));
                }
            }

            foreach (var writer in writers.Values)
            {
                writer.Dispose();
            }

            var aStore = new DailyBarStore(dailyFolder, DailyBarFile.SourceTossDaily);
            var aDays = 0;
            foreach (var year in writers.Keys)
            {
                var days = new SortedDictionary<DateOnly, List<DailyBar>>();
                foreach (var line in File.ReadLines(Path.Combine(temporary, $"{year}.csv")))
                {
                    var f = line.Split(',');
                    var date = DateOnly.ParseExact(f[0], "yyyy-MM-dd", CultureInfo.InvariantCulture);
                    if (!days.TryGetValue(date, out var list))
                    {
                        days[date] = list = [];
                    }

                    list.Add(new DailyBar(f[1], date,
                        decimal.Parse(f[2], CultureInfo.InvariantCulture), decimal.Parse(f[3], CultureInfo.InvariantCulture),
                        decimal.Parse(f[4], CultureInfo.InvariantCulture), decimal.Parse(f[5], CultureInfo.InvariantCulture),
                        long.Parse(f[6], CultureInfo.InvariantCulture)));
                }

                foreach (var (date, bars) in days)
                {
                    aStore.Write(date, bars);
                    aDays++;
                }
            }

            // The factor table: part A estimated, part B data.go.kr's (never a day after the gate).
            var dataGoRows = dataGoFactors is null
                ? []
                : PriceAdjustmentFile.Read(dataGoFactors).Where(r => r.Date >= LongHistoryRules.GateFrom && r.Date <= LongHistoryRules.GateTo).ToList();
            var table = estimated.Concat(dataGoRows.Where(r => boundary is null || r.Date >= boundary.Value)).ToList();
            var factorsPath = Path.Combine(outFolder, FactorsFile);
            var factorBytes = PriceAdjustmentFile.ToBytes(table);
            File.WriteAllBytes(factorsPath, factorBytes);

            var overlap = CompareOverlap(overlapCandidates, dataGoRows.Where(r => survivorSet.Contains(r.Symbol) && boundary is { } b && r.Date >= b).ToList());

            using var version = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            version.AppendData(Encoding.ASCII.GetBytes(tossSha));
            version.AppendData(bHash.GetHashAndReset());
            version.AppendData(SHA256.HashData(factorBytes));
            var allDays = aStore.ListDates();
            var meta = new LongDailyMeta(
                FormatName,
                FormatVersion,
                allDays.Count == 0 ? LongHistoryRules.GateFrom : allDays[0],
                allDays.Count == 0 ? LongHistoryRules.GateFrom : allDays[^1],
                boundary,
                aDays,
                bDays.Count,
                tossSha,
                manifest.Through,
                survivors,
                estimated.Count,
                table.Count - estimated.Count,
                Convert.ToHexString(version.GetHashAndReset()).ToLowerInvariant());
            File.WriteAllBytes(Path.Combine(outFolder, MetaFile), Utf8NoBom.GetBytes(JsonSerializer.Serialize(meta, JsonOptions) + "\n"));

            var result = new LongDailyBuildResult(meta, bMissing, bSymbolDays, overlap, gaps, gapCount);
            var report = Path.Combine(outFolder, ReportFile);
            Directory.CreateDirectory(Path.GetDirectoryName(report)!);
            File.WriteAllBytes(report, Utf8NoBom.GetBytes(Report(result, manifest, dataGoFactors is not null)));
            log($"구간 A {aDays}일 (토스, 생존 편향), 구간 B {bDays.Count}일 (공공데이터포털), 경계 {(boundary is null ? "없음" : boundary.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))}, 추정 계수 {estimated.Count}행");
            return result;
        }
        finally
        {
            foreach (var writer in writers.Values)
            {
                writer.Dispose();
            }

            Directory.Delete(temporary, recursive: true);
        }
    }

    /// <summary>
    /// The base-price factors of one symbol from its raw and adjusted Toss candles (docs/long-history.md 5.1): with
    /// <c>k_t = adjusted close ÷ raw close</c>, a day whose <c>k_{t−1} ÷ k_t</c> differs from 1 by more than the rounding
    /// allows is a factor day with <c>r_t ≈ k_{t−1} ÷ k_t</c>. Near a common split or merge ratio it is taken as that
    /// ratio (<c>split-merge</c>); otherwise a factor below 1 is <c>rights</c> and above 1 <c>other</c> with
    /// <c>review</c>. Every row has the flag <see cref="EstimatedFlag"/>.
    /// </summary>
    public static IReadOnlyList<PriceAdjustment> EstimateFactors(IReadOnlyList<DailyBar> raw, IReadOnlyList<DailyBar> adjusted)
    {
        ArgumentNullException.ThrowIfNull(raw);
        ArgumentNullException.ThrowIfNull(adjusted);
        var byDate = adjusted.ToDictionary(b => b.Date);
        var rows = new List<PriceAdjustment>();
        DailyBar? previousRaw = null;
        DailyBar? previousAdjusted = null;
        foreach (var bar in raw)
        {
            if (!byDate.TryGetValue(bar.Date, out var adj))
            {
                continue;
            }

            if (previousRaw is not null && previousAdjusted is not null)
            {
                var before = previousAdjusted.Close / previousRaw.Close;
                var now = adj.Close / bar.Close;
                var ratio = before / now;
                var tolerance = Math.Max(RatioTolerance, 1m / previousAdjusted.Close + 1m / adj.Close);
                if (Math.Abs(ratio - 1m) > tolerance)
                {
                    var snapped = CommonRatios.FirstOrDefault(c => Math.Abs(ratio / c - 1m) <= SnapTolerance);
                    var factor = PriceAdjustmentFile.RoundFactor(snapped != 0m ? snapped : ratio);
                    var kind = snapped != 0m ? PriceAdjustmentKind.SplitMerge : factor < 1m ? PriceAdjustmentKind.Rights : PriceAdjustmentKind.Other;
                    IReadOnlyList<string> flags = kind == PriceAdjustmentKind.Other ? [EstimatedFlag, "review"] : [EstimatedFlag];
                    rows.Add(new PriceAdjustment(
                        bar.Symbol, bar.Date, previousRaw.Date, previousRaw.Close,
                        Math.Round(previousRaw.Close * factor, 2, MidpointRounding.ToEven), factor, null, null, kind, flags));
                }
            }

            previousRaw = bar;
            previousAdjusted = adj;
        }

        return rows;
    }

    private static LongDailyOverlap CompareOverlap(IReadOnlyList<PriceAdjustment> estimated, IReadOnlyList<PriceAdjustment> dataGo)
    {
        var baseRows = dataGo.Where(r => r.Kind != PriceAdjustmentKind.CashDividend).ToList();
        var lookup = baseRows.ToDictionary(r => (r.Symbol, r.Date), r => r.Factor);
        var matched = estimated.Count(e => lookup.TryGetValue((e.Symbol, e.Date), out var f) && Math.Abs(e.Factor / f - 1m) <= SnapTolerance);
        return new LongDailyOverlap(baseRows.Count, estimated.Count, matched);
    }

    private static string Report(LongDailyBuildResult result, DailyHistoryBundleManifest manifest, bool hadDataGoFactors)
    {
        var m = result.Meta;
        var b = new StringBuilder();
        string D(DateOnly? d) => d is null ? "-" : d.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        b.Append("# 긴 일봉 폴더 (long-daily build)\n\n");
        b.Append("docs/long-history.md L4·L5. 시세 값은 이 보고서에 없다.\n\n");
        b.Append("| 항목 | 값 |\n| --- | --- |\n");
        b.Append($"| 기간 | {D(m.From)} ~ {D(m.To)} (관문 끝 {D(LongHistoryRules.GateTo)} 뒤는 넣지 않음) |\n");
        b.Append($"| 구간 A (토스 일봉) | {m.PartADays}일, {LongHistoryRules.SurvivorLabel} |\n");
        b.Append($"| 구간 B (공공데이터포털) | {m.PartBDays}일, 첫날 {D(m.Boundary)}, {LongHistoryRules.AllSymbolsLabel} |\n");
        b.Append($"| 토스 묶음 | {manifest.Symbols.Count}종목 가운데 파일 {m.Survivors.Count}종목, 404 {manifest.NotFound.Count}, 남은 것 {manifest.Unfinished.Count}, {D(manifest.From)} ~ {D(manifest.Through)} |\n");
        b.Append($"| 계수 | 구간 A 추정 {m.EstimatedFactorRows}행 (`{EstimatedFlag}`), 구간 B 공공데이터포털 {m.DataGoFactorRows}행{(hadDataGoFactors ? string.Empty : " (계수 표를 주지 않음: 구간 B의 분할·권리락을 고치지 않는다)")} |\n");
        b.Append($"| 자료의 판 | `{m.DataVersion}` |\n\n");
        b.Append("## 생존 편향 (2.3)\n\n");
        var share = result.PartBSymbolDays == 0 ? "-" : (result.PartBMissingSymbolDays / (decimal)result.PartBSymbolDays).ToString("P2", CultureInfo.InvariantCulture);
        b.Append($"- 구간 B에서 공공데이터포털에 있는데 토스 목록(지금 상장)에 없는 종목·날: {result.PartBMissingSymbolDays:N0} / {result.PartBSymbolDays:N0} ({share}).\n");
        b.Append("- 구간 A에서는 빠진 종목을 셀 수 없다: **모름**. 위의 비율은 참고일 뿐이고, 2000년 무렵은 퇴출이 더 많았을 수 있다.\n\n");
        b.Append("## 토스 비로 추정한 계수와 공공데이터포털 계수의 대조 (구간 B, 5.1)\n\n");
        var o = result.Overlap;
        b.Append($"| 공공데이터포털 기준가 계수 (토스 종목) | 토스 비 추정 | 맞음 (같은 날, 2% 안) | 공공데이터포털에만 | 토스 비에만 |\n| --- | --- | --- | --- | --- |\n");
        b.Append($"| {o.DataGoRows} | {o.EstimatedRows} | {o.Matched} | {o.OnlyDataGo} | {o.OnlyEstimated} |\n\n");
        b.Append("구간 A 계수의 정확도는 이 대조로만 미루어 본다. 구간 B가 없으면 대조도 없다.\n\n");
        b.Append("## 그날 가격제한폭 밖의 갭 (구간 A, L5)\n\n");
        b.Append($"가격제한폭: {D(LongHistoryRules.ThirtyPercentLimitFrom)}부터 ±30%, 그 앞 ±15% (2000년 무렵 코스닥의 더 좁은 폭은 확인하지 못해 쓰지 않음). ");
        b.Append($"시가가 (앞 종가 × 추정 계수)에서 그 폭 밖인 종목·날: **{result.GapsOverLimitCount}**. 계수가 빠졌을 수 있다.\n\n");
        foreach (var (symbol, date) in result.GapsOverLimit)
        {
            b.Append($"- {symbol} {D(date)}\n");
        }

        if (result.GapsOverLimitCount > result.GapsOverLimit.Count)
        {
            b.Append($"- … 외 {result.GapsOverLimitCount - result.GapsOverLimit.Count}건\n");
        }

        return b.ToString();
    }
}
