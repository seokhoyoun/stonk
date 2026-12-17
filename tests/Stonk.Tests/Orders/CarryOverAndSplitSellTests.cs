using Stonk.Core.Models;
using Stonk.Core.Risk;
using Stonk.Core.Trading;
using Stonk.Tests.TestDoubles;
using Stonk.Worker;
using Stonk.Worker.Orders;

namespace Stonk.Tests.Orders;

/// <summary>
/// Two gaps of the order path, on fakes:
///   1. real orders that had not ended when the day changed stay on record on the
///      new day, are followed, and block orders while their outcome is unknown;
///   2. a rule's sell over the single-order limit is sold in parts under it, never
///      refused because of the limit (buys keep the limit).
/// </summary>
public sealed class CarryOverAndSplitSellTests : IDisposable
{
    private const string A = "005930";
    private static readonly DateOnly Wednesday = new(2026, 12, 16);
    private static readonly DateOnly Thursday = new(2026, 12, 17);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly FakeTimeProvider _time = FakeTimeProvider.FromKst(2026, 12, 16, 15, 0);
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"stonk-carry-over-tests-{Guid.NewGuid():N}");

    public CarryOverAndSplitSellTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private string Folder => Path.Combine(_root, "orders");

    private static OrderRequest Buy(string id, int quantity = 10, string symbol = A) =>
        new(symbol, OrderSide.Buy, OrderType.Market, quantity, 0m, id, "test");

    private static OrderRequest Sell(string id, int quantity = 10, string symbol = A) =>
        new(symbol, OrderSide.Sell, OrderType.Market, quantity, 0m, id, "test");

    private OrderPathKit Live(RiskConfig? risk = null) =>
        new(_time, OrderSubmissionGate.LiveForTests(), risk, new WorkerOptions { UnfilledOrderLifetimeSeconds = 0 }, folder: Folder);

    private static void Hold(OrderPathKit kit, int quantity, decimal average, decimal current, string symbol = A)
    {
        kit.Broker.Positions.RemoveAll(p => p.Symbol == symbol);
        if (quantity > 0)
        {
            kit.Broker.Positions.Add(new Position(symbol, symbol, quantity, average, current, quantity * current, quantity * (current - average), 0m));
        }
    }

    // ---- Gap 1: orders that had not ended when the day changed

    [Fact]
    public async Task AnOpenBuyOfYesterday_IsCarriedOver_ItsFillIsBooked_AndTheFlattenSellsIt()
    {
        OrderStatusReport atTheBroker;
        using (var wednesday = Live())
        {
            var outcome = await wednesday.Executor.SubmitAsync(Buy("late-buy"), OrderPurpose.Signal, 1_000m, wednesday.Balance, Ct);
            atTheBroker = wednesday.Management.Accept(outcome.Record!.OrderId!, Buy("late-buy"));
            await wednesday.Monitor.PollAsync(Wednesday, Ct);
            Assert.Equal(LedgerOrderState.Open, wednesday.Ledger.Find("late-buy")!.State);
        }

        // The server was down from the close until the next morning; the buy filled meanwhile.
        _time.SetKst(2026, 12, 17, 9, 5);
        using var thursday = Live();
        thursday.Management.Orders[atTheBroker.OrderId] = atTheBroker;
        thursday.Management.Fill(atTheBroker.OrderId, 10, 1_000m);

        var carried = thursday.Ledger.Find("late-buy")!;
        Assert.Equal((LedgerOrderState.Open, Wednesday), (carried.State, carried.CarriedFrom));
        Assert.True(thursday.Monitor.HasWork);
        Assert.Contains(thursday.Logs.Entries, e =>
            e.Level == Microsoft.Extensions.Logging.LogLevel.Error && e.Message.Contains("ORDERS CARRIED OVER", StringComparison.Ordinal));

        await thursday.Monitor.PollAsync(Thursday, Ct);
        Assert.Equal(LedgerOrderState.Filled, thursday.Ledger.Find("late-buy")!.State);
        Assert.Equal(10, Assert.Single(thursday.Ledger.Positions).Quantity);
        Assert.False(thursday.Monitor.HasWork);

        Hold(thursday, 10, 1_000m, 1_000m);
        _time.SetKst(2026, 12, 17, 15, 16);
        await thursday.Flattener.RunAsync(thursday.Balance, Ct);
        var flatten = thursday.Broker.Orders[^1];
        Assert.Equal((OrderSide.Sell, 10), (flatten.Side, flatten.Quantity));
    }

    [Fact]
    public async Task AnUnknownOrderOfYesterday_BlocksEveryOrder_AndIsFoundInItsOwnDaysClosedList()
    {
        using (var wednesday = Live())
        {
            wednesday.Broker.Answer = r => wednesday.Broker.Result(r, false, null, OrderExecutor.UnknownOutcomeCode);
            var lost = await wednesday.Executor.SubmitAsync(Buy("lost"), OrderPurpose.Signal, 1_000m, wednesday.Balance, Ct);
            Assert.Equal(LedgerOrderState.Unknown, lost.Record!.State);
        }

        // The buy did reach the broker on Wednesday and filled there.
        var decidedAt = _time.GetUtcNow();
        _time.SetKst(2026, 12, 17, 9, 5);
        using var thursday = Live();
        thursday.Management.Accept("BROKER-WED-1", Buy("lost"), orderedAt: decidedAt.AddSeconds(1));
        thursday.Management.Fill("BROKER-WED-1", 10, 1_000m);
        Hold(thursday, 10, 1_000m, 1_000m);

        var carried = thursday.Ledger.Find("lost")!;
        Assert.Equal((LedgerOrderState.Unknown, Wednesday), (carried.State, carried.CarriedFrom));
        Assert.True(thursday.Ledger.HasUnresolvedOrders);

        var blocked = await thursday.Executor.SubmitAsync(Sell("blocked"), OrderPurpose.Signal, 1_000m, thursday.Balance, Ct);
        Assert.Equal(OrderExecutor.UnresolvedOrderCode, blocked.Result.BrokerReturnCode);
        Assert.Empty(thursday.Broker.Orders);

        // Today's list alone does not have it: it is looked for in Wednesday's, found, and its fill booked.
        await thursday.Monitor.PollAsync(Thursday, Ct);
        Assert.Contains(Wednesday, thursday.Management.ClosedListDays);
        Assert.DoesNotContain(Thursday, thursday.Management.ClosedListDays);
        var found = thursday.Ledger.Find("lost")!;
        Assert.Equal((LedgerOrderState.Filled, "BROKER-WED-1"), (found.State, found.OrderId));
        Assert.Equal(10, Assert.Single(thursday.Ledger.Positions).Quantity);

        // Settled: it no longer blocks, and an earlier day's unknown does not stop the new day's buys.
        Assert.False(thursday.Ledger.HasUnresolvedOrders);
        Assert.False(thursday.Ledger.HadUnknownOutcomeToday);
        _time.Advance(TimeSpan.FromMinutes(1));
        var buy = await thursday.Executor.SubmitAsync(Buy("next-buy", 1), OrderPurpose.Signal, 1_000m, thursday.Balance, Ct);
        Assert.Equal(LedgerOrderState.Open, buy.Record!.State);
    }

    [Fact]
    public async Task AnUnknownOrderOfYesterday_NotInItsOwnDaysList_IsOnlyThenShownNeverCreated()
    {
        using (var wednesday = Live())
        {
            wednesday.Broker.Answer = r => wednesday.Broker.Result(r, false, null, OrderExecutor.UnknownOutcomeCode);
            await wednesday.Executor.SubmitAsync(Buy("lost"), OrderPurpose.Signal, 1_000m, wednesday.Balance, Ct);
        }

        _time.SetKst(2026, 12, 17, 9, 5);
        using var thursday = Live();
        await thursday.Monitor.PollAsync(Thursday, Ct);

        Assert.Equal([Wednesday], thursday.Management.ClosedListDays);
        var settled = thursday.Ledger.Find("lost")!;
        Assert.Equal(LedgerOrderState.NotCreated, settled.State);
        Assert.Contains("2026-12-16", settled.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AnOrderCutOffMidSendYesterday_IsUnknownOnTheNewDay_AndSurvivesARestartThatDay()
    {
        using (var wednesday = Live())
        {
            wednesday.Ledger.RecordIntent(Buy("cut-off"), OrderPurpose.Signal, _time.GetUtcNow(), isDryRun: false);
            wednesday.Ledger.RecordIntent(Buy("dry", 1), OrderPurpose.Signal, _time.GetUtcNow(), isDryRun: true);
            wednesday.Ledger.RecordIntent(Buy("refused", 1), OrderPurpose.Signal, _time.GetUtcNow(), isDryRun: false);
            wednesday.Ledger.RecordResult("refused", LedgerOrderState.Refused, null, "insufficient", null);
        }

        _time.SetKst(2026, 12, 17, 9, 5);
        using (var thursday = Live())
        {
            var carried = Assert.Single(thursday.Ledger.Orders); // DryRun and ended orders are not carried
            Assert.Equal(("cut-off", LedgerOrderState.Unknown, Wednesday), (carried.ClientOrderId, carried.State, carried.CarriedFrom));
            Assert.True(thursday.Ledger.HasUnresolvedOrders);
        }

        _time.Advance(TimeSpan.FromMinutes(5));
        using var restarted = Live(); // Thursday's file is read back
        var again = Assert.Single(restarted.Ledger.Orders);
        Assert.Equal(("cut-off", LedgerOrderState.Unknown, Wednesday), (again.ClientOrderId, again.State, again.CarriedFrom));
    }

    [Fact]
    public async Task WhileRunning_TheDayChange_CarriesTheOpenOrderOver()
    {
        using var kit = Live();
        var outcome = await kit.Executor.SubmitAsync(Buy("open"), OrderPurpose.Signal, 1_000m, kit.Balance, Ct);
        kit.Management.Accept(outcome.Record!.OrderId!, Buy("open"));

        _time.SetKst(2026, 12, 17, 9, 0);
        kit.Ledger.OpenDay(Thursday);

        var carried = Assert.Single(kit.Ledger.Orders);
        Assert.Equal((LedgerOrderState.Open, Wednesday), (carried.State, carried.CarriedFrom));
        Assert.True(kit.Monitor.HasWork);
        Assert.Contains("ORDERS CARRIED OVER", kit.Logs.AllText, StringComparison.Ordinal);
    }

    // ---- Gap 2: a rule's sell over the single-order limit

    [Fact]
    public async Task ARulesSellOverTheSingleOrderLimit_IsSoldInPartsUnderIt()
    {
        using var kit = Live(new RiskConfig { MaxSingleOrderAmount = 4_000m });
        Hold(kit, 10, 900m, 1_000m); // bought under the limit, now worth 10,000

        var outcomes = await kit.Executor.SubmitSplitAsync(Sell("stonk-202612160600-005930-S"), OrderPurpose.Signal, 1_000m, kit.Balance, Ct);

        Assert.All(outcomes, o => Assert.Equal(LedgerOrderState.Open, o.Record!.State));
        Assert.Equal(
            [("stonk-202612160600-005930-S-1", 4), ("stonk-202612160600-005930-S-2", 4), ("stonk-202612160600-005930-S-3", 2)],
            kit.Broker.Orders.Select(o => (o.ClientOrderId!, o.Quantity)));
        Assert.All(kit.Broker.Orders, o => Assert.True(o.Quantity * 1_000m <= 4_000m));
    }

    [Fact]
    public async Task ABuyOverTheSingleOrderLimit_IsStillRefused_NotSplit()
    {
        using var kit = Live(new RiskConfig { MaxSingleOrderAmount = 4_000m });

        var outcomes = await kit.Executor.SubmitSplitAsync(Buy("big-buy"), OrderPurpose.Signal, 1_000m, kit.Balance, Ct);

        var refused = Assert.Single(outcomes);
        Assert.False(refused.ReachedBroker);
        Assert.Contains("exceeds cap", refused.Result.Message, StringComparison.Ordinal);
        Assert.Empty(kit.Broker.Orders);
    }

    [Fact]
    public async Task WhenAPartIsNotSent_ThePartsAfterItAreNotTried()
    {
        using var kit = Live(new RiskConfig { MaxSingleOrderAmount = 4_000m });
        Hold(kit, 10, 900m, 1_000m);
        kit.Broker.Answer = r => kit.Broker.Result(r, false, null, OrderExecutor.UnknownOutcomeCode);

        var outcomes = await kit.Executor.SubmitSplitAsync(Sell("split"), OrderPurpose.Signal, 1_000m, kit.Balance, Ct);

        Assert.Equal(LedgerOrderState.Unknown, Assert.Single(outcomes).Record!.State);
        Assert.Single(kit.Broker.Orders);
    }

    [Theory]
    [InlineData(10, 1_000, 4_000, new[] { 4, 4, 2 })]
    [InlineData(4, 1_000, 4_000, new[] { 4 })]
    [InlineData(3, 5_000, 4_000, new[] { 1, 1, 1 })] // one share above the limit is still sold, one at a time
    [InlineData(10, 1_000, 0, new[] { 10 })] // no limit
    public void TheSplitter_KeepsEachPartUnderTheLimit(int quantity, int price, int cap, int[] parts)
    {
        var split = SellSplitter.Split(Sell("s", quantity), price, cap);

        Assert.Equal(parts, split.Select(p => p.Quantity));
        int[] expectedParts = parts.Length == 1 ? [0] : Enumerable.Range(1, parts.Length).ToArray();
        Assert.Equal(expectedParts, split.Select(p => p.Part));
    }

    [Fact]
    public void RiskGuard_NeverRefusesASellBecauseOfTheLimit_AndLetsThePartsOfOneSellThroughTheCooldown()
    {
        var guard = new RiskGuard(new RiskConfig { MaxSingleOrderAmount = 4_000m }, _time);

        Assert.True(guard.EvaluateOrder(Sell("whole"), 1_000m, 0m, 0m).IsAllowed);
        Assert.False(guard.EvaluateOrder(Buy("whole-buy"), 1_000m, 0m, 0m).IsAllowed);

        var parts = SellSplitter.Split(Sell("p"), 1_000m, 4_000m);
        foreach (var part in parts)
        {
            Assert.True(guard.EvaluateOrder(part, 1_000m, 0m, 0m).IsAllowed);
            guard.RecordOrderSubmission(part.Symbol, part.Side);
        }

        // A separate sell right after is still a duplicate.
        Assert.False(guard.EvaluateOrder(Sell("again", 1), 1_000m, 0m, 0m).IsAllowed);
    }
}
