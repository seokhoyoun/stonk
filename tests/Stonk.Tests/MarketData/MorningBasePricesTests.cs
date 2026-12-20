using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;
using Stonk.Backtest.Data;
using Stonk.Broker.Toss;
using Stonk.Core.Feeds;
using Stonk.Core.Interfaces;
using Stonk.Core.MarketData;
using Stonk.Core.Models;
using Stonk.Core.Risk;
using Stonk.Tests.TestDoubles;
using Stonk.Worker;
using Stonk.Worker.MarketData;
using Stonk.Worker.Services;

namespace Stonk.Tests.MarketData;

/// <summary>
/// Server-side holding period step H3 (docs/holding-period.md 5.4, H3):
/// off by default, pre-open morning query window (never during session), failure logs and skips,
/// day archive format 3 carries <c>base-prices.csv</c>, and when the morning query fails for a stock,
/// <see cref="TradingHostedService"/> makes no trading decision for that stock that day.
/// </summary>
public sealed class MorningBasePricesTests
{
    private const string A = MarketDataHarness.A; // 005930
    private const string B = MarketDataHarness.B; // 000660
    private const string HeldOnly = "035420";

    private static readonly DateOnly Tuesday = new(2026, 12, 15);
    private static readonly DateOnly Wednesday = new(2026, 12, 16);
    private static readonly DateOnly Thursday = new(2026, 12, 17);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static MarketDataHarness Server(
        bool enabled = true,
        bool outbox = false,
        Action<MarketDataOptions>? configure = null,
        params string[] symbols) =>
        new(
            configure: o =>
            {
                o.BackfillEnabled = false;
                o.ExactBarsAfterClose = false;
                o.BasePriceEstimateEnabled = enabled;
                configure?.Invoke(o);
            },
            outbox: o => o.Enabled = outbox,
            symbols: symbols.Length == 0 ? [A, B] : symbols);

