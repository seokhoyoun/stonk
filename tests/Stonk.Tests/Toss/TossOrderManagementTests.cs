using System.Net;
using Microsoft.Extensions.Logging;
using Stonk.Broker.Toss;
using Stonk.Core.Models;
using Stonk.Core.Trading;

namespace Stonk.Tests.Toss;

/// <summary>Order status and cancelling on the Toss API: what is asked, how the answers are read, and that a cancel respects DryRun.</summary>
public sealed class TossOrderManagementTests
{
    private const string Orders = "/api/v1/orders";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task OpenOrders_AreAskedInOneRequest_AndOnlyKoreanOrdersAreRead()
    {
        using var h = new TossHarness();
        h.Server.On("GET", Orders, TossExamples.OpenOrders);

        var open = await h.OrderManagement(OrderSubmissionGate.DryRun).GetOpenOrdersAsync(Ct);

        // The document's example holds a Korean order and a US one; this program trades Korean stocks only.
        var order = Assert.Single(open);
        Assert.Equal(
            new OrderStatusReport(
                TossExamples.ExampleOpenOrderId, "005930", OrderSide.Buy, OrderType.Limit, BrokerOrderStatus.Working, "PENDING",
                10, 70_000m, 0, 0m, 0m, 0m, new DateTimeOffset(2026, 3, 29, 9, 30, 0, TimeSpan.FromHours(9)), null),
            order);
        var request = Assert.Single(h.Server.ApiRequests);
        Assert.Equal(("GET", "status=OPEN", "1"), (request.Method, request.Query, request.Account!));
    }

    [Fact]
    public async Task AFilledOrder_IsReadWithItsTotals()
    {
        using var h = new TossHarness();
        h.Server.On("GET", $"{Orders}/{TossExamples.ExampleOrderId}", TossExamples.FilledOrder);

        var order = await h.OrderManagement(OrderSubmissionGate.DryRun).GetOrderAsync(TossExamples.ExampleOrderId, Ct);

        Assert.Equal(BrokerOrderStatus.Filled, order.Status);
        Assert.Equal((10, 10, 700_000m, 1_400m, 0m), (order.Quantity, order.FilledQuantity, order.FilledAmount, order.Commission, order.Tax));
        Assert.Equal(new DateTimeOffset(2026, 3, 28, 9, 31, 15, TimeSpan.FromHours(9)), order.FilledAt);
        Assert.Equal("1", Assert.Single(h.Server.ApiRequests).Account);
    }

    [Fact]
    public async Task ClosedOrders_AreAskedForOneDay_PageByPage()
    {
        using var h = new TossHarness();
        var second = TossExamples.FilledOrder.Replace(TossExamples.ExampleOrderId, "test-order-on-the-second-page", StringComparison.Ordinal);
        h.Server.OnSequence("GET", Orders,
            _ => FakeTossServer.Result($"{{\"orders\":[{TossExamples.FilledOrder}],\"nextCursor\":\"{TossExamples.ExampleCursor}\",\"hasNext\":true}}"),
            _ => FakeTossServer.Result($"{{\"orders\":[{second}],\"nextCursor\":null,\"hasNext\":false}}"));

        var closed = await h.OrderManagement(OrderSubmissionGate.DryRun).GetClosedOrdersAsync(new DateOnly(2026, 3, 28), Ct);

        Assert.Equal([TossExamples.ExampleOrderId, "test-order-on-the-second-page"], closed.Select(o => o.OrderId));
        var queries = h.Server.ApiRequests.Select(r => r.Query).ToList();
        Assert.Equal("status=CLOSED&from=2026-03-28&to=2026-03-28&limit=100", queries[0]);
        Assert.Equal("status=CLOSED&from=2026-03-28&to=2026-03-28&limit=100&cursor=" + Uri.EscapeDataString(TossExamples.ExampleCursor), queries[1]);
        Assert.Equal(2, queries.Count);
    }

    [Theory]
    // status word                 open list / one order           closed list
    [InlineData("PENDING", BrokerOrderStatus.Working, BrokerOrderStatus.Working)]
    [InlineData("PENDING_CANCEL", BrokerOrderStatus.Working, BrokerOrderStatus.Working)]
    [InlineData("PENDING_REPLACE", BrokerOrderStatus.Working, BrokerOrderStatus.Working)]
    [InlineData("PARTIAL_FILLED", BrokerOrderStatus.Working, BrokerOrderStatus.Canceled)] // ended partly filled
    [InlineData("FILLED", BrokerOrderStatus.Filled, BrokerOrderStatus.Filled)]
    [InlineData("CANCELED", BrokerOrderStatus.Canceled, BrokerOrderStatus.Canceled)]
    [InlineData("REPLACED", BrokerOrderStatus.Canceled, BrokerOrderStatus.Canceled)]
    [InlineData("REJECTED", BrokerOrderStatus.Rejected, BrokerOrderStatus.Rejected)]
    [InlineData("SOMETHING_NEW", BrokerOrderStatus.Working, BrokerOrderStatus.Working)]  // an unknown word keeps the order watched
    public void EveryStatusWordOfTheApi_HasAMeaning(string word, BrokerOrderStatus open, BrokerOrderStatus closed)
    {
        Assert.Equal(open, TossOrderManagementClient.MapStatus(word, fromClosedList: false));
        Assert.Equal(closed, TossOrderManagementClient.MapStatus(word, fromClosedList: true));
    }

