using System.Globalization;
using System.Text;
using System.Text.Json;
using Stonk.Backtest;
using Stonk.Backtest.LongHistory;
using Stonk.Backtest.Search;
using Stonk.Core.MarketData;
using Stonk.Core.Models;
using Stonk.Core.Rules;

namespace Stonk.Tests.LongHistory;

/// <summary>
/// KRX's daily trading files and KIND's delisting list in the long daily folder and the gate (docs/long-history.md 2.4,
/// 2.5, stonk#141) on a small made-up market: Toss history from late 2009 (two symbols listed today), KRX files through
/// 2010 (those two and three more: one delisted mid-year, one moving from 코스닥 to 유가증권, one whose bars stop
/// without a delisting), data.go.kr from 2010-12 (overlapping KRX's December). Every number, code and name is made up.
/// </summary>
public sealed class KrxDelistingTests : IDisposable
{
    private static readonly string[] Survivors = ["100010", "100020"];
    private const string Delisted = "199990";
    private const string Moved = "199970";
    private const string Halted = "199980";

    private static readonly DateOnly TossFrom = new(2009, 11, 2);
    private static readonly DateOnly KrxFrom = new(2010, 1, 4);
    private static readonly DateOnly KrxTo = new(2010, 12, 31);
    private static readonly DateOnly DataGoFrom = new(2010, 12, 1);
    private static readonly DateOnly End = new(2011, 3, 31);
    private static readonly DateOnly ClosedDay = new(2010, 2, 15);
    private static readonly DateOnly DelistedLastBar = new(2010, 6, 30);
    private static readonly DateOnly DelistedOn = new(2010, 7, 1);
    private static readonly DateOnly MovedOn = new(2010, 9, 1);
    private static readonly DateOnly HaltedLastBar = new(2010, 10, 29);
    private static readonly DateOnly HaltedNoTrade = new(2010, 5, 3);
    private static readonly DateOnly SplitDay = new(2010, 8, 2);
    private static readonly DateOnly OtherCloseDay = new(2010, 12, 15);

    private const string Recipe = """
        {
          "kind": "stonk-recipe",
          "formatVersion": 3,
          "id": "test-krx-gate-hold-0001",
          "createdAt": "2026-12-21T18:00:00+09:00",
          "validFrom": "2027-01-04",
          "validTo": "2027-03-31",
          "rule": {
            "type": "blocks",
            "holding": { "kind": "open", "numbers": { "decisionMinute": 30, "targetPositions": 6 } },
            "entry": [ { "block": "daily-breakout", "numbers": { "lookbackDays": 20 } } ],
            "exit": { "numbers": { "stopLossPercent": 50 } }
          },
          "evidence": { "note": "made up for a test" }
        }
        """;

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"stonk-krx-delisting-{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static List<DateOnly> Weekdays(DateOnly from, DateOnly to)
    {
        var days = new List<DateOnly>();
        for (var d = from; d <= to; d = d.AddDays(1))
        {
            if (d.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday))
            {
                days.Add(d);
            }
        }

