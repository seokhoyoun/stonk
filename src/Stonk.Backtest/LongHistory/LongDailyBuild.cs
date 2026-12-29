using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Stonk.Core.MarketData;
using Stonk.Core.Models;

namespace Stonk.Backtest.LongHistory;

/// <summary>
/// One stretch of a long daily folder with one source (docs/long-history.md 2.4): part A from Toss (listed today only),
/// part B from KRX's daily trading files (2010–2019) and data.go.kr (2020 on), both with the symbols delisted since.
/// </summary>
/// <param name="Part"><c>A</c> or <c>B</c>.</param>
/// <param name="Source">The daily-bar files' <c>source</c>: <c>toss-daily</c>, <c>krx-daily</c> or <c>data-go-kr</c>.</param>
/// <param name="IncludesDelisted">Whether the stretch has the symbols delisted since (part B), or only those listed today (part A).</param>
public sealed record LongDailySegment(string Part, string Source, string Label, DateOnly From, DateOnly To, int Days, bool IncludesDelisted);

/// <summary>What a long daily folder holds (<c>long-daily.json</c>).</summary>
/// <param name="Boundary">The first part B day (every symbol, delisted ones included: KRX or data.go.kr), or <c>null</c> when the folder has no part B.</param>
/// <param name="PartBDays">Part B days from both sources (KRX and data.go.kr).</param>
/// <param name="Survivors">The symbols of the Toss history: listed on the day it was fetched (part A has no other).</param>
/// <param name="DataVersion">SHA-256 over the Toss bundle, the part B files, the factor table and the delisting list: the gate's ledger key.</param>
/// <param name="Segments">The stretches by source, oldest first (version 2; <c>null</c> in a version 1 folder, see <see cref="SegmentsOrDerived"/>).</param>
/// <param name="DelistingEvents">The rows of <c>delisted.csv</c> (KIND's list), or <c>null</c> when the folder has none.</param>
/// <param name="KrxFactorRows">Base-price factor rows computed from KRX's 대비 (part B before data.go.kr).</param>
/// <param name="ManualFactorRows">Rows from the manual factor file (flag <c>manual</c>), or <c>null</c> (not written) when none was given.</param>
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
    string DataVersion,
    IReadOnlyList<LongDailySegment>? Segments = null,
    int? DelistingEvents = null,
    int KrxFactorRows = 0,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? ManualFactorRows = null)
{
    /// <summary>The segments; a version 1 folder's are derived from <see cref="Boundary"/> (part B was data.go.kr only).</summary>
    public IReadOnlyList<LongDailySegment> SegmentsOrDerived()
    {
        if (Segments is not null)
        {
            return Segments;
        }

        var list = new List<LongDailySegment>();
        if (PartADays > 0)
        {
            list.Add(new LongDailySegment("A", DailyBarFile.SourceTossDaily, LongHistoryRules.SurvivorLabel, From, Boundary is { } b ? b.AddDays(-1) : To, PartADays, false));
        }

        if (Boundary is { } first)
        {
            list.Add(new LongDailySegment("B", DailyBarFile.SourceDataGoKr, LongHistoryRules.AllSymbolsLabel, first, To, PartBDays, true));
        }

        return list;
    }
}

/// <summary>KRX's daily trading files in a long daily folder build (docs/long-history.md 2.4).</summary>
/// <param name="Days">KRX days written (before data.go.kr's first day, within the gate).</param>
/// <param name="HaltedRows">Rows of a day without trades (no open): no daily bar is written, as data.go.kr's.</param>
/// <param name="UnreadableRows">Rows without a usable code or close.</param>
/// <param name="DuplicateRows">A symbol in both markets on one day: the 유가증권 row is kept.</param>
/// <param name="OverlapDays">KRX days data.go.kr also has: data.go.kr's are kept, KRX's only compared.</param>
/// <param name="OverlapSameClose">Symbol-days of the overlap with the same close in both.</param>
/// <param name="OverlapOtherClose">Symbol-days of the overlap whose closes differ.</param>
/// <param name="OverlapOnlyKrx">Symbol-days of the overlap only KRX has a bar of.</param>
/// <param name="OverlapOnlyDataGo">Symbol-days of the overlap only data.go.kr has a bar of.</param>
/// <param name="IgnoredDays">KRX days outside the gate, or on or after data.go.kr's first day without a data.go.kr file.</param>
public sealed record LongDailyKrx(
    DateOnly? From,
    DateOnly? To,
    int Days,
    long SymbolDays,
    int HaltedRows,
    int UnreadableRows,
    int DuplicateRows,
    int FactorRows,
    int OverlapDays,
    int OverlapSameClose,
    int OverlapOtherClose,
    int OverlapOnlyKrx,
    int OverlapOnlyDataGo,
    int IgnoredDays);

/// <summary>KIND's delisting list in a long daily folder build (docs/long-history.md 2.5).</summary>
/// <param name="Rows">Table rows read from the files.</param>
/// <param name="Unreadable">Rows without a usable code or date.</param>
/// <param name="Events">Distinct (code, date) pairs kept in <c>delisted.csv</c>.</param>
/// <param name="EventsInPartB">Pairs dated within part B.</param>
/// <param name="EndedNotListed">Symbols of part B not listed today (not in the Toss list) whose bars end before the folder's last day.</param>
/// <param name="EndedNotListedInList">Of those, how many the list has a delisting of on or after their last bar.</param>
public sealed record LongDailyDelisting(int Files, int Rows, int Unreadable, int Events, int EventsInPartB, int EndedNotListed, int EndedNotListedInList);