    [Fact]
    public async Task OffByDefault_InCodeAndInAppSettings_QueriesWritesAndBlocksNothing()
    {
        var defaults = new MarketDataOptions();
        Assert.False(defaults.BasePriceEstimateEnabled);
        Assert.Equal("/var/lib/stonk/adjustments/factors.csv", defaults.AdjustmentsFile);
        Assert.Equal(30, defaults.BasePriceQueryStartMinutesBeforeOpen);
        Assert.Equal(1, defaults.BasePriceQueryCutoffMinutesBeforeOpen);

        using var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "appsettings.json")));
        var marketData = json.RootElement.GetProperty("MarketData");
        Assert.False(marketData.GetProperty("BasePriceEstimateEnabled").GetBoolean());

        using var h = Server(enabled: false, outbox: true);
        h.Time.SetKst(2026, 12, 16, 8, 35);
        await h.TickUntilIdleAsync();

        Assert.Empty(h.PriceLimitClient.Requests);
        Assert.False(Directory.Exists(h.Storage.BasePricesDirectory));
        Assert.False(h.MorningBasePrices.IsDecisionBlocked(A, Wednesday));
    }

    [Fact]
    public async Task QueriesOnlyInPreOpenWindow_NeverOvernight_NeverDuringSession_AndSkipsHolidays()
    {
        using var h = Server(enabled: true, symbols: [A, B]);
        h.Held.Add(HeldOnly);
        h.PriceLimitClient.Limits[A] = KrxPriceLimits.ComputeLimits(70_000m);
        h.PriceLimitClient.Limits[B] = KrxPriceLimits.ComputeLimits(180_000m);
        h.PriceLimitClient.Limits[HeldOnly] = KrxPriceLimits.ComputeLimits(19_930m); // ambiguous boundary [19930, 19940]

        // Overnight (07:30): outside pre-open window -> no queries.
        h.Time.SetKst(2026, 12, 16, 7, 30);
        await h.TickUntilIdleAsync();
        Assert.Empty(h.PriceLimitClient.Requests);

        // During session (09:05): market open -> no queries.
        h.Time.SetKst(2026, 12, 16, 9, 5);
        await h.TickUntilIdleAsync();
        Assert.Empty(h.PriceLimitClient.Requests);

        // Past cutoff (08:59): too close to open -> no queries.
        h.Time.SetKst(2026, 12, 16, 8, 59);
        await h.TickUntilIdleAsync();
        Assert.Empty(h.PriceLimitClient.Requests);

        // Holiday (08:35 on a closed day): skipped.
        h.Calendar.Days[Thursday] = new TradingDay(Thursday, TradingDayStatus.Closed);
        h.Time.SetKst(2026, 12, 17, 8, 35);
        await h.TickUntilIdleAsync();
        Assert.Empty(h.PriceLimitClient.Requests);

        // Inside pre-open window (08:35 on open Wednesday): queries watchlist ∪ held symbols.
        h.Time.SetKst(2026, 12, 16, 8, 35);
        await h.TickUntilIdleAsync();

        Assert.Equal([B, A, HeldOnly], h.PriceLimitClient.Requests.Select(r => r.Symbol).ToArray());
        var saved = h.Storage.BasePriceStore.TryRead(Wednesday);
        Assert.NotNull(saved);
        Assert.Equal(3, saved.Estimates.Count);

        var estA = saved.Estimates.Single(e => e.Symbol == A);
        Assert.Equal(BasePriceEstimateStatus.Ok, estA.Status);
        Assert.Equal(70_000m, estA.BasePrice);
        Assert.Equal(1, estA.CandidateCount);

        var estHeld = saved.Estimates.Single(e => e.Symbol == HeldOnly);
        Assert.Equal(BasePriceEstimateStatus.Ok, estHeld.Status);
        Assert.Equal(19_935m, estHeld.BasePrice);
        Assert.Equal(2, estHeld.CandidateCount);
        Assert.True(estHeld.HasFlag(BasePriceEstimateFlags.Estimated));

        // Once the market opens, no more price-limit queries go out.
        h.Time.SetKst(2026, 12, 16, 9, 15);
        await h.TickUntilIdleAsync();
        Assert.Equal(3, h.PriceLimitClient.Requests.Count);
    }

    [Fact]
    public async Task Failure_LogsAndSkips_WithoutAffectingOtherSymbolsOrMinuteBarBackoff()
    {
        using var h = Server(enabled: true, symbols: [A, B]);
        h.PriceLimitClient.Limits[B] = KrxPriceLimits.ComputeLimits(180_000m);
        h.PriceLimitClient.ThrowFor = s => s == A
            ? new TossApiException(HttpStatusCode.InternalServerError, "server-error", "boom", null, "price limit query")
            : null;

        h.Time.SetKst(2026, 12, 16, 8, 35);
        await h.TickUntilIdleAsync();
        // Advance past retry pause so A exhausts its attempts and gets recorded as failed.
        h.Time.Advance(MorningBasePrices.PauseAfterFailure + TimeSpan.FromSeconds(1));
        await h.TickUntilIdleAsync();

        var saved = h.Storage.BasePriceStore.TryRead(Wednesday);
        Assert.NotNull(saved);

        var estB = saved.Estimates.Single(e => e.Symbol == B);
        Assert.Equal(BasePriceEstimateStatus.Ok, estB.Status);
        Assert.Equal(180_000m, estB.BasePrice);

        var estA = saved.Estimates.Single(e => e.Symbol == A);
        Assert.Equal(BasePriceEstimateStatus.Failed, estA.Status);
        Assert.Null(estA.BasePrice);
        Assert.True(estA.HasFlag(BasePriceEstimateFlags.QueryFailed));

        // Gate blocks A and allows B.
        Assert.True(h.MorningBasePrices.IsDecisionBlocked(A, Wednesday));
        Assert.False(h.MorningBasePrices.IsDecisionBlocked(B, Wednesday));

        // Minute-bar service warnings are untouched (no backoff triggered).
        Assert.Empty(h.Warnings);

        // Surviving a restart: fresh MorningBasePrices loads base-prices/2026-12-16.csv from disk.
        h.Restart();
        Assert.True(h.MorningBasePrices.IsDecisionBlocked(A, Wednesday));
        Assert.False(h.MorningBasePrices.IsDecisionBlocked(B, Wednesday));
    }

    [Fact]
    public async Task WhenMorningQueryFailsForAStock_TheTradingLoopMakesNoDecisionForThatStockThatDay_WhileOtherStocksTradeAndBarsStillRecord()
    {
        using var h = Server(enabled: true, symbols: [A, B]);
        h.PriceLimitClient.Limits[B] = KrxPriceLimits.ComputeLimits(70_000m);
        h.PriceLimitClient.ThrowFor = s => s == A
            ? new TossApiException(HttpStatusCode.NotFound, "stock-not-found", "missing", null, "price limit query")
            : null;

        // 1. Morning pre-open: B succeeds, A fails (404).
        h.Time.SetKst(2026, 12, 16, 8, 35);
        await h.TickUntilIdleAsync();
        Assert.True(h.MorningBasePrices.IsDecisionBlocked(A, Wednesday));
        Assert.False(h.MorningBasePrices.IsDecisionBlocked(B, Wednesday));

        // 2. Market opens: wire TradingHostedService with a strategy that always signals Buy on every symbol.
        using var kit = new OrderPathKit(h.Time, calendar: h.Calendar);
        var strategy = new AlwaysBuyStrategy();
        var sink = new ListSink();
        var workerOptions = Options.Create(new WorkerOptions
        {
            WatchSymbols = [A, B],
            BarSettleSeconds = 0,
            MaxBarEvaluationDelaySeconds = 30
        });
        var feedOptions = Options.Create(new MagicFormulaFeedOptions { Enabled = false });
        var loopLog = new CapturingLogger<TradingHostedService>();
        var loop = new TradingHostedService(
            kit.GatedBroker,
            h.Client,
            h.Calendar,
            h.Broker,
            kit.Gate,
            strategy,
            kit.RiskGuard,
            kit.Journal,
            kit.Executor,
            kit.Monitor,
            kit.Flattener,
            kit.Ledger,
            new JsonMagicFormulaFeedProvider(feedOptions, new CapturingLogger<JsonMagicFormulaFeedProvider>(), h.Time),
            Options.Create(kit.RiskConfig),
            workerOptions,
            feedOptions,
            h.Time,
            loopLog,
            barSink: sink,
            basePriceGate: h.MorningBasePrices);

        // Run two minutes during the session (09:01 and 09:02).
        h.Time.SetKst(2026, 12, 16, 9, 1, 5);
        await loop.RunMarketCycleAsync(Ct);
        h.Time.SetKst(2026, 12, 16, 9, 2, 5);
        await loop.RunMarketCycleAsync(Ct);

        // Stock A: ZERO buy signals, ZERO orders — yet its minute bars ARE still recorded.
        Assert.DoesNotContain(kit.Journal.Signals, s => s.Symbol == A);
        Assert.DoesNotContain(kit.Ledger.Orders, o => o.Symbol == A);
        Assert.Contains(sink.Bars, b => b.Symbol == A);

        // Stock B: bought normally and bars recorded.
        Assert.Contains(kit.Journal.Signals, s => s.Symbol == B && s.Side == OrderSide.Buy);
        Assert.Contains(kit.Ledger.Orders, o => o.Symbol == B && o.Side == OrderSide.Buy);
        Assert.Contains(sink.Bars, b => b.Symbol == B);

        // Warning logged once per (symbol, day).
        Assert.Single(loopLog.Entries, e => e.Message.Contains("Blocking new buy for 005930", StringComparison.Ordinal));
    }

    [Fact]
    public async Task WhenMorningQueryFailsForAHeldStock_ItsExitSellStillRuns_WhileNoBuyIsPlacedForBlockedSymbols()
    {
        using var h = Server(enabled: true, symbols: [A, B, HeldOnly]);
        h.PriceLimitClient.Limits[B] = KrxPriceLimits.ComputeLimits(70_000m);
        // Both A (held) and HeldOnly (not held) fail their morning base-price queries.
        h.PriceLimitClient.ThrowFor = s => s is A or HeldOnly
            ? new TossApiException(HttpStatusCode.NotFound, "stock-not-found", "missing", null, "price limit query")
            : null;

        h.Time.SetKst(2026, 12, 16, 8, 35);
        await h.TickUntilIdleAsync();
        Assert.True(h.MorningBasePrices.IsDecisionBlocked(A, Wednesday));
        Assert.True(h.MorningBasePrices.IsDecisionBlocked(HeldOnly, Wednesday));
        Assert.False(h.MorningBasePrices.IsDecisionBlocked(B, Wednesday));

        using var kit = new OrderPathKit(h.Time, calendar: h.Calendar);
        // A is already held (e.g. carried overnight); strategy exits held positions and buys unheld ones.
        kit.Broker.Positions.Add(new Position(A, "삼성전자", 5, 70_000m, 68_000m, 340_000m, -10_000m, -2.86m));
        var strategy = new SellHeldBuyUnheldStrategy();
        var workerOptions = Options.Create(new WorkerOptions
        {
            WatchSymbols = [A, B, HeldOnly],
            BarSettleSeconds = 0,
            MaxBarEvaluationDelaySeconds = 30
        });
        var feedOptions = Options.Create(new MagicFormulaFeedOptions { Enabled = false });
        var loopLog = new CapturingLogger<TradingHostedService>();
        var loop = new TradingHostedService(
            kit.GatedBroker,
            h.Client,
            h.Calendar,
            h.Broker,
            kit.Gate,
            strategy,
            kit.RiskGuard,
            kit.Journal,
            kit.Executor,
            kit.Monitor,
            kit.Flattener,
            kit.Ledger,
            new JsonMagicFormulaFeedProvider(feedOptions, new CapturingLogger<JsonMagicFormulaFeedProvider>(), h.Time),
            Options.Create(kit.RiskConfig),
            workerOptions,
            feedOptions,
            h.Time,
            loopLog,
            basePriceGate: h.MorningBasePrices);

        h.Time.SetKst(2026, 12, 16, 9, 1, 5);
        await loop.RunMarketCycleAsync(Ct);

        // Held stock A (blocked): exit sell IS NOT blocked — both signal and sell order go through.
        Assert.Contains(kit.Journal.Signals, s => s.Symbol == A && s.Side == OrderSide.Sell);
        Assert.Contains(kit.Ledger.Orders, o => o.Symbol == A && o.Side == OrderSide.Sell);

        // Unheld blocked stock HeldOnly: buy IS blocked — no signal, no order.
        Assert.DoesNotContain(kit.Journal.Signals, s => s.Symbol == HeldOnly);
        Assert.DoesNotContain(kit.Ledger.Orders, o => o.Symbol == HeldOnly);

        // Unheld unblocked stock B: buy proceeds normally.
        Assert.Contains(kit.Journal.Signals, s => s.Symbol == B && s.Side == OrderSide.Buy);
        Assert.Contains(kit.Ledger.Orders, o => o.Symbol == B && o.Side == OrderSide.Buy);
    }

    [Fact]
    public async Task WhenOffByDefault_TheGateNeverBlocksBuysEvenWithoutMorningEstimates()
    {
        using var h = Server(enabled: false, symbols: [A]);
        using var kit = new OrderPathKit(h.Time, calendar: h.Calendar);
        var strategy = new AlwaysBuyStrategy();
        var workerOptions = Options.Create(new WorkerOptions
        {
            WatchSymbols = [A],
            BarSettleSeconds = 0,
            MaxBarEvaluationDelaySeconds = 30
        });
        var feedOptions = Options.Create(new MagicFormulaFeedOptions { Enabled = false });
        var loop = new TradingHostedService(
            kit.GatedBroker,
            h.Client,
            h.Calendar,
            h.Broker,
            kit.Gate,
            strategy,
            kit.RiskGuard,
            kit.Journal,
            kit.Executor,
            kit.Monitor,
            kit.Flattener,
            kit.Ledger,
            new JsonMagicFormulaFeedProvider(feedOptions, new CapturingLogger<JsonMagicFormulaFeedProvider>(), h.Time),
            Options.Create(kit.RiskConfig),
            workerOptions,
            feedOptions,
            h.Time,
            new CapturingLogger<TradingHostedService>(),
            basePriceGate: h.MorningBasePrices);

        h.Time.SetKst(2026, 12, 16, 9, 1, 5);
        await loop.RunMarketCycleAsync(Ct);

        Assert.Contains(kit.Journal.Signals, s => s.Symbol == A && s.Side == OrderSide.Buy);
        Assert.Contains(kit.Ledger.Orders, o => o.Symbol == A && o.Side == OrderSide.Buy);
    }

    [Fact]
    public async Task DayArchiveVersionThree_CarriesBasePricesCsv_ValidatesHash_AndImportDaysExtractsIt()
    {
        using var h = Server(enabled: true, outbox: true, symbols: [A]);
        // Seed yesterday's closing minute bar (200,000) and today's 2:1 split limits (base 100,000 -> 130,000 / 70,000).
        h.Store.Write(Tuesday, A, MinuteBarFile.SourceTossCandles, [MarketDataHarness.Bar(A, Tuesday, 15, 30, 200_000m)]); // the closing bar (issue #85)
        h.PriceLimitClient.Limits[A] = KrxPriceLimits.ComputeLimits(100_000m);

        // Pre-open morning query runs and writes base-prices/2026-12-16.csv.
        h.Time.SetKst(2026, 12, 16, 8, 35);
        await h.TickUntilIdleAsync();

        var morning = h.Storage.BasePriceStore.TryRead(Wednesday);
        Assert.NotNull(morning);
        var est = Assert.Single(morning.Estimates);
        Assert.Equal(100_000m, est.BasePrice);
        Assert.Equal(200_000m, est.PreviousClose);
        Assert.Equal(0.5m, est.EstimatedFactor);
        Assert.True(est.HasFlag(BasePriceEstimateFlags.Changed));

        // Record today's minute bars and write the after-close archive.
        h.Store.Write(Wednesday, A, MinuteBarFile.SourceTossCandles, MarketDataHarness.Day(A, Wednesday, count: 2, price: 100_000m));
        h.Time.SetKst(2026, 12, 16, 16, 20);
        await h.TickUntilIdleAsync();

        var archive = Path.Combine(h.OutboxOptions.Directory, DailyArchive.FileName(Wednesday));
        Assert.True(File.Exists(archive));

        // Verify unpacked archive is version 3 with base-prices.csv.
        var unpacked = Path.Combine(h.Root, "unpacked");
        var manifest = MinuteBarBundle.Extract(archive, unpacked);
        Assert.Equal(MinuteBarBundle.FormatVersionWithDailyBars, manifest.Version);
        var bp = Assert.Single(manifest.BasePrices!);
        Assert.Equal($"bars/{Wednesday:yyyy-MM-dd}/base-prices.csv", bp.Path);
        Assert.Equal(1, bp.Rows);

        // Tampering with base-prices.csv hash is rejected.
        var manifestPath = Path.Combine(unpacked, MinuteBarBundle.ManifestName);
        var node = JsonNode.Parse(File.ReadAllText(manifestPath))!.AsObject();
        node["basePrices"]![0]!["sha256"] = new string('0', 64);
        File.WriteAllText(manifestPath, node.ToJsonString());
        Assert.Throws<MinuteBarBundleException>(() => MinuteBarBundle.VerifyDirectory(unpacked));

        // import-days extracts base-prices.csv into <data>/YYYY-MM-DD/base-prices.csv.
        var data = Path.Combine(h.Root, "research-data");
        var import = DailyArchiveImporter.Import(h.OutboxOptions.Directory, data);
        var item = Assert.Single(import.Results, r => r.Date == Wednesday);
        Assert.Equal(DailyArchiveOutcome.Added, item.Outcome);
        Assert.Contains("아침 기준가 추정 1종목", item.Detail, StringComparison.Ordinal);

        var importedPath = Path.Combine(data, Wednesday.ToString("yyyy-MM-dd"), BasePriceEstimateFile.DayFolderFileName);
        Assert.True(File.Exists(importedPath));
        var imported = BasePriceEstimateFile.Read(importedPath);
        Assert.Equal(100_000m, Assert.Single(imported.Estimates).BasePrice);
    }

    [Fact]
    public async Task LoadEffectiveAdjustments_CombinesFactorTableWithYesterdayAndTodayEstimates_AndTableWinsOnceCovered()
    {
        using var h = Server(enabled: true, symbols: [A, B]);
        var tablePath = Path.Combine(h.Root, "factors.csv");
        h.Options.AdjustmentsFile = tablePath;

        // Factor table only goes up to Tuesday (day before yesterday relative to Thursday): A had 0.5 on Tuesday.
        File.WriteAllText(tablePath,
            PriceAdjustmentFile.Header + "\n" +
            $"{A},2026-12-15,2026-12-14,200000,100000,0.5,1,,rights,\n",
            new UTF8Encoding(false));

        // Yesterday (Wednesday) morning estimate: B had 0.2 split (500,000 -> 100,000).
        // Also put an earlier estimate for Tuesday (same day as table) with a different value to prove the table wins.
        var tTue = new DateTimeOffset(2026, 12, 15, 8, 35, 0, TimeSpan.FromHours(9));
        var tWed = new DateTimeOffset(2026, 12, 16, 8, 35, 0, TimeSpan.FromHours(9));
        var tThu = new DateTimeOffset(2026, 12, 17, 8, 35, 0, TimeSpan.FromHours(9));

        h.Storage.BasePriceStore.Write(Tuesday,
        [
            new BasePriceEstimate(A, BasePriceEstimateStatus.Ok, 117_000m, 63_000m, 90_000m, 90_000m, 90_000m, 1, 200_000m, 0.45m, tTue, [BasePriceEstimateFlags.Changed])
        ]);
        h.Storage.BasePriceStore.Write(Wednesday,
        [
            new BasePriceEstimate(B, BasePriceEstimateStatus.Ok, 130_000m, 70_000m, 100_000m, 100_000m, 100_000m, 1, 500_000m, 0.2m, tWed, [BasePriceEstimateFlags.Changed])
        ]);
        // Today (Thursday) morning estimate: A had another 0.5 split (100,000 -> 50,000).
        h.Storage.BasePriceStore.Write(Thursday,
        [
            new BasePriceEstimate(A, BasePriceEstimateStatus.Ok, 65_000m, 35_000m, 50_000m, 50_000m, 50_000m, 1, 100_000m, 0.5m, tThu, [BasePriceEstimateFlags.Changed])
        ]);

        // As of Wednesday: sees Tuesday from table (0.5, NOT 0.45), Wednesday from estimate (0.2), NOT Thursday!
        var wedView = h.MorningBasePrices.LoadEffectiveAdjustments(Wednesday).AsOf(Wednesday);
        Assert.Equal(0.5m, wedView.Factor(A, Tuesday));
        Assert.Equal(0.2m, wedView.Factor(B, Wednesday));
        Assert.Equal(0.5m, wedView.Cumulative(A, new DateOnly(2026, 12, 14)));

        // As of Thursday: sees Tuesday (table 0.5) + Wednesday (estimate 0.2) + Thursday (estimate 0.5).
        var thuView = h.MorningBasePrices.LoadEffectiveAdjustments(Thursday).AsOf(Thursday);
        Assert.Equal(0.25m, thuView.Cumulative(A, new DateOnly(2026, 12, 14)));
        Assert.Equal(0.2m, thuView.Factor(B, Wednesday));

        // The book for H4: the table runs to Tuesday; A is estimated on Thursday, B on Wednesday only.
        var book = h.MorningBasePrices.LoadBasePriceBook(Thursday);
        Assert.Equal(Tuesday, book.TableThrough);
        Assert.Equal(new PreviousCloseAnswer(50_000m, PreviousCloseBasis.BasePrice), book.Answer(A, Thursday, Wednesday, 100_000m));
        Assert.Equal(PreviousCloseBasis.LastClose, book.Answer(B, Thursday, Wednesday, 100_000m).Basis); // no estimate for B this morning
        Assert.Equal(new PreviousCloseAnswer(100_000m, PreviousCloseBasis.BasePrice), h.MorningBasePrices.LoadBasePriceBook(Wednesday).Answer(B, Wednesday, Tuesday, 500_000m));

        await Task.CompletedTask;
    }

    [Fact]
    public void FilePriceAdjustmentSource_IsNoOpWhenOffOrMissingOrInvalid_AndFeedsOrderLedgerWhenEnabled()
    {
        var root = Path.Combine(Path.GetTempPath(), $"stonk-adj-source-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var tablePath = Path.Combine(root, "factors.csv");
            File.WriteAllText(tablePath,
                PriceAdjustmentFile.Header + "\n" +
                $"{A},2026-12-16,2026-12-15,100000,50000,0.5,2,,split-merge,\n",
                new UTF8Encoding(false));

            // 1. Off by default: returns Empty even when a valid table is on disk.
            var offSource = new FilePriceAdjustmentSource(
                Options.Create(new MarketDataOptions { BasePriceEstimateEnabled = false, AdjustmentsFile = tablePath }),
                new CapturingLogger<FilePriceAdjustmentSource>());
            Assert.Same(PriceAdjustments.Empty, offSource.Current);

            // 2. Enabled with missing file: returns Empty without error.
            var missingLog = new CapturingLogger<FilePriceAdjustmentSource>();
            var missingSource = new FilePriceAdjustmentSource(
                Options.Create(new MarketDataOptions { BasePriceEstimateEnabled = true, AdjustmentsFile = Path.Combine(root, "nope.csv") }),
                missingLog);
            Assert.Same(PriceAdjustments.Empty, missingSource.Current);
            Assert.Empty(missingLog.Entries);

            // 3. Enabled with invalid file: logs once and returns Empty.
            var badPath = Path.Combine(root, "bad.csv");
            File.WriteAllText(badPath, "not-a-header\n", new UTF8Encoding(false));
            var badLog = new CapturingLogger<FilePriceAdjustmentSource>();
            var badSource = new FilePriceAdjustmentSource(
                Options.Create(new MarketDataOptions { BasePriceEstimateEnabled = true, AdjustmentsFile = badPath }),
                badLog);
            Assert.Same(PriceAdjustments.Empty, badSource.Current);
            Assert.Same(PriceAdjustments.Empty, badSource.Current);
            Assert.Single(badLog.Entries);

            // 4. Enabled with valid file: OrderLedger adjusts a carried position on day-open (H5 integration).
            var onSource = new FilePriceAdjustmentSource(
                Options.Create(new MarketDataOptions { BasePriceEstimateEnabled = true, AdjustmentsFile = tablePath }),
                new CapturingLogger<FilePriceAdjustmentSource>());
            Assert.Equal(0.5m, onSource.Current.AsOf(Wednesday).Factor(A, Wednesday));

            var time = FakeTimeProvider.FromKst(2026, 12, 15, 10, 0);
            var ordersDir = Path.Combine(root, "orders");
            var ledger = new Stonk.Core.Trading.OrderLedger(ordersDir, time, new CapturingLogger<Stonk.Core.Trading.OrderLedger>(), onSource);
            ledger.OpenDay(Tuesday);
            var buy = new OrderRequest(A, OrderSide.Buy, OrderType.Market, 10, 0m, "buy-1", "test buy");
            ledger.RecordIntent(buy, Stonk.Core.Trading.OrderPurpose.Signal, time.GetUtcNow(), isDryRun: false, holding: HoldingStyle.Days);
            ledger.RecordResult("buy-1", Stonk.Core.Trading.LedgerOrderState.Open, "BRK-1", "accepted", null);
            ledger.RecordStatus("buy-1", new OrderStatusReport(
                "BRK-1", A, OrderSide.Buy, OrderType.Market, BrokerOrderStatus.Filled, "FILLED",
                10, 0m, 10, 1_000_000m, 0m, 0m, time.GetUtcNow(), time.GetUtcNow()));
            Assert.Equal(10, Assert.Single(ledger.Positions).Quantity);

            // Next day opens after midnight: 2:1 split (factor 0.5) doubles quantity 10 -> 20 and halves avg price 100,000 -> 50,000.
            time.SetKst(2026, 12, 16, 0, 1);
            ledger.OpenDay(Wednesday);
            var adjusted = Assert.Single(ledger.Positions);
            Assert.Equal(20, adjusted.Quantity);
            Assert.Equal(50_000m, adjusted.AveragePrice);

            // 5. Replacing the table on disk reloads automatically without restart.
            File.WriteAllText(tablePath,
                PriceAdjustmentFile.Header + "\n" +
                $"{A},2026-12-16,2026-12-15,100000,50000,0.5,2,,split-merge,\n" +
                $"{B},2026-12-17,2026-12-16,200000,100000,0.5,2,,split-merge,\n",
                new UTF8Encoding(false));
            Assert.Equal(0.5m, onSource.Current.AsOf(Thursday).Factor(B, Thursday));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    private sealed class AlwaysBuyStrategy : ITradingStrategy
    {
        public string Name => "always-buy-test";

        public List<string> EvaluatedSymbols { get; } = [];

        public Task<TradeSignal?> EvaluateAsync(StrategyContext context, CancellationToken cancellationToken = default)
        {
            EvaluatedSymbols.Add(context.Symbol);
            return Task.FromResult<TradeSignal?>(new TradeSignal(
                context.Symbol, OrderSide.Buy, OrderType.Market, 1, null, "test signal", context.AsOf));
        }
    }

    private sealed class SellHeldBuyUnheldStrategy : ITradingStrategy
    {
        public string Name => "sell-held-buy-unheld-test";

        public Task<TradeSignal?> EvaluateAsync(StrategyContext context, CancellationToken cancellationToken = default)
        {
            if (context.Position is { Quantity: > 0 } held)
            {
                return Task.FromResult<TradeSignal?>(new TradeSignal(
                    context.Symbol, OrderSide.Sell, OrderType.Market, held.Quantity, null, "stop-loss exit", context.AsOf));
            }

            return Task.FromResult<TradeSignal?>(new TradeSignal(
                context.Symbol, OrderSide.Buy, OrderType.Market, 1, null, "new entry", context.AsOf));
        }
    }
}
