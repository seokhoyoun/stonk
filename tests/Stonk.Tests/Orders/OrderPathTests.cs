using Stonk.Core.Models;
using Stonk.Core.Trading;
using Stonk.Tests.TestDoubles;
using Stonk.Worker;
using Stonk.Worker.Orders;

namespace Stonk.Tests.Orders;

/// <summary>
/// The worker's order path end to end, on fakes: every order goes through
/// RiskGuard (kill switch, limits), the order records and the DryRun gate;
/// fills are followed by order query; the flatten cancels before it sells.
/// </summary>
public sealed class OrderPathTests
{
    private const string A = "005930";
    private static readonly DateOnly Wednesday = new(2026, 12, 16);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly FakeTimeProvider _time = FakeTimeProvider.FromKst(2026, 12, 16, 10, 0);

    private static OrderRequest Buy(string id, int quantity = 10, string symbol = A) =>
        new(symbol, OrderSide.Buy, OrderType.Market, quantity, 0m, id, "test");

    private static OrderRequest Sell(string id, int quantity = 10, string symbol = A) =>
        new(symbol, OrderSide.Sell, OrderType.Market, quantity, 0m, id, "test");

    private OrderPathKit Live(RiskConfig? risk = null, WorkerOptions? options = null, string? folder = null) =>
        new(_time, OrderSubmissionGate.LiveForTests(), risk, options, folder: folder);

    private static void Hold(OrderPathKit kit, int quantity, decimal average, decimal current, string symbol = A)
    {
        kit.Broker.Positions.RemoveAll(p => p.Symbol == symbol);
        if (quantity > 0)
        {
            kit.Broker.Positions.Add(new Position(symbol, symbol, quantity, average, current, quantity * current, quantity * (current - average), 0m));
        }
    }

    /// <summary>Sends a buy, lets the broker fill it and lets the monitor see the fill.</summary>
    private async Task<LedgerOrder> BuyAndFillAsync(OrderPathKit kit, string id, int quantity, decimal price, decimal commission = 0m)
    {
        var outcome = await kit.Executor.SubmitAsync(Buy(id, quantity), OrderPurpose.Signal, price, kit.Balance, Ct);
        Assert.Equal(LedgerOrderState.Open, outcome.Record!.State);
        kit.Management.Accept(outcome.Record.OrderId!, Buy(id, quantity));
        kit.Management.Fill(outcome.Record.OrderId!, quantity, price, commission);
        await kit.Monitor.PollAsync(Wednesday, Ct);
        Hold(kit, quantity, price, price);
        return kit.Ledger.Find(id)!;
    }

    [Fact]
    public async Task WithDryRunOn_NoOrderReachesTheBroker_AndNoCancelReachesIt()
    {
        using var kit = new OrderPathKit(_time); // DryRun, as the worker starts
        Hold(kit, 10, 1_000m, 1_000m);

        var buy = await kit.Executor.SubmitAsync(Buy("dry-buy"), OrderPurpose.Signal, 1_000m, kit.Balance, Ct);
        _time.Advance(TimeSpan.FromMinutes(1));
        var sell = await kit.Executor.SubmitAsync(Sell("dry-sell"), OrderPurpose.Signal, 1_000m, kit.Balance, Ct);
        var cancel = await kit.GatedManagement.CancelOrderAsync("some-order", Ct);

        Assert.Empty(kit.Broker.Orders);
        Assert.Empty(kit.Management.CancelRequests);
        Assert.False(cancel.Accepted);
        Assert.All([buy, sell], o =>
        {
            Assert.True(o.Result.IsDryRun);
            Assert.Equal(LedgerOrderState.NotSent, o.Record!.State);
        });
        Assert.False(kit.Monitor.HasWork); // DryRun orders are never followed
    }

    [Fact]
    public async Task WithDryRunOn_TheFlattenSendsNothing()
    {
        using var kit = new OrderPathKit(_time);
        _time.SetKst(2026, 12, 16, 15, 16);
        Hold(kit, 10, 1_000m, 1_000m);

        await kit.Flattener.RunAsync(kit.Balance, Ct);

        Assert.Empty(kit.Broker.Orders);
        Assert.Empty(kit.Management.CancelRequests);
    }