/// <summary>What <see cref="LongDailyBuild.Build"/> found, for the report and the tests.</summary>
public sealed record LongDailyBuildResult(
    LongDailyMeta Meta,
    int PartBMissingSymbolDays,
    long PartBSymbolDays,
    LongDailyOverlap Overlap,
    IReadOnlyList<(string Symbol, DateOnly Date)> GapsOverLimit,
    int GapsOverLimitCount,
    LongDailyKrx? Krx = null,
    LongDailyDelisting? Delisting = null,
    FactorReview? Review = null);

/// <summary>Part A factors from the Toss ratio against part B's on the part B days both have (docs/long-history.md 5.1).</summary>
/// <param name="DataGoRows">Base-price rows of part B (KRX's 대비 and data.go.kr's table) for the Toss symbols (cash dividends not counted).</param>
/// <param name="EstimatedRows">Rows the Toss ratio gives on the same days.</param>
/// <param name="Matched">Same symbol and day, factors within 2%.</param>
public sealed record LongDailyOverlap(int DataGoRows, int EstimatedRows, int Matched)
{
    public int OnlyDataGo => DataGoRows - Matched;

    public int OnlyEstimated => EstimatedRows - Matched;
}

/// <summary>
/// <c>stonk-research long-daily build</c> (docs/long-history.md L4, L5, 2.4, 2.5): turns the server's long Toss history
/// bundle (L3), KRX's daily trading files (2010–2019, stonk#120) and data.go.kr's daily bars into one folder the gate reads:
/// <code>
/// &lt;out&gt;/toss/                    the unpacked bundle (checked against its manifest)
/// &lt;out&gt;/daily/YYYY-MM-DD.csv     daily-bar files: part A from Toss (source toss-daily), part B from KRX (krx-daily)
///                                then data.go.kr (data-go-kr)
/// &lt;out&gt;/factors.csv             part A factors estimated from the Toss ratio (flag estimated), KRX's from its 대비 (flag krx),
///                                data.go.kr's table
/// &lt;out&gt;/delisted.csv            KIND's delisting list (symbol,date), when given
/// &lt;out&gt;/long-daily.json         <see cref="LongDailyMeta"/>
/// &lt;out&gt;/reports/long-daily.md    rows, survivor counts, the overlaps, gaps beyond the day's price limit
/// </code>
/// On a day more than one source has, data.go.kr wins over KRX and both win over Toss (part B has every symbol, part A
/// only those listed today). Nothing after <see cref="LongHistoryRules.LongDailyTo"/> goes in: the gate cannot read the
/// common period because the folder does not have it. Same inputs, same bytes.
/// </summary>
public static class LongDailyBuild
{
    public const string FormatName = "stonk-long-daily";

    /// <summary>Version 2 adds the KRX part, the segments and the delisting list; version 1 folders are still read.</summary>
    public const int FormatVersion = 2;
    public const string MetaFile = "long-daily.json";
    public const string DailyFolder = "daily";
    public const string TossFolder = "toss";
    public const string FactorsFile = "factors.csv";
    public const string ReportFile = "reports/long-daily.md";

    /// <summary>The daily-bar files' source of a day from KRX's daily trading files (docs/daily-bar-format.md).</summary>
    public const string SourceKrxDaily = "krx-daily";

    /// <summary>A Toss ratio change within this share (or the adjusted prices' rounding, when larger) is no factor (5.1, 초안 0.5%).</summary>
    public const decimal RatioTolerance = 0.005m;

    /// <summary>A factor this close to a common split or merge ratio is taken as that ratio.</summary>
    public const decimal SnapTolerance = 0.02m;

    /// <summary>A KRX factor whose listed-share ratio times the factor is this close to 1 is a split or merge (as <c>mf-history adjustments</c>).</summary>
    public const decimal ShareRatioTolerance = 0.01m;

    public const string EstimatedFlag = "estimated";

    /// <summary>The flag of a factor computed from KRX's 대비 (<c>CMPPREVDD_PRC</c>).</summary>
    public const string KrxFlag = "krx";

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
        if (SearchDailyJoin.IsSearchFolder(folder))
        {
            throw new InvalidOperationException(
                $"'{folder}'는 탐색용 일봉 폴더입니다 ({SearchDailyJoin.MetaFile}). 관문은 탐색이 읽는 날을 읽지 않습니다. long-daily build로 만든 긴 일봉 폴더를 주십시오.");
        }

        if (File.Exists(Path.Combine(folder, SyntheticDelisted.MetaFile)) || Directory.Exists(Path.Combine(folder, SyntheticDelisted.DailyFolder)))
        {
            throw new InvalidOperationException($"'{folder}'에 가상 일봉이 있습니다. 가상 일봉은 긴 일봉 폴더와 다른 폴더에 두고 gate --synthetic 으로 주십시오.");
        }

        var path = Path.Combine(folder, MetaFile);
        if (!File.Exists(path))
        {
            throw new InvalidOperationException($"'{folder}' is not a long daily folder ({MetaFile} is missing; make it with long-daily build).");
        }