    [Fact]
    public async Task ACancel_IsPostedForThatOrder_WithTheAccountHeader()
    {
        using var h = new TossHarness();
        h.Server.On("POST", $"{Orders}/{TossExamples.ExampleOrderId}/cancel", TossExamples.CancelAccepted);

        var result = await h.OrderManagement(OrderSubmissionGate.LiveForTests()).CancelOrderAsync(TossExamples.ExampleOrderId, Ct);

        Assert.True(result.Accepted);
        var request = Assert.Single(h.Server.ApiRequests);
        Assert.Equal(("POST", "{}", "1"), (request.Method, request.Body!, request.Account!));
    }

    [Fact]
    public async Task WithDryRunOn_ACancelIsNeverSent_NeitherThroughTheGateNorByTheAdapterItself()
    {
        using var h = new TossHarness();
        h.Server.On("POST", $"{Orders}/{TossExamples.ExampleOrderId}/cancel", TossExamples.CancelAccepted);
        var adapter = h.OrderManagement(OrderSubmissionGate.DryRun);
        var gated = new DryRunOrderManagementClient(adapter, OrderSubmissionGate.DryRun, h.Logs.For<DryRunOrderManagementClient>());

        var throughTheGate = await gated.CancelOrderAsync(TossExamples.ExampleOrderId, Ct);
        var directly = await adapter.CancelOrderAsync(TossExamples.ExampleOrderId, Ct);

        Assert.Equal((false, DryRunOrderManagementClient.DryRunCode), (throughTheGate.Accepted, throughTheGate.Code));
        Assert.Equal((false, TossOrderManagementClient.DryRunBlockedCode), (directly.Accepted, directly.Code));
        Assert.Empty(h.Server.Requests); // not even a token request
    }

    [Theory]
    [InlineData(409, "already-filled")]
    [InlineData(409, "already-canceled")]
    [InlineData(409, "already-processing")]
    [InlineData(422, "cancel-restricted")]
    [InlineData(422, "order-hours-closed")]
    public async Task ACancelTheApiRefuses_SaysWhy_AndIsNotRepeatedHere(int status, string code)
    {
        using var h = new TossHarness();
        h.Server.On("POST", $"{Orders}/{TossExamples.ExampleOrderId}/cancel", _ => FakeTossServer.Error((HttpStatusCode)status, code));

        var result = await h.OrderManagement(OrderSubmissionGate.LiveForTests()).CancelOrderAsync(TossExamples.ExampleOrderId, Ct);

        Assert.Equal((false, code), (result.Accepted, result.Code));
        Assert.Single(h.Server.ApiRequests);
    }

    [Fact]
    public async Task ACancelWithNoUsableAnswer_IsReportedAsUnknown_ForTheCallerToTryAgain()
    {
        using var h = new TossHarness();
        h.Server.On("POST", $"{Orders}/{TossExamples.ExampleOrderId}/cancel", _ => FakeTossServer.Error(HttpStatusCode.InternalServerError, "internal-error"));

        var result = await h.OrderManagement(OrderSubmissionGate.LiveForTests()).CancelOrderAsync(TossExamples.ExampleOrderId, Ct);

        Assert.Equal((false, TossOrderManagementClient.UnknownCode), (result.Accepted, result.Code));
    }

    [Fact]
    public async Task OrderQueries_NeedAnAccount_AndLogNothingSecret()
    {
        using var h = new TossHarness(accountSeq: null);
        h.Server.On("GET", "/api/v1/accounts", """[{"accountNo":"12345678901","accountSeq":1,"accountType":"BROKERAGE"},{"accountNo":"12345678902","accountSeq":2,"accountType":"BROKERAGE"}]""");
        var client = h.OrderManagement(OrderSubmissionGate.LiveForTests());

        await Assert.ThrowsAsync<TossAccountSelectionException>(() => client.GetOpenOrdersAsync(Ct));
        await Assert.ThrowsAsync<TossAccountSelectionException>(() => client.CancelOrderAsync(TossExamples.ExampleOrderId, Ct));

        Assert.Empty(h.Server.RequestsTo("GET", Orders));
        Assert.Contains(h.Logs.Entries, e => e.Level == LogLevel.Error);
        h.AssertNothingSecretWasLogged("12345678901", "12345678902", TossExamples.ExampleOrderId);
    }
}