    [Fact]
    public async Task WithTheKillSwitchOn_NothingIsSent_NotEvenTheFlattensSell()
    {
        var risk = new RiskConfig { TradingEnabled = false };
        using var kit = Live(risk);
        Hold(kit, 10, 1_000m, 1_000m);

        var buy = await kit.Executor.SubmitAsync(Buy("killed-buy"), OrderPurpose.Signal, 1_000m, kit.Balance, Ct);
        var sell = await kit.Executor.SubmitAsync(Sell("killed-sell"), OrderPurpose.Signal, 1_000m, kit.Balance, Ct);

        Assert.All([buy, sell], o =>
        {
            Assert.False(o.ReachedBroker);
            Assert.Null(o.Record);
            Assert.Contains("kill switch", o.Result.Message, StringComparison.Ordinal);
        });
        Assert.Empty(kit.Broker.Orders);
        Assert.Equal(2, kit.Journal.Orders.Count); // refusals are journaled too
    }

    [Fact]
    public async Task PastTheDailyLossLimit_BuysAreRefused_SellsGoThrough()
    {
        using var kit = Live(new RiskConfig { MaxDailyLoss = 50_000m });
        Hold(kit, 10, 10_000m, 4_000m);
        kit.Broker.UnrealizedPnL = -60_000m;

        var buy = await kit.Executor.SubmitAsync(Buy("over-limit-buy"), OrderPurpose.Signal, 4_000m, kit.Balance, Ct);
        var sell = await kit.Executor.SubmitAsync(Sell("over-limit-sell"), OrderPurpose.Signal, 4_000m, kit.Balance, Ct);

        Assert.False(buy.ReachedBroker);
        Assert.Contains("Daily loss limit", buy.Result.Message, StringComparison.Ordinal);
        Assert.Equal(LedgerOrderState.Open, sell.Record!.State);
        Assert.Equal(Sell("over-limit-sell"), Assert.Single(kit.Broker.Orders));
    }

    [Fact]
    public async Task TheDailyOrderLimit_StopsBuys_ButNotSells()
    {
        using var kit = Live(new RiskConfig { MaxOrdersPerDay = 1 });
        Hold(kit, 10, 1_000m, 1_000m);

        var first = await kit.Executor.SubmitAsync(Buy("first"), OrderPurpose.Signal, 1_000m, kit.Balance, Ct);
        _time.Advance(TimeSpan.FromMinutes(1));
        var second = await kit.Executor.SubmitAsync(Buy("second"), OrderPurpose.Signal, 1_000m, kit.Balance, Ct);
        var sell = await kit.Executor.SubmitAsync(Sell("sell"), OrderPurpose.Signal, 1_000m, kit.Balance, Ct);

        Assert.True(first.ReachedBroker);
        Assert.False(second.ReachedBroker);
        Assert.Contains("Daily order limit", second.Result.Message, StringComparison.Ordinal);
        Assert.True(sell.ReachedBroker);
        Assert.Equal(["first", "sell"], kit.Broker.Orders.Select(o => o.ClientOrderId));
    }

