using System.Net;
using Microsoft.Extensions.Logging;
using Stonk.Broker.Toss;
using Stonk.Core.Models;
using Stonk.Core.Trading;

namespace Stonk.Tests.Toss;

/// <summary>Which account is used, and the price, balance and commission answers mapped to the Core models.</summary>
public sealed class TossAccountAndBrokerTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // ---- the account

    [Fact]
    public async Task AConfiguredAccount_IsUsedAsItIs_WithoutAskingForTheList()
    {
        using var h = new TossHarness(accountSeq: 7);

        Assert.Equal(7, await h.Accounts.GetAccountSeqAsync(Ct));
        Assert.Empty(h.Server.Requests);
        Assert.Equal("configured (TOSS_ACCOUNT_SEQ)", h.Accounts.Describe());
    }

    [Fact]
    public async Task WithNothingConfigured_TheOnlyAccountIsUsed_AndTheListIsAskedOnce()
    {
        using var h = new TossHarness(accountSeq: null);
        h.Server.On("GET", "/api/v1/accounts", TossExamples.OneAccount);

        Assert.Equal(1, await h.Accounts.GetAccountSeqAsync(Ct));
        Assert.Equal(1, await h.Accounts.GetAccountSeqAsync(Ct));

        var request = Assert.Single(h.Server.RequestsTo("GET", "/api/v1/accounts"));
        Assert.Null(request.Account); // the list itself needs no account header
        Assert.Equal("the only account of this client", h.Accounts.Describe());
        h.AssertNothingSecretWasLogged(TossExamples.ExampleAccountNo);
    }

    [Theory]
    [InlineData("""[{"accountNo":"12345678901","accountSeq":1,"accountType":"BROKERAGE"},{"accountNo":"12345678902","accountSeq":2,"accountType":"BROKERAGE"}]""", "has 2 accounts and none is chosen")]
    [InlineData("[]", "account list is empty")]
    public async Task SeveralAccountsAndNoneChosen_OrNoAccount_RefusesEveryAccountCall(string accounts, string expected)
    {
        using var h = new TossHarness(accountSeq: null);
        h.Server.On("GET", "/api/v1/accounts", accounts);

        var first = await Assert.ThrowsAsync<TossAccountSelectionException>(() => h.Accounts.GetAccountSeqAsync(Ct));
        await Assert.ThrowsAsync<TossAccountSelectionException>(() => h.Accounts.GetAccountSeqAsync(Ct));
        await Assert.ThrowsAsync<TossAccountSelectionException>(() => h.Broker(OrderSubmissionGate.LiveForTests()).GetAccountBalanceAsync(Ct));

        Assert.Contains(expected, first.Message, StringComparison.Ordinal);
        Assert.Single(h.Server.RequestsTo("GET", "/api/v1/accounts")); // the refusal is remembered
        Assert.Empty(h.Server.RequestsTo("GET", "/api/v1/holdings"));
        Assert.Single(h.Logs.Entries, e => e.Level == LogLevel.Error);

        // Not a single account number or accountSeq in a log line or in the error.
        h.AssertNothingSecretWasLogged("12345678901", "12345678902");
        Assert.DoesNotContain("1234567890", first.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AMistypedAccountSetting_RefusesAccountCalls_WithoutAnyRequest()
    {
        using var h = new TossHarness(accountSeq: null);
        h.Options.AccountSeqProblem = "TOSS_ACCOUNT_SEQ is set but is not a whole number.";

        await Assert.ThrowsAsync<TossAccountSelectionException>(() => h.Accounts.GetAccountSeqAsync(Ct));

        Assert.Empty(h.Server.Requests);
    }

    // ---- prices

    [Fact]
    public async Task APrice_IsMappedFromTheDocumentedAnswer()
    {
        using var h = new TossHarness();
        h.Server.On("GET", "/api/v1/prices", TossExamples.Prices);

        var quote = await h.Broker(OrderSubmissionGate.DryRun).GetCurrentPriceAsync("005930", Ct);

        Assert.Equal(new StockQuote("005930", 72_000m, new DateTimeOffset(2026, 3, 25, 9, 30, 0, 123, TimeSpan.FromHours(9))), quote);
        var request = Assert.Single(h.Server.ApiRequests);
        Assert.Equal(("GET", "/api/v1/prices", "symbols=005930"), (request.Method, request.Path, request.Query));
        Assert.Null(request.Account); // market data needs no account
    }

    [Fact]
    public async Task ManyPrices_AreAskedForInOneCall_AndInSeveralAbove200Symbols()
    {
        using var h = new TossHarness();
        h.Server.On("GET", "/api/v1/prices", request =>
        {
            var symbols = request.Query["symbols=".Length..].Split(',');
            return FakeTossServer.Result("[" + string.Join(",", symbols.Select(s =>
                $"{{\"symbol\":\"{s}\",\"timestamp\":null,\"lastPrice\":\"1000\",\"currency\":\"KRW\"}}")) + "]");
        });
        var broker = h.Broker(OrderSubmissionGate.DryRun);

        var three = await broker.GetCurrentPricesAsync(["005930", "000660", "035420"], Ct);
        Assert.Equal(["005930", "000660", "035420"], three.Select(q => q.Symbol));
        Assert.Equal("symbols=005930,000660,035420", Assert.Single(h.Server.ApiRequests).Query);

        // A price that has not traded yet has no timestamp: the time of the query is used.
        Assert.All(three, q => Assert.Equal(h.Time.GetUtcNow(), q.Timestamp));

        var many = Enumerable.Range(0, 450).Select(i => (100_000 + i).ToString(System.Globalization.CultureInfo.InvariantCulture)).ToList();
        var quotes = await broker.GetCurrentPricesAsync(many, Ct);

        Assert.Equal(450, quotes.Count);
        Assert.Equal([200, 200, 50], h.Server.ApiRequests.Skip(1).Select(r => r.Query.Split(',').Length));
    }

    [Fact]
    public async Task ASymbolThatCouldBreakTheQuery_IsRefusedBeforeAnyRequest()
    {
        using var h = new TossHarness();
        var broker = h.Broker(OrderSubmissionGate.DryRun);

        await Assert.ThrowsAsync<ArgumentException>(() => broker.GetCurrentPricesAsync(["005930", "000660&symbols=x"], Ct));

        Assert.Empty(h.Server.Requests);
    }

    // ---- balance

    [Fact]
    public async Task TheBalance_IsCashPlusTheKoreanHoldings_AndRealizedProfitIsLeftUnknown()
    {
        using var h = new TossHarness();
        h.Server.On("GET", "/api/v1/holdings", TossExamples.Holdings);
        h.Server.On("GET", "/api/v1/buying-power", TossExamples.BuyingPower);

        var balance = await h.Broker(OrderSubmissionGate.DryRun).GetAccountBalanceAsync(Ct);

        Assert.Equal(5_000_000m, balance.TotalCash);
        Assert.Equal(5_000_000m, balance.OrderableCash);
        Assert.Equal(12_200_000m, balance.TotalEvaluationAmount); // cash + 7,200,000 of Korean stock
        Assert.Equal(700_000m, balance.UnrealizedPnL);

        // The API reports no realized profit or loss for the day. It is not made up.
        Assert.Null(balance.RealizedPnL);

        // The US holding in the answer is not part of this program's account.
        var position = Assert.Single(balance.Positions);
        Assert.Equal(new Position("005930", "삼성전자", 100, 65_000m, 72_000m, 7_200_000m, 700_000m, 10.77m), position);

        var requests = h.Server.ApiRequests;
        Assert.Equal([("/api/v1/holdings", "", "1"), ("/api/v1/buying-power", "currency=KRW", "1")], requests.Select(r => (r.Path, r.Query, r.Account!)));
    }

    [Fact]
    public async Task AnEmptyAccount_IsCashOnly()
    {
        using var h = new TossHarness();
        h.Server.On("GET", "/api/v1/holdings", TossExamples.EmptyHoldings);
        h.Server.On("GET", "/api/v1/buying-power", TossExamples.BuyingPower);

        var balance = await h.Broker(OrderSubmissionGate.DryRun).GetAccountBalanceAsync(Ct);

        Assert.Empty(balance.Positions);
        Assert.Equal(5_000_000m, balance.TotalEvaluationAmount);
        Assert.Equal(0m, balance.UnrealizedPnL);
    }

    [Fact]
    public async Task TheCommissionRate_IsTheKoreanOneOfTheAccount()
    {
        using var h = new TossHarness();
        h.Server.On("GET", "/api/v1/commissions", TossExamples.Commissions);

        var rate = await h.Broker(OrderSubmissionGate.DryRun).GetDomesticCommissionRateAsync(Ct);

        Assert.Equal(0.00015m, rate);
        Assert.Equal("1", Assert.Single(h.Server.ApiRequests).Account);
    }

    [Fact]
    public async Task ABalanceQuery_LogsNeitherAmountsNorTheAccount()
    {
        using var h = new TossHarness(accountSeq: null);
        h.Server.On("GET", "/api/v1/accounts", TossExamples.OneAccount);
        h.Server.On("GET", "/api/v1/holdings", TossExamples.Holdings);
        h.Server.On("GET", "/api/v1/buying-power", TossExamples.BuyingPower);

        await h.Broker(OrderSubmissionGate.DryRun).GetAccountBalanceAsync(Ct);

        h.AssertNothingSecretWasLogged(TossExamples.ExampleAccountNo, "5000000", "7200000");
    }

    [Fact]
    public async Task AnErrorFromTheBalanceQuery_ReachesTheCaller()
    {
        using var h = new TossHarness();
        h.Server.On("GET", "/api/v1/holdings", _ => FakeTossServer.Error(HttpStatusCode.NotFound, "account-not-found", "계좌를 찾을 수 없습니다."));

        var error = await Assert.ThrowsAsync<TossApiException>(() => h.Broker(OrderSubmissionGate.DryRun).GetAccountBalanceAsync(Ct));

        Assert.Equal("account-not-found", error.Code);
    }
}
