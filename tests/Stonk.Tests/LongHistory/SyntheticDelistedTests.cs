using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Stonk.Backtest;
using Stonk.Backtest.Cli;
using Stonk.Backtest.Data;
using Stonk.Backtest.LongHistory;
using Stonk.Backtest.Search;
using Stonk.Core.MarketData;
using Stonk.Core.Models;
using Stonk.Core.Rules;

namespace Stonk.Tests.LongHistory;

/// <summary>
/// The synthetic delisted symbols of part A (docs/long-history.md 2.6) and the gate's second measurement, on a small
/// made-up market: two symbols listed today (Toss, 2000–2001), data.go.kr from 2020-01-02 to 2021-01-29 with a few that
/// fail, and a KIND list. Every number, code and name is made up.
/// </summary>
public sealed class SyntheticDelistedTests(SyntheticDelistedTests.Market market) : IDisposable, IClassFixture<SyntheticDelistedTests.Market>
{
    private static readonly string[] Survivors = ["900010", "900020"];

    // The real failures of 2020-2021: what may become a template.
    private const string WithMerge = "300010"; // rises, a 5:1 merge, a halt, seven days of 정리매매; one day without a volume
    private const string Plain = "300020";
    private const string MissingFactor = "300030"; // ten times the price on one day and no factor
    private const string GoesOn = "300040"; // bars after its delisting date
    private const string Short = "300050"; // 30 bars
    private const string Merged = "300060"; // 피흡수합병: not a failure

    // Part A's delistings.
    private const string Audit = "199910";
    private const string Bankrupt = "199920";
    private const string Relisted = "199960";
    private const string FirstDay = "199980";
    private const string Early = "199990";

    private static readonly DateOnly AFrom = new(2000, 1, 4);
    private static readonly DateOnly ATo = new(2001, 10, 31);
    private static readonly DateOnly BFrom = new(2020, 1, 2);
    private static readonly DateOnly BTo = new(2021, 1, 29);
    private static readonly DateOnly TemplateDelisted = new(2020, 12, 31);
    private static readonly DateOnly MergeDay = new(2020, 6, 1);
    private static readonly DateOnly NoVolumeDay = new(2020, 7, 1);
    private static readonly DateOnly HaltFrom = new(2020, 11, 2);
    private static readonly DateOnly SellOffFrom = new(2020, 12, 22); // seven weekdays to 2020-12-30
    private static readonly DateOnly AuditOn = new(2001, 6, 1);

    private static readonly List<DateOnly> ADays = Weekdays(AFrom, ATo);
    private static readonly List<DateOnly> BDays = Weekdays(BFrom, BTo);

    private const string Recipe = """
        {
          "kind": "stonk-recipe",
          "formatVersion": 3,
          "id": "test-synthetic-gate-0001",
          "createdAt": "2026-12-22T18:00:00+09:00",
          "validFrom": "2027-01-04",
          "validTo": "2027-03-31",
          "rule": {
            "type": "blocks",
            "holding": { "kind": "days", "numbers": { "maxHoldDays": 5, "decisionMinute": 30, "targetPositions": 2 } },
            "entry": [ { "block": "daily-breakout", "numbers": { "lookbackDays": 20 } } ],
            "exit": { "numbers": { "stopLossPercent": 50 } }
          },
          "evidence": { "note": "made up for a test" }
        }
        """;

    private static readonly (string Symbol, string Name, string Date, string Reason)[] KindRows =
    [
        (WithMerge, "가짜하나", "2020-12-31", "감사의견 거절"),
        (Plain, "가짜둘", "2020-12-31", "기업의 계속성 및 경영의 투명성 등을 종합적으로 고려하여 상장폐지기준에 해당한다고 결정"),
        (MissingFactor, "가짜셋", "2020-12-31", "최종부도"),
        (GoesOn, "가짜넷", "2020-12-31", "자본전액잠식"),
        (Short, "가짜다섯", "2020-02-13", "감사의견 거절"),
        (Merged, "가짜여섯", "2020-12-31", "피흡수합병"),
        (Audit, "가짜A", "2001-06-01", "감사의견거절(취소사유발생일 : \n 2001년 3월 23일)"),
        (Bankrupt, "가짜B", "2001-09-03", "최종부도 또는 당좌거래정지(1년) , 기타 등록취소"),
        ("199930", "가짜C", "2001-10-01", "피흡수합병 (합병기일: '01.7.1)"),
        ("199940", "가짜D", "2001-05-02", "기타 등록취소"),
        ("199950", "가짜E", "2001-07-02", "처음 보는 사유 글"),
        (Survivors[0], "가짜F", "2001-03-02", "자본전액잠식"),
        (Relisted, "가짜G", "2001-02-01", "자본전액잠식"),
        (Relisted, "가짜G", "2005-02-01", "유가증권시장 상장"),
        ("199975", "가짜H우", "2001-08-01", "감사의견거절"),
        (FirstDay, "가짜I", "2000-01-04", "최종부도"),
        (Early, "가짜J", "2000-02-01", "최종부도"),
        ("199970", "가짜K", "2012-03-02", "최종부도")
    ];