    [Fact]
    public async Task AnOrderIdentifierOnRecord_IsNeverSentAgain_EvenAfterARestart()
    {
        var root = Path.Combine(Path.GetTempPath(), $"stonk-order-path-restart-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(root);
            var folder = Path.Combine(root, "orders");
            using (var before = Live(folder: folder))
            {
                var first = await before.Executor.SubmitAsync(Buy("once"), OrderPurpose.Signal, 1_000m, before.Balance, Ct);
                Assert.True(first.ReachedBroker);
                _time.Advance(TimeSpan.FromMinutes(1));
                var again = await before.Executor.SubmitAsync(Buy("once"), OrderPurpose.Signal, 1_000m, before.Balance, Ct);
                Assert.Equal(OrderExecutor.DuplicateOrderCode, again.Result.BrokerReturnCode);
                Assert.Single(before.Broker.Orders);
            }

            _time.Advance(TimeSpan.FromMinutes(1));
            using var after = Live(folder: folder); // a new process on the same records
            var afterRestart = await after.Executor.SubmitAsync(Buy("once"), OrderPurpose.Signal, 1_000m, after.Balance, Ct);

            Assert.Equal(OrderExecutor.DuplicateOrderCode, afterRestart.Result.BrokerReturnCode);
            Assert.Empty(after.Broker.Orders);
            Assert.Equal(LedgerOrderState.Open, after.Ledger.Find("once")!.State);
            Assert.True(after.Monitor.HasWork); // the open order is followed again
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task AnOrderWhoseOutcomeIsUnknown_StopsEveryOrder_UntilItIsResolved()
    {
        using var kit = Live();
        Hold(kit, 10, 1_000m, 1_000m);
        kit.Broker.Answer = r => kit.Broker.Result(r, false, null, OrderExecutor.UnknownOutcomeCode);

        var lost = await kit.Executor.SubmitAsync(Buy("lost"), OrderPurpose.Signal, 1_000m, kit.Balance, Ct);
        kit.Broker.Answer = null;
        var sell = await kit.Executor.SubmitAsync(Sell("blocked-sell"), OrderPurpose.Signal, 1_000m, kit.Balance, Ct);

        Assert.Equal(LedgerOrderState.Unknown, lost.Record!.State);
        Assert.Equal(OrderExecutor.UnresolvedOrderCode, sell.Result.BrokerReturnCode);
        Assert.Single(kit.Broker.Orders);
    }

    [Fact]
    public async Task Fills_AreFollowedByOrderQuery_AndGiveTheDaysRealizedProfit()
    {
        using var kit = Live();

        var bought = await BuyAndFillAsync(kit, "buy", 10, 1_000m, commission: 10m);
        Assert.Equal(LedgerOrderState.Filled, bought.State);
        Assert.Equal(10, Assert.Single(kit.Ledger.Positions).Quantity);

        _time.Advance(TimeSpan.FromMinutes(1));
        var sell = await kit.Executor.SubmitAsync(Sell("sell"), OrderPurpose.Signal, 1_100m, kit.Balance, Ct);
        var orderId = sell.Record!.OrderId!;
        kit.Management.Accept(orderId, Sell("sell"));
        kit.Management.Fill(orderId, 4, 1_100m);
        await kit.Monitor.PollAsync(Wednesday, Ct);
        Assert.Equal((LedgerOrderState.Open, 4), (kit.Ledger.Find("sell")!.State, kit.Ledger.Find("sell")!.FilledQuantity));

        kit.Management.Fill(orderId, 10, 1_100m, commission: 10m, tax: 20m);
        await kit.Monitor.PollAsync(Wednesday, Ct);

        Assert.Equal(LedgerOrderState.Filled, kit.Ledger.Find("sell")!.State);
        Assert.Empty(kit.Ledger.Positions);
        // 11,000 sold - 10,000 cost - 10 buy commission - 10 sell commission - 20 tax
        Assert.Equal(960m, kit.Ledger.RealizedPnLToday);
        Assert.False(kit.Monitor.HasWork);
    }

    [Fact]
    public async Task ARulesOrderThatDoesNotFillInTime_IsCancelled()
    {
        using var kit = Live(options: new WorkerOptions { UnfilledOrderLifetimeSeconds = 60 });
        var outcome = await kit.Executor.SubmitAsync(Buy("slow"), OrderPurpose.Signal, 1_000m, kit.Balance, Ct);
        kit.Management.Accept(outcome.Record!.OrderId!, Buy("slow"));

        await kit.Monitor.PollAsync(Wednesday, Ct);
        Assert.Empty(kit.Management.CancelRequests);

        _time.Advance(TimeSpan.FromSeconds(61));
        await kit.Monitor.PollAsync(Wednesday, Ct);
        await kit.Monitor.PollAsync(Wednesday, Ct);

        Assert.Equal([outcome.Record.OrderId!], kit.Management.CancelRequests);
        Assert.Equal(LedgerOrderState.Canceled, kit.Ledger.Find("slow")!.State);
    }

    [Fact]
    public async Task TheFlatten_CancelsOpenOrdersFirst_ThenSellsWhatTheProgramBought()
    {
        using var kit = Live(options: new WorkerOptions { UnfilledOrderLifetimeSeconds = 0 });
        await BuyAndFillAsync(kit, "held", 10, 1_000m);
        _time.Advance(TimeSpan.FromMinutes(1));
        var waiting = await kit.Executor.SubmitAsync(Buy("waiting", 5), OrderPurpose.Signal, 1_000m, kit.Balance, Ct);
        kit.Management.Accept(waiting.Record!.OrderId!, Buy("waiting", 5));
        Hold(kit, 10, 1_000m, 1_000m); // shares the program held before it, or bought by hand, are not in its records

        _time.SetKst(2026, 12, 16, 15, 15);
        Assert.True(kit.Flattener.IsFlattenTime(_time.GetUtcNow()));
        var ordersBefore = kit.Broker.Orders.Count;

        // First pass: the waiting buy is cancelled, nothing is sold yet.
        await kit.Flattener.RunAsync(kit.Balance, Ct);
        Assert.Equal([waiting.Record.OrderId!], kit.Management.CancelRequests);
        Assert.Equal(ordersBefore, kit.Broker.Orders.Count);

        // The cancel is seen; the next pass sells the 10 the program bought.
        await kit.Monitor.PollAsync(Wednesday, Ct);
        Assert.Equal(LedgerOrderState.Canceled, kit.Ledger.Find("waiting")!.State);
        await kit.Flattener.RunAsync(kit.Balance, Ct);

        var flattenSell = kit.Broker.Orders[^1];
        Assert.Equal((OrderSide.Sell, OrderType.Market, 10), (flattenSell.Side, flattenSell.Type, flattenSell.Quantity));
        Assert.Equal(OrderPurpose.Flatten, kit.Ledger.Find(flattenSell.ClientOrderId!)!.Purpose);

        // The sell is open: another pass does not sell again.
        _time.Advance(TimeSpan.FromSeconds(30));
        await kit.Flattener.RunAsync(kit.Balance, Ct);
        Assert.Equal(ordersBefore + 1, kit.Broker.Orders.Count);
    }

    [Fact]
    public async Task TheFlatten_SellsOnlyWhatTheProgramBought_InPiecesUnderTheSingleOrderLimit()
    {
        using var kit = Live(new RiskConfig { MaxSingleOrderAmount = 4_000m }, new WorkerOptions { UnfilledOrderLifetimeSeconds = 0 });
        await BuyAndFillAsync(kit, "b1", 3, 1_000m);
        _time.Advance(TimeSpan.FromMinutes(1));
        await BuyAndFillAsync(kit, "b2", 3, 1_000m);
        Hold(kit, 20, 1_000m, 1_000m); // 14 more shares the program did not buy

        _time.SetKst(2026, 12, 16, 15, 16);
        await kit.Flattener.RunAsync(kit.Balance, Ct);

        var sell = kit.Broker.Orders[^1];
        Assert.Equal((OrderSide.Sell, 4), (sell.Side, sell.Quantity)); // 4 x 1,000 = the limit
        Assert.Equal(4, kit.Ledger.Orders.Where(o => o.Purpose == OrderPurpose.Flatten).Sum(o => o.Quantity));
    }

    [Fact]
    public async Task WithTheKillSwitchOn_TheFlattenSellsNothing_AndTheHoldingIsReportedAfterTheClose()
    {
        var risk = new RiskConfig();
        using var kit = Live(risk, new WorkerOptions { UnfilledOrderLifetimeSeconds = 0 });
        await BuyAndFillAsync(kit, "held", 10, 1_000m);
        var sentBefore = kit.Broker.Orders.Count;

        risk.TradingEnabled = false;
        _time.SetKst(2026, 12, 16, 15, 16);
        await kit.Flattener.RunAsync(kit.Balance, Ct);

        Assert.Equal(sentBefore, kit.Broker.Orders.Count);
        Assert.Equal(10, Assert.Single(kit.Flattener.ReportAfterClose(Wednesday)).Quantity);
    }
}
