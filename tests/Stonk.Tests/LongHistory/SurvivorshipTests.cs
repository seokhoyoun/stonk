using Stonk.Backtest;
using Stonk.Backtest.Cli;
using Stonk.Backtest.LongHistory;
using Stonk.Core.MarketData;
using Stonk.Core.Models;
using Stonk.Core.Rules;

namespace Stonk.Tests.LongHistory;

/// <summary>
/// The survivor-bias measurement on part B (docs/long-history.md 7.2) on a made-up market: three symbols listed today
/// that rise, and one delisted symbol, ranked first every day, that falls and stops trading mid-way (its last daily bar,
/// as if the last day of its liquidation trading). Every number is made up.
/// </summary>
public sealed class SurvivorshipTests : IDisposable
{
    private static readonly string[] Survivors = ["100010", "100020", "100030"];
    private const string Delisted = "199990";
    private static readonly DateOnly Boundary = new(2020, 1, 2);
    private static readonly DateOnly DelistedLastBar = new(2021, 6, 30);

    private const string MagicFormulaHolding = """
        {
          "kind": "stonk-recipe",
          "formatVersion": 3,
          "id": "test-survivorship-mf-0001",
          "createdAt": "2026-12-21T18:00:00+09:00",
          "validFrom": "2027-01-04",
          "validTo": "2027-03-31",
          "rule": {
            "type": "blocks",
            "holding": { "kind": "rebalance", "rebalance": "monthly", "numbers": { "decisionMinute": 30, "targetPositions": 2 } },
            "entry": [ { "block": "mf-rank", "numbers": { "topN": 5 } } ],
            "exit": { "numbers": { "stopLossPercent": 50.0, "exitRank": 10 } }
          },
          "evidence": { "note": "made up for a test" }
        }
        """;