    private static List<DateOnly> Weekdays(DateOnly from, DateOnly to) =>
        [.. Enumerable.Range(0, to.DayNumber - from.DayNumber + 1).Select(from.AddDays).Where(d => d.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday))];

    private static DailyBar Bar(string symbol, DateOnly date, decimal close, long volume = 1_000) =>
        new(symbol, date, Math.Round(close * 0.995m, 0), close, Math.Round(close * 0.99m, 0), close, volume);

    /// <summary>Up a little every other day and back less: a new high every second day, so the breakout turns true again and again.</summary>
    private static decimal Rise(int i) => (decimal)Math.Pow(1.004, i) * (i % 2 == 1 ? 1.008m : 1m);

    /// <summary>The traded bar of a template on its day (a merge multiplies its price by five), or no bar.</summary>
    private static DailyBar? TemplateDay(string symbol, DateOnly date)
    {
        if (date > new DateOnly(2020, 12, 30) || (date >= HaltFrom && date < SellOffFrom))
        {
            return null;
        }

        var value = 1_000m * Rise(Math.Min(BDays.IndexOf(date), BDays.IndexOf(HaltFrom)));
        if (date >= SellOffFrom)
        {
            value *= (decimal)Math.Pow(0.5, BDays.IndexOf(date) - BDays.IndexOf(SellOffFrom) + 1);
        }

        var price = symbol == WithMerge && date >= MergeDay ? value * 5m : value;
        return Bar(symbol, date, Math.Round(price, 0), symbol == WithMerge && date == NoVolumeDay ? 0 : symbol == WithMerge && date < MergeDay ? 50_000 : 10_000);
    }

    private static byte[] KindHtml(IEnumerable<(string Symbol, string Name, string Date, string Reason)> rows, bool withReason = true)
    {
        var b = new StringBuilder("<table><tr><th>번호</th><th>회사명</th><th>종목코드</th><th>폐지일자</th>").Append(withReason ? "<th>폐지사유</th>" : string.Empty).Append("<th>비고</th></tr>\n");
        foreach (var (symbol, name, date, reason) in rows)
        {
            b.Append($"<tr><td>1</td><td>{name}</td><td>{symbol}</td><td>{date}</td>{(withReason ? $"<td>{reason}</td>" : string.Empty)}<td>&nbsp;</td></tr>\n");
        }

        return CodePagesEncodingProvider.Instance.GetEncoding(949)!.GetBytes(b.Append("</table>").ToString());
    }

    /// <summary>The inputs and the synthetic folder, built once for the class.</summary>
    public sealed class Market : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), $"stonk-synthetic-market-{Guid.NewGuid():N}");

        public Market()
        {
            Long = Path.Combine(_root, "long");
            Daily = Path.Combine(_root, "daily");
            Factors = Path.Combine(_root, "factors.csv");
            Kind = Path.Combine(_root, "kind.xls");
            Synthetic = Path.Combine(_root, "synthetic");
            var toss = Path.Combine(_root, "toss");
            var store = new DailyBarStore(Daily, DailyBarFile.SourceDataGoKr);

            // The gate's part B has only the listed symbols, so a loss in it can only come from the synthetic ones.
            var partB = new DailyBarStore(Path.Combine(_root, "part-b"), DailyBarFile.SourceDataGoKr);
            var all = ADays.Concat(BDays).ToList();
            decimal Price(int s, DateOnly d) => Math.Round(100_000m * (1 + 0.1m * s) * Rise(all.IndexOf(d)), 0);
            for (var s = 0; s < Survivors.Length; s++)
            {
                var bars = all.Select(d => Bar(Survivors[s], d, Price(s, d))).ToList();
                DailyHistoryFile.Write(Path.Combine(toss, "raw", Survivors[s] + ".csv"), Survivors[s], false, "toss-daily", bars);
                DailyHistoryFile.Write(Path.Combine(toss, "adjusted", Survivors[s] + ".csv"), Survivors[s], true, "toss-daily", bars);
            }

            foreach (var d in BDays)
            {
                var bars = Survivors.Select((symbol, s) => Bar(symbol, d, Price(s, d))).ToList();
                partB.Write(d, bars);
                bars.AddRange(new[] { WithMerge, Plain }.Select(symbol => TemplateDay(symbol, d)).OfType<DailyBar>());
                if (TemplateDay(Plain, d) is { } like)
                {
                    bars.Add(Bar(MissingFactor, d, d >= MergeDay ? like.Close * 10m : like.Close));
                    bars.Add(Bar(Merged, d, like.Close));
                }

                bars.Add(Bar(GoesOn, d, 5_000m));
                if (d < new DateOnly(2020, 2, 13))
                {
                    bars.Add(Bar(Short, d, 3_000m));
                }

                store.Write(d, bars);
            }

            var before = MergeDay.AddDays(-3); // the Friday
            var close = TemplateDay(WithMerge, before)!.Close;
            File.WriteAllBytes(Factors, PriceAdjustmentFile.ToBytes(
            [
                new PriceAdjustment("399990", new DateOnly(2020, 1, 20), new DateOnly(2020, 1, 17), 1_000m, 980m, 0.98m, null, null, PriceAdjustmentKind.Rights, []),
                new PriceAdjustment(WithMerge, MergeDay, before, close, close * 5m, 5m, 0.2m, null, PriceAdjustmentKind.SplitMerge, []),
                new PriceAdjustment("399990", new DateOnly(2021, 1, 15), new DateOnly(2021, 1, 14), 1_000m, 980m, 0.98m, null, null, PriceAdjustmentKind.Rights, [])
            ]));
            File.WriteAllBytes(Kind, KindHtml(KindRows));
            var bundle = Path.Combine(_root, "toss.tar.gz");
            DailyHistoryBundle.Pack(toss, Survivors, new HashSet<string>(), AFrom, BTo, "toss-daily", bundle);
            LongDailyBuild.Build(bundle, partB.RootDirectory, null, Long, null, null, [Kind]);
            Meta = SyntheticDelisted.Build(Long, [Kind], Daily, Factors, Synthetic);
        }

        public string Long { get; }

        public string Daily { get; }

        public string Factors { get; }

        public string Kind { get; }

        public string Synthetic { get; }

        public SyntheticMeta Meta { get; }

        public void Dispose() => Directory.Delete(_root, recursive: true);
    }

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"stonk-synthetic-{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Copy(string from, string to)
    {
        foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(to, Path.GetRelativePath(from, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }

        return to;
    }

    private static SortedDictionary<string, string> Hashes(string folder) =>
        new(Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).ToDictionary(
            f => Path.GetRelativePath(folder, f), f => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(f)))), StringComparer.Ordinal);

    private static List<DailyBar> SyntheticBars(string folder, string symbol)
    {
        var store = new DailyBarStore(Path.Combine(folder, SyntheticDelisted.DailyFolder), SyntheticDelisted.Source);
        return [.. store.ListDates().Select(d => store.TryRead(d)!.Find(symbol)).OfType<DailyBar>()];
    }

    private static BacktestSettings Settings() => new()
    {
        InitialCash = 100_000_000m,
        Costs = new CostSettings { CommissionRate = 0.0005m, SellTaxRate = 0.0020m, Rounding = CostRounding.Ceiling },
        Fills = new FillSettings { SpreadTicks = 1, SlippageTicks = 0 },
        Risk = new RiskConfig { MaxDailyLoss = 100_000_000_000m, MaxSingleOrderAmount = 100_000_000_000m, MaxPositionWeightPercent = 0 }
    };

    private static GateCandidate Candidate()
    {
        var read = RecipeFile.Parse(Recipe, acceptHoldingFormat: true);
        Assert.True(read.Recipe is not null, read.Problem);
        return new("1등", read.Recipe!, "synthetic-test-sha");
    }

    private string Ledger => Path.Combine(_root, "ledger.json");

    private Task<GateReport> Gate(string name, string? synthetic, string? longDaily = null, IWatchlistSource? watchlist = null) => LongHistoryGate.RunAsync(
        Candidate(), [], longDaily ?? market.Long, TrialLedger.Open(Ledger), "search-1", Settings(), watchlist ?? new AllDataSymbolsWatchlist(),
        Path.Combine(_root, name), syntheticFolder: synthetic, cancellationToken: Ct);

    [Theory]
    [InlineData("감사의견 의견거절", DelistingOutcome.Failed)]
    [InlineData("감사의견거절(취소사유발생일 : '04.3.26)", DelistingOutcome.Failed)]
    [InlineData("감사범위 제한으로 인한 한정의견", DelistingOutcome.Failed)]
    [InlineData("최종부도 및 은행거래정지\n  (취소사유발생일: 2003.2.20)", DelistingOutcome.Failed)]
    [InlineData("발행한 어음 또는 수표가 주거래은행에 의하여 최종부도로 결정되거나 거래은행에 의한 거래 정지", DelistingOutcome.Failed)]
    [InlineData("자본잠식(자본금의 50/100이상 잠식) 2년 계속", DelistingOutcome.Failed)]
    [InlineData("자본전액잠식(2년) , 기타 등록취소", DelistingOutcome.Failed)]
    [InlineData("주식분산기준미달 , 자본전액잠식(2년)", DelistingOutcome.Failed)]
    [InlineData("회사정리절차 개시 신청 기각 결정", DelistingOutcome.Failed)]
    [InlineData("화의 불인가", DelistingOutcome.Failed)]
    [InlineData("회생절차폐지결정사유 및 당해 코스닥시장상장법인의 계속기업 가능성 유무를 고려한 결과  상장폐지기준에 해당한다고 결정", DelistingOutcome.Failed)]
    [InlineData("기업의 계속성, 경영의 투명성 또는 기타 코스닥시장의 건전성 등을 종합적으로 고려하여 상장폐지가 필요하다고 인정", DelistingOutcome.Failed)]
    [InlineData("주된 영업의 정지에 의한 상장폐지기준 해당", DelistingOutcome.Failed)]
    [InlineData("영업활동정지 6월 계속", DelistingOutcome.Failed)]
    [InlineData("최근 3사업연도 연속 자기자본 대비 50% 초과 법인세\n  비용차감전계속사업손실 발생", DelistingOutcome.Failed)]
    [InlineData("2사업연도 연속 매출액 30억원 미달(상장폐지사유일 : 2006년 04월 10일)", DelistingOutcome.Failed)]
    [InlineData("액면가액일정비율 미달로 연속하여 10일간 지속", DelistingOutcome.Failed)]
    [InlineData("보통주 시가총액 미달(25억미만 30일 계속) 후 60일간 25억미만 연속10일 이상", DelistingOutcome.Failed)]
    [InlineData("보통주 주가수준 미달(액면가 20/100미만 30일 계속) 후 60일간 20/100미만 연속 10일 이상", DelistingOutcome.Failed)]
    [InlineData("거래실적부진(취소사유발생일 : 2004년 7월 30일)", DelistingOutcome.Failed)]
    [InlineData("법정제출기한까지 사업보고서를 제출하지 아니한 후 법정제출기한의 다음날부터 10일 이내에 사업보고서 미제출", DelistingOutcome.Failed)]
    [InlineData("최근 2년간 3회이상 불성실공시법인으로 지정", DelistingOutcome.Failed)]
    [InlineData("해산 사유 발생", DelistingOutcome.NotFailed)]
    [InlineData("증권투자회사법 제64조의 규정에 의한 해산사유의 발생", DelistingOutcome.NotFailed)]
    [InlineData("존속기간 만료", DelistingOutcome.NotFailed)]
    [InlineData("존립기간의 만료", DelistingOutcome.NotFailed)]
    [InlineData("피흡수 합병 (합병기일 : '03.9.30)", DelistingOutcome.NotFailed)]
    [InlineData("지주회사의 완전자회사화(지주회사 신규상장)", DelistingOutcome.NotFailed)]
    [InlineData("한국증권거래소 상장", DelistingOutcome.NotFailed)]
    [InlineData("유가증권시장 상장", DelistingOutcome.NotFailed)]
    [InlineData("유가증권시장 이전상장", DelistingOutcome.NotFailed)]
    [InlineData("신청에 의한 상장폐지", DelistingOutcome.NotFailed)]
    [InlineData("상장폐지신청(2005.12.21)", DelistingOutcome.NotFailed)]
    [InlineData("자진등록취소", DelistingOutcome.NotFailed)]
    [InlineData("합병상장예비심사 신청서 미제출", DelistingOutcome.NotFailed)]
    [InlineData("기타 등록취소", DelistingOutcome.Unknown)]
    [InlineData("주식분산기준 미달 2년 연속", DelistingOutcome.Unknown)]
    [InlineData("상장폐지유예기간종료", DelistingOutcome.Unknown)]
    [InlineData("주된영업의 양도", DelistingOutcome.Unknown)]
    [InlineData("처음 보는 글", DelistingOutcome.Unknown)]
    [InlineData("", DelistingOutcome.Unknown)]
    public void AReason_IsSortedByItsKeyWords_WhateverItsSpacesAndDates(string reason, DelistingOutcome expected) =>
        Assert.Equal(expected, DelistingReasons.Classify("123450", "가짜회사", reason).Outcome);

    [Fact]
    public void ASpacAndAPreferredShare_AreNotMade_WhateverTheReason()
    {
        Assert.Equal((DelistingOutcome.NotFailed, DelistingReasons.SpacName), DelistingReasons.Classify("123450", "가짜제1호스팩", "감사의견 거절"));
        Assert.Equal((DelistingOutcome.NotFailed, DelistingReasons.PreferredName), DelistingReasons.Classify("123455", "가짜우", "감사의견 거절"));
    }

    [Fact]
    public void OnlyRealFailuresAreMade_AndEverythingLeftOutIsCounted()
    {
        var m = market.Meta;

        Assert.Equal(3, m.Symbols);
        Assert.Equal([new SyntheticCount("2000", 1), new SyntheticCount("2001", 2)], m.SymbolsByYear);
        Assert.Equal(10, m.ListRows);
        Assert.Equal(6, m.FailedByReason.Sum(c => c.Count));
        Assert.Equal([DelistingReasons.PreferredName, "합병"], m.NotFailedByReason.Select(c => c.Name));
        Assert.Equal([new SyntheticCount("기타 등록취소만", 1), new SyntheticCount(DelistingReasons.UnknownName, 1)], m.UnknownByReason);
        Assert.Equal(3, m.FailedNotMade.Count); // a listed code, a code delisted again later, a delisting on the first day
        Assert.Equal(m.FailedByReason.Sum(c => c.Count), m.Symbols + m.FailedNotMade.Sum(c => c.Count));
        Assert.Equal(m.ListRows, new[] { m.FailedByReason, m.NotFailedByReason, m.UnknownByReason }.Sum(x => x.Sum(c => c.Count)));
        Assert.Equal((1, 6), (m.CutAtStart, m.FailedAfterPartA)); // the one of 2012 and the five of 2020
        Assert.Equal((5, 2, 3), (m.Templates.Candidates, m.Templates.Used, m.Templates.Rejected.Sum(c => c.Count)));
        Assert.Equal((1, true), (m.Templates.FactorsApplied, m.Templates.MedianVolumesOnly)); // two templates are fewer than ten
        Assert.Equal(1, m.Templates.VolumesFilled);
    }

    [Fact]
    public void ASyntheticSymbol_HasItsTemplatesMoves_EndingTheDayBeforeItsDelisting_WithoutTheMerge()
    {
        // Two symbols, two templates of the same shape: one of them has the 5:1 merge.
        foreach (var (symbol, delistedOn) in new[] { (Audit, AuditOn), (Bankrupt, new DateOnly(2001, 9, 3)) })
        {
            var bars = SyntheticBars(market.Synthetic, symbol);
            var template = BDays.Where(d => TemplateDay(Plain, d) is not null).ToList();

            Assert.Equal(template.Count, bars.Count);
            var delisted = ADays.IndexOf(delistedOn);
            var templateEnd = BDays.IndexOf(TemplateDelisted);
            for (var i = 0; i < bars.Count; i++)
            {
                // The same trading days before the delisting, so the halt is where it was.
                Assert.Equal(ADays[delisted - (templateEnd - BDays.IndexOf(template[i]))], bars[i].Date);
                Assert.True(new[] { bars[i].Open, bars[i].High, bars[i].Low, bars[i].Close }.All(KrxTickSize.IsAligned));
                Assert.Equal(10_000, bars[i].Volume);
                if (i > 0 && bars[i].Close >= 1_000m)
                {
                    var expected = TemplateDay(Plain, template[i])!.Close / TemplateDay(Plain, template[i - 1])!.Close;
                    Assert.True(Math.Abs(bars[i].Close / bars[i - 1].Close - expected) < 0.012m, $"{symbol} {i}"); // rounding only
                }
            }

            Assert.True(bars[^1].Close < bars.Max(b => b.Close) * 0.02m); // it went towards 0
        }

        var levels = new[] { Audit, Bankrupt }.Select(s => SyntheticBars(market.Synthetic, s)[0].Close).Order().ToList();
        Assert.Equal([1_000m, 5_000m], levels); // the merged one in the prices of its last days
    }

    [Fact]
    public void AMissingVolume_BecomesTheMedianOfTheTemplates_AndTenTemplatesKeepTheirOwn()
    {
        var root = Path.Combine(_root, "ten");
        var daily = Path.Combine(root, "daily");
        var store = new DailyBarStore(daily, DailyBarFile.SourceDataGoKr);
        var symbols = Enumerable.Range(0, 11).Select(i => (400010 + 10 * i).ToString(CultureInfo.InvariantCulture)).ToList();
        var made = Enumerable.Range(0, 11).Select(i => (150010 + 10 * i).ToString(CultureInfo.InvariantCulture)).ToList();
        foreach (var d in BDays)
        {
            store.Write(d, symbols.Select((s, i) => TemplateDay(Plain, d) is { } b
                ? b with { Symbol = s, Volume = i == 0 && d == NoVolumeDay ? 0 : 1_000 * (i + 1) }
                : null).OfType<DailyBar>().Append(Bar(GoesOn, d, 5_000m)));
        }

        var kind = Path.Combine(root, "kind.xls");
        File.WriteAllBytes(kind, KindHtml(symbols.Select(s => (s, "가짜", "2020-12-31", "최종부도")).Concat(made.Select(s => (s, "가짜", "2001-06-01", "최종부도")))));

        var meta = SyntheticDelisted.Build(market.Long, [kind], daily, market.Factors, Path.Combine(root, "out"));

        Assert.Equal((11, false, 1), (meta.Templates.Used, meta.Templates.MedianVolumesOnly, meta.Templates.VolumesFilled));
        var volumes = made.Select(s => SyntheticBars(Path.Combine(root, "out"), s).Select(b => b.Volume).Distinct().Order().ToList()).ToList();
        Assert.Equal(Enumerable.Range(1, 11).Select(i => 1_000L * i), volumes.Select(v => v[0]).Order()); // every template once
        Assert.Equal([1_000L, 6_000L], volumes.Single(v => v[0] == 1_000L)); // the median of 2,000 ... 11,000 (the lower middle)
    }

    [Fact]
    public void TheSameInputs_GiveTheSameBytes_AndOnlyTheDetailFileNamesCodes()
    {
        var again = Path.Combine(_root, "again");
        SyntheticDelisted.Build(market.Long, [market.Kind], market.Daily, market.Factors, again);

        Assert.Equal(Hashes(market.Synthetic), Hashes(again));
        var detail = File.ReadAllText(Path.Combine(again, SyntheticDelisted.DetailFile));
        Assert.Contains(Audit, detail, StringComparison.Ordinal);
        Assert.DoesNotContain("가짜", detail, StringComparison.Ordinal);
        foreach (var file in new[] { SyntheticDelisted.ReportFile, SyntheticDelisted.ReasonsFile, SyntheticDelisted.MetaFile })
        {
            var text = File.ReadAllText(Path.Combine(again, file));
            Assert.All(new[] { Audit, Bankrupt, Early, WithMerge, Plain, "가짜" }, code => Assert.DoesNotContain(code, text, StringComparison.Ordinal));
        }

        Assert.Contains(SyntheticDelisted.Notice, File.ReadAllText(Path.Combine(again, SyntheticDelisted.ReportFile)), StringComparison.Ordinal);
        Assert.Contains("처음 보는 사유 글", File.ReadAllText(Path.Combine(again, SyntheticDelisted.ReasonsFile)), StringComparison.Ordinal);
    }

    [Fact]
    public void BadInputs_StopTheBuild_AndLeaveNothing()
    {
        Directory.CreateDirectory(_root);
        var output = Path.Combine(_root, "out");
        var noReason = Path.Combine(_root, "no-reason.xls");
        File.WriteAllBytes(noReason, KindHtml(KindRows, withReason: false));
        var oldFactors = Path.Combine(_root, "old.csv");
        File.WriteAllBytes(oldFactors, PriceAdjustmentFile.ToBytes(PriceAdjustmentFile.Read(market.Factors).Take(1)));

        Assert.Throws<InvalidDataException>(() => SyntheticDelisted.Build(market.Long, [noReason], market.Daily, market.Factors, output));
        Assert.Throws<InvalidDataException>(() => SyntheticDelisted.Build(market.Long, [market.Kind], market.Daily, oldFactors, output));
        Assert.Throws<InvalidDataException>(() => SyntheticDelisted.Build(market.Long, [market.Kind], market.Daily, market.Factors, Path.Combine(market.Long, "synthetic")));
        Assert.False(Directory.Exists(output));
        Assert.False(Directory.Exists(Path.Combine(market.Long, "synthetic")));
    }

    [Fact]
    public async Task TheGate_PassesOnListedSymbolsAlone_ButFailsWithTheSyntheticOnes_SoTheVerdictIsNoTrade()
    {
        var plain = await Gate("plain", null);
        var both = await Gate("both", market.Synthetic);

        Assert.True(plain.Passed, string.Join("; ", plain.Criteria.Select(c => $"{c.Key} {c.Value}")));
        Assert.Null(plain.Synthetic);
        var s = both.Synthetic!;
        Assert.Equal((true, false, false), (s.ListedOnlyPassed, s.Passed, both.Passed));
        Assert.Equal(LongHistoryGate.VerdictFail, both.Verdict);
        Assert.Equal(plain.Whole, both.Whole); // the first measurement is the same one
        Assert.Equal(plain.Criteria, both.Criteria);
        Assert.True(s.IntervalsOfSynthetic > 0);
        Assert.Equal(0, s.StuckSynthetic); // sold at half the price on the first day of 정리매매
        Assert.False(s.Criteria.Single(c => c.Key == "G2").Passed);
        Assert.Equal(s.Whole.MaxDrawdown - both.Whole!.MaxDrawdown, s.DrawdownDifference);
        Assert.Equal(["G1", "G2", "G3", "G4"], s.Criteria.Select(c => c.Key));
        Assert.Equal(plain.Criteria.Select(c => c.Threshold), s.Criteria.Select(c => c.Threshold));
        Assert.Equal("2026-12-20", both.CriteriaVersion);
        Assert.Equal((1, 2), (plain.GateReads, both.GateReads)); // other data: one more read, not two

        var text = await File.ReadAllTextAsync(Path.Combine(_root, "both", LongHistoryGate.ReportFile), Ct);
        Assert.Contains(SyntheticDelisted.Notice, text, StringComparison.Ordinal);
        Assert.Contains("| 만든 가상 종목 | 3 ", text, StringComparison.Ordinal);
        Assert.Contains("2000 1, 2001 2", text, StringComparison.Ordinal);
        Assert.Contains("(가상 종목을 더함)", text, StringComparison.Ordinal);
        Assert.Contains("no-trade", text, StringComparison.Ordinal);
        Assert.DoesNotContain(Audit, text, StringComparison.Ordinal);
        Assert.DoesNotContain(Audit, await File.ReadAllTextAsync(Path.Combine(_root, "both", LongHistoryGate.JsonFile), Ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ASyntheticHoldingThatNeverTradesAgain_IsWorthZeroFromTheDayAfterItsLastBar()
    {
        // The same templates without their 정리매매: the halt goes on to the delisting.
        var daily = Copy(market.Daily, Path.Combine(_root, "halted"));
        var store = new DailyBarStore(daily, DailyBarFile.SourceDataGoKr);
        foreach (var d in BDays.Where(d => d >= SellOffFrom && d < TemplateDelisted))
        {
            store.Write(d, store.TryRead(d)!.Bars.Where(b => b.Symbol is not (WithMerge or Plain)));
        }

        var folder = Path.Combine(_root, "halted-synthetic");
        SyntheticDelisted.Build(market.Long, [market.Kind], daily, market.Factors, folder);

        var s = (await Gate("halted-gate", folder)).Synthetic!;

        Assert.True(s.StuckSynthetic > 0);
        Assert.True(s.Whole.TotalReturn < s.WholeAtLastClose.TotalReturn);
        Assert.True(s.Whole.MaxDrawdown > s.WholeAtLastClose.MaxDrawdown);
        Assert.False(s.Passed);
    }

    [Fact]
    public async Task LeavingTheSyntheticFolderOutAfterItFailed_DoesNotBringThePassBack()
    {
        Assert.True((await Gate("passed-without", null)).Passed);
        await Gate("then-with", market.Synthetic);

        var without = await Gate("without-again", null);

        Assert.Equal((true, false, LongHistoryGate.VerdictFail), (without.AlreadyRead, without.Passed, without.Verdict));
        Assert.Equal(2, without.GateReads);
    }

    [Fact]
    public async Task WithoutSyntheticBars_TheReportHasNoTraceOfThem_AndTheSameGateWithThemWritesTheSameBytesTwice()
    {
        await Gate("plain", null);
        using (var json = JsonDocument.Parse(await File.ReadAllBytesAsync(Path.Combine(_root, "plain", LongHistoryGate.JsonFile), Ct)))
        {
            Assert.Equal(2, json.RootElement.GetProperty("version").GetInt32());
            Assert.False(json.RootElement.TryGetProperty("synthetic", out _));
        }

        Assert.DoesNotContain("가상", await File.ReadAllTextAsync(Path.Combine(_root, "plain", LongHistoryGate.ReportFile), Ct), StringComparison.Ordinal);
        Assert.DoesNotContain("+synthetic.", await File.ReadAllTextAsync(Ledger, Ct), StringComparison.Ordinal);

        // Repeat without --synthetic (AlreadyRead) and a fresh run on a second ledger write identical bytes.
        await Gate("plain-repeat", null);
        var ledger2 = Path.Combine(_root, "ledger-2.json");
        await LongHistoryGate.RunAsync(
            Candidate(), [], market.Long, TrialLedger.Open(ledger2), "search-1", Settings(), new AllDataSymbolsWatchlist(),
            Path.Combine(_root, "plain-again"), cancellationToken: Ct);
        await LongHistoryGate.RunAsync(
            Candidate(), [], market.Long, TrialLedger.Open(ledger2), "search-1", Settings(), new AllDataSymbolsWatchlist(),
            Path.Combine(_root, "plain-repeat-again"), cancellationToken: Ct);
        Assert.Equal(Hashes(Path.Combine(_root, "plain")), Hashes(Path.Combine(_root, "plain-again")));
        Assert.Equal(Hashes(Path.Combine(_root, "plain-repeat")), Hashes(Path.Combine(_root, "plain-repeat-again")));
        Assert.Equal(await File.ReadAllBytesAsync(Ledger, Ct), await File.ReadAllBytesAsync(ledger2, Ct));

        // Survivorship without synthetic bars is likewise unaffected and byte-identical across runs.
        await LongDailySurvivorship.RunAsync([Candidate()], market.Long, Settings(), new AllDataSymbolsWatchlist(), Path.Combine(_root, "surv-1"), Ct);
        await LongDailySurvivorship.RunAsync([Candidate()], market.Long, Settings(), new AllDataSymbolsWatchlist(), Path.Combine(_root, "surv-2"), Ct);
        Assert.Equal(Hashes(Path.Combine(_root, "surv-1")), Hashes(Path.Combine(_root, "surv-2")));
        Assert.DoesNotContain("가상", await File.ReadAllTextAsync(Path.Combine(_root, "surv-1", LongDailySurvivorship.ReportFile), Ct), StringComparison.Ordinal);

        // Pin the normalized outputs (dataVersion and line endings normalized so OS differences do not matter).
        var longVersion = LongDailyBuild.ReadMeta(market.Long).DataVersion;
        var combined = string.Join('\n',
            new[]
            {
                Path.Combine(_root, "plain", LongHistoryGate.JsonFile),
                Path.Combine(_root, "plain", LongHistoryGate.ReportFile),
                Path.Combine(_root, "plain-repeat", LongHistoryGate.JsonFile),
                Path.Combine(_root, "plain-repeat", LongHistoryGate.ReportFile),
                Ledger,
                Path.Combine(_root, "surv-1", LongDailySurvivorship.JsonFile),
                Path.Combine(_root, "surv-1", LongDailySurvivorship.ReportFile)
            }.Select(p => File.ReadAllText(p, Encoding.UTF8)
                .ReplaceLineEndings("\n")
                .Replace(longVersion, "<DATA_VERSION>", StringComparison.Ordinal)
                .Replace(longVersion[..12], "<DATA_VER12>", StringComparison.Ordinal)));
        Assert.Equal("1d5e43ebfd711498a4f3d870552cf23800f1529caed5ce75d308985395849f8f", Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(combined))));

        File.Delete(Ledger);
        await Gate("one", market.Synthetic);
        File.Delete(Ledger);
        await Gate("two", market.Synthetic);
        Assert.Equal(Hashes(Path.Combine(_root, "one")), Hashes(Path.Combine(_root, "two")));
    }

    [Fact]
    public async Task AFailureOnListedSymbols_StaysAFailure_WhateverTheSyntheticOnesDo()
    {
        // Only the synthetic symbols are watched: the first measurement buys nothing and fails.
        var report = await Gate("only-synthetic", market.Synthetic, watchlist: new FixedWatchlist([Audit, Bankrupt, Early]));

        Assert.False(report.Synthetic!.ListedOnlyPassed);
        Assert.False(report.Passed);
        Assert.Equal(LongHistoryGate.VerdictFail, report.Verdict);
    }

    private sealed class FixedWatchlist(IReadOnlyList<string> symbols) : IWatchlistSource
    {
        public WatchlistSelection GetWatchlist(DateOnly tradingDate, IReadOnlyList<string> symbolsWithData) =>
            new([.. symbols.Where(symbolsWithData.Contains)], "fixed");

        public string Describe() => "fixed";
    }

    [Fact]
    public async Task AWrongSyntheticFolder_StopsTheGate_BeforeTheLedgerIsWritten()
    {
        var changed = Copy(market.Synthetic, Path.Combine(_root, "changed"));
        File.Delete(Directory.EnumerateFiles(Path.Combine(changed, SyntheticDelisted.DailyFolder)).Order(StringComparer.Ordinal).First());
        var other = Copy(market.Synthetic, Path.Combine(_root, "other"));
        var metaPath = Path.Combine(other, SyntheticDelisted.MetaFile);
        await File.WriteAllTextAsync(metaPath, (await File.ReadAllTextAsync(metaPath, Ct)).Replace(market.Meta.LongDataVersion, new string('0', 64), StringComparison.Ordinal), Ct);

        await Assert.ThrowsAsync<InvalidDataException>(() => Gate("g1", changed));
        await Assert.ThrowsAsync<InvalidDataException>(() => Gate("g2", other));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Gate("g3", market.Daily)); // not a synthetic folder at all
        Assert.False(File.Exists(Ledger));
    }

    [Fact]
    public async Task SyntheticBarsAmongRealOnes_StopEveryReader()
    {
        var file = Directory.EnumerateFiles(Path.Combine(market.Synthetic, SyntheticDelisted.DailyFolder)).Order(StringComparer.Ordinal).Last();
        var name = Path.GetFileName(file);

        // In the long daily folder: as a day file (part A), marked as a Toss day, or as a folder.
        var asDay = Copy(market.Long, Path.Combine(_root, "as-day"));
        var target = Path.Combine(asDay, LongDailyBuild.DailyFolder, name);
        File.Copy(file, target, overwrite: true);
        Assert.Contains(SyntheticDelisted.Source, (await Assert.ThrowsAsync<InvalidDataException>(() => Gate("m1", null, asDay))).Message, StringComparison.Ordinal);
        await File.WriteAllTextAsync(target, (await File.ReadAllTextAsync(file, Ct)).Replace("source=synthetic", "source=toss-daily", StringComparison.Ordinal), Ct);
        await Assert.ThrowsAsync<InvalidDataException>(() => Gate("m2", null, asDay));
        var asFolder = Copy(market.Long, Path.Combine(_root, "as-folder"));
        Copy(Path.Combine(market.Synthetic, SyntheticDelisted.DailyFolder), Path.Combine(asFolder, SyntheticDelisted.DailyFolder));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Gate("m3", null, asFolder));

        // In part B, for the survivorship measurement.
        var partB = Copy(market.Long, Path.Combine(_root, "part-b"));
        var bDay = Path.Combine(partB, LongDailyBuild.DailyFolder, "2020-03-02.csv");
        await File.WriteAllTextAsync(bDay, (await File.ReadAllTextAsync(bDay, Ct)).Replace("source=data-go-kr", "source=synthetic", StringComparison.Ordinal), Ct);
        await Assert.ThrowsAsync<InvalidDataException>(() => LongDailySurvivorship.RunAsync(
            [Candidate()], partB, Settings(), new AllDataSymbolsWatchlist(), Path.Combine(_root, "survivorship"), Ct));

        // The synthetic folder itself given to the readers of real bars, the search's join among them.
        Assert.Throws<InvalidOperationException>(() => LongDailyBuild.ReadMeta(market.Synthetic));
        Assert.Throws<InvalidOperationException>(() => SearchDailyJoin.ReadMeta(market.Synthetic));
        Assert.Throws<InvalidOperationException>(() => SearchDailyJoin.Join(market.Synthetic, market.Daily, market.Factors, Path.Combine(_root, "joined")));

        // As data.go.kr's daily bars: the store the search and the server read them with refuses the source.
        var server = new DailyBarStore(Path.Combine(market.Synthetic, SyntheticDelisted.DailyFolder), DailyBarFile.SourceDataGoKr);
        Assert.Throws<FormatException>(() => server.TryRead(server.ListDates()[0]));
        Assert.Throws<FormatException>(() => SyntheticDelisted.Build(market.Long, [market.Kind], Path.GetDirectoryName(bDay)!, market.Factors, Path.Combine(_root, "from-synthetic")));

        // As the server's Toss daily file in a minute-bar folder.
        var tossDay = server.ListDates()[0];
        var minuteRoot = Path.Combine(_root, "minute-data");
        var tossTarget = DailyBarSources.TossPath(minuteRoot, tossDay);
        Directory.CreateDirectory(Path.GetDirectoryName(tossTarget)!);
        File.Copy(Path.Combine(market.Synthetic, SyntheticDelisted.DailyFolder, $"{tossDay:yyyy-MM-dd}.csv"), tossTarget);
        Assert.Throws<InvalidDataException>(() => new DailyBarSources(minuteRoot, null).Toss(tossDay));

        // In a search daily folder read by SearchDelistings.FromSearchFolder.
        var searchFolder = Path.Combine(_root, "search-synthetic");
        var searchDay = new DateOnly(2020, 1, 2);
        new DailyBarStore(Path.Combine(searchFolder, LongDailyBuild.DailyFolder), SyntheticDelisted.Source)
            .Write(searchDay, [Bar(Survivors[0], searchDay, 10_000m)]);
        var searchMeta = new SearchDailyMeta(
            SearchDailyJoin.FormatName, SearchDailyJoin.FormatVersion, searchDay, searchDay, searchDay, 1,
            [new SearchDailySegment(SearchDailyJoin.InputNow, DailyBarFile.SourceDataGoKr, searchDay, searchDay, 1)],
            0, 0, 0, null, searchDay, Survivors, null, "long-v", "data-v");
        await File.WriteAllTextAsync(
            Path.Combine(searchFolder, SearchDailyJoin.MetaFile),
            JsonSerializer.Serialize(searchMeta, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }),
            Ct);
        Assert.Throws<InvalidDataException>(() => SearchDelistings.FromSearchFolder(searchFolder));
    }

    [Fact]
    public async Task WhenNoSyntheticSymbolIsBought_BothMeasurementsMatch_AndTheReportWarns()
    {
        var report = await Gate("no-synthetic-buys", market.Synthetic, watchlist: new FixedWatchlist(Survivors));
        var s = report.Synthetic!;

        Assert.True(report.Passed);
        Assert.Equal(LongHistoryGate.VerdictPassWithBias, report.Verdict);
        Assert.Equal((true, true, 0, 0), (s.ListedOnlyPassed, s.Passed, s.IntervalsOfSynthetic, s.StuckSynthetic));
        Assert.Equal((0m, 0m, 0m, 0), (s.TotalDifference, s.AnnualizedDifference, s.DrawdownDifference, s.IntervalsDifference));
        Assert.Equal(report.Whole, s.Whole with { Source = report.Whole!.Source });
        Assert.Contains("후보가 가상 종목을 한 번도 사지 않았다", await File.ReadAllTextAsync(Path.Combine(_root, "no-synthetic-buys", LongHistoryGate.ReportFile), Ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task RepeatingTheSameSyntheticGate_UsesTheLedgersVerdict_WithoutReadingAgain()
    {
        var first = await Gate("syn-first", market.Synthetic);
        var second = await LongHistoryGate.RunAsync(
            Candidate(), [], market.Long, TrialLedger.Open(Ledger), "search-1", Settings(), new AllDataSymbolsWatchlist(),
            Path.Combine(_root, "syn-second"), (_, _) => throw new InvalidOperationException("must not read"), Ct, market.Synthetic);

        Assert.Equal((true, first.Passed, first.Verdict, first.GateReads), (second.AlreadyRead, second.Passed, second.Verdict, second.GateReads));
    }

    [Fact]
    public void ADelistingDuringTheYearEndClosureBetweenPartAAndPartB_BelongsToPartA_AndEndsOnItsLastDay()
    {
        var root = Path.Combine(_root, "year-end");
        var toss = Path.Combine(root, "toss");
        var partB = new DailyBarStore(Path.Combine(root, "part-b"), DailyBarFile.SourceDataGoKr);
        var aDays = Weekdays(new DateOnly(2009, 1, 2), new DateOnly(2009, 12, 30));
        var bDays = Weekdays(new DateOnly(2010, 1, 4), new DateOnly(2010, 2, 26));
        var all = aDays.Concat(bDays).ToList();
        for (var s = 0; s < Survivors.Length; s++)
        {
            var bars = all.Select((d, i) => Bar(Survivors[s], d, Math.Round(50_000m * (1 + 0.1m * s) * Rise(i), 0))).ToList();
            DailyHistoryFile.Write(Path.Combine(toss, "raw", Survivors[s] + ".csv"), Survivors[s], false, "toss-daily", bars);
            DailyHistoryFile.Write(Path.Combine(toss, "adjusted", Survivors[s] + ".csv"), Survivors[s], true, "toss-daily", bars);
            foreach (var bar in bars.Where(b => b.Date >= bDays[0]))
            {
                partB.Merge([bar]);
            }
        }

        var bundle = Path.Combine(root, "toss.tar.gz");
        DailyHistoryBundle.Pack(toss, Survivors, new HashSet<string>(), all[0], all[^1], "toss-daily", bundle);
        var longFolder = Path.Combine(root, "long");
        LongDailyBuild.Build(bundle, partB.RootDirectory, null, longFolder);

        var kind = Path.Combine(root, "kind.xls");
        const string yearEndCode = "199900";
        File.WriteAllBytes(kind, KindHtml(
        [
            (Plain, "가짜둘", "2020-12-31", "감사의견 거절"),
            (yearEndCode, "가짜연말", "2009-12-31", "최종부도")
        ]));

        var outFolder = Path.Combine(root, "synthetic");
        var meta = SyntheticDelisted.Build(longFolder, [kind], market.Daily, market.Factors, outFolder);

        Assert.Equal((1, 1), (meta.Symbols, meta.FailedAfterPartA)); // only Plain (2020) is after part A, not 2009-12-31
        var barsMade = SyntheticBars(outFolder, yearEndCode);
        Assert.Equal(new DateOnly(2009, 12, 30), barsMade[^1].Date);
        var loaded = SyntheticDelisted.Load(outFolder, LongDailyBuild.ReadMeta(longFolder));
        Assert.Equal(new DateOnly(2009, 12, 30), loaded.LastBars[yearEndCode]);
    }

    [Fact]
    public async Task EmptyKindListAndMissingSyntheticFolder_ReturnUsageError()
    {
        Directory.CreateDirectory(_root);
        var recipe = Path.Combine(_root, "recipe.json");
        await File.WriteAllTextAsync(recipe, Recipe, Ct);
        var output = new StringWriter();
        var error = new StringWriter();

        var emptyKind = await BacktestCommandLine.RunAsync(
            ["long-daily", "synthetic", "--long-daily", market.Long, "--kind-delisted", ",", "--datago-daily", market.Daily, "--datago-factors", market.Factors, "--out", Path.Combine(_root, "empty-kind")],
            output, error, cancellationToken: Ct);
        var missingSynthetic = await BacktestCommandLine.RunAsync(
            ["gate", "--recipe", recipe, "--long-daily", market.Long, "--synthetic", Path.Combine(_root, "missing"), "--ledger", Ledger, "--cash", "10000000", "--out", Path.Combine(_root, "missing-syn")],
            output, error, cancellationToken: Ct);

        Assert.Equal(BacktestCommandLine.ExitUsage, emptyKind);
        Assert.Equal(BacktestCommandLine.ExitUsage, missingSynthetic);
        Assert.Throws<InvalidDataException>(() => SyntheticDelisted.Build(market.Long, [], market.Daily, market.Factors, Path.Combine(_root, "empty-api")));
    }

    [Fact]
    public async Task TheCommands_PrintCountsOnly_AndTheGateSaysBothResults()
    {
        Directory.CreateDirectory(_root);
        var recipe = Path.Combine(_root, "recipe.json");
        await File.WriteAllTextAsync(recipe, Recipe, Ct);
        var output = new StringWriter();
        var error = new StringWriter();
        var folder = Path.Combine(_root, "cli");

        var made = await BacktestCommandLine.RunAsync(
            ["long-daily", "synthetic", "--long-daily", market.Long, "--kind-delisted", market.Kind, "--datago-daily", market.Daily, "--datago-factors", market.Factors, "--out", folder],
            output, error, cancellationToken: Ct);
        var gate = await BacktestCommandLine.RunAsync(
            ["gate", "--recipe", recipe, "--long-daily", market.Long, "--synthetic", folder, "--ledger", Ledger, "--cash", "10000000", "--out", Path.Combine(_root, "cli-gate")],
            output, error, cancellationToken: Ct);

        Assert.True((made, gate) == (0, 0), error.ToString());
        var text = output.ToString();
        Assert.Contains("만든 종목 3", text, StringComparison.Ordinal);
        Assert.Contains("둘 다 넘어야 합격", text, StringComparison.Ordinal);
        Assert.Contains(SyntheticDelisted.Notice, text, StringComparison.Ordinal);
        Assert.All(new[] { Audit, Bankrupt, WithMerge, "가짜" }, code => Assert.DoesNotContain(code, text, StringComparison.Ordinal));
    }
}