        var meta = JsonSerializer.Deserialize<LongDailyMeta>(File.ReadAllBytes(path), JsonOptions);
        return meta is { Format: FormatName, Version: 1 or FormatVersion }
            ? meta
            : throw new InvalidOperationException($"{path} is not a {FormatName} version 1 or {FormatVersion} file.");
    }

    /// <param name="tossBundle">The bundle of <c>Stonk.Worker market-data daily-history pack</c>.</param>
    /// <param name="dataGoDaily">data.go.kr daily-bar files (<c>mf-history daily-bars</c>' <c>derived/daily</c>), or <c>null</c> for none.</param>
    /// <param name="dataGoFactors">data.go.kr's factor table (<c>mf-history adjustments</c>), or <c>null</c> for none.</param>
    /// <param name="krxDaily">KRX's daily trading files (<c>stk_bydd_trd/</c>, <c>ksq_bydd_trd/</c>), or <c>null</c> for none.</param>
    /// <param name="kindDelisted">KIND's 상장폐지현황 downloads (one per market), or <c>null</c> for none.</param>
    /// <param name="manualFactors">A manual factor file (<see cref="ManualFactorFile"/>), or <c>null</c> for none: then the folder is byte for byte what it was before.</param>
    public static LongDailyBuildResult Build(
        string tossBundle,
        string? dataGoDaily,
        string? dataGoFactors,
        string outFolder,
        Action<string>? log = null,
        string? krxDaily = null,
        IReadOnlyList<string>? kindDelisted = null,
        string? manualFactors = null)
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

        if (krxDaily is not null && !Directory.Exists(krxDaily))
        {
            throw new InvalidOperationException($"KRX daily trading folder '{krxDaily}' does not exist.");
        }

        // Read the manual factors and the delisting list first: a bad file stops the build before anything is unpacked.
        var manual = manualFactors is null ? null : ManualFactorFile.Read(manualFactors).ToDictionary(m => (m.Symbol, m.Date));
        var manualRows = new Dictionary<(string, DateOnly), PriceAdjustment>();
        void Resolve(ManualFactor m, DateOnly previousDate, decimal previousClose) =>
            manualRows[(m.Symbol, m.Date)] = new PriceAdjustment(
                m.Symbol, m.Date, previousDate, previousClose, Math.Round(previousClose * m.Factor, 2, MidpointRounding.ToEven),
                m.Factor, null, null, m.Kind, m.Kind == PriceAdjustmentKind.Other ? [ManualFactorFile.Flag, "review"] : [ManualFactorFile.Flag]);

        DelistingList? delisting = null;
        int kindRows = 0, kindUnreadable = 0;
        if (kindDelisted is { Count: > 0 })
        {
            var events = new List<DelistingEvent>();
            foreach (var file in kindDelisted)
            {
                var (read, rows, unreadable) = DelistingList.ReadKind(File.ReadAllBytes(file));
                events.AddRange(read);
                kindRows += rows;
                kindUnreadable += unreadable;
            }

            delisting = new DelistingList(events);
        }

        var tossFolder = Path.Combine(outFolder, TossFolder);
        var manifest = DailyHistoryBundle.Extract(tossBundle, tossFolder);
        SyntheticDelisted.Refuse(manifest.Source, tossBundle);
        string tossSha;
        using (var stream = File.OpenRead(tossBundle))
        {
            tossSha = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
        }

        log($"토스 묶음: {manifest.Files.Count / 2}종목 (404 {manifest.NotFound.Count}, 남은 것 {manifest.Unfinished.Count}), {manifest.From:yyyy-MM-dd} ~ {manifest.Through:yyyy-MM-dd}");
        var survivors = manifest.Files.Where(f => !f.Adjusted).Select(f => f.Symbol).Order(StringComparer.Ordinal).ToList();
        var survivorSet = survivors.ToHashSet(StringComparer.Ordinal);

        var dailyFolder = Path.Combine(outFolder, DailyFolder);
        Directory.CreateDirectory(dailyFolder);
        var dataGoStore = dataGoDaily is null ? null : new DailyBarStore(dataGoDaily, DailyBarFile.SourceDataGoKr);
        var dataGoDates = dataGoStore?.ListDates().Where(d => d >= LongHistoryRules.GateFrom && d <= LongHistoryRules.LongDailyTo).ToList() ?? [];
        var dataGoDateSet = dataGoDates.ToHashSet();
        DateOnly? dataGoFirst = dataGoDates.Count == 0 ? null : dataGoDates[0];

        long bSymbolDays = 0;
        var bMissing = 0;
        var lastBar = new Dictionary<string, DateOnly>(StringComparer.Ordinal); // part B symbols' last bar
        using var bHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        void CountPartB(DateOnly date, IReadOnlyList<DailyBar> bars)
        {
            bSymbolDays += bars.Count;
            foreach (var bar in bars)
            {
                bMissing += survivorSet.Contains(bar.Symbol) ? 0 : 1;
                lastBar[bar.Symbol] = date;
            }
        }

        // The part B gap check (docs/long-history.md 5.3): the open against the symbol's last part B close times the day's factor.
        var dataGoPriceFactors = (dataGoFactors is null || dataGoFirst is null
                ? []
                : PriceAdjustmentFile.Read(dataGoFactors).Where(r => r.Date >= dataGoFirst.Value && r.Date <= LongHistoryRules.LongDailyTo && r.HasPriceFactor))
            .ToDictionary(r => (r.Symbol, r.Date), r => r.Factor);
        var bLast = new Dictionary<string, (DateOnly Date, decimal Close)>(StringComparer.Ordinal);
        var bGaps = new List<(string Symbol, DateOnly Date, decimal Ratio)>();
        void CheckPartB(DateOnly date, IReadOnlyList<DailyBar> bars, Func<string, decimal?> automatic)
        {
            foreach (var bar in bars)
            {
                if (bLast.TryGetValue(bar.Symbol, out var previous))
                {
                    decimal factor;
                    if (manual is not null && manual.TryGetValue((bar.Symbol, date), out var m))
                    {
                        Resolve(m, previous.Date, previous.Close);
                        factor = m.Factor;
                    }
                    else
                    {
                        factor = automatic(bar.Symbol) ?? 1m;
                    }

                    if (bar.Open > 0m && previous.Close > 0m)
                    {
                        var ratio = bar.Open / (previous.Close * factor);
                        if (Math.Abs(ratio - 1m) > LongHistoryRules.PriceLimitOn(date) + 0.001m)
                        {
                            bGaps.Add((bar.Symbol, date, ratio));
                        }
                    }
                }

                bLast[bar.Symbol] = (date, bar.Close);
            }
        }

        // Part B, first stretch: KRX's days before data.go.kr's first day (data.go.kr wins on any day it has).
        var krxDays = new List<DateOnly>();
        var krxFactors = new List<PriceAdjustment>();
        LongDailyKrx? krx = null;
        if (krxDaily is not null)
        {
            var krxStore = new DailyBarStore(dailyFolder, SourceKrxDaily);
            long symbolDays = 0;
            int halted = 0, unreadable = 0, duplicates = 0, overlapDays = 0, same = 0, other = 0, onlyKrx = 0, onlyDataGo = 0, ignored = 0;
            var previous = new Dictionary<string, KrxDailyRow>(StringComparer.Ordinal);
            foreach (var date in KrxDailyBars.ListDays(krxDaily))
            {
                if (date < LongHistoryRules.GateFrom || date > LongHistoryRules.LongDailyTo)
                {
                    ignored++;
                    continue;
                }

                var (rows, bad, dup) = KrxDailyBars.ReadDay(krxDaily, date);
                if (rows.Count == 0)
                {
                    continue; // a closed day: {"OutBlock_1": []}
                }

                var bars = rows.Where(r => r.Bar is not null).Select(r => r.Bar!).ToList();
                if (dataGoDateSet.Contains(date))
                {
                    overlapDays++;
                    var official = dataGoStore!.TryRead(date)!.Bars.ToDictionary(b => b.Symbol, StringComparer.Ordinal);
                    foreach (var bar in bars)
                    {
                        if (!official.Remove(bar.Symbol, out var o))
                        {
                            onlyKrx++;
                        }
                        else if (o.Close == bar.Close)
                        {
                            same++;
                        }
                        else
                        {
                            other++;
                        }
                    }

                    onlyDataGo += official.Count;
                    continue;
                }

                if (dataGoFirst is { } f && date >= f)
                {
                    ignored++;
                    continue;
                }

                unreadable += bad;
                duplicates += dup;
                halted += rows.Count - bars.Count;
                var dayFactors = new Dictionary<string, decimal>(StringComparer.Ordinal);
                foreach (var row in rows)
                {
                    if (KrxFactor(row, date, previous) is { } factor)
                    {
                        krxFactors.Add(factor);
                        dayFactors[factor.Symbol] = factor.Factor;
                    }
                }

                if (bars.Count == 0)
                {
                    continue;
                }

                krxStore.Write(date, bars);
                bHash.AppendData(File.ReadAllBytes(krxStore.GetPath(date)));
                krxDays.Add(date);
                symbolDays += bars.Count;
                CountPartB(date, bars);
                CheckPartB(date, bars, s => dayFactors.TryGetValue(s, out var f) ? f : null);
            }

            krx = new LongDailyKrx(
                krxDays.Count == 0 ? null : krxDays[0], krxDays.Count == 0 ? null : krxDays[^1], krxDays.Count, symbolDays,
                halted, unreadable, duplicates, krxFactors.Count, overlapDays, same, other, onlyKrx, onlyDataGo, ignored);
            log($"KRX 일별매매: {krxDays.Count}일 (상장폐지 포함), 계수 {krxFactors.Count}행, 공공데이터포털과 겹친 날 {overlapDays}일 (공공데이터포털을 씀)");
        }

        // Part B, second stretch: data.go.kr's days up to the gate's last day.
        foreach (var date in dataGoDates)
        {
            var source = dataGoStore!.GetPath(date);
            var bytes = File.ReadAllBytes(source);
            var content = DailyBarFile.Parse(Utf8NoBom.GetString(bytes), source);
            if (content.Date != date || content.Source != DailyBarFile.SourceDataGoKr)
            {
                throw new InvalidDataException($"{source} is not a data-go-kr daily file of {date:yyyy-MM-dd}.");
            }

            File.WriteAllBytes(Path.Combine(dailyFolder, Path.GetFileName(source)), bytes);
            bHash.AppendData(bytes);
            CountPartB(date, content.Bars);
            CheckPartB(date, content.Bars, s => dataGoPriceFactors.TryGetValue((s, date), out var f) ? f : null);
        }

        DateOnly? boundary = krxDays.Count > 0 ? krxDays[0] : dataGoFirst;
        var aEnd = boundary is { } first ? first.AddDays(-1) : LongHistoryRules.LongDailyTo;

        // Part A: the Toss raw history before the boundary, turned into day files year by year (one symbol's whole
        // history is read once; a year's rows wait in a temporary file).
        var temporary = Path.Combine(outFolder, ".years");
        Directory.CreateDirectory(temporary);
        var writers = new SortedDictionary<int, StreamWriter>();
        var estimated = new List<PriceAdjustment>();
        var overlapCandidates = new List<PriceAdjustment>();
        var gaps = new List<(string Symbol, DateOnly Date)>();
        var aGaps = new List<(string Symbol, DateOnly Date, decimal Ratio)>();
        var gapCount = 0;
        try
        {
            foreach (var symbol in survivors)
            {
                var raw = DailyHistoryFile.Read(Path.Combine(tossFolder, DailyHistoryFile.RawFolder, symbol + DailyHistoryFile.FileExtension)).Bars;
                var adjusted = DailyHistoryFile.Read(Path.Combine(tossFolder, DailyHistoryFile.AdjustedFolder, symbol + DailyHistoryFile.FileExtension)).Bars;
                var factors = EstimateFactors(raw, adjusted);
                estimated.AddRange(factors.Where(f => f.Date >= LongHistoryRules.GateFrom && f.Date <= aEnd));
                overlapCandidates.AddRange(factors.Where(f => boundary is { } b && f.Date >= b && f.Date <= LongHistoryRules.LongDailyTo));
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
                        var factor = byDate.GetValueOrDefault(bar.Date, 1m);
                        if (manual is not null && manual.TryGetValue((symbol, bar.Date), out var m))
                        {
                            Resolve(m, raw[i - 1].Date, raw[i - 1].Close);
                            factor = m.Factor;
                        }

                        var basePrice = raw[i - 1].Close * factor;
                        if (Math.Abs(bar.Open / basePrice - 1m) > LongHistoryRules.PriceLimitOn(bar.Date) + 0.001m)
                        {
                            gapCount++;
                            aGaps.Add((symbol, bar.Date, bar.Open / basePrice));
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

            // The factor table: part A estimated, part B KRX's from its 대비 then data.go.kr's (never a day after the gate).
            var dataGoRows = dataGoFactors is null
                ? []
                : PriceAdjustmentFile.Read(dataGoFactors).Where(r => r.Date >= LongHistoryRules.GateFrom && r.Date <= LongHistoryRules.LongDailyTo).ToList();
            DateOnly? dataGoCut = dataGoFirst ?? (krxDays.Count > 0 ? krxDays[^1].AddDays(1) : boundary);
            var dataGoKept = dataGoRows.Where(r => dataGoCut is null || r.Date >= dataGoCut.Value).ToList();
            var table = estimated.Concat(krxFactors).Concat(dataGoKept).ToList();
            var replaced = 0;
            if (manual is not null)
            {
                var unresolved = manual.Values.Where(m => !manualRows.ContainsKey((m.Symbol, m.Date))).OrderBy(m => m.Line).ToList();
                if (unresolved.Count > 0)
                {
                    throw new InvalidDataException(
                        $"{manualFactors}: {unresolved.Count} line(s) have no bar of that symbol on that day, or no bar before it in the same part: "
                        + string.Join(", ", unresolved.Take(20).Select(m => $"line {m.Line}")));
                }

                var dividend = table.FirstOrDefault(r => manualRows.ContainsKey((r.Symbol, r.Date)) && r.HasCashDividend);
                if (dividend is not null)
                {
                    throw new InvalidDataException($"{manualFactors}: line {manual[(dividend.Symbol, dividend.Date)].Line}: the automatic row of that day has a cash dividend; a manual row does not replace it.");
                }

                replaced = table.Count(r => manualRows.ContainsKey((r.Symbol, r.Date)));
                table = table.Where(r => !manualRows.ContainsKey((r.Symbol, r.Date))).Concat(manualRows.Values).ToList();
            }

            var factorsPath = Path.Combine(outFolder, FactorsFile);
            var factorBytes = PriceAdjustmentFile.ToBytes(table);
            File.WriteAllBytes(factorsPath, factorBytes);

            // Part B's rows are the table's from the boundary on (part A's estimated rows end the day before it).
            var partBRows = table.Where(r => survivorSet.Contains(r.Symbol) && boundary is { } b && r.Date >= b).ToList();
            var overlap = CompareOverlap(overlapCandidates, partBRows);
            var lastDay = lastBar.Count == 0 ? (DateOnly?)null : lastBar.Values.Max();
            var review = new FactorReview(
                ReviewTossOnly(overlapCandidates, partBRows),
                aGaps.Select(g => FactorReview.Row(FactorReview.GapTable, "A", g.Symbol, g.Date, g.Ratio)).ToList(),
                bGaps.Select(g => FactorReview.Row(FactorReview.GapTable, "B", g.Symbol, g.Date, g.Ratio,
                    !survivorSet.Contains(g.Symbol) && lastBar[g.Symbol] < lastDay && lastBar[g.Symbol].DayNumber - g.Date.DayNumber <= FactorReview.LastDays
                        ? FactorReview.LastDaysOfDelisted
                        : null)).ToList(),
                manualRows.Count,
                replaced);

            byte[]? delistingBytes = null;
            LongDailyDelisting? delistingResult = null;
            if (delisting is not null)
            {
                delistingBytes = delisting.ToBytes();
                File.WriteAllBytes(Path.Combine(outFolder, DelistingList.FileName), delistingBytes);
                var ended = lastBar.Where(p => !survivorSet.Contains(p.Key) && p.Value < lastDay).ToList();
                delistingResult = new LongDailyDelisting(
                    kindDelisted!.Count, kindRows, kindUnreadable, delisting.Events.Count,
                    delisting.Events.Count(e => boundary is { } b && e.Date >= b && e.Date <= LongHistoryRules.LongDailyTo),
                    ended.Count,
                    ended.Count(p => delisting.DelistedOnOrAfter(p.Key, p.Value) is not null));
            }

            var dataVersion = ComputeDataVersion(tossSha, bHash.GetHashAndReset(), factorBytes, delistingBytes);

            var allDays = aStore.ListDates();
            var segments = new List<LongDailySegment>();
            var aDates = allDays.Where(d => boundary is null || d < boundary.Value).ToList();
            if (aDates.Count > 0)
            {
                segments.Add(new LongDailySegment("A", DailyBarFile.SourceTossDaily, LongHistoryRules.SurvivorLabel, aDates[0], aDates[^1], aDates.Count, false));
            }

            if (krxDays.Count > 0)
            {
                segments.Add(new LongDailySegment("B", SourceKrxDaily, LongHistoryRules.KrxLabel, krxDays[0], krxDays[^1], krxDays.Count, true));
            }

            if (dataGoDates.Count > 0)
            {
                segments.Add(new LongDailySegment("B", DailyBarFile.SourceDataGoKr, LongHistoryRules.AllSymbolsLabel, dataGoDates[0], dataGoDates[^1], dataGoDates.Count, true));
            }

            var meta = new LongDailyMeta(
                FormatName,
                FormatVersion,
                allDays.Count == 0 ? LongHistoryRules.GateFrom : allDays[0],
                allDays.Count == 0 ? LongHistoryRules.GateFrom : allDays[^1],
                boundary,
                aDays,
                krxDays.Count + dataGoDates.Count,
                tossSha,
                manifest.Through,
                survivors,
                estimated.Count,
                dataGoKept.Count,
                dataVersion,
                segments,
                delisting?.Events.Count,
                krxFactors.Count,
                manual is null ? null : manualRows.Count);
            File.WriteAllBytes(Path.Combine(outFolder, MetaFile), Utf8NoBom.GetBytes(JsonSerializer.Serialize(meta, JsonOptions) + "\n"));

            var result = new LongDailyBuildResult(meta, bMissing, bSymbolDays, overlap, gaps, gapCount, krx, delistingResult, review);
            var report = Path.Combine(outFolder, ReportFile);
            Directory.CreateDirectory(Path.GetDirectoryName(report)!);
            File.WriteAllBytes(Path.Combine(outFolder, FactorReview.File), review.ToCsv());
            File.WriteAllBytes(report, Utf8NoBom.GetBytes(Report(result, manifest, dataGoFactors is not null)));
            log($"구간 A {aDays}일 (토스, 생존 편향), 구간 B {meta.PartBDays}일 (KRX {krxDays.Count} + 공공데이터포털 {dataGoDates.Count}, 상장폐지 포함), 경계 {(boundary is null ? "없음" : boundary.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))}, 추정 계수 {estimated.Count}행{(delisting is null ? string.Empty : $", 상장폐지 목록 {delisting.Events.Count}건")}");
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

    /// <summary>The folder's <see cref="LongDailyMeta.DataVersion"/>: <paramref name="partB"/> is the SHA-256 over the part B day files, oldest first.</summary>
    internal static string ComputeDataVersion(string tossSha, byte[] partB, byte[] factors, byte[]? delisting)
    {
        using var version = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        version.AppendData(Encoding.ASCII.GetBytes(tossSha));
        version.AppendData(partB);
        version.AppendData(SHA256.HashData(factors));
        if (delisting is not null)
        {
            version.AppendData(SHA256.HashData(delisting));
        }

        return Convert.ToHexString(version.GetHashAndReset()).ToLowerInvariant();
    }

    /// <summary>
    /// The base-price factor of a KRX row (docs/long-history.md 2.4), as <c>mf-history adjustments</c> does with
    /// data.go.kr's <c>vs</c>: base price = close − 대비 (<c>CMPPREVDD_PRC</c>); a base price other than the symbol's last
    /// traded close is a factor <c>base ÷ last close</c>. A day without trades (volume 0: the close is carried) is skipped
    /// and the next traded day is compared with the last one. Near the listed-share ratio's inverse it is a split or
    /// merge, else below 1 rights and above 1 other (with <c>review</c>). Every row has the flag <see cref="KrxFlag"/>.
    /// Cash dividends are not in KRX's files: the KRX part has none (5.2).
    /// </summary>
    public static PriceAdjustment? KrxFactor(KrxDailyRow row, DateOnly date, IDictionary<string, KrxDailyRow> previous)
    {
        ArgumentNullException.ThrowIfNull(row);
        ArgumentNullException.ThrowIfNull(previous);
        if (row.Volume == 0 || row.Change is not { } change)
        {
            return null;
        }

        var hadBefore = previous.TryGetValue(row.Symbol, out var before);
        previous[row.Symbol] = row with { Bar = row.Bar ?? new DailyBar(row.Symbol, date, row.Close, row.Close, row.Close, row.Close, row.Volume) };
        var basePrice = row.Close - change;
        if (!hadBefore || basePrice <= 0m || basePrice == before!.Close)
        {
            return null;
        }

        var factor = basePrice / before.Close;
        decimal? shareRatio = row.ListedShares is { } now && before.ListedShares is { } then ? now / (decimal)then : null;
        var kind = shareRatio is { } ratio && Math.Abs(ratio * factor - 1m) <= ShareRatioTolerance ? PriceAdjustmentKind.SplitMerge
            : factor < 1m ? PriceAdjustmentKind.Rights
            : PriceAdjustmentKind.Other;
        IReadOnlyList<string> flags = kind == PriceAdjustmentKind.Other ? [KrxFlag, "review"] : [KrxFlag];
        return new PriceAdjustment(row.Symbol, date, before.Bar!.Date, before.Close, basePrice, PriceAdjustmentFile.RoundFactor(factor), shareRatio, null, kind, flags);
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

    /// <summary>The common split or merge ratio nearest to <paramref name="ratio"/> and <c>|ratio ÷ it − 1|</c>.</summary>
    public static (decimal Common, decimal Distance) NearestCommon(decimal ratio)
    {
        var best = CommonRatios[0];
        var distance = decimal.MaxValue;
        foreach (var c in CommonRatios)
        {
            var d = Math.Abs(ratio / c - 1m);
            if (d < distance)
            {
                (best, distance) = (c, d);
            }
        }

        return (best, distance);
    }

    /// <summary>The Toss-ratio factors of part B days that part B's table does not match (the "Toss only" of <see cref="CompareOverlap"/>), classed.</summary>
    private static List<FactorReviewRow> ReviewTossOnly(IReadOnlyList<PriceAdjustment> estimated, IReadOnlyList<PriceAdjustment> partB)
    {
        var bySymbol = partB.Where(r => r.HasPriceFactor).GroupBy(r => r.Symbol, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        var rows = new List<FactorReviewRow>();
        foreach (var e in estimated)
        {
            var mine = bySymbol.GetValueOrDefault(e.Symbol) ?? [];
            var sameDay = mine.FirstOrDefault(r => r.Date == e.Date);
            if (sameDay is not null && Math.Abs(e.Factor / sameDay.Factor - 1m) <= SnapTolerance)
            {
                continue; // matched
            }

            var cls = sameDay is not null ? FactorReview.SameDayOtherRatio
                : mine.Any(r => Math.Abs(r.Date.DayNumber - e.Date.DayNumber) <= FactorReview.NearDays && Math.Abs(e.Factor / r.Factor - 1m) <= SnapTolerance) ? FactorReview.NearDay
                : null;
            rows.Add(FactorReview.Row(FactorReview.TossOnlyTable, "B", e.Symbol, e.Date, e.Factor, cls));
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
        b.Append("docs/long-history.md L4·L5, 2.4·2.5. 시세 값은 이 보고서에 없다.\n\n");
        b.Append("| 항목 | 값 |\n| --- | --- |\n");
        b.Append($"| 기간 | {D(m.From)} ~ {D(m.To)} (긴 일봉 끝 {D(LongHistoryRules.LongDailyTo)} 뒤는 넣지 않음) |\n");
        foreach (var segment in m.SegmentsOrDerived())
        {
            b.Append($"| 구간 {segment.Part} (`{segment.Source}`) | {D(segment.From)} ~ {D(segment.To)}, {segment.Days}일, {(segment.IncludesDelisted ? "상장폐지 종목 포함" : "상장폐지 종목 없음")}: {segment.Label} |\n");
        }

        b.Append($"| 구간 B 첫날 | {D(m.Boundary)} |\n");
        b.Append($"| 토스 묶음 | {manifest.Symbols.Count}종목 가운데 파일 {m.Survivors.Count}종목, 404 {manifest.NotFound.Count}, 남은 것 {manifest.Unfinished.Count}, {D(manifest.From)} ~ {D(manifest.Through)} |\n");
        b.Append($"| 계수 | 구간 A 추정 {m.EstimatedFactorRows}행 (`{EstimatedFlag}`), KRX 대비로 구함 {m.KrxFactorRows}행 (`{KrxFlag}`), 공공데이터포털 {m.DataGoFactorRows}행{(hadDataGoFactors ? string.Empty : " (계수 표를 주지 않음: 공공데이터포털 날의 분할·권리락을 고치지 않는다)")} |\n");
        b.Append($"| 상장폐지 목록 (KIND) | {(m.DelistingEvents is { } events ? $"{events}건 (`{DelistingList.FileName}`)" : "주지 않음: 관문은 지금 상장 목록(토스)에 없는 종목을 상장폐지로 본다")} |\n");
        b.Append($"| 자료의 판 | `{m.DataVersion}` |\n\n");
        if (result.Krx is { } k)
        {
            b.Append("## KRX 일별매매 (2.4)\n\n");
            b.Append($"- 쓴 날: {k.Days}일 ({D(k.From)} ~ {D(k.To)}), 종목·날 {k.SymbolDays:N0}. 원래 가격(수정하지 않은 값)이고 그날 거래된 전 종목(뒤에 상장폐지된 종목 포함)이다.\n");
            b.Append($"- 거래 없는 줄(시가 없음, 일봉을 쓰지 않음): {k.HaltedRows:N0}, 읽지 못한 줄: {k.UnreadableRows:N0}, 두 시장에 함께 있는 종목(유가증권 줄을 씀): {k.DuplicateRows:N0}.\n");
            b.Append($"- 계수: KRX 대비(`CMPPREVDD_PRC`)로 구한 기준가 계수 {k.FactorRows:N0}행. 현금 배당은 없다.\n");
            b.Append($"- 공공데이터포털과 겹친 날: {k.OverlapDays}일 (공공데이터포털 일봉을 쓰고 KRX는 대조만). 종가 같음 {k.OverlapSameClose:N0}, 다름 {k.OverlapOtherClose:N0}, KRX에만 {k.OverlapOnlyKrx:N0}, 공공데이터포털에만 {k.OverlapOnlyDataGo:N0}.\n");
            b.Append($"- 쓰지 않은 날(관문 기간 밖, 또는 공공데이터포털 첫날 뒤): {k.IgnoredDays}일.\n\n");
        }

        if (result.Delisting is { } x)
        {
            b.Append("## 상장폐지 목록 (KIND, 2.5)\n\n");
            b.Append($"- 파일 {x.Files}개, 표의 줄 {x.Rows:N0}, 읽지 못한 줄 {x.Unreadable:N0}, (종목코드, 폐지일) {x.Events:N0}건, 그 가운데 구간 B 안의 폐지일 {x.EventsInPartB:N0}건.\n");
            b.Append($"- 구간 B에서 지금 상장 목록에 없고 일봉이 폴더 끝 전에 끝난 종목: {x.EndedNotListed:N0}, 그 가운데 마지막 일봉 날이나 그 뒤의 폐지가 목록에 있는 것: {x.EndedNotListedInList:N0}. 나머지는 관문에서 \"거래 정지\"로 본다(마지막 종가).\n\n");
        }

        b.Append("## 생존 편향 (2.3)\n\n");
        var share = result.PartBSymbolDays == 0 ? "-" : (result.PartBMissingSymbolDays / (decimal)result.PartBSymbolDays).ToString("P2", CultureInfo.InvariantCulture);
        b.Append($"- 구간 B(KRX·공공데이터포털)에 있는데 토스 목록(지금 상장)에 없는 종목·날: {result.PartBMissingSymbolDays:N0} / {result.PartBSymbolDays:N0} ({share}).\n");
        b.Append("- 구간 A에서는 빠진 종목을 셀 수 없다: **모름**. 위의 비율은 참고일 뿐이고, 2000년 무렵은 퇴출이 더 많았을 수 있다.\n\n");
        b.Append("## 토스 비로 추정한 계수와 구간 B 계수의 대조 (5.1)\n\n");
        var o = result.Overlap;
        b.Append($"| 구간 B 기준가 계수 (토스 종목, KRX·공공데이터포털) | 토스 비 추정 | 맞음 (같은 날, 2% 안) | 구간 B에만 | 토스 비에만 |\n| --- | --- | --- | --- | --- |\n");
        b.Append($"| {o.DataGoRows} | {o.EstimatedRows} | {o.Matched} | {o.OnlyDataGo} | {o.OnlyEstimated} |\n\n");
        b.Append("구간 A 계수의 정확도는 이 대조로만 미루어 본다. 구간 B가 없으면 대조도 없다.\n\n");
        b.Append("## 그날 가격제한폭 밖의 갭 (구간 A, L5)\n\n");
        b.Append($"가격제한폭: {D(LongHistoryRules.ThirtyPercentLimitFrom)}부터 ±30%, 그 앞 ±15% (2000년 무렵 코스닥의 더 좁은 폭은 확인하지 못해 쓰지 않음). ");
        b.Append($"시가가 (앞 종가 × 추정 계수)에서 그 폭 밖인 종목·날: **{result.GapsOverLimitCount}**. 계수가 빠졌을 수 있다. 종목과 날은 아래 검토 표에만 있다.\n\n");
        if (result.Review is { } r)
        {
            b.Append("## 계수 검토 (5.3, daily-base-search D1)\n\n");
            b.Append($"종목코드·날·비·흔한 분할·병합 비율과의 거리·분류 추정은 `{FactorReview.File}`에만 있다. **그 파일은 연구용 PC에만 두고 이슈에 붙이지 않는다.** 여기와 이슈에는 수만 적는다.\n\n");
            b.Append("| 표 | 수 | 분류별 |\n| --- | --- | --- |\n");
            b.Append($"| 토스 비에만 있는 계수 (구간 B) | {r.TossOnly.Count} | {FactorReview.CountsByClass(r.TossOnly)} |\n");
            b.Append($"| 가격제한폭 밖 갭, 구간 A | {r.GapsA.Count} | {FactorReview.CountsByClass(r.GapsA)} |\n");
            b.Append($"| 가격제한폭 밖 갭, 구간 B (구간 B의 앞 종가 × 계수 표의 계수) | {r.GapsB.Count} | {FactorReview.CountsByClass(r.GapsB)} |\n");
            b.Append($"| 보정 파일 (`{ManualFactorFile.Flag}`) | {(m.ManualFactorRows is null ? "주지 않음" : $"{r.ManualRows}행 (자동 계수를 바꾼 것 {r.ManualReplaced})")} | |\n\n");
            b.Append("분류: ");
            b.Append(string.Join("; ", FactorReview.Classes.Select(c => $"`{c}` {FactorReview.ClassName(c)}")));
            b.Append(". 비는 토스 비 추정 계수, 갭은 시가 ÷ (앞 종가 × 그날 계수)이다.\n");
        }

        return b.ToString();
    }
}
