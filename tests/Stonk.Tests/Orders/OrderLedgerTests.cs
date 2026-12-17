using Stonk.Core.Models;
using Stonk.Core.Trading;
using Stonk.Tests.TestDoubles;

namespace Stonk.Tests.Orders;

/// <summary>
/// The program's own order records: written before an order is sent, kept on
/// disk, and enough to rebuild orders, positions and the day's realized profit
/// and loss after a restart or a crash.
/// </summary>
public sealed class OrderLedgerTests : IDisposable
{
    private const string A = "005930";
    private static readonly DateOnly Wednesday = new(2026, 12, 16);
    private static readonly DateOnly Thursday = new(2026, 12, 17);

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"stonk-ledger-tests-{Guid.NewGuid():N}");
    private readonly FakeTimeProvider _time = FakeTimeProvider.FromKst(2026, 12, 16, 9, 1, 5);
    private readonly LogCollector _logs = new();

    public OrderLedgerTests()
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

    private string FileOf(DateOnly day) => Path.Combine(Folder, $"orders-{day:yyyy-MM-dd}.jsonl");

    /// <summary>A ledger on the folder, as a newly started process would have.</summary>
    private OrderLedger Open(DateOnly? day = null, string? folder = null)
    {
        var ledger = new OrderLedger(folder ?? Folder, _time, _logs.For<OrderLedger>());
        ledger.OpenDay(day ?? Wednesday);
        return ledger;
    }

    private static OrderRequest Buy(string id, int quantity = 50, decimal price = 0m, string symbol = A) =>
        new(symbol, OrderSide.Buy, price > 0 ? OrderType.Limit : OrderType.Market, quantity, price, id, "test");

    private static OrderRequest Sell(string id, int quantity = 50, string symbol = A) =>
        new(symbol, OrderSide.Sell, OrderType.Market, quantity, 0m, id, "test");

    private OrderStatusReport Report(
        string orderId, OrderSide side, BrokerOrderStatus status, int quantity, int filled, decimal price,
        decimal commission = 0m, decimal tax = 0m, string symbol = A) =>
        new(orderId, symbol, side, OrderType.Market, status, status.ToString().ToUpperInvariant(), quantity, 0m,
            filled, filled * price, commission, tax, _time.GetUtcNow(), filled > 0 ? _time.GetUtcNow() : null);

    /// <summary>Sends an order through the ledger the way the order path does: intent, accepted, filled.</summary>
    private void Fill(OrderLedger ledger, OrderRequest request, decimal price, decimal commission, decimal tax = 0m, decimal? costBasis = null)
    {
        ledger.RecordIntent(request, OrderPurpose.Signal, _time.GetUtcNow(), isDryRun: false, costBasis);
        ledger.RecordResult(request.ClientOrderId!, LedgerOrderState.Open, "broker-" + request.ClientOrderId, "accepted", null);
        ledger.RecordStatus(request.ClientOrderId!, Report(
            "broker-" + request.ClientOrderId, request.Side, BrokerOrderStatus.Filled, request.Quantity, request.Quantity, price, commission, tax, request.Symbol));
    }

    [Fact]
    public void AnOrder_IsOnDiskBeforeItIsSent_AndEachStepIsAnotherLine()
    {
        var ledger = Open();

        var intended = ledger.RecordIntent(Buy("order-1", price: 70_000m), OrderPurpose.Signal, _time.GetUtcNow(), isDryRun: false);

        Assert.True(ledger.IsPersistent);
        Assert.Equal(LedgerOrderState.Intended, intended.State);
        var lines = File.ReadAllLines(FileOf(Wednesday));
        Assert.Equal(2, lines.Length); // the day's opening positions, then the order
        Assert.Contains("\"type\":\"Opening\"", lines[0], StringComparison.Ordinal);
        Assert.Contains("\"type\":\"Intent\"", lines[1], StringComparison.Ordinal);
        Assert.Contains("\"id\":\"order-1\"", lines[1], StringComparison.Ordinal);

        ledger.RecordResult("order-1", LedgerOrderState.Open, "broker-1", "accepted", null);
        ledger.RecordStatus("order-1", Report("broker-1", OrderSide.Buy, BrokerOrderStatus.Working, 50, 20, 70_000m, 210m));
        ledger.RecordStatus("order-1", Report("broker-1", OrderSide.Buy, BrokerOrderStatus.Filled, 50, 50, 70_000m, 525m));

        Assert.Equal(5, File.ReadAllLines(FileOf(Wednesday)).Length);
        var order = ledger.Find("order-1")!;
        Assert.Equal((LedgerOrderState.Filled, "broker-1", 50, 3_500_000m, 525m), (order.State, order.OrderId, order.FilledQuantity, order.FilledAmount, order.Commission));
        Assert.True(order.IsFinal);
        Assert.Equal(new BookPosition(A, 50, 3_500_000m, 525m), Assert.Single(ledger.Positions));
    }

    [Fact]
    public void RealizedProfit_IsTheBacktestsNumber_ForTheSameFills()
    {
        // docs/backtest.md, the hand calculation: buy 50 at 10,010 (commission 251),
        // sell 50 at 10,190 (commission 255, tax 1,019) leaves +7,475 won.
        var ledger = Open();

        Fill(ledger, Buy("buy-1"), price: 10_010m, commission: 251m);
        Assert.Equal(0m, ledger.RealizedPnLToday); // nothing is realized by a buy
        Fill(ledger, Sell("sell-1"), price: 10_190m, commission: 255m, tax: 1_019m);

        Assert.Equal(7_475m, ledger.RealizedPnLToday);
        Assert.Empty(ledger.Positions);
    }

    [Fact]
    public void APartialSale_TakesItsShareOfTheCostAndOfTheBuyCommission()
    {
        var ledger = Open();
        Fill(ledger, Buy("buy-1", 100), price: 10_000m, commission: 500m);

        // 40 of 100 sold in two fills of the same order: 30, then 10 more.
        ledger.RecordIntent(Sell("sell-1", 40), OrderPurpose.Signal, _time.GetUtcNow(), isDryRun: false);
        ledger.RecordResult("sell-1", LedgerOrderState.Open, "broker-s", "accepted", null);
        ledger.RecordStatus("sell-1", Report("broker-s", OrderSide.Sell, BrokerOrderStatus.Working, 40, 30, 10_500m, commission: 150m, tax: 600m));
        ledger.RecordStatus("sell-1", Report("broker-s", OrderSide.Sell, BrokerOrderStatus.Filled, 40, 40, 10_500m, commission: 200m, tax: 800m));

        // 40 x (10,500 - 10,000) = 20,000 gross; minus 200 (40% of the buy commission), 200 and 800.
        Assert.Equal(18_800m, ledger.RealizedPnLToday);
        Assert.Equal(new BookPosition(A, 60, 600_000m, 300m), Assert.Single(ledger.Positions));
    }

    [Fact]
    public void AfterARestart_OrdersPositionsAndRealizedProfitAreAllBack()
    {
        var before = Open();
        Fill(before, Buy("buy-1", 100), price: 10_000m, commission: 500m);
        Fill(before, Sell("sell-1", 40), price: 10_500m, commission: 200m, tax: 800m);
        before.RecordIntent(Buy("buy-2", 10, 9_900m), OrderPurpose.Signal, _time.GetUtcNow(), isDryRun: false);
        before.RecordResult("buy-2", LedgerOrderState.Open, "broker-b2", "accepted", null);
        before.RecordCancelRequested("buy-2");
        before.RecordIntent(Buy("dry-1", 1), OrderPurpose.Signal, _time.GetUtcNow(), isDryRun: true);
        before.RecordResult("dry-1", LedgerOrderState.NotSent, null, "DRYRUN", null);

        var after = Open(); // a new process on the same folder

        Assert.Equal(before.Orders, after.Orders);
        Assert.Equal(before.Positions, after.Positions);
        Assert.Equal(18_800m, after.RealizedPnLToday);
        Assert.Equal(LedgerOrderState.Open, after.Find("buy-2")!.State);
        Assert.NotNull(after.Find("buy-2")!.CancelRequestedAt);
        Assert.True(after.Find("dry-1")!.IsDryRun);
        Assert.False(after.HasUnresolvedOrders);
        Assert.False(after.HadUnknownOutcomeToday);

        // The duplicate guard survives too: the same identifier cannot be written down twice.
        Assert.Throws<InvalidOperationException>(() => after.RecordIntent(Buy("buy-2", 10, 9_900m), OrderPurpose.Signal, _time.GetUtcNow(), false));
    }

    /// <summary>
    /// The process dies after writing the order down and before the broker's answer
    /// is on record. On the next start nobody knows whether an order exists.
    /// </summary>
    [Fact]
    public void AnOrderCutOffMidSend_IsUnknownAfterTheRestart_UntilItIsFoundOrShownNotToExist()
    {
        var before = Open();
        before.RecordIntent(Buy("buy-1", 10), OrderPurpose.Signal, _time.GetUtcNow(), isDryRun: false);
        before.RecordIntent(Sell("sell-9", 5), OrderPurpose.Signal, _time.GetUtcNow(), isDryRun: false);
        before.RecordIntent(Buy("dry-1", 1), OrderPurpose.Signal, _time.GetUtcNow(), isDryRun: true);

        var after = Open();

        Assert.Equal(LedgerOrderState.Unknown, after.Find("buy-1")!.State);
        Assert.Equal("interrupted", after.Find("buy-1")!.Code);
        Assert.Equal(LedgerOrderState.NotSent, after.Find("dry-1")!.State); // a DryRun order was never going anywhere
        Assert.True(after.HasUnresolvedOrders);
        Assert.Null(after.RealizedPnLToday); // not knowable while an order's fate is open
        Assert.Equal(2, _logs.Entries.Count(e => e.Message.StartsWith("ORDER OUTCOME UNKNOWN after a restart", StringComparison.Ordinal)));

        // The broker's order list shows one of them; the other is nowhere.
        after.RecordFound("buy-1", "broker-1");
        after.RecordStatus("buy-1", Report("broker-1", OrderSide.Buy, BrokerOrderStatus.Filled, 10, 10, 70_000m, 105m));
        after.RecordNotCreated("sell-9", "not in the broker's open or closed orders");

        Assert.False(after.HasUnresolvedOrders);
        Assert.True(after.HadUnknownOutcomeToday); // the day keeps the mark
        Assert.Equal(0m, after.RealizedPnLToday);
        Assert.Equal(LedgerOrderState.NotCreated, after.Find("sell-9")!.State);
        Assert.Equal(10, Assert.Single(after.Positions).Quantity);

        // And all of that is on disk as well.
        var again = Open();
        Assert.Equal(after.Orders, again.Orders);
        Assert.True(again.HadUnknownOutcomeToday);
        Assert.False(again.HasUnresolvedOrders);
    }

    [Fact]
    public void AnUnknownOutcomeRecordedWhileRunning_IsKeptTheSameWay()
    {
        var ledger = Open();
        ledger.RecordIntent(Buy("buy-1", 10), OrderPurpose.Signal, _time.GetUtcNow(), isDryRun: false);
        ledger.RecordResult("buy-1", LedgerOrderState.Unknown, null, "unknown-outcome", "no answer");

        Assert.True(ledger.HasUnresolvedOrders);
        Assert.True(Open().HasUnresolvedOrders);
        Assert.Null(Open().RealizedPnLToday);
    }

    [Fact]
    public void AHalfWrittenLastLine_IsDropped_AndTheFileGoesOn()
    {
        var before = Open();
        Fill(before, Buy("buy-1", 10), price: 70_000m, commission: 105m);
        File.AppendAllText(FileOf(Wednesday), "{\"type\":\"Intent\",\"at\":\"2026-12-16T00:0"); // the process died here

        var after = Open();

        Assert.True(after.IsPersistent);
        Assert.Single(after.Orders);
        Assert.Contains(_logs.Entries, e => e.Message.Contains("half-written line", StringComparison.Ordinal));
        Fill(after, Sell("sell-1", 10), price: 71_000m, commission: 107m, tax: 1_420m);

        // Every line of the file is a whole record again.
        var again = Open();
        Assert.True(again.IsPersistent);
        Assert.Equal(2, again.Orders.Count);
        Assert.Equal(10 * 1_000m - 105m - 107m - 1_420m, again.RealizedPnLToday);
    }

    [Fact]
    public void ADamagedFile_IsNotGuessedAt_TheLedgerSaysItCannotKeepRecords()
    {
        var before = Open();
        Fill(before, Buy("buy-1", 10), price: 70_000m, commission: 105m);
        var lines = File.ReadAllLines(FileOf(Wednesday));
        lines[1] = "this is not a record";
        File.WriteAllLines(FileOf(Wednesday), lines);

        var after = Open();

        Assert.False(after.IsPersistent);
        Assert.Contains("could not be read", after.Problem, StringComparison.Ordinal);
        Assert.Contains(_logs.Entries, e => e.Message.StartsWith("ORDER RECORDS ARE NOT BEING KEPT", StringComparison.Ordinal));
    }

    [Fact]
    public void WhenAnOrderCannotBeWrittenDown_RecordingItFails_SoThatItIsNotSent()
    {
        var ledger = Open();
        Directory.Delete(Folder, recursive: true); // the disk went away

        Assert.Throws<OrderLedgerException>(() => ledger.RecordIntent(Buy("buy-1"), OrderPurpose.Signal, _time.GetUtcNow(), isDryRun: false));

        Assert.Null(ledger.Find("buy-1"));
        Assert.False(ledger.IsPersistent);
    }

    [Fact]
    public void WithoutAStateFolder_NothingIsCreated_AndTheLedgerWorksInMemoryAndSaysSo()
    {
        var folder = Path.Combine(_root, "not-installed", "orders");
        var ledger = Open(folder: folder);

        var order = ledger.RecordIntent(Buy("dry-1"), OrderPurpose.Signal, _time.GetUtcNow(), isDryRun: true);

        Assert.False(ledger.IsPersistent);
        Assert.Equal($"the parent folder of '{folder}' does not exist.", ledger.Problem);
        Assert.Equal("dry-1", order.ClientOrderId);
        Assert.False(Directory.Exists(Path.Combine(_root, "not-installed")));
        Assert.False(new OrderLedger(null, _time, _logs.For<OrderLedger>()).IsPersistent);
    }

    [Fact]
    public void TheNextDay_StartsWithYesterdaysPositions_AndNoRealizedProfit()
    {
        var wednesday = Open();
        Fill(wednesday, Buy("buy-1", 100), price: 10_000m, commission: 500m);
        Fill(wednesday, Sell("sell-1", 40), price: 10_500m, commission: 200m, tax: 800m);

        // The same process runs into the next day.
        _time.SetKst(2026, 12, 17, 8, 59);
        wednesday.OpenDay(Thursday);

        Assert.Empty(wednesday.Orders);
        Assert.Equal(0m, wednesday.RealizedPnLToday);
        Assert.Equal(new BookPosition(A, 60, 600_000m, 300m), Assert.Single(wednesday.Positions));
        Assert.True(File.Exists(FileOf(Thursday)));

        // A process started on a later day, after days without a file, finds them too.
        Fill(wednesday, Sell("sell-2", 10), price: 10_100m, commission: 50m, tax: 202m);
        var monday = Open(new DateOnly(2026, 12, 21));
        Assert.Equal(new BookPosition(A, 50, 500_000m, 250m), Assert.Single(monday.Positions));
        Assert.Equal(0m, monday.RealizedPnLToday);
    }

    [Fact]
    public void SellingSharesTheProgramDidNotBuy_UsesTheAccountsAveragePrice_OrAdmitsItDoesNotKnow()
    {
        var known = Open();
        Fill(known, Sell("sell-1", 10), price: 71_000m, commission: 100m, tax: 1_400m, costBasis: 70_000m);
        Assert.Equal(10 * 1_000m - 100m - 1_400m, known.RealizedPnLToday);

        var unknown = Open(Thursday);
        Fill(unknown, Sell("sell-2", 10), price: 71_000m, commission: 100m, tax: 1_400m);
        Assert.Null(unknown.RealizedPnLToday);
        Assert.Null(Open(Thursday).RealizedPnLToday); // and still not after a restart
    }

    [Fact]
    public void AnOlderReport_NeverTakesFillsBack_AndAFinishedOrderStaysFinished()
    {
        var ledger = Open();
        ledger.RecordIntent(Buy("buy-1", 50), OrderPurpose.Signal, _time.GetUtcNow(), isDryRun: false);
        ledger.RecordResult("buy-1", LedgerOrderState.Open, "broker-1", "accepted", null);
        ledger.RecordStatus("buy-1", Report("broker-1", OrderSide.Buy, BrokerOrderStatus.Canceled, 50, 20, 70_000m, 210m));

        ledger.RecordStatus("buy-1", Report("broker-1", OrderSide.Buy, BrokerOrderStatus.Working, 50, 0, 70_000m));

        var order = ledger.Find("buy-1")!;
        Assert.Equal((LedgerOrderState.Canceled, 20), (order.State, order.FilledQuantity));
        Assert.Equal(30, order.RemainingQuantity);
        Assert.Equal(20, Assert.Single(ledger.Positions).Quantity);
    }

    [Fact]
    public void TheFiles_BelongToTheOwnerOnly()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // file modes are a Unix matter; the server is Linux
        }

        var ledger = Open();
        ledger.RecordIntent(Buy("buy-1"), OrderPurpose.Signal, _time.GetUtcNow(), isDryRun: false);

        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(FileOf(Wednesday)));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(Folder));
    }
}
