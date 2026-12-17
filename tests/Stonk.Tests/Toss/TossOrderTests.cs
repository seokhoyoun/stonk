using System.Net;
using Microsoft.Extensions.Logging;
using Stonk.Broker.Toss;
using Stonk.Core.Models;
using Stonk.Core.Trading;
using Stonk.Tests.TestDoubles;

namespace Stonk.Tests.Toss;

/// <summary>
/// Orders. There is no paper-trading server, so what these tests pin is what
/// keeps real money safe: nothing is sent while DryRun is on, every order has an
/// idempotency key, an order whose answer never came is only ever repeated as the
/// very same request, and when the outcome stays unknown no further order goes out.
/// </summary>
public sealed class TossOrderTests
{
    private const string Orders = "/api/v1/orders";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static OrderRequest LimitBuy(string clientOrderId = "my-order-001") =>
        new("005930", OrderSide.Buy, OrderType.Limit, 10, 70_000m, clientOrderId, "test");

    // ---- DryRun

    [Fact]
    public async Task WithDryRunOn_TheProgramsBroker_NeverCallsTheOrderEndpoint_NorAnythingElse()
    {
        using var h = new TossHarness();
        h.Server.On("POST", Orders, TossExamples.OrderCreated);
        var broker = new DryRunBrokerClient(h.Broker(OrderSubmissionGate.DryRun), OrderSubmissionGate.DryRun, h.Logs.For<DryRunBrokerClient>(), h.Time);

        var result = await broker.PlaceOrderAsync(LimitBuy(), Ct);

        Assert.True(result.IsDryRun);
        Assert.Equal(DryRunBrokerClient.DryRunReturnCode, result.BrokerReturnCode);
        Assert.StartsWith("DRYRUN-", result.OrderId, StringComparison.Ordinal);
        Assert.Empty(h.Server.Requests); // not even a token request
        Assert.Contains(h.Logs.Entries, e => e.Message.StartsWith("[DRY-RUN] Order not sent to the broker", StringComparison.Ordinal));
    }

