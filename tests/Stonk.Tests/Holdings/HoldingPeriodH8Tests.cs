using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Stonk.Backtest;
using Stonk.Backtest.Data;
using Stonk.Core.Feeds;
using Stonk.Core.MarketData;
using Stonk.Core.Models;
using Stonk.Core.Rules;
using Stonk.Core.Strategies;
using Stonk.Core.Trading;
using Stonk.Tests.TestDoubles;
using Stonk.Worker;
using Stonk.Worker.MarketData;
using Stonk.Worker.Orders;
using Stonk.Worker.Recipes;
using Stonk.Worker.Services;
using Stonk.Worker.Virtual;

namespace Stonk.Tests.Holdings;

/// <summary>
/// docs/holding-period.md H8: the server reads recipe format 3 and runs it in DryRun's virtual fills. The same multi-day
/// recipe gives the same orders and fills in the backtest and in the live loop over several days (with restarts and day
/// changes); the flatten sells only same-day holdings; held symbols are asked when they leave the list; a changed recipe
/// lets the old rule retire; <c>positions close-all</c> sells everything. Every price here is made up.
/// </summary>
public sealed partial class HoldingPeriodH8Tests : IDisposable
{
    private const string A = "005930";
    private const string B = "000660";
    private const string C = "035420";

    private static readonly DateOnly[] Days = [new(2027, 1, 4), new(2027, 1, 5), new(2027, 1, 6), new(2027, 1, 7)];

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"stonk-h8-{Guid.NewGuid():N}");

    public HoldingPeriodH8Tests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string MarketDataFolder => Path.Combine(_root, "market-data");

    private string KeepFolder => Path.Combine(_root, "recipes-kept");

    /// <summary>A days-held recipe on daily breakouts: buys a newly true breakout at 09:32, sells two trading days later at 09:30.</summary>
    internal static string SwingJson(string id = "test-swing-1", int maxHoldDays = 2, string extraExit = "", string extraHolding = "") => $$"""
        {
          "kind": "stonk-recipe",
          "formatVersion": 3,
          "id": "{{id}}",
          "createdAt": "2026-12-20T18:00:00+09:00",
          "validFrom": "2027-01-04",
          "validTo": "2027-03-31",
          "rule": {
            "type": "blocks",
            "holding": { "kind": "days", "numbers": { "maxHoldDays": {{maxHoldDays}}, "decisionMinute": 30, "targetPositions": 2{{extraHolding}} } },
            "entry": [ { "block": "daily-breakout", "numbers": { "lookbackDays": 20 } } ],
            "exit": { "numbers": { "stopLossPercent": 8.0{{extraExit}} } }
          },
          "evidence": { "note": "EXAMPLE ONLY. made-up numbers." }
        }
        """;

    /// <summary>A recipe that holds what it buys with no exit at all (open).</summary>
    internal static string HoldJson(string id = "test-hold-1") => $$"""
        {
          "kind": "stonk-recipe",
          "formatVersion": 3,
          "id": "{{id}}",
          "createdAt": "2026-12-20T18:00:00+09:00",
          "validFrom": "2027-01-04",
          "validTo": "2027-03-31",
          "rule": {
            "type": "blocks",
            "holding": { "kind": "open", "numbers": { "decisionMinute": 30, "targetPositions": 2 } },
            "entry": [ { "block": "daily-breakout", "numbers": { "lookbackDays": 20 } } ]
          }
        }
        """;

    // ---- made-up market ----

    /// <summary>Flat at 10,000 since October; A closes 10,600 on the last day of 2026 (a breakout seen on Jan 4).</summary>
    private void WriteHistory()
    {
        var store = new MarketDataStorage(Options.Create(new MarketDataOptions { DataDirectory = MarketDataFolder })).DailyStore;
        for (var day = new DateOnly(2026, 10, 1); day <= new DateOnly(2026, 12, 31); day = day.AddDays(1))
        {
            if (day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
            {
                continue;
            }

            var d = day;
            store.Write(d, new[] { A, B, C }.Select(s =>
            {
                var close = s == A && d == new DateOnly(2026, 12, 31) ? 10_600m : 10_000m;
                return new DailyBar(s, d, close, close, close, close, 100_000);
            }));
        }
    }

    /// <summary>The server's daily bar of a day, made from its minute bars (what the evening fetch would find).</summary>
    private void WriteDailyBars(DateOnly day, Dictionary<string, List<MinuteBar>> bars)
    {
        var store = new MarketDataStorage(Options.Create(new MarketDataOptions { DataDirectory = MarketDataFolder })).DailyStore;
        store.Write(day, bars.Select(p => new DailyBar(
            p.Key, day, p.Value[0].Open, p.Value.Max(b => b.High), p.Value.Min(b => b.Low), p.Value[^1].Close, p.Value.Sum(b => b.Volume))));
    }

    /// <summary>
    /// The minute bars of a day: flat at 10,000 with a small wave, except that B climbs on Jan 4 (a breakout seen on
    /// Jan 5) and A drifts up a little each day it is held.
    /// </summary>
    private static Dictionary<string, List<MinuteBar>> MinuteBars(DateOnly day)
    {
        List<MinuteBar> Make(string symbol, Func<int, decimal> price)
        {
            var list = new List<MinuteBar>(390);
            for (var i = 0; i < 390; i++)
            {
                var open = price(i);
                var close = price(i + 1);
                list.Add(new MinuteBar(symbol, day, new TimeOnly(9, 0).AddMinutes(i), open, Math.Max(open, close) + 10m, Math.Min(open, close) - 10m, close, 5_000));
            }

            return list;
        }

        decimal Wave(int i, int phase) => 10_000m + 10m * (decimal)Math.Round(3 * Math.Sin((i + phase) / 20.0));
        var dayIndex = Array.IndexOf(Days, day);
        return new Dictionary<string, List<MinuteBar>>
        {
            [A] = Make(A, i => 10_600m + dayIndex * 50m + 10m * (decimal)Math.Round(3 * Math.Sin(i / 15.0))),
            [B] = Make(B, i => dayIndex == 0 ? 10_000m + i * 2m - i * 2m % 10m : 10_800m + Wave(i, 5) - 10_000m),
            [C] = Make(C, i => Wave(i, 11) - 50m) // always under its old highs: never a breakout
        };
    }

    /// <summary>The watch list of each day: A leaves after the first day, B after the third (6.4: held symbols are still asked).</summary>
    private static string[] WatchOn(DateOnly day) => Array.IndexOf(Days, day) switch
    {
        0 => [A, B, C],
        1 or 2 => [B, C],
        _ => [C]
    };

    private sealed class ByDayWatchlist : IWatchlistSource
    {
        public WatchlistSelection GetWatchlist(DateOnly tradingDate, IReadOnlyList<string> symbolsWithData) => new(WatchOn(tradingDate), "by-day");

        public string Describe() => "by day";
    }

    // ---- the live loop over days ----

    private sealed class Loop : IDisposable
    {
        public required TradingHostedService Service { get; init; }

        public required OrderPathKit Orders { get; init; }

        public required FakeBarClient Bars { get; init; }

        public required WorkerOptions Worker { get; init; }

        public required RecipeStrategy Rule { get; init; }

        public void Dispose() => Orders.Dispose();
    }

    private Loop NewLoop(FakeTimeProvider time, string recipePath, LogCollector logs, OrderSubmissionGate? gate = null, decimal cash = 10_000_000m, CloseAllRequest? closeAll = null, RiskConfig? risk = null)
    {
        gate ??= OrderSubmissionGate.DryRun;
        risk ??= new RiskConfig();
        var calendar = new FakeCalendar();
        var orders = new OrderPathKit(time, gate, risk, calendar: calendar, folder: Path.Combine(_root, "orders"),
            virtualTrading: new VirtualTradingOptions { InitialCash = cash, RecordsDirectory = Path.Combine(_root, "virtual") });
        var useLog = new LateUseLog { Target = orders.Virtual };
        var rule = new RecipeStrategy(
            Options.Create(new RecipeOptions { FilePath = recipePath, KeepDirectory = KeepFolder }),
            gate,
            Options.Create(risk),
            logs.For<RecipeStrategy>(),
            useLog);
        var bars = new FakeBarClient(time) { VisibleAfter = TimeSpan.FromSeconds(1) };
        var feedOptions = new MagicFormulaFeedOptions { Enabled = false };
        var worker = new WorkerOptions { WatchSymbols = [] };
        var marketData = Options.Create(new MarketDataOptions { DataDirectory = MarketDataFolder, DailyBarsEnabled = true });
        var service = new TradingHostedService(
            brokerClient: orders.GatedBroker,
            barClient: bars,
            calendar: calendar,
            brokerInfo: new FakeBrokerInfo(),
            orderGate: orders.Gate,
            strategy: rule,
            riskGuard: orders.RiskGuard,
            tradeJournal: orders.Journal,
            executor: orders.Executor,
            orderMonitor: orders.Monitor,
            flattener: orders.Flattener,
            ledger: orders.Ledger,
            feedProvider: new JsonMagicFormulaFeedProvider(Options.Create(feedOptions), new CapturingLogger<JsonMagicFormulaFeedProvider>(), time),
            riskConfig: Options.Create(risk),
            workerOptions: Options.Create(worker),
            feedOptions: Options.Create(feedOptions),
            timeProvider: time,
            logger: orders.Logs.For<TradingHostedService>(),
            virtualAccount: orders.Virtual,
            dailyHistory: new LiveDailyBarHistory(marketData, new MarketDataStorage(marketData)),
            closeAll: closeAll);
        return new Loop { Service = service, Orders = orders, Bars = bars, Worker = worker, Rule = rule };
    }

    private sealed class LateUseLog : IRecipeUseLog
    {
        public IRecipeUseLog? Target { get; set; }

        public bool RecipeInUse(DateOnly marketDate, Recipe recipe, TimeOnly barTime) => Target?.RecipeInUse(marketDate, recipe, barTime) ?? false;
    }

    /// <summary>Gives the loop the day's bars and list, and runs it every 5 seconds from the time set until <paramref name="until"/>.</summary>
    private static async Task RunAsync(Loop loop, FakeTimeProvider time, DateOnly day, Dictionary<string, List<MinuteBar>> bars, TimeOnly until)
    {
        loop.Orders.Ledger.OpenDay(day);
        loop.Worker.WatchSymbols.Clear();
        loop.Worker.WatchSymbols.AddRange(WatchOn(day));
        loop.Bars.Today.Clear();
        foreach (var (symbol, list) in bars)
        {
            loop.Bars.Today[symbol] = list;
        }

        var end = new DateTimeOffset(day.ToDateTime(until), TimeSpan.FromHours(9));
        while (time.GetUtcNow() <= end)
        {
            await loop.Service.RunMarketCycleAsync(Ct);
            time.Advance(TimeSpan.FromSeconds(5));
        }
    }

    private string WriteRecipe(string json, string name = "recipe.json")
    {
        var path = Path.Combine(_root, name);
        File.WriteAllText(path, json);
        return path;
    }

    // ---- the tests ----

    [Theory]
    [InlineData("none")]
    [InlineData("mid-day")]
    [InlineData("day-change")]
    public async Task AMultiDayRecipe_GivesTheSameOrdersAndFills_InTheBacktestAndInVirtualFills_OverDays(string restart)
    {
        WriteHistory();
        var recipePath = WriteRecipe(SwingJson());
        var recipe = RecipeFile.Read(recipePath, acceptHoldingFormat: true).Recipe!;
        const decimal cash = 10_000_000m;

        // The live loop, day after day: the evening's daily bars are written after each day, as the server's fetch does.
        var time = FakeTimeProvider.FromKst(2027, 1, 4, 9, 0);
        var logs = new LogCollector();
        var loop = NewLoop(time, recipePath, logs, cash: cash);
        var signals = new List<TradeSignal>();
        var results = new List<VirtualDayResult>();
        var allBars = new Dictionary<DateOnly, Dictionary<string, List<MinuteBar>>>();
        try
        {
            foreach (var day in Days)
            {
                var bars = MinuteBars(day);
                allBars[day] = bars;
                time.SetKst(day.Year, day.Month, day.Day, 9, 0);
                if (restart == "day-change" && day == Days[2])
                {
                    signals.AddRange(loop.Orders.Journal.Signals);
                    loop.Dispose();
                    loop = NewLoop(time, recipePath, logs, cash: cash);
                }

                if (restart == "mid-day" && day == Days[1])
                {
                    await RunAsync(loop, time, day, bars, new TimeOnly(11, 0, 30));
                    signals.AddRange(loop.Orders.Journal.Signals);
                    loop.Dispose();
                    loop = NewLoop(time, recipePath, logs, cash: cash);
                }

                await RunAsync(loop, time, day, bars, new TimeOnly(15, 30, 30));
                time.SetKst(day.Year, day.Month, day.Day, 15, 45);
                results.Add(loop.Orders.Virtual!.CloseDayIfOver()!);
                WriteDailyBars(day, bars);
            }

            signals.AddRange(loop.Orders.Journal.Signals);
            Assert.Empty(loop.Orders.Broker.Orders); // nothing real
        }
        finally
        {
            loop.Dispose();
        }

        // The backtest of the same days, with the same daily bars and lists.
        var data = new InMemoryMinuteBarSource();
        foreach (var (day, bars) in allBars)
        {
            foreach (var (symbol, list) in bars)
            {
                data.Add(symbol, day, list);
            }
        }

        var store = new MarketDataStorage(Options.Create(new MarketDataOptions { DataDirectory = MarketDataFolder })).DailyStore;
        var settings = new BacktestSettings { InitialCash = cash, FlattenAt = new TimeOnly(15, 15), From = Days[0], To = Days[^1] };
        var backtest = await new BacktestEngine(data, new ByDayWatchlist(), settings, DailyBarHistory.FromStore(store))
            .RunAsync(recipe.CreateRule(RuleSettings.FromRisk(new RiskConfig())), Ct);

        // A bought on Jan 4, B on Jan 5; each sold two trading days later at the decision bar, also after leaving the list.
        var expectedOrders = backtest.Signals.Select(s => (s.Symbol, s.Side, s.Quantity, s.Date.ToDateTime(s.Time))).ToList();
        var actualOrders = signals.Select(s => (s.Symbol, s.Side, s.Quantity, s.GeneratedAt.ToOffset(TimeSpan.FromHours(9)).DateTime)).ToList();
        Assert.Equal(
            [(A, OrderSide.Buy, Days[0]), (B, OrderSide.Buy, Days[1]), (A, OrderSide.Sell, Days[2]), (B, OrderSide.Sell, Days[3])],
            expectedOrders.Select(o => (o.Symbol, o.Side, DateOnly.FromDateTime(o.Item4))).ToArray());
        Assert.Equal(expectedOrders, actualOrders);

        // The same fills, to the won, day by day.
        var expectedFills = backtest.Fills
            .Select(f => (f.Date, f.Symbol, f.Side, f.Time, f.SignalTime, f.Quantity, f.Price, f.Commission, f.Tax, f.CashAfter)).ToList();
        var actualFills = results
            .SelectMany(r => r.Fills.Select(f => (r.Date, f.Symbol, f.Side, f.Time, f.SignalTime, f.Quantity, f.Price, f.Commission, f.Tax, f.CashAfter)))
            .ToList();
        Assert.Equal(expectedFills, actualFills);
        Assert.Equal(4, actualFills.Select(f => (f.Symbol, f.Side)).Distinct().Count()); // a buy may fill over more than one bar

        // Held over night: A after Jan 4 and 5, B after Jan 5 and 6; the flatten sold neither.
        Assert.Equal([A], results[0].PositionsLeft.Select(p => p.Symbol));
        Assert.Equal([A, B], results[1].PositionsLeft.Select(p => p.Symbol).Order(StringComparer.Ordinal).Reverse());
        Assert.Equal([B], results[2].PositionsLeft.Select(p => p.Symbol));
        Assert.Empty(results[3].PositionsLeft);
        Assert.All(results, r => Assert.DoesNotContain(r.Fills, f => f.Kind == Stonk.Core.Trading.Simulation.SimulatedFillKind.FlattenAtLastClose));
        Assert.Equal(backtest.Days[^1].EndCash, results[^1].EndCash);

        // Every day's result names the recipe, and the order records keep the buys' holding style.
        Assert.All(results.Where(r => r.Fills.Count > 0), r => Assert.Contains(r.Recipes!, u => u.Sha256 == recipe.Sha256));
        Assert.Contains(logs.Entries, e => e.Message.StartsWith("Recipe in use: id=test-swing-1, rule=blocks, holding=days", StringComparison.Ordinal));
        Assert.DoesNotContain(logs.Entries, e => e.Level >= LogLevel.Error);
        Assert.True(File.Exists(Path.Combine(KeepFolder, recipe.Sha256 + ".json")));
    }

    [Fact]
    public async Task ASameDayRecipe_WritesTheSameFilesAsBefore_NoHoldingOrRecipeFieldAnywhere()
    {
        WriteHistory();
        var recipePath = WriteRecipe("""
            {
              "kind": "stonk-recipe",
              "formatVersion": 1,
              "id": "test-orb-1",
              "createdAt": "2026-12-20T18:00:00+09:00",
              "validFrom": "2027-01-04",
              "validTo": "2027-01-31",
              "rule": { "type": "opening-range-breakout", "numbers": { "rangeMinutes": 15, "takeProfitPercent": 1.5, "stopLossPercent": 1.0, "exitByMinute": 300 } }
            }
            """);
        var time = FakeTimeProvider.FromKst(2027, 1, 4, 9, 0);
        var logs = new LogCollector();
        using (var loop = NewLoop(time, recipePath, logs))
        {
            await RunAsync(loop, time, Days[0], MinuteBars(Days[0]), new TimeOnly(15, 30, 30));
            time.SetKst(2027, 1, 4, 15, 45);
            var result = loop.Orders.Virtual!.CloseDayIfOver()!;

            Assert.NotEmpty(result.Fills);
            Assert.Empty(result.PositionsLeft);
            Assert.All(loop.Orders.Ledger.Orders, o => Assert.Equal(HoldingStyle.SameDay, o.Holding));
            Assert.Null(loop.Rule.Retiring);
        }

        // Every file the day wrote reads as before H8: the new fields are left out when they hold their defaults.
        var written = Directory.GetFiles(Path.Combine(_root, "orders"), "*", SearchOption.AllDirectories)
            .Concat(Directory.GetFiles(Path.Combine(_root, "virtual"), "*", SearchOption.AllDirectories))
            .ToList();
        Assert.NotEmpty(written);
        Assert.All(written, file =>
        {
            var text = File.ReadAllText(file);
            Assert.DoesNotContain("\"recipe\":", text, StringComparison.Ordinal);
            Assert.DoesNotContain("\"holding\":", text, StringComparison.Ordinal);
        });
        Assert.False(Directory.Exists(KeepFolder)); // no copy is kept of a same-day recipe
    }

    [Fact]
    public async Task TheFlatten_SellsOnlySameDayHoldings_AndClosingTheDaySellsNoMultiDayHoldingAtItsLastClose()
    {
        WriteHistory();
        var recipePath = WriteRecipe(SwingJson());
        var time = FakeTimeProvider.FromKst(2027, 1, 4, 9, 0);
        var logs = new LogCollector();
        using var loop = NewLoop(time, recipePath, logs);
        await RunAsync(loop, time, Days[0], MinuteBars(Days[0]), new TimeOnly(15, 30, 30));

        // The virtual account holds A of the days style (tagged with the recipe) after the flatten time.
        var holding = Assert.Single(loop.Orders.Virtual!.Holdings);
        Assert.Equal((A, HoldingStyle.Days), (holding.Symbol, holding.Style));
        Assert.NotNull(holding.Recipe);
        Assert.DoesNotContain(loop.Orders.Ledger.Orders, o => o.Purpose == OrderPurpose.Flatten);

        time.SetKst(2027, 1, 4, 15, 45);
        var result = loop.Orders.Virtual.CloseDayIfOver()!;
        Assert.Equal([A], result.PositionsLeft.Select(p => p.Symbol));
        Assert.Contains(loop.Orders.Logs.Entries, e => e.Message.StartsWith("[VIRTUAL] Holding overnight: 1 position(s)", StringComparison.Ordinal));

        // The order records keep the buy intent's style (DryRun: not sent, so no real position).
        var intent = Assert.Single(loop.Orders.Ledger.Orders, o => o.Side == OrderSide.Buy);
        Assert.Equal(HoldingStyle.Days, intent.Holding);
        Assert.Empty(loop.Orders.Ledger.Positions);

        // The next morning it is carried as a multi-day holding, not as a leftover to flatten.
        time.SetKst(2027, 1, 5, 9, 0);
        loop.Orders.Virtual.OpenDay(Days[1]);
        Assert.Contains(loop.Orders.Logs.Entries, e => e.Message.StartsWith("[VIRTUAL] Multi-day virtual holdings carried into 2027-01-05", StringComparison.Ordinal));
        Assert.DoesNotContain(loop.Orders.Logs.Entries, e => e.Message.Contains("Today's flatten sells them", StringComparison.Ordinal));
    }

    [Fact]
    public async Task PositionsCloseAll_SellsTheMultiDayHoldings_OnTheOrderRoad_ThenTheRuleIsAskedAgain()
    {
        WriteHistory();
        var recipePath = WriteRecipe(HoldJson());
        var time = FakeTimeProvider.FromKst(2027, 1, 4, 9, 0);
        var logs = new LogCollector();
        var requestFile = Path.Combine(_root, "commands", "close-all.json");
        var closeAll = new CloseAllRequest(Options.Create(new WorkerOptions { CloseAllRequestFile = requestFile }), time, logs.For<CloseAllRequest>());
        using var loop = NewLoop(time, recipePath, logs, closeAll: closeAll);
        await RunAsync(loop, time, Days[0], MinuteBars(Days[0]), new TimeOnly(11, 0));
        Assert.Equal([A], loop.Orders.Virtual!.Positions.Select(p => p.Symbol));

        // The command only writes the request; the running loop sells, virtually, and then removes it.
        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection()
            .AddSingleton<TimeProvider>(time)
            .AddSingleton(Options.Create(new WorkerOptions { CloseAllRequestFile = requestFile }))
            .BuildServiceProvider();
        var output = new StringWriter();
        Assert.Equal(PositionsCommand.ExitOk, PositionsCommand.Run(["close-all"], output, new StringWriter(), services));
        Assert.True(File.Exists(requestFile));
        Assert.Empty(loop.Orders.Broker.Orders);

        await RunAsync(loop, time, Days[0], MinuteBars(Days[0]), new TimeOnly(11, 5));
        Assert.Empty(loop.Orders.Virtual.Positions);
        Assert.False(File.Exists(requestFile));
        var sale = Assert.Single(loop.Orders.Ledger.Orders, o => o.Purpose == OrderPurpose.Flatten);
        Assert.Equal((A, OrderSide.Sell), (sale.Symbol, sale.Side));
        Assert.StartsWith("Close all (positions close-all, virtual)", sale.Reason, StringComparison.Ordinal);
        Assert.Contains(logs.Entries, e => e.Message.StartsWith("positions close-all is done", StringComparison.Ordinal));
        Assert.Empty(loop.Orders.Broker.Orders); // nothing real

        // --cancel removes a request; with none there it says so.
        CloseAllRequest.Write(requestFile, time.GetUtcNow());
        Assert.Equal(PositionsCommand.ExitOk, PositionsCommand.Run(["close-all", "--cancel"], new StringWriter(), new StringWriter(), services));
        Assert.False(File.Exists(requestFile));
        Assert.Equal(PositionsCommand.ExitUsage, PositionsCommand.Run(["sell-all"], new StringWriter(), new StringWriter(), services));
    }

    [Fact]
    public async Task ANewRecipe_TakesOverAtOnce_AndTheOldRuleRetires_SellingOnlyByItsOwnExits()
    {
        WriteHistory();
        var recipePath = WriteRecipe(SwingJson());
        var first = RecipeFile.Read(recipePath, acceptHoldingFormat: true).Recipe!;
        var time = FakeTimeProvider.FromKst(2027, 1, 4, 9, 0);
        var logs = new LogCollector();
        var loop = NewLoop(time, recipePath, logs);
        try
        {
            var day0 = MinuteBars(Days[0]);
            await RunAsync(loop, time, Days[0], day0, new TimeOnly(15, 30, 30));
            time.SetKst(2027, 1, 4, 15, 45);
            loop.Orders.Virtual!.CloseDayIfOver();
            WriteDailyBars(Days[0], day0);

            // Over night the file changes to a recipe that never sells (open). A, bought by the first, stays its own.
            File.WriteAllText(recipePath, HoldJson("test-hold-2"));
            var second = RecipeFile.Read(recipePath, acceptHoldingFormat: true).Recipe!;
            time.SetKst(2027, 1, 5, 9, 0);
            var day1 = MinuteBars(Days[1]);
            await RunAsync(loop, time, Days[1], day1, new TimeOnly(15, 30, 30));
            Assert.Equal(second.Sha256, loop.Rule.Active!.Sha256);
            Assert.Equal(first.Sha256, loop.Rule.Retiring!.Sha256);
            time.SetKst(2027, 1, 5, 15, 45);
            loop.Orders.Virtual.CloseDayIfOver();
            WriteDailyBars(Days[1], day1);

            // The new rule bought B (its own breakout) and tagged it; A is still the first rule's.
            var holdings = loop.Orders.Virtual.Holdings.ToDictionary(h => h.Symbol);
            Assert.Equal(first.Sha256, holdings[A].Recipe);
            Assert.Equal(second.Sha256, holdings[B].Recipe);
            Assert.Equal(HoldingStyle.Open, holdings[B].Style);

            // A third recipe waits: one rule retires at a time.
            File.WriteAllText(recipePath, SwingJson("test-swing-3", maxHoldDays: 5));
            time.SetKst(2027, 1, 6, 9, 0);
            var day2 = MinuteBars(Days[2]);
            await RunAsync(loop, time, Days[2], day2, new TimeOnly(9, 31, 30));

            // The first rule sold A by its own exit (held two days) at the decision bar; the second still holds B.
            Assert.Contains(loop.Orders.Journal.Signals, s => s is { Symbol: A, Side: OrderSide.Sell });
            Assert.DoesNotContain(loop.Orders.Journal.Signals, s => s is { Symbol: B, Side: OrderSide.Sell });
            await RunAsync(loop, time, Days[2], day2, new TimeOnly(9, 40));

            // Once the first rule holds nothing it is done; the waiting recipe takes over and the second retires with B.
            Assert.Equal("test-swing-3", loop.Rule.Active!.Id);
            Assert.Equal(second.Sha256, loop.Rule.Retiring!.Sha256);
            Assert.Contains(logs.Entries, e => e.Message.Contains("the new recipe waits until the retiring rule", StringComparison.Ordinal));

            // A restart finds the retiring rule from the kept copy (6.2, 7): B is still not sold (open, no exit) and
            // nothing logs an orphan.
            loop.Dispose();
            loop = NewLoop(time, recipePath, logs);
            await RunAsync(loop, time, Days[2], day2, new TimeOnly(10, 0));
            Assert.Equal(second.Sha256, loop.Rule.Retiring!.Sha256);
            Assert.DoesNotContain(logs.Entries, e => e.Level >= LogLevel.Error);
            Assert.Contains(B, loop.Orders.Virtual!.Positions.Select(p => p.Symbol));
        }
        finally
        {
            loop.Dispose();
        }
    }

    [Fact]
    public async Task AHoldingWhoseRuleCannotBeFound_IsSoldByNoRule_AndSaysSo()
    {
        WriteHistory();
        var recipePath = WriteRecipe(SwingJson());
        var time = FakeTimeProvider.FromKst(2027, 1, 4, 9, 0);
        var logs = new LogCollector();
        var loop = NewLoop(time, recipePath, logs);
        try
        {
            var day0 = MinuteBars(Days[0]);
            await RunAsync(loop, time, Days[0], day0, new TimeOnly(15, 30, 30));
            time.SetKst(2027, 1, 4, 15, 45);
            loop.Orders.Virtual!.CloseDayIfOver();
            WriteDailyBars(Days[0], day0);

            // While the worker is down the recipe changes and its kept copy is lost.
            loop.Dispose();
            Directory.Delete(KeepFolder, recursive: true);
            File.WriteAllText(recipePath, HoldJson("test-hold-2"));
            time.SetKst(2027, 1, 5, 9, 0);
            loop = NewLoop(time, recipePath, logs);
            await RunAsync(loop, time, Days[1], MinuteBars(Days[1]), new TimeOnly(10, 0));

            var error = Assert.Single(logs.Entries, e => e.Level == LogLevel.Error);
            Assert.Contains("have no rule", error.Message, StringComparison.Ordinal);
            Assert.Contains("positions close-all", error.Message, StringComparison.Ordinal);
            Assert.Null(loop.Rule.Retiring);
            Assert.Contains(A, loop.Orders.Virtual!.Positions.Select(p => p.Symbol));
            Assert.DoesNotContain(loop.Orders.Journal.Signals, s => s.Symbol == A);
        }
        finally
        {
            loop.Dispose();
        }
    }

    [Fact]
    public async Task WithDryRunOff_AFormat3RecipeIsNotRead_AndTheLoopMakesNoOrder()
    {
        WriteHistory();
        var recipePath = WriteRecipe(SwingJson());
        var time = FakeTimeProvider.FromKst(2027, 1, 4, 9, 0);
        var logs = new LogCollector();
        using var loop = NewLoop(time, recipePath, logs, gate: OrderSubmissionGate.LiveForTests());
        await RunAsync(loop, time, Days[0], MinuteBars(Days[0]), new TimeOnly(10, 0));

        Assert.Null(loop.Rule.Active);
        Assert.Empty(loop.Orders.Journal.Signals);
        Assert.Empty(loop.Orders.Broker.Orders);
        Assert.Empty(loop.Orders.Ledger.Orders);
        Assert.Contains(logs.Entries, e => e.Message.StartsWith("Recipe: not applied because DryRun is off", StringComparison.Ordinal));
        Assert.DoesNotContain(logs.Entries, e => e.Message.StartsWith("Recipe in use", StringComparison.Ordinal));
        Assert.False(Directory.Exists(KeepFolder));
    }

    [Fact]
    public async Task OnADayTheBasePriceIsNotKnown_AMultiDayRuleNeitherBuysNorSells_ButASameDayRuleStillSells()
    {
        var recipePath = WriteRecipe(SwingJson());
        var logs = new LogCollector();
        var rule = new RecipeStrategy(
            Options.Create(new RecipeOptions { FilePath = recipePath, KeepDirectory = KeepFolder }),
            OrderSubmissionGate.DryRun,
            Options.Create(new RiskConfig()),
            logs.For<RecipeStrategy>());
        var day = Days[1];
        var bars = MinuteBars(day)[A].Take(33).ToList(); // up to the 09:32 bar: the buy bar
        var history = Enumerable.Range(0, 30)
            .Select(i => new DailyBar(A, day.AddDays(-40 + i), 10_000m, 10_000m, 10_000m, i == 29 ? 10_600m : 10_000m, 1_000))
            .ToList();
        var dayData = new StrategyDayData(day, history.Select(b => b.Date), _ => history);

        StrategyContext Context(PreviousCloseBasis basis, Position? held = null)
        {
            var balance = new AccountBalance(10_000_000m, 10_000_000m, 10_000_000m, 0m, 0m, held is null ? [] : [held], DateTimeOffset.UnixEpoch);
            var session = StrategyContextFactory.Summarize(bars, PreviousCloseAnswer.Unchecked(10_000m)) with { PreviousCloseBasis = basis };
            return StrategyContextFactory.Create(bars, session, balance, MarketTimeZone.Seoul, dayData);
        }

        Assert.NotNull(await rule.EvaluateAsync(Context(PreviousCloseBasis.BasePrice), Ct));
        Assert.Null(await rule.EvaluateAsync(Context(PreviousCloseBasis.LastClose), Ct));
        Assert.Contains(logs.Entries, e => e.Message.Contains("the day's base price is not known", StringComparison.Ordinal));
    }

    [Fact]
    public void AFactorDayPosition_TheBrokerCountsDifferently_BlocksBuysOfThatSymbolOnly()
    {
        var time = FakeTimeProvider.FromKst(2027, 1, 5, 8, 0);
        var logs = new LogCollector();
        var folder = Path.Combine(_root, "orders-real");

        // Day 1: the records hold 10 A and 5 B. A has a 1:2 split on day 2 (base price half the close).
        var adjustments = new FixedPriceAdjustmentSource(new PriceAdjustments([
            new PriceAdjustment(A, new DateOnly(2027, 1, 5), new DateOnly(2027, 1, 4), 20_000m, 10_000m, 0.5m, 2m, null, PriceAdjustmentKind.SplitMerge, [])]));
        var ledger = new OrderLedger(folder, time, logs.For<OrderLedger>(), adjustments);
        ledger.OpenDay(new DateOnly(2027, 1, 4));
        RecordFilledBuy(ledger, A, 10, 20_000m, time);
        RecordFilledBuy(ledger, B, 5, 30_000m, time);
        ledger.OpenDay(new DateOnly(2027, 1, 5));
        Assert.Equal([A], ledger.AdjustedToday);
        Assert.Equal(20, ledger.Positions.Single(p => p.Symbol == A).Quantity);

        var check = new FactorDayQuantityCheck(logs.For<TradingHostedService>());
        Position Held(string symbol, int quantity) => new(symbol, string.Empty, quantity, 10_000m, 10_000m, 10_000m * quantity, 0m, 0m);
        var day = new DateOnly(2027, 1, 5);

        // The broker agrees: nothing blocked.
        check.Observe(day, ledger, new AccountBalance(1m, 1m, 1m, 0m, 0m, [Held(A, 20), Held(B, 5)], time.GetUtcNow()));
        Assert.False(check.BlocksBuy(A, day));

        // The broker shows another quantity: buys of A are blocked for the day, B is not, and one error says why.
        check.Observe(day, ledger, new AccountBalance(1m, 1m, 1m, 0m, 0m, [Held(A, 10), Held(B, 5)], time.GetUtcNow()));
        check.Observe(day, ledger, new AccountBalance(1m, 1m, 1m, 0m, 0m, [Held(A, 10), Held(B, 5)], time.GetUtcNow()));
        Assert.True(check.BlocksBuy(A, day));
        Assert.False(check.BlocksBuy(B, day));
        Assert.Single(logs.Entries, e => e.Level == LogLevel.Error && e.Message.StartsWith($"BUYS OF {A} BLOCKED", StringComparison.Ordinal));
        Assert.False(check.BlocksBuy(A, day.AddDays(1)));
    }

    private static void RecordFilledBuy(OrderLedger ledger, string symbol, int quantity, decimal price, TimeProvider time)
    {
        var request = new OrderRequest(symbol, OrderSide.Buy, OrderType.Market, quantity, 0m, $"stonk-test-{symbol}-B", "test");
        ledger.RecordIntent(request, OrderPurpose.Signal, time.GetUtcNow(), isDryRun: false);
        ledger.RecordResult(request.ClientOrderId!, LedgerOrderState.Open, "order-" + symbol, null, null);
        ledger.RecordStatus(request.ClientOrderId!, new OrderStatusReport(
            "order-" + symbol, symbol, OrderSide.Buy, OrderType.Market, BrokerOrderStatus.Filled, "FILLED",
            quantity, 0m, quantity, price * quantity, 0m, 0m, time.GetUtcNow(), time.GetUtcNow()));
    }
}