        return days;
    }

    /// <summary>A steady rise from a different start per symbol.</summary>
    private static decimal Value(int symbol, int i) => Math.Round((decimal)(10_000.0 * (1 + 0.1 * symbol) * Math.Pow(1.002, i)), 0);

    private static DailyBar Bar(string symbol, DateOnly date, decimal price) =>
        new(symbol, date, Math.Round(price * 0.995m, 0), price, Math.Round(price * 0.99m, 0), price, 1_000);

    private static Dictionary<string, string> KrxRow(DailyBar bar, decimal previousClose, long listedShares, bool noTrade = false) => new()
    {
        ["BAS_DD"] = bar.Date.ToString("yyyyMMdd", CultureInfo.InvariantCulture),
        ["ISU_CD"] = bar.Symbol,
        ["ISU_NM"] = "가짜회사" + bar.Symbol[^2..],
        ["MKT_NM"] = "-",
        ["SECT_TP_NM"] = "-",
        ["TDD_CLSPRC"] = bar.Close.ToString("#,0", CultureInfo.InvariantCulture),
        ["CMPPREVDD_PRC"] = (bar.Close - previousClose).ToString(CultureInfo.InvariantCulture),
        ["FLUC_RT"] = "0.00",
        ["TDD_OPNPRC"] = noTrade ? "0" : bar.Open.ToString(CultureInfo.InvariantCulture),
        ["TDD_HGPRC"] = noTrade ? "0" : bar.High.ToString(CultureInfo.InvariantCulture),
        ["TDD_LWPRC"] = noTrade ? "0" : bar.Low.ToString(CultureInfo.InvariantCulture),
        ["ACC_TRDVOL"] = noTrade ? "0" : bar.Volume.ToString("#,0", CultureInfo.InvariantCulture),
        ["ACC_TRDVAL"] = "0",
        ["MKTCAP"] = "1",
        ["LIST_SHRS"] = listedShares.ToString(CultureInfo.InvariantCulture)
    };

    private sealed record Inputs(string Bundle, string DataGo, string Krx, string Kind);

    /// <summary>Writes the Toss bundle, KRX's files, data.go.kr's daily bars and KIND's list (cp949 HTML).</summary>
    private Inputs Write(int yearShift = 0, string sub = "default")
    {
        DateOnly Shift(DateOnly d) => yearShift == 0 ? d : d.AddYears(yearShift);
        var tossFrom = Shift(TossFrom);
        var krxFrom = Shift(KrxFrom);
        var krxTo = Shift(KrxTo);
        var dataGoFrom = Shift(DataGoFrom);
        var end = yearShift == 0 ? End : new DateOnly(2009, 12, 30);
        var closedDay = Shift(ClosedDay);
        var delistedLastBar = Shift(DelistedLastBar);
        var delistedOn = Shift(DelistedOn);
        var movedOn = Shift(MovedOn);
        var haltedLastBar = Shift(HaltedLastBar);
        var haltedNoTrade = Shift(HaltedNoTrade);
        var splitDay = Shift(SplitDay);
        var otherCloseDay = Shift(OtherCloseDay);

        var dir = Path.Combine(_root, "inputs-" + sub);
        var toss = Path.Combine(dir, "toss-history");
        var days = Weekdays(tossFrom, end);
        var krx = Path.Combine(dir, "krx");
        var dataGo = new DailyBarStore(Path.Combine(dir, "datago"), DailyBarFile.SourceDataGoKr);
        var krxDays = new SortedDictionary<DateOnly, (List<Dictionary<string, string>> Kospi, List<Dictionary<string, string>> Kosdaq)>();
        var dataGoDays = new SortedDictionary<DateOnly, List<DailyBar>>();
        var lastKrxClose = new Dictionary<string, decimal>(StringComparer.Ordinal); // KRX's 대비 is from the last traded close
        foreach (var d in days.Where(d => d >= krxFrom && d <= krxTo))
        {
            krxDays[d] = ([], []);
        }

        foreach (var d in days.Where(d => d >= dataGoFrom))
        {
            dataGoDays[d] = [];
        }

        // The survivors: in Toss (raw and adjusted), in KRX's 유가증권 file and in data.go.kr.
        for (var s = 0; s < Survivors.Length; s++)
        {
            var raw = new List<DailyBar>();
            var adjusted = new List<DailyBar>();
            for (var i = 0; i < days.Count; i++)
            {
                var date = days[i];
                var rawPrice = s == 0 && date < splitDay ? Value(s, i) * 5m : Value(s, i);
                var bar = Bar(Survivors[s], date, rawPrice);
                raw.Add(bar);
                adjusted.Add(Bar(Survivors[s], date, Value(s, i)));
                if (krxDays.TryGetValue(date, out var krxDay) && date != closedDay)
                {
                    var previous = lastKrxClose.GetValueOrDefault(bar.Symbol, bar.Close);
                    var basePrice = s == 0 && date == splitDay ? previous / 5m : previous;
                    var shares = s == 0 && date >= splitDay ? 5_000_000L : 1_000_000L;
                    var krxBar = s == 1 && date == otherCloseDay ? bar with { Close = bar.Close + 10m, High = bar.Close + 10m } : bar;
                    krxDay.Kospi.Add(KrxRow(krxBar, basePrice, shares));
                    lastKrxClose[bar.Symbol] = bar.Close;
                }

                if (dataGoDays.TryGetValue(date, out var dataGoDay))
                {
                    dataGoDay.Add(bar);
                }
            }

            DailyHistoryFile.Write(Path.Combine(toss, "raw", Survivors[s] + ".csv"), Survivors[s], false, "toss-daily", raw);
            DailyHistoryFile.Write(Path.Combine(toss, "adjusted", Survivors[s] + ".csv"), Survivors[s], true, "toss-daily", adjusted);
        }

        // The other three: KRX's 코스닥 file only (the moved one in 유가증권 from its move, and in data.go.kr).
        var others = new[] { (Delisted, 2, delistedLastBar), (Moved, 3, end), (Halted, 4, haltedLastBar) };
        foreach (var (symbol, s, last) in others)
        {
            var krxIndex = 0;
            foreach (var date in days.Where(d => d >= krxFrom && d <= last))
            {
                var bar = Bar(symbol, date, Value(s, krxIndex));
                krxIndex++;
                if (krxDays.TryGetValue(date, out var krxDay) && date != closedDay)
                {
                    var previous = lastKrxClose.GetValueOrDefault(symbol, bar.Close);
                    var noTrade = symbol == Halted && date == haltedNoTrade;
                    var row = noTrade
                        ? KrxRow(bar with { Close = previous, High = previous }, previous, 1_000_000L, noTrade: true) // the close carried, 대비 0
                        : KrxRow(bar, previous, 1_000_000L);
                    (symbol == Moved && date >= movedOn ? krxDay.Kospi : krxDay.Kosdaq).Add(row);
                    lastKrxClose[symbol] = noTrade ? previous : bar.Close;
                }

                if (dataGoDays.TryGetValue(date, out var dataGoDay))
                {
                    dataGoDay.Add(bar);
                }
            }
        }

        foreach (var (date, (kospi, kosdaq)) in krxDays)
        {
            var closed = date == closedDay;
            foreach (var (service, rows) in new[] { ("stk_bydd_trd", kospi), ("ksq_bydd_trd", kosdaq) })
            {
                var path = Path.Combine(krx, service, date.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + ".json");
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, JsonSerializer.Serialize(new Dictionary<string, object> { ["OutBlock_1"] = closed ? [] : rows }));
            }
        }

        foreach (var (date, bars) in dataGoDays)
        {
            dataGo.Write(date, bars);
        }

        var bundle = Path.Combine(dir, "toss.tar.gz");
        DailyHistoryBundle.Pack(toss, Survivors, new HashSet<string>(), tossFrom, end, "toss-daily", bundle);

        var kind = Path.Combine(dir, "kind-kosdaq.xls");
        File.WriteAllBytes(kind, KindHtml(
            ("1", "가짜회사90", Delisted, delistedOn.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), "감사의견 거절"),
            ("2", "가짜회사70", Moved, movedOn.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), "유가증권시장 이전상장"),
            ("3", "가짜회사90", Delisted, "2001-03-02", "피흡수합병"),
            ("4", "가짜회사00", "", "2010-01-01", "-")));
        return new Inputs(bundle, dataGo.RootDirectory, krx, kind);
    }

    private static byte[] KindHtml(params (string No, string Name, string Code, string Date, string Reason)[] rows)
    {
        var b = new StringBuilder("<html><head><meta http-equiv=\"Content-Type\" content=\"text/html; charset=euc-kr\"></head><body>\n<table>\n");
        b.Append("<thead><tr><th>번호</th><th>회사명</th><th>종목코드</th><th>폐지일자</th><th>폐지사유</th><th>비고</th></tr></thead>\n<tbody>\n");
        foreach (var r in rows)
        {
            b.Append(CultureInfo.InvariantCulture, $"<tr><td>{r.No}</td><td class=\"first\">{r.Name}</td><td style=\"mso-number-format:'\\@'\">{r.Code}</td><td>{r.Date}</td><td>{r.Reason}</td><td>&nbsp;</td></tr>\n");
        }

        b.Append("</tbody></table></body></html>\n");
        return CodePagesEncodingProvider.Instance.GetEncoding(949)!.GetBytes(b.ToString());
    }

    private static BacktestSettings Settings() => new()
    {
        InitialCash = 10_000_000m,
        Costs = new CostSettings { CommissionRate = 0.0005m, SellTaxRate = 0.0020m, Rounding = CostRounding.Ceiling },
        Fills = new FillSettings { SpreadTicks = 1, SlippageTicks = 0 },
        Risk = new RiskConfig { MaxDailyLoss = 1_000_000_000m, MaxSingleOrderAmount = 10_000_000m, MaxPositionWeightPercent = 0 }
    };

    private static GateCandidate Candidate()
    {
        var read = RecipeFile.Parse(Recipe, acceptHoldingFormat: true);
        Assert.True(read.Recipe is not null, read.Problem);
        return new("1등", read.Recipe!, "krx-test-sha");
    }

    private Task<GateReport> Gate(string folder, string name, Func<DateOnly, IReadOnlyDictionary<string, DailyBar>?, IReadOnlyDictionary<string, DailyBar>?>? onRead = null) =>
        LongHistoryGate.RunAsync(
            Candidate(), [], folder, TrialLedger.Open(Path.Combine(_root, name + "-ledger.json")), "search-krx", Settings(),
            new AllDataSymbolsWatchlist(), Path.Combine(_root, name), onRead, cancellationToken: Ct);

    [Fact]
    public void AKrxFile_ReadsStringNumbersWithCommas_LeavesANoTradeRowWithoutABar_AndAClosedDayIsEmpty()
    {
        var day = new DateOnly(2010, 3, 2);
        var json = """
            {"OutBlock_1": [
              {"BAS_DD": "20100302", "ISU_CD": "100010", "TDD_CLSPRC": "1,234", "CMPPREVDD_PRC": "-6", "TDD_OPNPRC": "1,230", "TDD_HGPRC": "1,240", "TDD_LWPRC": "1,220", "ACC_TRDVOL": "12,345", "LIST_SHRS": "1,000,000"},
              {"BAS_DD": "20100302", "ISU_CD": "199980", "TDD_CLSPRC": "500", "CMPPREVDD_PRC": "0", "TDD_OPNPRC": "0", "TDD_HGPRC": "0", "TDD_LWPRC": "0", "ACC_TRDVOL": "0", "LIST_SHRS": "10"},
              {"BAS_DD": "20100302", "ISU_CD": "", "TDD_CLSPRC": "500"}
            ]}
            """u8;

        var (rows, unreadable) = KrxDailyBars.Parse(json, day);

        Assert.Equal(1, unreadable);
        Assert.Equal(new DailyBar("100010", day, 1230m, 1240m, 1220m, 1234m, 12_345), rows[0].Bar);
        Assert.Equal((-6m, 1_000_000L), (rows[0].Change!.Value, rows[0].ListedShares!.Value));
        Assert.Null(rows[1].Bar);
        Assert.Empty(KrxDailyBars.Parse("""{"OutBlock_1": []}"""u8, day).Rows);
    }

    [Fact]
    public void AKrxDayWithOnlyOneMarketsFile_StopsTheBuild()
    {
        var krx = Path.Combine(_root, "krx-one");
        Directory.CreateDirectory(Path.Combine(krx, "stk_bydd_trd"));
        Directory.CreateDirectory(Path.Combine(krx, "ksq_bydd_trd"));
        File.WriteAllText(Path.Combine(krx, "stk_bydd_trd", "20100104.json"), """{"OutBlock_1": []}""");

        var error = Assert.Throws<InvalidDataException>(() => KrxDailyBars.ListDays(krx));
        Assert.Contains("2010-01-04", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void KindsList_ReadsTheCp949Table_KeepsEveryCodeDatePair_AndCountsABadRow()
    {
        var bytes = KindHtml(
            ("1", "가짜회사90", Delisted, "2010-07-01", "감사의견 거절"),
            ("2", "가짜회사90", Delisted, "2001/03/02", "피흡수합병"),
            ("3", "가짜회사00", "", "2010-01-01", "-"));

        var (events, rows, unreadable) = DelistingList.ReadKind(bytes);
        var list = new DelistingList(events);

        Assert.Equal((3, 1), (rows, unreadable));
        Assert.Equal([new DelistingEvent(Delisted, new DateOnly(2001, 3, 2)), new DelistingEvent(Delisted, DelistedOn)], list.Events);
        Assert.Equal(DelistedOn, list.DelistedOnOrAfter(Delisted, DelistedLastBar));
        Assert.Null(list.DelistedOnOrAfter(Delisted, new DateOnly(2011, 1, 3)));
        Assert.Equal(list.Events, DelistingList.Parse(Encoding.UTF8.GetString(list.ToBytes())).Events);
        Assert.Throws<InvalidDataException>(() => DelistingList.ReadKind(Encoding.UTF8.GetBytes("<table><tr><td>x</td></tr></table>")));
    }

    [Fact]
    public void TheBuild_PutsKrxBetweenTossAndDataGo_WithTheDelistedSymbol_AndDataGoWinsTheOverlap()
    {
        var inputs = Write();
        var folder = Path.Combine(_root, "long");

        var result = LongDailyBuild.Build(inputs.Bundle, inputs.DataGo, null, folder, null, inputs.Krx, [inputs.Kind]);
        var meta = LongDailyBuild.ReadMeta(folder);
        var store = new DailyBarStore(Path.Combine(folder, LongDailyBuild.DailyFolder), DailyBarFile.SourceTossDaily);
        DailyBarFileContent Day(DateOnly d) => DailyBarFile.TryRead(store.GetPath(d))!;

        Assert.Equal(KrxFrom, meta.Boundary);
        Assert.Equal(
            [("A", "toss-daily", TossFrom, new DateOnly(2010, 1, 1), false), ("B", LongDailyBuild.SourceKrxDaily, KrxFrom, new DateOnly(2010, 11, 30), true), ("B", "data-go-kr", DataGoFrom, End, true)],
            meta.Segments!.Select(s => (s.Part, s.Source, s.From, s.To, s.IncludesDelisted)));
        Assert.Equal(DailyBarFile.SourceTossDaily, Day(new DateOnly(2010, 1, 1)).Source);
        Assert.DoesNotContain(Day(new DateOnly(2010, 1, 1)).Bars, b => b.Symbol == Delisted);
        Assert.Equal(LongDailyBuild.SourceKrxDaily, Day(KrxFrom).Source);
        Assert.Contains(Day(KrxFrom).Bars, b => b.Symbol == Delisted);
        Assert.Contains(Day(DelistedLastBar).Bars, b => b.Symbol == Delisted);
        Assert.DoesNotContain(Day(DelistedOn).Bars, b => b.Symbol == Delisted); // included up to its last day only
        Assert.DoesNotContain(Day(HaltedNoTrade).Bars, b => b.Symbol == Halted); // no trade: no bar
        Assert.False(File.Exists(store.GetPath(ClosedDay)));
        Assert.Equal(DailyBarFile.SourceDataGoKr, Day(OtherCloseDay).Source);

        var krx = result.Krx!;
        var overlap = Weekdays(DataGoFrom, KrxTo).Count;
        Assert.Equal((overlap, overlap * 3 - 1, 1, 0, 0), (krx.OverlapDays, krx.OverlapSameClose, krx.OverlapOtherClose, krx.OverlapOnlyKrx, krx.OverlapOnlyDataGo));
        Assert.Equal(1, krx.HaltedRows);

        var factor = Assert.Single(PriceAdjustmentFile.Read(Path.Combine(folder, LongDailyBuild.FactorsFile)), r => r.Flags.Contains(LongDailyBuild.KrxFlag));
        Assert.Equal((Survivors[0], SplitDay, 0.2m, PriceAdjustmentKind.SplitMerge), (factor.Symbol, factor.Date, factor.Factor, factor.Kind));
        Assert.Equal(new LongDailyOverlap(DataGoRows: 1, EstimatedRows: 1, Matched: 1), result.Overlap); // Toss's ratio agrees with KRX's 대비

        Assert.Equal(3, meta.DelistingEvents);
        Assert.Equal((4, 1, 3, 2, 2, 1), (result.Delisting!.Rows, result.Delisting.Unreadable, result.Delisting.Events, result.Delisting.EventsInPartB, result.Delisting.EndedNotListed, result.Delisting.EndedNotListedInList));
        var report = File.ReadAllText(Path.Combine(folder, LongDailyBuild.ReportFile));
        Assert.Contains("KRX 일별매매", report, StringComparison.Ordinal);
        Assert.DoesNotContain("가짜회사", report, StringComparison.Ordinal);
        Assert.DoesNotContain("가짜회사", File.ReadAllText(Path.Combine(folder, DelistingList.FileName)), StringComparison.Ordinal);
    }

    [Fact]
    public void WithoutKrx_TheSameDaysAreTossOnly_AndTheDelistedSymbolIsLeftOut()
    {
        var inputs = Write();
        var folder = Path.Combine(_root, "long-no-krx");

        LongDailyBuild.Build(inputs.Bundle, inputs.DataGo, null, folder);
        var meta = LongDailyBuild.ReadMeta(folder);
        var store = new DailyBarStore(Path.Combine(folder, LongDailyBuild.DailyFolder), DailyBarFile.SourceTossDaily);

        Assert.Equal(DataGoFrom, meta.Boundary);
        Assert.Equal([("A", TossFrom, new DateOnly(2010, 11, 30), false), ("B", DataGoFrom, End, true)], meta.Segments!.Select(s => (s.Part, s.From, s.To, s.IncludesDelisted)));
        Assert.DoesNotContain(DailyBarFile.TryRead(store.GetPath(KrxFrom))!.Bars, b => b.Symbol == Delisted);
        Assert.Null(meta.DelistingEvents);
    }

    [Fact]
    public async Task TheGate_NeverReadsPartB_After2009_12_30()
    {
        var inputs = Write();
        var folder = Path.Combine(_root, "long-boundary");
        LongDailyBuild.Build(inputs.Bundle, inputs.DataGo, null, folder, null, inputs.Krx, [inputs.Kind]);

        var readDates = new List<DateOnly>();
        var report = await Gate(folder, "gate-boundary", (d, day) =>
        {
            readDates.Add(d);
            return day;
        });

        Assert.NotEmpty(readDates);
        Assert.All(readDates, d => Assert.True(d <= LongHistoryRules.GateTo, $"Gate read {d:yyyy-MM-dd} past {LongHistoryRules.GateTo:yyyy-MM-dd}"));
        Assert.Equal(LongHistoryRules.GateTo, report.ReadTo);
        var seg = Assert.Single(report.Coverage);
        Assert.Equal(("A", DailyBarFile.SourceTossDaily, false), (seg.Part, seg.Source, seg.IncludesDelisted));
        Assert.Equal(LongHistoryRules.GateTo, seg.To);
    }

    [Fact]
    public async Task TheGate_ShowsTheStretchesAndDelistedCoverage_AndJudgesWithTheDelistedHoldingAtZero()
    {
        var inputs = Write(yearShift: -1, sub: "gate-2009");
        var folder = Path.Combine(_root, "long-2009");
        LongDailyBuild.Build(inputs.Bundle, inputs.DataGo, null, folder, null, inputs.Krx, [inputs.Kind]);

        var report = await Gate(folder, "gate");

        Assert.Equal([false, true, true], report.Coverage.Select(s => s.IncludesDelisted));
        var delisting = report.Delisting!;
        Assert.Equal(DelistedHoldings.RuleWithList, delisting.Rule);
        Assert.Equal(3, delisting.Events);
        var delisted = Assert.Single(delisting.Holdings, h => h.Symbol == Delisted);
        Assert.Equal((true, DelistedLastBar.AddYears(-1), (DateOnly?)DelistedOn.AddYears(-1)), (delisted.Delisted, delisted.LastBar, delisted.DelistedOn));
        var halted = Assert.Single(delisting.Holdings, h => h.Symbol == Halted);
        Assert.False(halted.Delisted); // not in KIND's list: a halt, kept at its last close
        Assert.DoesNotContain(delisting.Holdings, h => h.Symbol == Moved); // its bars go on after its 코스닥 delisting

        Assert.True(report.Whole!.TotalReturn < report.WholeAtLastClose!.TotalReturn);
        var drop = delisted.LiquidationValue / Settings().InitialCash;
        Assert.Equal(Math.Round(report.WholeAtLastClose.TotalReturn - drop, 6), Math.Round(report.Whole.TotalReturn, 6));
        Assert.Equal(report.Whole.TotalReturn > 0m, report.Criteria.Single(c => c.Key == "G1").Passed);
        Assert.Equal(
            $"{LongHistoryRules.SurvivorLabel} ~ 2009-01-02, 그 뒤 {LongHistoryRules.KrxLabel} ~ 2009-11-30, 그 뒤 {LongHistoryRules.AllSymbolsLabel}",
            report.Whole.Source);

        var text = File.ReadAllText(Path.Combine(_root, "gate", LongHistoryGate.ReportFile));
        Assert.Contains("## 자료의 구간과 상장폐지 포함 여부", text, StringComparison.Ordinal);
        Assert.Contains("포함 (폐지일까지)", text, StringComparison.Ordinal);
        Assert.Contains("없음 (지금 상장 종목만)", text, StringComparison.Ordinal);
        Assert.Contains($"| {Delisted} | 상장폐지 (0원) |", text, StringComparison.Ordinal);
        Assert.Contains("마지막 종가로 둔 셈", text, StringComparison.Ordinal);
        using var json = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(_root, "gate", LongHistoryGate.JsonFile)));
        Assert.Equal(2, json.RootElement.GetProperty("version").GetInt32());
        Assert.Equal(3, json.RootElement.GetProperty("coverage").GetArrayLength());
    }

    [Fact]
    public async Task WithoutKindsList_TheGateFallsBackToTodaysListedList_SoTheHaltedSymbolCountsAsDelistedToo()
    {
        var inputs = Write(yearShift: -1, sub: "gate-no-kind-2009");
        var folder = Path.Combine(_root, "long-no-kind");
        LongDailyBuild.Build(inputs.Bundle, inputs.DataGo, null, folder, null, inputs.Krx);

        var report = await Gate(folder, "gate-no-kind");

        Assert.Equal(DelistedHoldings.RuleWithoutList, report.Delisting!.Rule);
        Assert.Null(report.Delisting.Events);
        Assert.All(report.Delisting.Holdings, h => Assert.True(h.Delisted && h.DelistedOn is null));
        Assert.Equal([Delisted, Halted], report.Delisting.Holdings.Select(h => h.Symbol));
    }
}
