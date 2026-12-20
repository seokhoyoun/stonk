using System.Globalization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Stonk.Backtest;
using Stonk.Backtest.Data;
using Stonk.Core.Feeds;
using Stonk.Core.Interfaces;
using Stonk.Core.Models;
using Stonk.Core.Trading;
using Stonk.Tests.Backtest;
using Stonk.Tests.TestDoubles;
using Stonk.Worker;
using Stonk.Worker.Orders;
using Stonk.Worker.Services;
using Stonk.Worker.Virtual;

namespace Stonk.Tests.Virtual;

/// <summary>
/// Virtual fills ("가상 체결"), on fakes: while DryRun is on, the orders the DryRun
/// gate keeps back fill against the real minute bars with the backtest's code, the
/// rule and RiskGuard see the virtual account, it survives a restart, and nothing
/// virtual ever reaches real trading.
/// </summary>
public sealed partial class VirtualFillTests : IDisposable
{
    private const string A = "005930";
    private const string B = "000660";
    private static readonly DateOnly Wednesday = new(2026, 12, 16);

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"stonk-virtual-tests-{Guid.NewGuid():N}");

    public VirtualFillTests()
    {
        Directory.CreateDirectory(_root);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string OrdersFolder => Path.Combine(_root, "orders");

    private string VirtualFolder => Path.Combine(_root, "virtual");

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private VirtualTradingOptions VirtualOptions(decimal cash = 1_000_000m) => new()
    {
        InitialCash = cash,
        RecordsDirectory = VirtualFolder
    };

    private VirtualAccount NewAccount(TimeProvider time, OrderSubmissionGate? gate = null, decimal cash = 1_000_000m, LogCollector? logs = null) =>
        new(Options.Create(VirtualOptions(cash)), Options.Create(new RiskConfig()), gate ?? OrderSubmissionGate.DryRun, time,
            (logs ?? new LogCollector()).For<VirtualAccount>());

    private static MinuteBar Flat(string symbol, string hhmm, decimal price) =>
        BacktestTestKit.Flat(symbol, Wednesday, hhmm, price);

    private static OrderRequest Buy(string id, int quantity, string symbol = A) =>
        new(symbol, OrderSide.Buy, OrderType.Market, quantity, 0m, id, "test");

    private static OrderRequest Sell(string id, int quantity, string symbol = A) =>
        new(symbol, OrderSide.Sell, OrderType.Market, quantity, 0m, id, "test");

    [Theory]
    // an ordinary day closes at 15:30, as before
    [InlineData(2026, 12, 16, 15, 31, true)]
    // a CSAT day (KrxSessionDays) closes at 16:30: the virtual day is not closed at 15:30
    [InlineData(2026, 11, 19, 15, 31, false)]
    [InlineData(2026, 11, 19, 16, 30, false)]
    [InlineData(2026, 11, 19, 16, 31, true)]
    // the year's first trading day opens late but closes at 15:30
    [InlineData(2027, 1, 4, 15, 31, true)]
    public void TheVirtualDayCloses_AfterThatDaysOwnClose(int year, int month, int day, int hour, int minute, bool closed)
    {
        var date = new DateOnly(year, month, day);
        var time = FakeTimeProvider.FromKst(year, month, day, 10, 1, 5);
        var account = NewAccount(time);
        account.OpenDay(date);
        account.OnBars([BacktestTestKit.Flat(A, date, "10:00", 10_000m)]);
        Assert.True(account.Submit(Buy("buy-1", 3), OrderPurpose.Signal, time.GetUtcNow()).Accepted);

        time.SetKst(year, month, day, hour, minute);
        var result = account.CloseDayIfOver();

        Assert.Equal(closed, result is not null);
        if (result is not null)
        {
            Assert.Equal(date, result.Date);
            Assert.Equal(1, result.Orders.Lapsed); // no later bar came: the order lapsed at the day's close
        }
    }

    [Fact]
    public void ARestart_KeepsVirtualCashPositionsRealizedProfitAndWaitingOrders()
    {
        var time = FakeTimeProvider.FromKst(2026, 12, 16, 9, 1, 5);
        var first = NewAccount(time);
        first.OpenDay(Wednesday);
        first.OnBars([Flat(A, "09:00", 10_000m)]);

        // Decided at 09:01:05 on the 09:00 bar: fills on the 09:01 bar's open plus one tick.
        Assert.True(first.Submit(Buy("buy-1", 30), OrderPurpose.Signal, time.GetUtcNow()).Accepted);
        time.SetKst(2026, 12, 16, 9, 2, 5);
        first.OnBars([Flat(A, "09:01", 10_100m)]);
        Assert.True(first.Submit(Sell("sell-1", 10), OrderPurpose.Signal, time.GetUtcNow()).Accepted);
        time.SetKst(2026, 12, 16, 9, 3, 5);
        first.OnBars([Flat(A, "09:02", 10_300m)]);

        // One more order that has not filled when the program stops.
        Assert.True(first.Submit(Sell("sell-2", 5), OrderPurpose.Signal, time.GetUtcNow()).Accepted);
        var before = first.Balance();

        var second = NewAccount(time);
        second.OpenDay(Wednesday); // the same day again: nothing changes
        var after = second.Balance();

        Assert.Equal(before.TotalCash, after.TotalCash);
        Assert.Equal(before.OrderableCash, after.OrderableCash);
        Assert.Equal(before.RealizedPnL, after.RealizedPnL);
        Assert.Equal(20, Assert.Single(after.Positions).Quantity);
        Assert.Equal(before.Positions.Single().AveragePurchasePrice, after.Positions.Single().AveragePurchasePrice);
        Assert.Equal("sell-2", Assert.Single(second.Pending).Request.ClientOrderId);
        Assert.Equal(first.FillsToday, second.FillsToday);
        Assert.Equal(first.OrdersToday, second.OrdersToday);

        // After the restart the day's bars come again (the loop's backfill): only the
        // waiting order fills, on the first bar of its minute or later.
        time.SetKst(2026, 12, 16, 9, 4, 5);
        second.OnBars([Flat(A, "09:00", 10_000m), Flat(A, "09:01", 10_100m), Flat(A, "09:02", 10_300m), Flat(A, "09:03", 10_500m)]);
        Assert.Equal(15, Assert.Single(second.Positions).Quantity);
        var lastFill = second.FillsToday[^1];
        Assert.Equal("sell-2", lastFill.ClientOrderId);
        Assert.Equal(new TimeOnly(9, 3), lastFill.Time);
        Assert.Equal(10_490m, lastFill.Price); // 10,500 one tick down
        Assert.Equal(3, second.FillsToday.Count);
    }

    [Fact]
    public void FillsAndCosts_AreTheBacktests_HandCalculated()
    {
        // The backtest's hand calculation (docs/backtest.md): 50 shares, 0.05% commission,
        // 0.20% tax, rounded up, one tick.
        var time = FakeTimeProvider.FromKst(2026, 12, 16, 9, 1, 5);
        var account = NewAccount(time, cash: 5_000_000m);
        account.OpenDay(Wednesday);
        account.OnBars([BacktestTestKit.Bar(A, Wednesday, "09:00", 9_950m, 10_000m, 9_950m, 10_000m)]);
        account.Submit(Buy("buy", 50), OrderPurpose.Signal, time.GetUtcNow());
        time.SetKst(2026, 12, 16, 9, 2, 5);
        account.OnBars([BacktestTestKit.Bar(A, Wednesday, "09:01", 10_000m, 10_100m, 10_000m, 10_050m)]);
        time.SetKst(2026, 12, 16, 9, 3, 5);
        account.OnBars([BacktestTestKit.Bar(A, Wednesday, "09:02", 10_050m, 10_200m, 10_050m, 10_200m)]);
        account.Submit(Sell("sell", 50), OrderPurpose.Signal, time.GetUtcNow());
        time.SetKst(2026, 12, 16, 9, 4, 5);
        account.OnBars([BacktestTestKit.Bar(A, Wednesday, "09:03", 10_200m, 10_300m, 10_150m, 10_300m)]);

        var buy = account.FillsToday[0];
        var sell = account.FillsToday[1];
        Assert.Equal((10_010m, 251m, 0m), (buy.Price, buy.Commission, buy.Tax));
        Assert.Equal((10_190m, 255m, 1_019m), (sell.Price, sell.Commission, sell.Tax));
        Assert.Equal(7_475m, account.RealizedToday);
        Assert.Equal(5_007_475m, account.Cash);
    }

    [Fact]
    public async Task WithDryRunOff_VirtualPositionsAreIgnored_AndNeverSoldWithARealOrder()
    {
        // A virtual account with a position, left by an earlier run in DryRun.
        var time = FakeTimeProvider.FromKst(2026, 12, 16, 9, 1, 5);
        var dry = NewAccount(time);
        dry.OpenDay(Wednesday);
        dry.OnBars([Flat(A, "09:00", 10_000m)]);
        dry.Submit(Buy("virtual-buy", 30), OrderPurpose.Signal, time.GetUtcNow());
        time.SetKst(2026, 12, 16, 9, 2, 5);
        dry.OnBars([Flat(A, "09:01", 10_000m)]);
        Assert.Equal(30, Assert.Single(dry.Positions).Quantity);

        // The same folders, DryRun off.
        time.SetKst(2026, 12, 16, 15, 16);
        using var kit = new OrderPathKit(time, OrderSubmissionGate.LiveForTests(), folder: OrdersFolder, virtualTrading: VirtualOptions());
        var account = kit.Virtual!;
        Assert.False(account.IsActive);
        Assert.Empty(account.Positions); // not even read
        Assert.Throws<InvalidOperationException>(() => account.Balance());
        Assert.Throws<InvalidOperationException>(() => account.Submit(Sell("x", 1), OrderPurpose.Signal, time.GetUtcNow()));

        // An order marked as selling a virtual position is refused before RiskGuard and the broker.
        var marked = Sell("virtual-sell", 30) with { VirtualOnly = true };
        var outcome = await kit.Executor.SubmitAsync(marked, OrderPurpose.Flatten, 10_000m, kit.Balance, Ct);
        Assert.False(outcome.ReachedBroker);
        Assert.Equal(OrderExecutor.VirtualOnlyCode, outcome.Result.BrokerReturnCode);
        Assert.Null(outcome.Virtual);

        // The flatten looks at the real records only: nothing to sell, nothing sent.
        Assert.False(kit.Flattener.IsVirtual);
        await kit.Flattener.RunAsync(kit.Balance, Ct);
        Assert.Empty(kit.Broker.Orders);

        // A real order is a real order and never touches the virtual account.
        time.SetKst(2026, 12, 16, 10, 0);
        var real = await kit.Executor.SubmitAsync(Buy("real-buy", 1), OrderPurpose.Signal, 10_000m, kit.Balance, Ct);
        Assert.Equal(LedgerOrderState.Open, real.Record!.State);
        Assert.Null(real.Virtual);
        Assert.Equal(["real-buy"], kit.Broker.Orders.Select(o => o.ClientOrderId));

        // The file left by the DryRun run is untouched.
        var again = NewAccount(time);
        Assert.Equal(30, Assert.Single(again.Positions).Quantity);
        Assert.Single(again.FillsToday);
    }

    [Fact]
    public async Task WithDryRunOff_TheRuleSeesTheBrokersAccount_NotTheVirtualOne()
    {
        var time = FakeTimeProvider.FromKst(2026, 12, 16, 9, 1, 5);
        var dry = NewAccount(time);
        dry.OpenDay(Wednesday);
        dry.OnBars([Flat(A, "09:00", 10_000m)]);
        dry.Submit(Buy("virtual-buy", 30), OrderPurpose.Signal, time.GetUtcNow());
        time.SetKst(2026, 12, 16, 9, 2, 5);
        dry.OnBars([Flat(A, "09:01", 10_000m)]);

        var strategy = new ScriptedStrategy(_ => null);
        using var loop = LiveLoop.Create(this, strategy, OrderSubmissionGate.LiveForTests(), [A], start: (9, 0));
        loop.Bars.Today[A] = Enumerable.Range(0, 5).Select(i => Flat(A, $"09:0{i}", 10_000m)).ToList();
        loop.Orders.Broker.Cash = 123_456m;

        await loop.RunUntilAsync(9, 2, 55);

        Assert.NotEmpty(strategy.Contexts);
        Assert.All(strategy.Contexts, c =>
        {
            Assert.Equal(123_456m, c.Balance.TotalCash);
            Assert.Null(c.Position);
            Assert.Empty(c.Balance.Positions);
        });
        Assert.True(loop.Orders.Broker.BalanceCalls > 0);
    }

    [Fact]
    public async Task InDryRun_TheRuleSeesTheVirtualAccount_CanSellWhatItBought_AndTheLossLimitBitesOnVirtualLosses()
    {
        // Buy at 09:00, sell at 09:02 at a loss, try to buy again at 09:04.
        var strategy = ScriptedStrategy.At(new()
        {
            ["09:00"] = c => BacktestTestKit.Buy(c, 50),
            ["09:02"] = c => c.Position is { Quantity: > 0 } held ? BacktestTestKit.Sell(c, held.Quantity) : null,
            ["09:04"] = c => BacktestTestKit.Buy(c, 10)
        });
        var risk = new RiskConfig { MaxDailyLoss = 10_000m };
        using var loop = LiveLoop.Create(this, strategy, OrderSubmissionGate.DryRun, [A], start: (9, 0), risk: risk);
        loop.Bars.Today[A] =
        [
            Flat(A, "09:00", 10_000m),
            Flat(A, "09:01", 10_000m),
            Flat(A, "09:02", 9_000m),
            Flat(A, "09:03", 9_000m),
            Flat(A, "09:04", 9_000m),
            Flat(A, "09:05", 9_000m)
        ];

        await loop.RunUntilAsync(9, 6, 10);

        var account = loop.Orders.Virtual!;
        Assert.Empty(loop.Orders.Broker.Orders); // nothing real
        Assert.Equal(0, loop.Orders.Broker.BalanceCalls); // the virtual account stands in for the broker's

        // The rule saw its virtual position and sold it.
        var atSell = strategy.Contexts.Single(c => c.LastBar.Time == new TimeOnly(9, 2));
        Assert.Equal(50, atSell.Position!.Quantity);
        Assert.Equal(10_010m, atSell.Position.AveragePurchasePrice);
        Assert.Equal(1_000_000m - 50 * 10_010m - 251m, atSell.Balance.TotalCash);

        // 50 x (8,990 - 10,010) minus costs: past the 10,000 won limit, so the next buy is refused.
        Assert.True(account.RealizedToday < -10_000m);
        var refused = loop.Orders.Journal.Orders.Last();
        Assert.Equal(OrderSide.Buy, refused.Request.Side);
        Assert.False(refused.RiskCheck!.IsAllowed);
        Assert.Contains("Daily loss limit", refused.Result.Message, StringComparison.Ordinal);
        Assert.Empty(account.Positions);
        Assert.Equal(2, account.FillsToday.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AScriptedDay_GivesTheBacktestsResult_ForTheSameBarsAndSignals(bool restartAtEleven)
    {
        var bars = new Dictionary<string, List<MinuteBar>>
        {
            [A] = DayOfBars(A, 10_000m, 10m),
            [B] = DayOfBars(B, 60_000m, 100m)
        };
        Func<StrategyContext, TradeSignal?> rule = c => (c.Symbol, c.LastBar.Time.ToString("HH:mm", CultureInfo.InvariantCulture)) switch
        {
            (A, "09:00") => BacktestTestKit.Buy(c, 50),
            (B, "09:05") => BacktestTestKit.Buy(c, 5),
            (A, "09:30") => BacktestTestKit.Sell(c, 20),
            (A, "10:00") => BacktestTestKit.Buy(c, 10, limit: 10_040m), // the 10:01 bar opens above it and trades through it
            (A, "10:30") => BacktestTestKit.Buy(c, 7, limit: c.LastPrice - 200m), // never traded through: lapses
            (A, "11:30") => BacktestTestKit.Sell(c, 10, limit: 10_000m), // the 11:31 bar opens below it and trades through it
            (B, "13:00") => c.Position is { } held ? BacktestTestKit.Sell(c, held.Quantity) : null,
            (A, "15:00") => BacktestTestKit.Buy(c, 3),
            _ => null
        };
        const decimal cash = 3_000_000m;

        // The backtest.
        var data = new InMemoryMinuteBarSource().Add(A, Wednesday, bars[A]).Add(B, Wednesday, bars[B]);
        var settings = new BacktestSettings { InitialCash = cash, FlattenAt = new TimeOnly(15, 15) };
        var backtest = await new BacktestEngine(data, new FixedWatchlist([A, B]), settings)
            .RunAsync(new ScriptedStrategy(rule), Ct);

        // The live loop in DryRun on the same bars, with the same rule.
        var loop = LiveLoop.Create(this, new ScriptedStrategy(rule), OrderSubmissionGate.DryRun, [A, B], start: (9, 0), cash: cash);
        try
        {
            loop.Bars.Today[A] = bars[A];
            loop.Bars.Today[B] = bars[B];
            if (restartAtEleven)
            {
                await loop.RunUntilAsync(11, 0, 30);
                var time = loop.Time;
                loop.Dispose();
                loop = LiveLoop.Create(this, new ScriptedStrategy(rule), OrderSubmissionGate.DryRun, [A, B], time: time, cash: cash);
                loop.Bars.Today[A] = bars[A];
                loop.Bars.Today[B] = bars[B];
            }

            await loop.RunUntilAsync(15, 30, 30);
            loop.Time.SetKst(2026, 12, 16, 15, 45);
            var result = loop.Orders.Virtual!.CloseDayIfOver();

            Assert.NotNull(result);
            Assert.Empty(loop.Orders.Broker.Orders);
            var day = Assert.Single(backtest.Days);
            var expectedFills = backtest.Fills
                .Select(f => (f.Symbol, f.Side, f.Time, f.SignalTime, f.Quantity, f.ReferencePrice, f.Price, f.Commission, f.Tax, f.CashAfter))
                .ToList();
            var actualFills = result.Fills
                .Select(f => (f.Symbol, f.Side, f.Time, f.SignalTime, f.Quantity, f.ReferencePrice, f.Price, f.Commission, f.Tax, f.CashAfter))
                .ToList();
            Assert.Equal(expectedFills, actualFills);
            Assert.Equal(8, actualFills.Count);
            Assert.Contains(actualFills, f => f.Time == new TimeOnly(10, 1) && f.Price == 10_040m); // limit, traded through
            Assert.Contains(actualFills, f => f.Symbol == A && f.Time == new TimeOnly(15, 15)); // the flatten
            Assert.Equal(backtest.Trades.Sum(t => t.NetPnL), result.RealizedPnL);
            Assert.Equal(day.EndCash, result.EndCash);
            Assert.Equal(day.Commission, result.Commission);
            Assert.Equal(day.Tax, result.Tax);
            Assert.Equal(day.EndEquity, result.EndEquity);
            Assert.Empty(result.PositionsLeft);
            Assert.Equal(
                backtest.RejectedOrders.Count(r => r.Stage == RejectionStage.Expired),
                result.Orders.Lapsed);

            // The result file says what the result says, and that it is virtual.
            var path = loop.Orders.Virtual.ResultPath(Wednesday)!;
            Assert.StartsWith(VirtualFolder, path, StringComparison.Ordinal);
            var read = VirtualAccount.ReadResult(path);
            Assert.True(read.Virtual);
            Assert.Equal(VirtualAccount.ResultKind, read.Kind);
            Assert.Equal(result.RealizedPnL, read.RealizedPnL);
            Assert.Equal(result.Fills, read.Fills);
            Assert.Contains("\"virtual\": true", File.ReadAllText(path), StringComparison.Ordinal);
            Assert.Single(loop.Orders.Logs.Entries, e => e.Message.StartsWith("[VIRTUAL] Virtual result 2026-12-16", StringComparison.Ordinal));

            // Once a day: asking again does nothing.
            Assert.Null(loop.Orders.Virtual.CloseDayIfOver());

            // The real order records hold the orders as "not sent", never a fill or a position.
            Assert.Empty(loop.Orders.Ledger.Positions);
            Assert.All(loop.Orders.Ledger.Orders, o => Assert.Equal(LedgerOrderState.NotSent, o.State));
            Assert.Equal(0m, loop.Orders.Ledger.RealizedPnLToday);
        }
        finally
        {
            loop.Dispose();
        }
    }

    [Fact]
    public async Task TheFlatten_SellsVirtualPositionsOnTheBarAfterTheFlattenTime_WithOrdersThatAreNeverSent()
    {
        var strategy = ScriptedStrategy.At(new() { ["15:00"] = c => BacktestTestKit.Buy(c, 10) });
        using var loop = LiveLoop.Create(this, strategy, OrderSubmissionGate.DryRun, [A], start: (14, 59));
        loop.Bars.Today[A] = Enumerable.Range(0, 30)
            .Select(i => Flat(A, new TimeOnly(14, 58).AddMinutes(i).ToString("HH:mm", CultureInfo.InvariantCulture), 10_000m + i * 10m))
            .ToList();

        await loop.RunUntilAsync(15, 16, 30);

        var account = loop.Orders.Virtual!;
        Assert.Empty(account.Positions);
        var flatten = account.FillsToday[^1];
        Assert.Equal(Stonk.Core.Trading.Simulation.SimulatedFillKind.Flatten, flatten.Kind);
        Assert.Equal(new TimeOnly(15, 15), flatten.Time);
        Assert.Equal(10_170m - 10m, flatten.Price); // the 15:15 bar's open, one tick down
        Assert.Empty(loop.Orders.Broker.Orders);
        var record = Assert.Single(loop.Orders.Ledger.Orders, o => o.Purpose == OrderPurpose.Flatten);
        Assert.Equal(LedgerOrderState.NotSent, record.State);
    }

    [Fact]
    public async Task TheWorkersSettings_BindTheVirtualAccount_WithANeutralDefault()
    {
        var configuration = new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(AppContext.BaseDirectory, "appsettings.json"), optional: false)
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["VirtualTrading:Fills:SlippageTicks"] = "2",
                ["VirtualTrading:Costs:CommissionRate"] = "0.00015"
            })
            .Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddStonkWorkerCore(configuration);
        await using var provider = services.BuildServiceProvider();

        var options = provider.GetRequiredService<IOptions<VirtualTradingOptions>>().Value;
        Assert.Equal(10_000_000m, options.InitialCash);
        Assert.Equal("/var/lib/stonk-worker/virtual", options.RecordsDirectory);
        Assert.Equal(2, options.Fills.SlippageTicks);
        Assert.Equal(1, options.Fills.SpreadTicks);
        Assert.Equal(0.00015m, options.Costs.CommissionRate);
        Assert.Equal(0.002m, options.Costs.SellTaxRate);
    }

    /// <summary>Every minute 09:00..15:29 of a symbol, moving on its tick grid.</summary>
    private static List<MinuteBar> DayOfBars(string symbol, decimal basePrice, decimal tick)
    {
        var list = new List<MinuteBar>();
        for (var i = 0; i < 390; i++)
        {
            var open = basePrice + tick * (((i * 7) % 13) - 6);
            var close = open + tick * (((i * 3) % 5) - 2);
            var high = Math.Max(open, close) + tick * 3;
            var low = Math.Min(open, close) - tick * 3;
            list.Add(new MinuteBar(symbol, Wednesday, new TimeOnly(9, 0).AddMinutes(i), open, high, low, close, 5_000));
        }

        return list;
    }

    /// <summary>The trading loop wired as the worker wires it, with the virtual account, on fakes.</summary>
    private sealed class LiveLoop : IDisposable
    {
        public required TradingHostedService Service { get; init; }

        public required OrderPathKit Orders { get; init; }

        public required FakeBarClient Bars { get; init; }

        public required FakeTimeProvider Time { get; init; }

        public void Dispose() => Orders.Dispose();

        public static LiveLoop Create(
            VirtualFillTests owner,
            ITradingStrategy strategy,
            OrderSubmissionGate gate,
            string[] symbols,
            (int Hour, int Minute)? start = null,
            FakeTimeProvider? time = null,
            RiskConfig? risk = null,
            decimal cash = 1_000_000m,
            IPreviousCloseProvider? previousClose = null)
        {
            time ??= FakeTimeProvider.FromKst(2026, 12, 16, start!.Value.Hour, start.Value.Minute);
            risk ??= new RiskConfig();
            var calendar = new FakeCalendar();
            var orders = new OrderPathKit(time, gate, risk, calendar: calendar, folder: owner.OrdersFolder, virtualTrading: owner.VirtualOptions(cash));
            var bars = new FakeBarClient(time) { VisibleAfter = TimeSpan.FromSeconds(1) };
            var feedOptions = new MagicFormulaFeedOptions { Enabled = false };
            var service = new TradingHostedService(
                brokerClient: orders.GatedBroker,
                barClient: bars,
                calendar: calendar,
                brokerInfo: new FakeBrokerInfo(),
                orderGate: orders.Gate,
                strategy: strategy,
                riskGuard: orders.RiskGuard,
                tradeJournal: orders.Journal,
                executor: orders.Executor,
                orderMonitor: orders.Monitor,
                flattener: orders.Flattener,
                ledger: orders.Ledger,
                feedProvider: new JsonMagicFormulaFeedProvider(
                    Options.Create(feedOptions), new CapturingLogger<JsonMagicFormulaFeedProvider>(), time),
                riskConfig: Options.Create(risk),
                workerOptions: Options.Create(new WorkerOptions { WatchSymbols = [.. symbols] }),
                feedOptions: Options.Create(feedOptions),
                timeProvider: time,
                logger: orders.Logs.For<TradingHostedService>(),
                virtualAccount: orders.Virtual,
                previousClose: previousClose);
            return new LiveLoop { Service = service, Orders = orders, Bars = bars, Time = time };
        }

        /// <summary>Runs the loop every 5 seconds, as the worker does, until the given market time.</summary>
        public async Task RunUntilAsync(int hour, int minute, int second = 0)
        {
            var until = new DateTimeOffset(2026, 12, 16, hour, minute, second, TimeSpan.FromHours(9));
            while (Time.GetUtcNow() <= until)
            {
                await Service.RunMarketCycleAsync(TestContext.Current.CancellationToken);
                Time.Advance(TimeSpan.FromSeconds(5));
            }
        }
    }
}
