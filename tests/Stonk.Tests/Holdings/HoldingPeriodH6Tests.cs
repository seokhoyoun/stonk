using Microsoft.Extensions.Options;
using Stonk.Backtest;
using Stonk.Backtest.Data;
using Stonk.Backtest.Reporting;
using Stonk.Core.Interfaces;
using Stonk.Core.MarketData;
using Stonk.Core.Models;
using Stonk.Core.Strategies;
using Stonk.Core.Trading;
using Stonk.Core.Trading.Simulation;
using Stonk.Tests.Backtest;
using Stonk.Tests.TestDoubles;
using Stonk.Worker.MarketData;
using Stonk.Worker.Virtual;

namespace Stonk.Tests.Holdings;

/// <summary>
/// docs/holding-period.md H6: cash-dividend accounting in SimulatedAccount, BacktestEngine, VirtualAccount,
/// and OrderLedger (15.4% withholding tax, equity on ex-date, spendable cash on pay-date or ex-date + 30 days,
/// no look-ahead when disclosed_date &gt; ex_date, server default-off, real OrderLedger untouched).
/// All prices and dividends here are made up.
/// </summary>
public sealed class HoldingPeriodH6Tests : IDisposable
{
    private const string A = "100210";
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"stonk-h6-tests-{Guid.NewGuid():N}");
    private readonly FakeTimeProvider _time = FakeTimeProvider.FromKst(2024, 2, 27, 9, 1, 5);
    private readonly LogCollector _logs = new();

    public HoldingPeriodH6Tests()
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

    private static DateOnly Day(int year, int month, int day) => new(year, month, day);

    private static PriceAdjustment CashDiv(
        string symbol,
        DateOnly exDate,
        DateOnly prevDate,
        decimal prevClose,
        decimal cashDividend,
        DateOnly? payDate = null,
        DateOnly? disclosedDate = null) =>
        new(symbol, exDate, prevDate, prevClose, prevClose, 1m, null, cashDividend, PriceAdjustmentKind.CashDividend, [])
        {
            DividendFactor = PriceAdjustmentFile.ComputeDividendFactor(prevClose, cashDividend),
            RecordDate = exDate.AddDays(1),
            PayDate = payDate,
            DisclosedDate = disclosedDate ?? exDate.AddDays(-14)
        };

    private static MinuteBar Bar(string symbol, DateOnly day, int hour, int minute, decimal price) =>
        new(symbol, day, new TimeOnly(hour, minute), price, price, price, price, 10_000);

    // ---- SimulatedAccount ----

    [Fact]
    public void SimulatedAccount_AccruesNet15Point4TaxOnExDate_AndPaysIntoCashOnPayDate()
    {
        var d1 = Day(2024, 2, 27);
        var ex = Day(2024, 2, 28);
        var pay = Day(2024, 4, 19);

        var costs = new CostSettings { CommissionRate = 0m, SellTaxRate = 0m }; // default DividendTaxRate = 0.154m
        var fills = new FillSettings { SpreadTicks = 0, SlippageTicks = 0 };
        var account = new SimulatedAccount(2_000_000m, costs, fills, SaleProceedsUse.SameDay);
        account.MarkBar(Bar(A, d1, 9, 0, 20_000m));
        Assert.Null(account.Submit(new OrderRequest(A, OrderSide.Buy, OrderType.Market, 100), d1, new TimeOnly(9, 1), out _));
        account.FillOn(d1, new TimeOnly(9, 1), new Dictionary<string, MinuteBar> { [A] = Bar(A, d1, 9, 1, 20_000m) });
        account.MarkBar(Bar(A, d1, 15, 19, 20_000m));

        Assert.Equal(0m, account.Cash);
        Assert.Equal(2_000_000m, account.Equity);

        var table = new PriceAdjustments([CashDiv(A, ex, d1, 20_000m, 1_000m, payDate: pay, disclosedDate: Day(2024, 2, 7))]);

        // Ex-dividend morning: 100 × 1,000 = 100,000 gross; 15.4% tax = 15,400; net = 84,600.
        account.StartDay();
        var exResult = account.ApplyCashDividends(table.AsOf(ex), d1);

        Assert.Single(exResult.Recognized);
        Assert.Empty(exResult.Paid);
        Assert.Equal(0m, account.Cash);
        Assert.Equal(0m, account.OrderableCash);
        Assert.Equal(84_600m, account.ReceivableDividends);

        // Ex-dividend bar trades at 19,000 (exact 1,000 drop). Equity = 1,900,000 + 84,600 = 1,984,600 (-15,400 tax only).
        account.MarkBar(Bar(A, ex, 9, 0, 19_000m));
        Assert.Equal(1_984_600m, account.Equity);
        var balance = account.BuildBalance(DateTimeOffset.UtcNow);
        Assert.Equal(0m, balance.TotalCash);
        Assert.Equal(0m, balance.OrderableCash);
        Assert.Equal(1_984_600m, balance.TotalEvaluationAmount);

        // Day before pay date: still receivable, not cash.
        account.StartDay();
        var beforePay = account.ApplyCashDividends(table.AsOf(pay.AddDays(-1)), ex);
        Assert.Empty(beforePay.Paid);
        Assert.Equal(0m, account.Cash);
        Assert.Equal(84_600m, account.ReceivableDividends);

        // Pay date: moves from receivable to spendable cash; Equity does NOT jump!
        account.StartDay();
        var onPay = account.ApplyCashDividends(table.AsOf(pay), pay.AddDays(-1));
        Assert.Single(onPay.Paid);
        Assert.Equal(84_600m, account.Cash);
        Assert.Equal(84_600m, account.OrderableCash);
        Assert.Equal(0m, account.ReceivableDividends);
        Assert.Empty(account.PendingDividends);
        Assert.Equal(1_984_600m, account.Equity);
    }

    [Fact]
    public void SimulatedAccount_UnknownPayDate_SettlesOnExDatePlus30Days_EvenAfterSellingTheShares()
    {
        var d1 = Day(2024, 2, 27);
        var ex = Day(2024, 2, 28);
        var fallbackPay = ex.AddDays(30); // 2024-03-29

        var costs = new CostSettings { CommissionRate = 0m, SellTaxRate = 0m };
        var fills = new FillSettings { SpreadTicks = 0, SlippageTicks = 0 };
        var account = new SimulatedAccount(200_000m, costs, fills, SaleProceedsUse.SameDay);
        account.MarkBar(Bar(A, d1, 9, 0, 20_000m));
        account.Submit(new OrderRequest(A, OrderSide.Buy, OrderType.Market, 10), d1, new TimeOnly(9, 1), out _);
        account.FillOn(d1, new TimeOnly(9, 1), new Dictionary<string, MinuteBar> { [A] = Bar(A, d1, 9, 1, 20_000m) });

        var table = new PriceAdjustments([CashDiv(A, ex, d1, 20_000m, 1_000m, payDate: null, disclosedDate: Day(2024, 2, 7))]);

        account.StartDay();
        account.ApplyCashDividends(table.AsOf(ex), d1);
        Assert.Equal(8_460m, account.ReceivableDividends);

        // Sell all 10 shares on ex-date at 19,000.
        account.MarkBar(Bar(A, ex, 9, 0, 19_000m));
        account.Submit(new OrderRequest(A, OrderSide.Sell, OrderType.Market, 10), ex, new TimeOnly(9, 1), out _);
        account.FillOn(ex, new TimeOnly(9, 1), new Dictionary<string, MinuteBar> { [A] = Bar(A, ex, 9, 1, 19_000m) });
        Assert.Empty(account.Positions);
        Assert.Equal(190_000m, account.Cash);
        Assert.Equal(198_460m, account.Equity);

        // Day 29 after ex-date: not yet paid.
        account.StartDay();
        account.ApplyCashDividends(table.AsOf(fallbackPay.AddDays(-1)), ex);
        Assert.Equal(190_000m, account.Cash);
        Assert.Equal(8_460m, account.ReceivableDividends);

        // Day 30 after ex-date: settled into cash even though 0 shares are held!
        account.StartDay();
        var settled = account.ApplyCashDividends(table.AsOf(fallbackPay), fallbackPay.AddDays(-1));
        Assert.Single(settled.Paid);
        Assert.Equal(198_460m, account.Cash);
        Assert.Equal(0m, account.ReceivableDividends);
        Assert.Equal(198_460m, account.Equity);
    }

    [Fact]
    public void SimulatedAccount_LateDisclosedDividend_HasZeroLookAhead_RecognizedAfterDisclosure()
    {
        var d1 = Day(2023, 12, 26);
        var ex = Day(2023, 12, 27);
        var disclosed = Day(2024, 2, 15);
        var recognized = Day(2024, 2, 16);
        var pay = Day(2024, 4, 12);

        var costs = new CostSettings { CommissionRate = 0m, SellTaxRate = 0m };
        var fills = new FillSettings { SpreadTicks = 0, SlippageTicks = 0 };
        var account = new SimulatedAccount(100_000m, costs, fills, SaleProceedsUse.SameDay);
        account.MarkBar(Bar(A, d1, 9, 0, 10_000m));
        account.Submit(new OrderRequest(A, OrderSide.Buy, OrderType.Market, 10), d1, new TimeOnly(9, 1), out _);
        account.FillOn(d1, new TimeOnly(9, 1), new Dictionary<string, MinuteBar> { [A] = Bar(A, d1, 9, 1, 10_000m) });

        var table = new PriceAdjustments([CashDiv(A, ex, d1, 10_000m, 500m, payDate: pay, disclosedDate: disclosed)]);

        // On ex-date: NOT recognized yet! Zero look-ahead in equity, cash, balance, or PendingDividends.
        account.StartDay();
        var exRes = account.ApplyCashDividends(table.AsOf(ex), d1);
        Assert.Single(exRes.Accrued);
        Assert.Empty(exRes.Recognized);
        Assert.Empty(exRes.Paid);
        Assert.Equal(0m, account.ReceivableDividends);
        Assert.Empty(account.PendingDividends);
        account.MarkBar(Bar(A, ex, 9, 0, 9_500m));
        Assert.Equal(95_000m, account.Equity);

        // On disclosure date itself: still not recognized (morning of disclosure precedes filing).
        account.StartDay();
        var discRes = account.ApplyCashDividends(table.AsOf(disclosed), ex);
        Assert.Empty(discRes.Recognized);
        Assert.Equal(0m, account.ReceivableDividends);
        Assert.Equal(95_000m, account.Equity);

        // Morning after disclosure (2024-02-16): recognized into ReceivableDividends & Equity (10 × 500 × 0.846 = 4,230).
        account.StartDay();
        var recRes = account.ApplyCashDividends(table.AsOf(recognized), disclosed);
        Assert.Single(recRes.Recognized);
        Assert.True(recRes.Recognized[0].DisclosedAfterExDate);
        Assert.Equal(4_230m, account.ReceivableDividends);
        Assert.Single(account.PendingDividends);
        Assert.Equal(0m, account.Cash);
        Assert.Equal(99_230m, account.Equity);

        // Pay date (2024-04-12): settled into cash.
        account.StartDay();
        var payRes = account.ApplyCashDividends(table.AsOf(pay), recognized);
        Assert.Single(payRes.Paid);
        Assert.Equal(4_230m, account.Cash);
        Assert.Equal(0m, account.ReceivableDividends);
        Assert.Equal(99_230m, account.Equity);
    }

    [Fact]
    public void SimulatedAccount_LateDisclosedDividendWithMissingPayDate_NeverPaysBeforeDisclosure()
    {
        // ex 2023-12-27 (+30d = 2024-01-26), but disclosed 2024-02-15 -> must not pay on 2024-01-26; pays on 2024-02-16!
        var d1 = Day(2023, 12, 26);
        var ex = Day(2023, 12, 27);
        var exPlus30 = ex.AddDays(30); // 2024-01-26 (before disclosure!)
        var disclosed = Day(2024, 2, 15);
        var recognized = Day(2024, 2, 16);

        var costs = new CostSettings { CommissionRate = 0m, SellTaxRate = 0m };
        var fills = new FillSettings { SpreadTicks = 0, SlippageTicks = 0 };
        var account = new SimulatedAccount(100_000m, costs, fills, SaleProceedsUse.SameDay);
        account.MarkBar(Bar(A, d1, 9, 0, 10_000m));
        account.Submit(new OrderRequest(A, OrderSide.Buy, OrderType.Market, 10), d1, new TimeOnly(9, 1), out _);
        account.FillOn(d1, new TimeOnly(9, 1), new Dictionary<string, MinuteBar> { [A] = Bar(A, d1, 9, 1, 10_000m) });

        var table = new PriceAdjustments([CashDiv(A, ex, d1, 10_000m, 500m, payDate: null, disclosedDate: disclosed)]);

        account.StartDay();
        account.ApplyCashDividends(table.AsOf(ex), d1);
        Assert.Equal(0m, account.Cash);
        Assert.Equal(0m, account.ReceivableDividends);

        // On ex+30 (still before disclosure): must NOT settle into cash!
        account.StartDay();
        var tooEarly = account.ApplyCashDividends(table.AsOf(exPlus30), ex);
        Assert.Empty(tooEarly.Paid);
        Assert.Equal(0m, account.Cash);
        Assert.Equal(0m, account.ReceivableDividends);

        // Morning after disclosure (2024-02-16): recognized AND settled into cash immediately!
        account.StartDay();
        var onRec = account.ApplyCashDividends(table.AsOf(recognized), exPlus30);
        Assert.Single(onRec.Recognized);
        Assert.Single(onRec.Paid);
        Assert.Equal(4_230m, account.Cash);
        Assert.Equal(0m, account.ReceivableDividends);
    }

    [Fact]
    public void SimulatedAccount_SimultaneousSplitAndCashDividend_UsesPreSplitShares_AndPreservesTotalWealth()
    {
        var d1 = Day(2024, 4, 12);
        var ex = Day(2024, 4, 15);
        var pay = Day(2024, 5, 15);

        // Zero costs and zero dividend tax to verify exact 0-won wealth conservation.
        var costs = new CostSettings { CommissionRate = 0m, SellTaxRate = 0m, DividendTaxRate = 0m };
        var fills = new FillSettings { SpreadTicks = 0, SlippageTicks = 0 };
        var account = new SimulatedAccount(200_000m, costs, fills, SaleProceedsUse.SameDay);
        account.MarkBar(Bar(A, d1, 9, 0, 20_000m));
        account.Submit(new OrderRequest(A, OrderSide.Buy, OrderType.Market, 10), d1, new TimeOnly(9, 1), out _);
        account.FillOn(d1, new TimeOnly(9, 1), new Dictionary<string, MinuteBar> { [A] = Bar(A, d1, 9, 1, 20_000m) });

        var row = new PriceAdjustment(A, ex, d1, 20_000m, 10_000m, 0.5m, 2m, 1_000m, PriceAdjustmentKind.SplitMerge, [])
        {
            DividendFactor = PriceAdjustmentFile.ComputeDividendFactor(20_000m, 1_000m),
            RecordDate = Day(2024, 4, 16),
            PayDate = pay,
            DisclosedDate = Day(2024, 3, 20)
        };
        var view = new PriceAdjustments([row]).AsOf(ex);

        account.StartDay();
        var divRes = account.ApplyCashDividends(view, d1);
        var splitRes = account.ApplyPriceAdjustments(view, d1);

        // Cash dividend used pre-split 10 shares (10 × 1,000 = 10,000); split made 20 shares at avg 10,000.
        Assert.Equal(10, Assert.Single(divRes.Recognized).Quantity);
        Assert.Equal(10_000m, account.ReceivableDividends);
        Assert.Equal(20, Assert.Single(splitRes).QuantityAfter);

        // Stock trades at theoretical ex-price 9,500: 20 × 9,500 + 10,000 = 200,000 (0 won PnL!).
        account.MarkBar(Bar(A, ex, 9, 0, 9_500m));
        Assert.Equal(200_000m, account.Equity);
    }

    // ---- BacktestEngine ----

    [Fact]
    public async Task BacktestEngine_PreservesEquityContinuity_AcrossExDateAndPayDate_AndReportsDividends()
    {
        var d1 = Day(2024, 2, 27);
        var ex = Day(2024, 2, 28);
        var pay = Day(2024, 3, 5);

        var source = new InMemoryMinuteBarSource();
        source.Add(A, d1, [Bar(A, d1, 9, 0, 20_000m), Bar(A, d1, 9, 1, 20_000m), Bar(A, d1, 15, 19, 20_000m)]);
        source.Add(A, ex, [Bar(A, ex, 9, 0, 19_000m), Bar(A, ex, 9, 1, 19_000m), Bar(A, ex, 15, 19, 19_000m)]);
        source.Add(A, pay, [Bar(A, pay, 9, 0, 19_000m), Bar(A, pay, 15, 19, 19_000m)]);

        var adjustments = new PriceAdjustments([
            CashDiv(A, ex, d1, 20_000m, 1_000m, payDate: pay, disclosedDate: Day(2024, 2, 7))
        ]);
        var dailyHistory = new DailyBarHistory(
            [d1, ex],
            d => d == d1
                ? new Dictionary<string, DailyBar> { [A] = new(A, d1, 20_000m, 20_000m, 20_000m, 20_000m, 10_000) }
                : d == ex
                    ? new Dictionary<string, DailyBar> { [A] = new(A, ex, 19_000m, 19_000m, 19_000m, 19_000m, 10_000) }
                    : null,
            adjustments);

        var settings = new BacktestSettings
        {
            InitialCash = 2_000_000m,
            FlattenAt = null, // carry overnight
            Costs = new CostSettings { CommissionRate = 0m, SellTaxRate = 0m }, // 15.4% dividend tax
            Fills = new FillSettings { SpreadTicks = 0, SlippageTicks = 0 },
            Risk = new RiskConfig { MaxSingleOrderAmount = 2_000_000m }
        };

        var observedOnExDate = new List<(decimal? PrevClose, decimal? DivAvg, decimal? DailyClose)>();
        var strategy = new DelegateStrategy(ctx =>
        {
            if (ctx.LastBar.Date == d1 && ctx.LastBar.Time == new TimeOnly(9, 0) && ctx.Position is null)
            {
                return new TradeSignal(A, OrderSide.Buy, OrderType.Market, 100, null, "buy before ex", ctx.AsOf);
            }

            if (ctx.LastBar.Date == ex && ctx.LastBar.Time == new TimeOnly(9, 0))
            {
                observedOnExDate.Add((ctx.Session.PreviousClose, ctx.DividendAdjustedAveragePrice,
                    ctx.DailyBars.Count > 0 ? ctx.DailyBars[^1].Close : null));
            }

            return null;
        });

        var engine = new BacktestEngine(source, new FixedWatchlist([A]), settings, dailyHistory, adjustments);
        var result = await engine.RunAsync(strategy, TestContext.Current.CancellationToken);

        Assert.Equal(3, result.Days.Count);

        // Day 1: bought 100 at 20,000 -> EndEquity 2,000,000, EndCash 0.
        Assert.Equal(2_000_000m, result.Days[0].EndEquity);
        Assert.Equal(0m, result.Days[0].EndCash);

        // Day 2 (ex-date): StartEquity equals Day 1 EndEquity (continuous!), EndEquity = 1,900,000 + 84,600 = 1,984,600, EndCash still 0!
        Assert.Equal(2_000_000m, result.Days[1].StartEquity);
        Assert.Equal(1_984_600m, result.Days[1].EndEquity);
        Assert.Equal(-15_400m, result.Days[1].NetPnL);
        Assert.Equal(0m, result.Days[1].EndCash);

        // Day 3 (pay-date): StartEquity = 1,984,600, EndEquity = 1,984,600, EndCash = 84,600!
        Assert.Equal(1_984_600m, result.Days[2].StartEquity);
        Assert.Equal(1_984_600m, result.Days[2].EndEquity);
        Assert.Equal(0m, result.Days[2].NetPnL);
        Assert.Equal(84_600m, result.Days[2].EndCash);

        // On ex-date morning: PreviousClose stayed 20,000 (unadjusted), while DailyBars & DividendAdjustedAveragePrice were 19,000!
        var seen = Assert.Single(observedOnExDate);
        Assert.Equal(20_000m, seen.PrevClose);
        Assert.Equal(19_000m, seen.DivAvg);
        Assert.Equal(19_000m, seen.DailyClose);

        // Summary & ReportWriter include dividend totals.
        var summary = BacktestSummary.From(result);
        Assert.Equal(100_000m, summary.DividendGross);
        Assert.Equal(15_400m, summary.DividendTax);
        Assert.Equal(84_600m, summary.DividendNet);
        Assert.Equal(84_600m, summary.DividendPaidCash);
        Assert.Equal(0m, summary.DividendReceivableEnd);
        Assert.Equal(0, summary.DividendsDisclosedAfterExDate);

        var text = ReportWriter.FormatSummary(result, summary, isFrameworkCheck: false);
        Assert.Contains("현금 배당:", text, StringComparison.Ordinal);
        Assert.Contains("84,600원", text, StringComparison.Ordinal);
    }

    // ---- VirtualAccount & server defaults ----

    [Fact]
    public void VirtualAccount_AccruesPersistsAcrossRestart_AndSettlesCashDividends_OnlyWhenDryRunAndSourceProvideThem()
    {
        var d1 = Day(2024, 2, 27);
        var ex = Day(2024, 2, 28);
        var pay = Day(2024, 4, 19);
        var vFolder = Path.Combine(_root, "stonk-worker", "virtual");

        var table = new PriceAdjustments([CashDiv(A, ex, d1, 20_000m, 1_000m, payDate: pay, disclosedDate: Day(2024, 2, 7))]);
        var source = new FixedPriceAdjustmentSource(table);

        VirtualAccount CreateVirtual(IPriceAdjustmentSource adj)
        {
            var risk = new RiskConfig
            {
                MarketSession = new MarketSessionConfig { FlattenBeforeClose = false }
            };
            var gate = OrderSubmissionGate.DryRun;
            var opts = new VirtualTradingOptions
            {
                RecordsDirectory = vFolder,
                InitialCash = 2_000_000m,
                Costs = new CostSettings { CommissionRate = 0m, SellTaxRate = 0m },
                Fills = new FillSettings { SpreadTicks = 0, SlippageTicks = 0 }
            };
            return new VirtualAccount(
                Options.Create(opts),
                Options.Create(risk),
                gate,
                _time,
                _logs.For<VirtualAccount>(),
                adj);
        }

        // Day 1: buy 100 shares at 20,000.
        var v1 = CreateVirtual(source);
        v1.OpenDay(d1);
        v1.OnBars([Bar(A, d1, 9, 0, 20_000m)]);
        var sub = v1.Submit(new OrderRequest(A, OrderSide.Buy, OrderType.Market, 100, ClientOrderId: "v-buy-1"),
            OrderPurpose.Signal, _time.GetUtcNow());
        Assert.True(sub.Accepted);
        v1.OnBars([Bar(A, d1, 9, 1, 20_000m)]);
        Assert.Equal(0m, v1.Cash);
        Assert.Equal(100, Assert.Single(v1.Positions).Quantity);

        // Day 2 (ex-date): dividend accrued into ReceivableDividends; virtual cash stays 0.
        _time.SetKst(2024, 2, 28, 8, 50);
        v1.OpenDay(ex);
        Assert.Equal(0m, v1.Cash);
        Assert.Equal(84_600m, v1.ReceivableDividends);
        Assert.Single(v1.PendingDividends);
        Assert.Single(v1.DividendsToday);
        v1.OnBars([Bar(A, ex, 9, 0, 19_000m)]);
        Assert.Equal(1_984_600m, v1.Balance().TotalEvaluationAmount);

        // Simulate worker restart on ex-date: PendingDividends & ReceivableDividends survive reload!
        var restarted = CreateVirtual(source);
        Assert.Equal(ex, restarted.Day);
        Assert.Equal(0m, restarted.Cash);
        Assert.Equal(84_600m, restarted.ReceivableDividends);
        Assert.Single(restarted.PendingDividends);
        Assert.Equal(1_984_600m, restarted.Balance().TotalEvaluationAmount);

        // Pay date: dividend settles into virtual cash!
        _time.SetKst(2024, 4, 19, 8, 50);
        restarted.OpenDay(pay);
        Assert.Equal(84_600m, restarted.Cash);
        Assert.Equal(0m, restarted.ReceivableDividends);
        Assert.Empty(restarted.PendingDividends);
        Assert.Equal("paid", Assert.Single(restarted.DividendsToday).EventKind);
    }

    [Fact]
    public void ServerDefaultOff_FilePriceAdjustmentSourceReturnsEmpty_AndOrderLedgerIgnoresCashDividendOnlyRows()
    {
        var d1 = Day(2024, 2, 27);
        var ex = Day(2024, 2, 28);
        var tableFile = Path.Combine(_root, "factors.csv");
        File.WriteAllBytes(tableFile, PriceAdjustmentFile.ToBytes([
            CashDiv(A, ex, d1, 20_000m, 1_000m, payDate: Day(2024, 4, 19), disclosedDate: Day(2024, 2, 7))
        ]));

        // Default MarketDataOptions has BasePriceEstimateEnabled = false -> returns Empty without reading disk.
        var defaultOpts = new MarketDataOptions { AdjustmentsFile = tableFile };
        Assert.False(defaultOpts.BasePriceEstimateEnabled);
        var offSource = new FilePriceAdjustmentSource(Options.Create(defaultOpts), _logs.For<FilePriceAdjustmentSource>());
        Assert.Same(PriceAdjustments.Empty, offSource.Current);

        // When enabled, FilePriceAdjustmentSource reads the v2 file with cash dividends cleanly!
        var onOpts = new MarketDataOptions { BasePriceEstimateEnabled = true, AdjustmentsFile = tableFile };
        var onSource = new FilePriceAdjustmentSource(Options.Create(onOpts), _logs.For<FilePriceAdjustmentSource>());
        Assert.Equal(1, onSource.Current.Count);

        // Real OrderLedger does NOT alter positions or realized PnL on cash-dividend-only rows (docs/holding-period.md 5.6).
        var ledgerFolder = Path.Combine(_root, "stonk-worker", "orders");
        var ledger = new OrderLedger(ledgerFolder, _time, _logs.For<OrderLedger>(), onSource);
        ledger.OpenDay(d1);
        var req = new OrderRequest(A, OrderSide.Buy, OrderType.Market, 10, 0m, "real-buy-1", "test");
        ledger.RecordIntent(req, OrderPurpose.Signal, _time.GetUtcNow(), isDryRun: false, holding: HoldingStyle.Days);
        ledger.RecordResult("real-buy-1", LedgerOrderState.Open, "brk-1", "ok", null);
        ledger.RecordStatus("real-buy-1", new OrderStatusReport(
            "brk-1", A, OrderSide.Buy, OrderType.Market, BrokerOrderStatus.Filled, "FILLED",
            10, 0m, 10, 200_000m, 100m, 0m, _time.GetUtcNow(), _time.GetUtcNow()));

        _time.SetKst(2024, 2, 28, 8, 30);
        var nextDay = new OrderLedger(ledgerFolder, _time, _logs.For<OrderLedger>(), onSource);
        nextDay.OpenDay(ex);
        Assert.Equal(new BookPosition(A, 10, 200_000m, 100m), Assert.Single(nextDay.Positions));
        Assert.Equal(0m, nextDay.RealizedPnLToday);
    }

    private sealed class DelegateStrategy(Func<StrategyContext, TradeSignal?> eval) : ITradingStrategy
    {
        public string Name => "test-delegate";

        public Task<TradeSignal?> EvaluateAsync(StrategyContext context, CancellationToken cancellationToken = default) =>
            Task.FromResult(eval(context));
    }
}