    private const string SameDayRecipe = """
        {
          "kind": "stonk-recipe",
          "formatVersion": 3,
          "id": "test-survivorship-sameday-0001",
          "createdAt": "2026-12-21T18:00:00+09:00",
          "validFrom": "2027-01-04",
          "validTo": "2027-03-31",
          "rule": {
            "type": "blocks",
            "holding": { "kind": "same-day", "numbers": { "decisionMinute": 30, "targetPositions": 5 } },
            "entry": [ { "block": "daily-breakout", "numbers": { "lookbackDays": 20 } } ],
            "exit": { "numbers": { "stopLossPercent": 8.0, "exitByMinute": 300 } }
          },
          "evidence": { "note": "made up for a test" }
        }
        """;

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"stonk-survivorship-{Guid.NewGuid():N}");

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

    private static DailyBar Bar(string symbol, DateOnly date, decimal price) =>
        new(symbol, date, price, price, price, price, 1_000);

    /// <summary>Writes the Toss bundle (part A from 2019-10-01, survivors only) and data.go.kr's part B, then builds the folder.</summary>
    private string Build()
    {
        var days = Weekdays(new DateOnly(2019, 10, 1), new DateOnly(2022, 12, 30));
        var toss = Path.Combine(_root, "toss-history");
        var dataGo = new DailyBarStore(Path.Combine(_root, "datago"), DailyBarFile.SourceDataGoKr);
        var dataGoDays = new SortedDictionary<DateOnly, List<DailyBar>>();
        for (var s = 0; s < Survivors.Length; s++)
        {
            var bars = days.Select((d, i) => Bar(Survivors[s], d, Math.Round(10_000m * (1 + 0.1m * s) * (decimal)Math.Pow(1.001, i), 0))).ToList();
            DailyHistoryFile.Write(Path.Combine(toss, "raw", Survivors[s] + ".csv"), Survivors[s], false, "toss-daily", bars);
            DailyHistoryFile.Write(Path.Combine(toss, "adjusted", Survivors[s] + ".csv"), Survivors[s], true, "toss-daily", bars);
            foreach (var bar in bars.Where(b => b.Date >= Boundary))
            {
                (dataGoDays.TryGetValue(bar.Date, out var list) ? list : dataGoDays[bar.Date] = []).Add(bar);
            }
        }

        var delistedDays = days.Where(d => d >= Boundary && d <= DelistedLastBar).ToList();
        for (var i = 0; i < delistedDays.Count; i++)
        {
            dataGoDays[delistedDays[i]].Add(Bar(Delisted, delistedDays[i], Math.Round(20_000m * (decimal)Math.Pow(0.999, i), 0)));
        }

        foreach (var (date, bars) in dataGoDays)
        {
            dataGo.Write(date, bars);
        }

        var bundle = Path.Combine(_root, "toss.tar.gz");
        DailyHistoryBundle.Pack(toss, Survivors, new HashSet<string>(), days[0], days[^1], "toss-daily", bundle);
        var folder = Path.Combine(_root, "long");
        LongDailyBuild.Build(bundle, dataGo.RootDirectory, null, folder);
        return folder;
    }

    /// <summary>The magic-formula list of every day: the delisted company first (while it trades and after), then the three listed ones.</summary>
    private static RankedWatchlist Ranks(int topN = 2)
    {
        var day = new Dictionary<string, int>(StringComparer.Ordinal) { [Delisted] = 1, [Survivors[0]] = 2, [Survivors[1]] = 3, [Survivors[2]] = 4 };
        return new RankedWatchlist(
            Weekdays(Boundary, LongHistoryRules.LongDailyTo).ToDictionary(d => d, IReadOnlyDictionary<string, int> (_) => day),
            topN);
    }

    private static BacktestSettings Settings() => new()
    {
        InitialCash = 10_000_000m,
        Costs = new CostSettings { CommissionRate = 0.0005m, SellTaxRate = 0.0020m, Rounding = CostRounding.Ceiling },
        Fills = new FillSettings { SpreadTicks = 1, SlippageTicks = 0 },
        Risk = new RiskConfig { MaxDailyLoss = 1_000_000_000m, MaxSingleOrderAmount = 100_000_000m, MaxPositionWeightPercent = 0 }
    };

    private static GateCandidate Candidate(string label, string json)
    {
        var read = RecipeFile.Parse(json, acceptHoldingFormat: true);
        Assert.True(read.Recipe is not null, read.Problem);
        return new(label, read.Recipe!, label + "-sha");
    }

    [Fact]
    public void TheSurvivorsOnlyList_DropsTheDelistedCompany_AndMovesTheNextListedOneUp()
    {
        var survivors = Survivors.ToHashSet(StringComparer.Ordinal);
        var date = new DateOnly(2021, 3, 2);

        var selection = new SurvivorsOnlyWatchlist(Ranks(), survivors).GetWatchlist(date, [Delisted, .. Survivors]);
        var fixedList = new SurvivorsOnlyWatchlist(new FixedWatchlist([Delisted, Survivors[1]]), survivors).GetWatchlist(date, [Delisted, .. Survivors]);

        Assert.Equal([Survivors[0], Survivors[1]], selection.Symbols); // as many as the inner list watched
        Assert.Equal(new Dictionary<string, int> { [Survivors[0]] = 1, [Survivors[1]] = 2, [Survivors[2]] = 3 }, selection.Ranks);
        Assert.Equal(date, selection.FeedAsOf);
        Assert.Equal([Survivors[1]], fixedList.Symbols);
        Assert.Null(fixedList.Ranks);
    }

    [Fact]
    public async Task TheDelistedHolding_IsStuckAtItsLastClose_CountedWithAZeroWonCase_AndTheSurvivorsOnlyUniverseLooksBetter()
    {
        var folder = Build();
        var report = await LongDailySurvivorship.RunAsync(
            [Candidate("mf", MagicFormulaHolding), Candidate("same-day", SameDayRecipe)], folder, Settings(), Ranks(), Path.Combine(_root, "out"), Ct);

        Assert.Equal(Boundary, report.From);
        Assert.Equal(LongHistoryRules.LongDailyTo, report.To);
        var delistedDays = Weekdays(Boundary, DelistedLastBar).Count;
        Assert.Equal(delistedDays, report.MissingSymbolDays);
        Assert.Equal((delistedDays + (Survivors.Length * report.TradingDays)), report.SymbolDays);
        Assert.Equal((1, 1), (report.SymbolsNotListed, report.SymbolsNotListedEndingEarly));

        var mf = report.Recipes[0];
        Assert.Null(mf.NotApplicable);
        var all = mf.AllSymbols!;
        var only = mf.SurvivorsOnly!;

        // (가) buys the delisted company first: it cannot be sold after its last bar and sits at its last close.
        var stuck = Assert.Single(all.Stuck);
        Assert.Equal((Delisted, true, DelistedLastBar), (stuck.Symbol, stuck.Delisted, stuck.LastBar));
        Assert.True(stuck.ValueShare > 0m);
        Assert.True(all.ZeroTotalReturn < all.TotalReturn);
        Assert.True(all.ZeroMaxDrawdown >= all.MaxDrawdown);

        // (나) never sees it: the next listed company takes its place, and the result looks better.
        Assert.Empty(only.Stuck);
        Assert.Equal(only.TotalReturn, only.ZeroTotalReturn);
        Assert.True(only.TotalReturn > all.TotalReturn, $"{only.TotalReturn} vs {all.TotalReturn}");
        Assert.True(mf.AnnualizedDifference > 0m);
        Assert.True(mf.ZeroAnnualizedDifference > mf.AnnualizedDifference);
        Assert.True(all.HoldingIntervals >= 2 && only.HoldingIntervals >= 2);
        Assert.True(all.BuyFills > 0 && only.BuyFills > 0);
        Assert.Equal((report.TradingDays, report.TradingDays), (all.DaysWithFeedRanks, only.DaysWithFeedRanks));

        Assert.NotNull(report.Recipes[1].NotApplicable); // a same-day recipe reads minute bars

        var text = File.ReadAllText(Path.Combine(_root, "out", LongDailySurvivorship.ReportFile));
        Assert.Contains("생존 편향 어림", text, StringComparison.Ordinal);
        Assert.Contains($"| {Delisted} | 상장폐지 |", text, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(_root, "out", LongDailySurvivorship.JsonFile)));
    }

    [Fact]
    public async Task TheSameInputs_WriteTheSameBytes()
    {
        var folder = Build();
        await LongDailySurvivorship.RunAsync([Candidate("mf", MagicFormulaHolding)], folder, Settings(), Ranks(), Path.Combine(_root, "a"), Ct);
        await LongDailySurvivorship.RunAsync([Candidate("mf", MagicFormulaHolding)], folder, Settings(), Ranks(), Path.Combine(_root, "b"), Ct);

        foreach (var file in new[] { LongDailySurvivorship.ReportFile, LongDailySurvivorship.JsonFile })
        {
            Assert.Equal(File.ReadAllBytes(Path.Combine(_root, "a", file)), File.ReadAllBytes(Path.Combine(_root, "b", file)));
        }
    }

    [Fact]
    public async Task TheCommand_NeedsARecipe_AndALongDailyFolder()
    {
        var output = new StringWriter();
        var error = new StringWriter();

        var noRecipe = await BacktestCommandLine.RunAsync(["long-daily", "survivorship", "--long-daily", _root, "--cash", "1000000", "--out", _root], output, error, cancellationToken: Ct);
        var noFolder = await BacktestCommandLine.RunAsync(
            ["long-daily", "survivorship", "--long-daily", Path.Combine(_root, "none"), "--recipe", "x.json", "--cash", "1000000", "--out", _root], output, error, cancellationToken: Ct);

        Assert.Equal(BacktestCommandLine.ExitUsage, noRecipe);
        Assert.Equal(BacktestCommandLine.ExitUsage, noFolder);
    }
}