    [Fact]
    public async Task WithDryRunOn_TheAdapterItselfAlsoRefuses_ShouldAnOrderEverReachIt()
    {
        using var h = new TossHarness();
        h.Server.On("POST", Orders, TossExamples.OrderCreated);

        var result = await h.Broker(OrderSubmissionGate.DryRun).PlaceOrderAsync(LimitBuy(), Ct);

        Assert.False(result.Success);
        Assert.True(result.IsDryRun);
        Assert.Equal(TossBrokerClient.DryRunBlockedReturnCode, result.BrokerReturnCode);
        Assert.Empty(h.Server.Requests);
        Assert.Single(h.Logs.Entries, e => e.Level == LogLevel.Error && e.Message.Contains("It was NOT sent", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("true", null)]
    [InlineData("maybe", null)]
    [InlineData(null, "true")]
    [InlineData("", "")]
    public async Task EveryValueButFalse_KeepsTheOrderEndpointUntouched(string? environmentValue, string? settingsValue)
    {
        using var h = new TossHarness();
        h.Server.On("POST", Orders, TossExamples.OrderCreated);
        var gate = OrderSubmissionGate.Parse(environmentValue, settingsValue, legacyKisValue: "false");
        var broker = new DryRunBrokerClient(h.Broker(gate), gate, h.Logs.For<DryRunBrokerClient>(), h.Time);

        await broker.PlaceOrderAsync(LimitBuy(), Ct);

        Assert.Empty(h.Server.RequestsTo("POST", Orders));
    }

    // ---- a real order (DryRun off)

    [Fact]
    public async Task AnOrder_IsSentInTheDocumentedShape_WithItsClientOrderId_AndTheAccountHeader()
    {
        using var h = new TossHarness();
        h.Server.On("POST", Orders, TossExamples.OrderCreated);

        var result = await h.Broker(OrderSubmissionGate.LiveForTests()).PlaceOrderAsync(LimitBuy(), Ct);

        var request = Assert.Single(h.Server.RequestsTo("POST", Orders));
        Assert.Equal(TossExamples.KrLimitBuyBody, request.Body); // the document's own example request
        Assert.Equal("1", request.Account);
        Assert.Equal("test-access-token-1", request.Bearer);

        Assert.True(result.Success);
        Assert.False(result.IsDryRun);
        Assert.Equal(TossExamples.ExampleOrderId, result.OrderId);
        Assert.Equal(TossBrokerClient.AcceptedReturnCode, result.BrokerReturnCode);
        Assert.Contains("Accepted is not filled", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AMarketOrder_HasNoPrice_AndASell_SaysSell()
    {
        using var h = new TossHarness();
        h.Server.On("POST", Orders, TossExamples.OrderCreated);

        await h.Broker(OrderSubmissionGate.LiveForTests()).PlaceOrderAsync(
            new OrderRequest("005930", OrderSide.Sell, OrderType.Market, 3, 0m, "stonk-202612160001-005930-S"), Ct);

        Assert.Equal(
            """{"clientOrderId":"stonk-202612160001-005930-S","symbol":"005930","side":"SELL","orderType":"MARKET","quantity":"3"}""",
            Assert.Single(h.Server.RequestsTo("POST", Orders)).Body);
    }

    [Fact]
    public async Task AnOrderWithoutAnIdentifier_GetsOne_SoThatItCanBeRepeatedSafely()
    {
        using var h = new TossHarness();
        h.Server.On("POST", Orders, TossExamples.OrderCreated);

        await h.Broker(OrderSubmissionGate.LiveForTests()).PlaceOrderAsync(LimitBuy(clientOrderId: null!), Ct);

        Assert.Matches("^\\{\"clientOrderId\":\"[0-9a-f]{32}\",", Assert.Single(h.Server.RequestsTo("POST", Orders)).Body!);
    }

    [Fact]
    public void TheIdentifierASignalGets_FitsTheApisRule()
    {
        var request = new TradeSignal("005930", OrderSide.Buy, OrderType.Market, 1, null, "test",
            new DateTimeOffset(2026, 12, 16, 9, 1, 0, TimeSpan.FromHours(9))).ToOrderRequest();

        // At most 36 characters of letters, digits, '-' and '_' (OpenAPI, clientOrderId).
        Assert.Equal("stonk-202612160001-005930-B", request.ClientOrderId);
        Assert.Matches("^[A-Za-z0-9_-]{1,36}$", request.ClientOrderId!);
    }

    [Theory]
    // Refusals from the official document: the API says no and says why. Nothing was created.
    [InlineData(422, "insufficient-buying-power")]
    [InlineData(422, "order-hours-closed")]
    [InlineData(422, "investor-exchange-not-integrated")]
    [InlineData(422, "idempotency-key-conflict")]
    [InlineData(409, "opposite-pending-order-exists")]
    [InlineData(400, "invalid-request")]
    [InlineData(403, "ip-not-allowed")]
    public async Task ARefusal_IsReportedOnce_AndIsNotRepeated(int status, string code)
    {
        using var h = new TossHarness();
        h.Server.On("POST", Orders, _ => FakeTossServer.Error((HttpStatusCode)status, code, "거절 사유"));
        var broker = h.Broker(OrderSubmissionGate.LiveForTests());

        var result = await broker.PlaceOrderAsync(LimitBuy(), Ct);

        Assert.False(result.Success);
        Assert.Equal(code, result.BrokerReturnCode);
        Assert.Equal("거절 사유", result.Message);
        Assert.Single(h.Server.RequestsTo("POST", Orders));

        // A clear refusal does not close the order path: the next order is sent.
        await broker.PlaceOrderAsync(LimitBuy("my-order-002"), Ct);
        Assert.Equal(2, h.Server.RequestsTo("POST", Orders).Count);
    }

    public static TheoryData<string> UnclearAnswers => ["500", "503", "409 request-in-progress", "no connection", "timeout", "502 not json"];

    private static HttpResponseMessage Unclear(string kind) => kind switch
    {
        "500" => FakeTossServer.Error(HttpStatusCode.InternalServerError, "internal-error", "처리 중 문제가 생겼어요. 잠시 후 다시 시도해주세요."),
        "503" => FakeTossServer.Error(HttpStatusCode.ServiceUnavailable, "maintenance", "점검 중입니다. 잠시 후 다시 시도해 주세요."),
        "409 request-in-progress" => FakeTossServer.Error(HttpStatusCode.Conflict, "request-in-progress", "동일 주문 키에 대해 처리 중인 요청이 있습니다. 잠시 후 다시 시도해 주세요."),
        "no connection" => throw new HttpRequestException("connection reset by peer"),
        "timeout" => throw new TaskCanceledException("the request timed out"),
        _ => FakeTossServer.Json(HttpStatusCode.BadGateway, "<html>bad gateway</html>")
    };

    /// <summary>
    /// The answer to an order never came, or says nothing: whether an order exists is
    /// not known. The only thing sent again is the very same request with the same
    /// clientOrderId, which the API answers with the first attempt's result.
    /// </summary>
    [Theory]
    [MemberData(nameof(UnclearAnswers))]
    public async Task AfterAnUnclearAnswer_TheVerySameRequestIsSentAgain_NeverADifferentOne(string kind)
    {
        using var h = new TossHarness();
        h.Server.OnSequence("POST", Orders, _ => Unclear(kind), _ => FakeTossServer.Result(TossExamples.OrderCreated));

        var result = await h.Broker(OrderSubmissionGate.LiveForTests()).PlaceOrderAsync(LimitBuy(), Ct);

        Assert.True(result.Success);
        Assert.Equal(TossExamples.ExampleOrderId, result.OrderId);
        var requests = h.Server.RequestsTo("POST", Orders);
        Assert.Equal(2, requests.Count);
        Assert.All(requests, r => Assert.Equal(TossExamples.KrLimitBuyBody, r.Body));
    }

    [Theory]
    [MemberData(nameof(UnclearAnswers))]
    public async Task WhenTheOutcomeStaysUnknown_ItStopsAfterAFewTries_AndSendsNoFurtherOrderThatDay(string kind)
    {
        using var h = new TossHarness();
        h.Server.On("POST", Orders, _ => Unclear(kind));
        var broker = h.Broker(OrderSubmissionGate.LiveForTests());

        var result = await broker.PlaceOrderAsync(LimitBuy(), Ct);

        Assert.False(result.Success);
        Assert.Equal(TossBrokerClient.UnknownOutcomeReturnCode, result.BrokerReturnCode);
        var requests = h.Server.RequestsTo("POST", Orders);
        Assert.Equal(1 + h.Options.OrderUnknownOutcomeRetries, requests.Count); // not retried without end
        Assert.All(requests, r => Assert.Equal(TossExamples.KrLimitBuyBody, r.Body));
        Assert.Single(h.Logs.Entries, e => e.Level == LogLevel.Error && e.Message.StartsWith("ORDER OUTCOME UNKNOWN", StringComparison.Ordinal));

        // Another order, even a sell of another symbol: refused here, nothing sent.
        var next = await broker.PlaceOrderAsync(new OrderRequest("000660", OrderSide.Sell, OrderType.Market, 1, 0m, "my-order-002"), Ct);
        Assert.False(next.Success);
        Assert.Equal(TossBrokerClient.OrderPathClosedReturnCode, next.BrokerReturnCode);
        Assert.Contains("Check the account's open orders by hand", next.Message, StringComparison.Ordinal);
        Assert.Equal(requests.Count, h.Server.RequestsTo("POST", Orders).Count);

        // The next trading day starts clean.
        h.Time.Advance(TimeSpan.FromDays(1));
        h.Server.On("POST", Orders, TossExamples.OrderCreated);
        Assert.True((await broker.PlaceOrderAsync(LimitBuy("my-order-003"), Ct)).Success);
    }

    [Fact]
    public async Task ARateLimitedOrder_IsRepeatedAsTheSameRequest_AfterTheWaitTheApiAsksFor()
    {
        using var h = new TossHarness();
        h.Server.OnSequence("POST", Orders, _ => FakeTossServer.RateLimited(retryAfterSeconds: 1), _ => FakeTossServer.Result(TossExamples.OrderCreated));

        var result = await h.Broker(OrderSubmissionGate.LiveForTests()).PlaceOrderAsync(LimitBuy(), Ct);

        Assert.True(result.Success);
        Assert.All(h.Server.RequestsTo("POST", Orders), r => Assert.Equal(TossExamples.KrLimitBuyBody, r.Body));
    }

    [Theory]
    [InlineData("", 10, 70_000, "my-order-001")]
    [InlineData("005930", 0, 70_000, "my-order-001")]
    [InlineData("005930", -5, 70_000, "my-order-001")]
    [InlineData("005930", 10, 0, "my-order-001")]
    [InlineData("005930", 10, 70_000.5, "my-order-001")]
    [InlineData("005930", 10, 70_000, "has a space")]
    [InlineData("005930", 10, 70_000, "longer-than-thirty-six-characters-in-all")]
    public async Task AnOrderThatCannotBeValid_IsNotSent(string symbol, int quantity, double price, string clientOrderId)
    {
        using var h = new TossHarness();
        h.Server.On("POST", Orders, TossExamples.OrderCreated);

        var result = await h.Broker(OrderSubmissionGate.LiveForTests()).PlaceOrderAsync(
            new OrderRequest(symbol, OrderSide.Buy, OrderType.Limit, quantity, (decimal)price, clientOrderId), Ct);

        Assert.False(result.Success);
        Assert.Equal(TossBrokerClient.InvalidOrderReturnCode, result.BrokerReturnCode);
        Assert.Empty(h.Server.Requests);
    }

    [Fact]
    public async Task WithSeveralAccountsAndNoneChosen_NoOrderIsSent()
    {
        using var h = new TossHarness(accountSeq: null);
        h.Server.On("GET", "/api/v1/accounts", """[{"accountNo":"12345678901","accountSeq":1,"accountType":"BROKERAGE"},{"accountNo":"12345678902","accountSeq":2,"accountType":"BROKERAGE"}]""");
        h.Server.On("POST", Orders, TossExamples.OrderCreated);

        var result = await h.Broker(OrderSubmissionGate.LiveForTests()).PlaceOrderAsync(LimitBuy(), Ct);

        Assert.False(result.Success);
        Assert.Equal(TossBrokerClient.AccountNotSelectedReturnCode, result.BrokerReturnCode);
        Assert.Empty(h.Server.RequestsTo("POST", Orders));
    }

    [Fact]
    public async Task OrderLogs_HoldNoTokenNoSecretAndNoAccount()
    {
        using var h = new TossHarness(accountSeq: null);
        h.Server.On("GET", "/api/v1/accounts", TossExamples.OneAccount);
        h.Server.OnSequence("POST", Orders,
            _ => FakeTossServer.Error(HttpStatusCode.InternalServerError, "internal-error"),
            _ => FakeTossServer.Result(TossExamples.OrderCreated),
            _ => FakeTossServer.Error((HttpStatusCode)422, "insufficient-buying-power", "주문 가능 금액이 부족합니다."));
        var broker = h.Broker(OrderSubmissionGate.LiveForTests());

        await broker.PlaceOrderAsync(LimitBuy(), Ct);
        await broker.PlaceOrderAsync(LimitBuy("my-order-002"), Ct);

        Assert.True(h.Logs.Entries.Count >= 4);
        h.AssertNothingSecretWasLogged(TossExamples.ExampleAccountNo);
    }

    // ---- the gate itself

    [Theory]
    [InlineData(null, null, true, "default (no value set)")]
    [InlineData("", "  ", true, "default (no value set)")]
    [InlineData("true", null, true, "STONK_DRY_RUN=true")]
    [InlineData("TRUE", "false", true, "STONK_DRY_RUN=true")]            // the environment wins over the settings file
    [InlineData("false", "true", false, "STONK_DRY_RUN=false")]
    [InlineData(" False ", null, false, "STONK_DRY_RUN=false")]
    [InlineData(null, "false", false, "Trading:DryRun=false")]
    [InlineData(null, "True", true, "Trading:DryRun=true")]
    [InlineData("0", "false", true, "STONK_DRY_RUN (unreadable value, treated as true)")]
    [InlineData("no", null, true, "STONK_DRY_RUN (unreadable value, treated as true)")]
    [InlineData("off", null, true, "STONK_DRY_RUN (unreadable value, treated as true)")]
    [InlineData("flase", null, true, "STONK_DRY_RUN (unreadable value, treated as true)")]
    [InlineData(null, "disabled", true, "Trading:DryRun (unreadable value, treated as true)")]
    public void OrdersAreOn_OnlyWhenTheSettingIsExactlyFalse(string? environmentValue, string? settingsValue, bool expectedDryRun, string decidedBy)
    {
        var gate = OrderSubmissionGate.Parse(environmentValue, settingsValue, legacyKisValue: null);

        Assert.Equal(expectedDryRun, gate.IsDryRun);
        Assert.Equal(decidedBy, gate.DecidedBy);
        Assert.Equal(decidedBy.Contains("unreadable", StringComparison.Ordinal) ? 1 : 0, gate.Warnings.Count);
    }

    [Theory]
    [InlineData("false")]
    [InlineData("true")]
    [InlineData("anything")]
    public void TheOldKisSwitch_DecidesNothing_AndIsPointedOut(string legacyValue)
    {
        var gate = OrderSubmissionGate.Parse(environmentValue: null, settingsValue: null, legacyKisValue: legacyValue);

        Assert.True(gate.IsDryRun);
        Assert.Equal("default (no value set)", gate.DecidedBy);
        Assert.Contains("KIS_DRY_RUN is set but no longer read", Assert.Single(gate.Warnings), StringComparison.Ordinal);

        // And it does not turn orders off either, when the operator has turned them on.
        Assert.False(OrderSubmissionGate.Parse("false", null, legacyValue).IsDryRun);
    }

    [Fact]
    public async Task TheDryRunWrapper_PassesQueriesThrough_AndOrdersOnlyWhenTheGateIsOpen()
    {
        var time = FakeTimeProvider.FromKst(2026, 12, 16, 10, 0);
        var inner = new FakeBroker(time);
        var logs = new LogCollector();
        var closed = new DryRunBrokerClient(inner, OrderSubmissionGate.DryRun, logs.For<DryRunBrokerClient>(), time);
        var open = new DryRunBrokerClient(inner, OrderSubmissionGate.LiveForTests(), logs.For<DryRunBrokerClient>(), time);

        await closed.GetCurrentPriceAsync("005930", Ct);
        await closed.GetCurrentPricesAsync(["005930"], Ct);
        await closed.GetAccountBalanceAsync(Ct);
        await closed.PlaceOrderAsync(LimitBuy(), Ct);
        Assert.Equal((2, 1, 0), (inner.PriceCalls, inner.BalanceCalls, inner.Orders.Count));

        var result = await open.PlaceOrderAsync(LimitBuy(), Ct);
        Assert.False(result.IsDryRun);
        Assert.Equal(LimitBuy(), Assert.Single(inner.Orders));
    }
}
