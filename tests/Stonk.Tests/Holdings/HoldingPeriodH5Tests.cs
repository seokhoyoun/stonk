using System.Text.Json;
using Microsoft.Extensions.Options;
using Stonk.Backtest;
using Stonk.Backtest.Cli;
using Stonk.Backtest.Data;
using Stonk.Core.MarketData;
using Stonk.Core.Models;
using Stonk.Core.Strategies;
using Stonk.Core.Trading;
using Stonk.Core.Trading.Simulation;
using Stonk.Tests.Backtest;
using Stonk.Tests.TestDoubles;
using Stonk.Worker.Virtual;

namespace Stonk.Tests.Holdings;

/// <summary>
/// docs/holding-period.md H5: every holding keeps the day it was bought and its holding style (order records, the
/// book, the virtual account, after a restart), a rule's context carries daily bars, rank, buy date and days held, and
/// on a factor day the quantity and the average price are adjusted with the fractions of a share paid out in cash.
/// </summary>
public sealed class HoldingPeriodH5Tests : IDisposable
{
    private const string A = "005930";
    private const string B = "000660";
    private static readonly DateOnly Tuesday = new(2026, 12, 15);
    private static readonly DateOnly Wednesday = new(2026, 12, 16);
    private static readonly DateOnly Thursday = new(2026, 12, 17);
    private static readonly DateOnly Friday = new(2026, 12, 18);

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"stonk-h5-tests-{Guid.NewGuid():N}");
    private readonly FakeTimeProvider _time = FakeTimeProvider.FromKst(2026, 12, 16, 9, 1, 5);
    private readonly LogCollector _logs = new();

    public HoldingPeriodH5Tests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "stonk-worker"));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private string Folder => Path.Combine(_root, "stonk-worker", "orders");

    /// <summary>A 1:1.5 bonus issue of A on Thursday: Wednesday's close 15,000, Thursday's base price 10,000 (r = 2/3).</summary>
    private static PriceAdjustment Bonus(string symbol = A, DateOnly? day = null, DateOnly? previous = null) =>
        new(symbol, day ?? Thursday, previous ?? Wednesday, 15_000m, 10_000m, PriceAdjustmentFile.RoundFactor(10_000m / 15_000m),
            1.5m, null, PriceAdjustmentKind.Rights, []);

    /// <summary>A 5:1 split of A on Thursday: Wednesday's close 50,000, Thursday's base price 10,000 (r = 0.2).</summary>
    private static PriceAdjustment Split(string symbol = A) =>
        new(symbol, Thursday, Wednesday, 50_000m, 10_000m, 0.2m, 5m, null, PriceAdjustmentKind.SplitMerge, []);

    private static FixedPriceAdjustmentSource Source(params PriceAdjustment[] rows) => new(new PriceAdjustments(rows));

    // ---- the book ----

    [Fact]
    public void Book_OnASplitDay_MultipliesTheQuantity_DividesTheAveragePrice_AndKeepsTheCost()
    {
        var book = new PositionBook();
        book.ApplyBuy(A, 7, 350_000m, 175m, Wednesday, HoldingStyle.Days);

        var adjustment = book.ApplyAdjustment(A, new PriceAdjustments([Split()]).AsOf(Thursday), Wednesday);

        Assert.NotNull(adjustment);
        Assert.Equal((7, 35, 50_000m, 10_000m, 0m, 0m), (adjustment.QuantityBefore, adjustment.QuantityAfter,
            adjustment.AveragePriceBefore, adjustment.AveragePriceAfter, adjustment.CashInLieu, adjustment.Net));
        Assert.Equal(new BookPosition(A, 35, 350_000m, 175m), Assert.Single(book.Positions));
        Assert.Equal(new HoldingInfo(A, Wednesday, HoldingStyle.Days), book.HoldingOf(A)); // a split is not a new buy
    }

    [Fact]
    public void Book_OnABonusDay_PaysTheFractionOfAShareInCash_AtTheBasePrice()
    {
        // 7 shares at 15,000 (commission 21) become 10.5: 10 shares at 10,000 and half a share paid out at 10,000.
        var book = new PositionBook();
        book.ApplyBuy(A, 7, 105_000m, 21m, Wednesday);

        var adjustment = book.ApplyAdjustment(A, new PriceAdjustments([Bonus()]).AsOf(Thursday), Wednesday)!;

        Assert.Equal(10, adjustment.QuantityAfter);
        Assert.Equal(10_000m, adjustment.AveragePriceAfter);
        Assert.Equal(5_000m, adjustment.CashInLieu);
        Assert.Equal(5_000m, adjustment.CostOut);         // the half share's part of the cost
        Assert.Equal(1m, adjustment.BuyCommissionOut);    // and of the buy commission: 21 x 5,000 / 105,000
        Assert.Equal(-1m, adjustment.Net);
        Assert.Equal(new BookPosition(A, 10, 100_000m, 20m), Assert.Single(book.Positions));

        // The same factor day is never applied twice: from Thursday on there is nothing after it.
        Assert.Null(book.ApplyAdjustment(A, new PriceAdjustments([Bonus()]).AsOf(Friday), Thursday));
    }

    [Fact]
    public void Book_KeepsTheFirstBuyDate_UntilEverythingIsSold()
    {
        var book = new PositionBook();
        book.ApplyBuy(A, 10, 100_000m, 50m, Tuesday, HoldingStyle.Open);
        book.ApplyBuy(A, 5, 50_000m, 25m, Wednesday, HoldingStyle.SameDay);
        Assert.Equal(new HoldingInfo(A, Tuesday, HoldingStyle.Open), book.HoldingOf(A));

        book.ApplySell(A, 12, 120_000m, 60m, 240m);
        Assert.Equal(new HoldingInfo(A, Tuesday, HoldingStyle.Open), book.HoldingOf(A));

        book.ApplySell(A, 3, 30_000m, 15m, 60m);
        Assert.Null(book.HoldingOf(A));
        book.ApplyBuy(A, 1, 10_000m, 5m, Thursday);
        Assert.Equal(new HoldingInfo(A, Thursday, HoldingStyle.SameDay), book.HoldingOf(A));
    }

    // ---- the order records ----

    private OrderLedger Ledger(DateOnly day, IPriceAdjustmentSource? source = null)
    {
        var ledger = new OrderLedger(Folder, _time, _logs.For<OrderLedger>(), source);
        ledger.OpenDay(day);
        return ledger;
    }

    private void Fill(OrderLedger ledger, OrderRequest request, decimal price, decimal commission, HoldingStyle holding = HoldingStyle.SameDay)
    {
        ledger.RecordIntent(request, OrderPurpose.Signal, _time.GetUtcNow(), isDryRun: false, holding: holding);
        ledger.RecordResult(request.ClientOrderId!, LedgerOrderState.Open, "broker-" + request.ClientOrderId, "accepted", null);
        ledger.RecordStatus(request.ClientOrderId!, new OrderStatusReport(
            "broker-" + request.ClientOrderId, request.Symbol, request.Side, OrderType.Market, BrokerOrderStatus.Filled, "FILLED",
            request.Quantity, 0m, request.Quantity, request.Quantity * price, commission, 0m, _time.GetUtcNow(), _time.GetUtcNow()));
    }

    private static OrderRequest Buy(string id, int quantity, string symbol = A) =>
        new(symbol, OrderSide.Buy, OrderType.Market, quantity, 0m, id, "test");

    [Fact]
    public void Ledger_BuyDateAndHoldingStyle_AreTheSameAfterARestart_AndOnTheNextDays()
    {
        var before = Ledger(Wednesday);
        Fill(before, Buy("buy-a", 7), 15_000m, 21m, HoldingStyle.Days);
        Fill(before, Buy("buy-b", 3, B), 20_000m, 30m);
        var expected = new[] { new HoldingInfo(B, Wednesday, HoldingStyle.SameDay), new HoldingInfo(A, Wednesday, HoldingStyle.Days) }
            .OrderBy(h => h.Symbol, StringComparer.Ordinal).ToList();
        Assert.Equal(expected, before.Holdings);
        Assert.Equal(HoldingStyle.Days, before.Find("buy-a")!.Holding);

        var restarted = Ledger(Wednesday); // a new process the same day reads the day's file back
        Assert.Equal(expected, restarted.Holdings);
        Assert.Equal(before.Positions, restarted.Positions);

        var thursday = Ledger(Thursday); // a new process on the next day starts from Wednesday's file
        Assert.Equal(expected, thursday.Holdings);
        var friday = Ledger(Friday);
        Assert.Equal(expected, friday.Holdings);
        Assert.Equal(expected, Ledger(Friday).Holdings);
    }

    [Fact]
    public void Ledger_FilesWrittenBeforeBuyDates_StillLoad_WithAnUnknownBuyDateAndTheSameDayStyle()
    {
        // Exactly what the current version writes: an opening line without buy dates, and an order without a style.
        Directory.CreateDirectory(Folder);
        File.WriteAllText(Path.Combine(Folder, "orders-2026-12-16.jsonl"),
            "{\"type\":\"Opening\",\"at\":\"2026-12-16T00:00:00+00:00\",\"positions\":[{\"symbol\":\"005930\",\"quantity\":10,\"cost\":100000,\"buyCommission\":50}]}\n" +
            "{\"type\":\"Intent\",\"at\":\"2026-12-16T00:01:05+00:00\",\"id\":\"buy-b\",\"symbol\":\"000660\",\"side\":\"Buy\",\"orderType\":\"Market\",\"quantity\":2,\"price\":0,\"purpose\":\"Signal\",\"reason\":\"test\",\"dryRun\":false,\"decidedAt\":\"2026-12-16T00:01:05+00:00\"}\n");

        var same = Ledger(Wednesday);
        Assert.Equal(new BookPosition(A, 10, 100_000m, 50m), Assert.Single(same.Positions));
        Assert.Equal(new HoldingInfo(A, null, HoldingStyle.SameDay), Assert.Single(same.Holdings));
        Assert.Equal(HoldingStyle.SameDay, same.Find("buy-b")!.Holding);

        var next = Ledger(Thursday);
        Assert.Equal(new BookPosition(A, 10, 100_000m, 50m), Assert.Single(next.Positions));
        Assert.Equal(new HoldingInfo(A, null, HoldingStyle.SameDay), Assert.Single(next.Holdings));
    }

    [Fact]
    public void Ledger_OnABonusDay_AdjustsTheCarriedPosition_PaysTheFractionAsRealized_AndAfterARestartIsTheSame()
    {
        var source = Source(Bonus());
        var wednesday = Ledger(Wednesday, source);
        Fill(wednesday, Buy("buy-a", 7), 15_000m, 21m, HoldingStyle.Open);

        _time.SetKst(2026, 12, 17, 8, 0);
        var thursday = Ledger(Thursday, source);

        Assert.Equal(new BookPosition(A, 10, 100_000m, 20m), Assert.Single(thursday.Positions));
        Assert.Equal(-1m, thursday.RealizedPnLToday); // 5,000 cash for the half share - 5,000 of cost - 1 of buy commission
        Assert.Equal(new HoldingInfo(A, Wednesday, HoldingStyle.Open), Assert.Single(thursday.Holdings));
        Assert.Contains("POSITION ADJUSTED", _logs.AllText, StringComparison.Ordinal);

        var restarted = Ledger(Thursday, source);
        Assert.Equal(thursday.Positions, restarted.Positions);
        Assert.Equal(thursday.Holdings, restarted.Holdings);
        Assert.Equal(-1m, restarted.RealizedPnLToday);

        // Friday: the factor of Thursday is behind; nothing is adjusted again.
        _time.SetKst(2026, 12, 18, 8, 0);
        var friday = Ledger(Friday, source);
        Assert.Equal(new BookPosition(A, 10, 100_000m, 20m), Assert.Single(friday.Positions));
        Assert.Equal(0m, friday.RealizedPnLToday);
    }

    [Fact]
    public void Ledger_OverSeveralClosedDays_AppliesTheFactorDaysInBetween_Once()
    {
        var source = Source(Split());
        var tuesday = Ledger(Tuesday, source);
        Fill(tuesday, Buy("buy-a", 7), 50_000m, 175m);

        // The server was off on Wednesday and Thursday: Friday's file starts from Tuesday's, over Thursday's split.
        var friday = Ledger(Friday, source);
        Assert.Equal(new BookPosition(A, 35, 350_000m, 175m), Assert.Single(friday.Positions));
        Assert.Equal(new HoldingInfo(A, Tuesday, HoldingStyle.SameDay), Assert.Single(friday.Holdings));
    }

    [Fact]
    public void Ledger_InMemoryDayChange_AdjustsToo()
    {
        var source = Source(Split());
        var ledger = Ledger(Wednesday, source);
        Fill(ledger, Buy("buy-a", 7), 50_000m, 175m);

        ledger.OpenDay(Thursday); // the same process, the next day

        Assert.Equal(new BookPosition(A, 35, 350_000m, 175m), Assert.Single(ledger.Positions));
        Assert.Equal(0m, ledger.RealizedPnLToday);
    }

    // ---- the simulated account (backtest and virtual) ----

    [Fact]
    public void SimulatedAccount_SavedBeforeHoldingsWereKept_StillLoads()
    {
        var account = new SimulatedAccount(1_000_000m, new CostSettings(), new FillSettings(), SaleProceedsUse.SameDay);
        account.MarkBar(BacktestTestKit.Flat(A, Wednesday, "09:00", 10_000m));
        account.Submit(Buy("b", 3), Wednesday, BacktestTestKit.T("09:01"), out _);
        account.FillOn(Wednesday, BacktestTestKit.T("09:01"), new Dictionary<string, MinuteBar> { [A] = BacktestTestKit.Flat(A, Wednesday, "09:01", 10_000m) });
        var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        var json = JsonSerializer.Serialize(account.ToState(), options);
        Assert.Contains("\"holdings\"", json, StringComparison.Ordinal);

        // The same file without the new field, as the current version writes it.
        var node = System.Text.Json.Nodes.JsonNode.Parse(json)!.AsObject();
        node.Remove("holdings");
        var old = JsonSerializer.Deserialize<SimulatedAccountState>(node.ToJsonString(), options)!;
        var loaded = new SimulatedAccount(old, new CostSettings(), new FillSettings(), SaleProceedsUse.SameDay);

        Assert.Equal(account.Positions, loaded.Positions);
        Assert.Equal(new HoldingInfo(A, null, HoldingStyle.SameDay), Assert.Single(loaded.Holdings));
        Assert.Equal(new HoldingInfo(A, Wednesday, HoldingStyle.SameDay), Assert.Single(account.Holdings));
        Assert.Equal(Wednesday, Assert.Single(account.BuildBalance(DateTimeOffset.UnixEpoch).Positions).BoughtOn);
    }

    [Fact]
    public void VirtualAccount_OnABonusDay_AdjustsTheCarriedPosition_PaysTheFractionInCash_AndKeepsItAfterARestart()
    {
        var risk = new RiskConfig { MarketSession = new MarketSessionConfig { FlattenBeforeClose = false } };
        var options = Options.Create(new VirtualTradingOptions { InitialCash = 1_000_000m, RecordsDirectory = Path.Combine(_root, "virtual") });
        var source = Source(Bonus());
        VirtualAccount NewAccount() => new(options, Options.Create(risk), OrderSubmissionGate.DryRun, _time, _logs.For<VirtualAccount>(), source);

        var wednesday = NewAccount();
        wednesday.OpenDay(Wednesday);
        wednesday.OnBars([BacktestTestKit.Flat(A, Wednesday, "09:00", 15_000m)]);
        Assert.True(wednesday.Submit(Buy("buy-a", 7), OrderPurpose.Signal, _time.GetUtcNow()).Accepted);
        wednesday.OnBars([BacktestTestKit.Flat(A, Wednesday, "09:01", 15_000m)]);
        var bought = Assert.Single(wednesday.Positions);
        Assert.Equal(7, bought.Quantity);
        _time.SetKst(2026, 12, 16, 16, 0);
        Assert.NotNull(wednesday.CloseDayIfOver());
        var cashBefore = wednesday.Cash;

        _time.SetKst(2026, 12, 17, 8, 50);
        var thursday = NewAccount(); // a restart over the night
        thursday.OpenDay(Thursday);

        var position = Assert.Single(thursday.Positions);
        Assert.Equal(10, position.Quantity);
        var averageAfter = bought.AveragePrice * 10_000m / 15_000m;
        Assert.InRange(Math.Abs(position.AveragePrice - averageAfter), 0m, 0.000001m);
        Assert.Equal(cashBefore + 5_000m, thursday.Cash); // half a share at the base price
        Assert.Equal(new HoldingInfo(A, Wednesday, HoldingStyle.SameDay), Assert.Single(thursday.Holdings));
        var record = Assert.Single(thursday.AdjustmentsToday);
        Assert.Equal((7, 10, 5_000m), (record.QuantityBefore, record.QuantityAfter, record.CashInLieu));
        var balance = Assert.Single(thursday.Balance().Positions);
        Assert.Equal((Wednesday, (HoldingStyle?)HoldingStyle.SameDay), (balance.BoughtOn, balance.Holding));

        var again = NewAccount(); // and again the same morning: nothing more happens
        again.OpenDay(Thursday);
        Assert.Equal(thursday.Positions, again.Positions);
        Assert.Equal(thursday.Cash, again.Cash);
        Assert.Equal(thursday.Holdings, again.Holdings);
    }

    [Fact]
    public async Task Backtest_CarryingOverABonusDay_AdjustsQuantityAndAveragePrice_AndTheEquityGoesOn()
    {
        var data = new InMemoryMinuteBarSource()
            .Add(A, Wednesday, [BacktestTestKit.Flat(A, Wednesday, "09:00", 15_000m), BacktestTestKit.Flat(A, Wednesday, "09:01", 15_000m)])
            .Add(A, Thursday, [BacktestTestKit.Flat(A, Thursday, "09:00", 10_000m), BacktestTestKit.Flat(A, Thursday, "09:01", 10_000m)]);
        var strategy = new ScriptedStrategy(c =>
            c.LastBar.Date == Wednesday && c.LastBar.Time == BacktestTestKit.T("09:00") ? BacktestTestKit.Buy(c, 7) : null);
        var settings = BacktestTestKit.Settings(); // flatten off: the position is carried overnight

        var result = await new BacktestEngine(data, new AllDataSymbolsWatchlist(), settings, adjustments: new PriceAdjustments([Bonus()]))
            .RunAsync(strategy, TestContext.Current.CancellationToken);

        var thursday = strategy.Contexts.First(c => c.LastBar.Date == Thursday);
        var position = thursday.Position!;
        Assert.Equal(10, position.Quantity);
        Assert.Equal(15_010m * 10_000m / 15_000m, position.AveragePurchasePrice); // filled at 15,000 + one tick
        Assert.Equal(Wednesday, thursday.BoughtOn);
        Assert.Equal(1, thursday.DaysHeld);
        Assert.Equal(HoldingStyle.SameDay, thursday.Holding);
        Assert.Equal(0, strategy.Contexts.First(c => c.LastBar.Date == Wednesday && c.Position is not null).DaysHeld);

        // Wednesday ends with 7 shares at 15,000; Thursday starts with 10 at 10,000 and 5,000 in cash: the same value.
        Assert.Equal(result.Days[0].EndEquity, result.Days[1].StartEquity);
        Assert.Contains(result.Notes, n => n.Contains("단주 현금 5000", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Backtest_WithoutATable_CarriesThePositionAsBefore()
    {
        var data = new InMemoryMinuteBarSource()
            .Add(A, Wednesday, [BacktestTestKit.Flat(A, Wednesday, "09:00", 15_000m), BacktestTestKit.Flat(A, Wednesday, "09:01", 15_000m)])
            .Add(A, Thursday, [BacktestTestKit.Flat(A, Thursday, "09:00", 10_000m)]);
        var strategy = new ScriptedStrategy(c =>
            c.LastBar.Date == Wednesday && c.LastBar.Time == BacktestTestKit.T("09:00") ? BacktestTestKit.Buy(c, 7) : null);

        await BacktestTestKit.RunAsync(data, strategy, BacktestTestKit.Settings());

        var thursday = strategy.Contexts.First(c => c.LastBar.Date == Thursday);
        Assert.Equal((7, 15_010m), (thursday.Position!.Quantity, thursday.Position.AveragePurchasePrice));
        Assert.Empty(thursday.DailyBars);
        Assert.Null(thursday.Rank);
    }

    [Fact]
    public async Task BacktestRun_TakesTheAdjustmentTable_AndRefusesAMissingOrBrokenOne()
    {
        var data = Path.Combine(_root, "data");
        var output = new StringWriter();
        Assert.Equal(BacktestCommandLine.ExitOk, await BacktestCommandLine.RunAsync(
            ["generate-synthetic", "--out", data, "--symbols", A, "--from", "2026-12-18", "--days", "2", "--seed", "7"],
            output, new StringWriter(), cancellationToken: TestContext.Current.CancellationToken));

        var table = Path.Combine(_root, "factors.csv");
        File.WriteAllBytes(table, PriceAdjustmentFile.ToBytes([Split()]));
        async Task<(int Code, string Output, string Error)> Run(string path)
        {
            var o = new StringWriter();
            var e = new StringWriter();
            var code = await BacktestCommandLine.RunAsync(
                ["run", "--data", data, "--out", Path.Combine(_root, "out"), "--strategy", "framework-check-do-nothing", "--cash", "10000000", "--adjustments", path],
                o, e, cancellationToken: TestContext.Current.CancellationToken);
            return (code, o.ToString(), e.ToString());
        }

        var ok = await Run(table);
        Assert.Equal(BacktestCommandLine.ExitOk, ok.Code);
        Assert.Contains("가격 조정 계수 표", ok.Output, StringComparison.Ordinal);

        Assert.Equal(BacktestCommandLine.ExitUsage, (await Run(Path.Combine(_root, "missing.csv"))).Code);

        File.WriteAllText(table, "not a table\n");
        var broken = await Run(table);
        Assert.Equal(BacktestCommandLine.ExitFailed, broken.Code);
        Assert.Contains("--adjustments", broken.Error, StringComparison.Ordinal);
    }

    // ---- the context ----

    private static DailyBar Daily(string symbol, DateOnly day, decimal close) => new(symbol, day, close, close, close, close, 1_000);

    [Fact]
    public void DayData_CountsTradingDaysHeld_FromTheBuyDay()
    {
        var day = new StrategyDayData(Friday, [Thursday, Tuesday, Wednesday, Friday]);

        Assert.Equal(0, day.TradingDaysSince(Friday));
        Assert.Equal(1, day.TradingDaysSince(Thursday));
        Assert.Equal(3, day.TradingDaysSince(Tuesday));
        Assert.Null(day.TradingDaysSince(new DateOnly(2026, 12, 14))); // before the first known trading day
        Assert.Null(new StrategyDayData(Friday).TradingDaysSince(Thursday));
        Assert.Equal(0, new StrategyDayData(Friday).TradingDaysSince(Friday));
    }

    [Fact]
    public void DailyBarHistory_GivesFinishedDaysOnly_AdjustedToTheMorning_WithoutALaterFactor()
    {
        var days = new Dictionary<DateOnly, IReadOnlyDictionary<string, DailyBar>>
        {
            [Tuesday] = new Dictionary<string, DailyBar> { [A] = Daily(A, Tuesday, 14_000m), [B] = Daily(B, Tuesday, 1_000m) },
            [Wednesday] = new Dictionary<string, DailyBar> { [A] = Daily(A, Wednesday, 15_000m) },
            [Thursday] = new Dictionary<string, DailyBar> { [A] = Daily(A, Thursday, 10_500m) },
            [Friday] = new Dictionary<string, DailyBar> { [A] = Daily(A, Friday, 11_000m) }
        };
        var table = new PriceAdjustments([Bonus()]);
        var history = new DailyBarHistory(days.Keys, d => days.GetValueOrDefault(d), table);

        // Wednesday morning: Thursday's factor is not known yet, and nothing of Wednesday is in it.
        var wednesday = history.Before(A, Wednesday);
        Assert.Equal([14_000m], wednesday.Select(b => b.Close));

        // Thursday morning: the earlier days in Thursday's prices.
        var r = table.AsOf(Thursday).Cumulative(A, Wednesday);
        var thursday = history.Before(A, Thursday);
        Assert.Equal([14_000m * r, 15_000m * r], thursday.Select(b => b.Close));
        Assert.Equal(Math.Round(1_000m / r, MidpointRounding.AwayFromZero), thursday[0].Volume);

        // Friday morning: Thursday's own bar is already in Thursday's prices; at most two days asked.
        Assert.Equal([15_000m * r, 10_500m], history.Before(A, Friday, maxDays: 2).Select(b => b.Close));
        Assert.Equal([1_000m], history.Before(B, Friday).Select(b => b.Close));
    }

    [Fact]
    public void Context_CarriesDailyBarsRankBuyDateAndDaysHeld()
    {
        var bar = BacktestTestKit.Flat(A, Friday, "09:30", 11_000m);
        var held = new Position(A, "", 10, 10_000m, 11_000m, 110_000m, 10_000m, 10m) { BoughtOn = Wednesday, Holding = HoldingStyle.Days };
        var balance = new AccountBalance(0m, 0m, 110_000m, 0m, 10_000m, [held], DateTimeOffset.UnixEpoch);
        var dailyAsked = 0;
        var day = new StrategyDayData(
            Friday,
            [Wednesday, Thursday],
            symbol =>
            {
                dailyAsked++;
                return [Daily(symbol, Thursday, 10_500m)];
            },
            new Dictionary<string, int> { [A] = 7 });

        var context = StrategyContextFactory.Create([bar], new SessionSummary(11_000m, 11_000m, 11_000m, 1, null), balance, TimeZoneInfo.Utc, day);

        Assert.Equal(0, dailyAsked); // read only when a rule looks
        Assert.Equal((Wednesday, 2, (HoldingStyle?)HoldingStyle.Days, 7), (context.BoughtOn!.Value, context.DaysHeld!.Value, context.Holding, context.Rank!.Value));
        Assert.Equal(10_500m, Assert.Single(context.DailyBars).Close);
        Assert.Equal(1, dailyAsked);
    }

    [Fact]
    public void Context_ForABrokersBalance_TakesTheBuyDateFromTheOrderRecords()
    {
        var bar = BacktestTestKit.Flat(A, Friday, "09:30", 11_000m);
        var held = new Position(A, "삼성전자", 10, 10_000m, 11_000m, 110_000m, 10_000m, 10m); // a broker's balance says nothing of it
        var balance = new AccountBalance(0m, 0m, 110_000m, null, 10_000m, [held], DateTimeOffset.UnixEpoch);
        var day = new StrategyDayData(Friday, [Thursday], holdings: s => s == A ? new HoldingInfo(A, Thursday, HoldingStyle.Rebalance) : null);

        var context = StrategyContextFactory.Create([bar], new SessionSummary(11_000m, 11_000m, 11_000m, 1, null), balance, TimeZoneInfo.Utc, day);
        Assert.Equal((Thursday, 1, (HoldingStyle?)HoldingStyle.Rebalance), (context.BoughtOn!.Value, context.DaysHeld!.Value, context.Holding));

        var withoutDay = StrategyContextFactory.Create([bar], new SessionSummary(11_000m, 11_000m, 11_000m, 1, null), balance, TimeZoneInfo.Utc);
        Assert.Null(withoutDay.BoughtOn);
        Assert.Null(withoutDay.DaysHeld);
        Assert.Empty(withoutDay.DailyBars);
    }
}
