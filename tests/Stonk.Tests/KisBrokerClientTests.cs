using System.Net;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Stonk.Broker.Kis;
using Stonk.Core.Models;
using Stonk.Tests.TestDoubles;

namespace Stonk.Tests;

public sealed class KisBrokerClientTests
{
    private sealed class StubTokenManager(string token = "stub-access-token") : IKisTokenManager
    {
        public int Calls { get; private set; }

        public Task<string> GetAccessTokenAsync(CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(token);
        }

        public void InvalidateToken()
        {
        }
    }

    private static KisOptions CreateOptions(bool isPaper = true, bool dryRun = true) => new()
    {
        IsPaper = isPaper,
        DryRun = dryRun,
        AppKey = "test-app-key",
        AppSecret = "test-app-secret",
        AccountNo = "50012345",
        AccountProductCode = "01"
    };

    [Fact]
    public async Task PlaceOrderAsync_WhenDryRunTrue_ReturnsSimulatedResultWithoutHttpOrTokenCall()
    {
        var handler = new StubHttpMessageHandler((_, _) =>
            throw new InvalidOperationException("HTTP request must NOT be sent in DryRun mode."));

        var tokenManager = new StubTokenManager();
        var time = FakeTimeProvider.FromKst(2026, 12, 16, 10, 15);
        using var httpClient = new HttpClient(handler);

        var client = new KisBrokerClient(
            httpClient,
            tokenManager,
            Options.Create(CreateOptions(isPaper: true, dryRun: true)),
            NullLogger<KisBrokerClient>.Instance,
            time);

        var order = new OrderRequest("005930", OrderSide.Buy, OrderType.Limit, 5, 70_000m);
        var result = await client.PlaceOrderAsync(order, TestContext.Current.CancellationToken);

        Assert.True(result.Success);
        Assert.True(result.IsDryRun);
        Assert.StartsWith("DRYRUN-", result.OrderId);
        Assert.Equal("005930", result.Symbol);
        Assert.Equal(5, result.Quantity);
        Assert.Equal(0, handler.CallCount);
        Assert.Equal(0, tokenManager.Calls);
    }

    [Theory]
    [InlineData(true, OrderSide.Buy, "VTTC0802U")]
    [InlineData(true, OrderSide.Sell, "VTTC0801U")]
    [InlineData(false, OrderSide.Buy, "TTTC0802U")]
    [InlineData(false, OrderSide.Sell, "TTTC0801U")]
    public async Task PlaceOrderAsync_WhenDryRunFalse_SendsExpectedTrIdAndParsesOrderNumber(
        bool isPaper,
        OrderSide side,
        string expectedTrId)
    {
        var handler = new StubHttpMessageHandler((_, _) =>
        {
            var json = """
                {
                  "rt_cd": "0",
                  "msg_cd": "APBK0013",
                  "msg1": "주문 전송 완료 되었습니다.",
                  "output": {
                    "KRX_FWDG_ORD_ORGNO": "91252",
                    "ODNO": "0000117057",
                    "ORD_TMD": "101530"
                  }
                }
                """;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            });
        });

        var tokenManager = new StubTokenManager();
        using var httpClient = new HttpClient(handler);

        var client = new KisBrokerClient(
            httpClient,
            tokenManager,
            Options.Create(CreateOptions(isPaper: isPaper, dryRun: false)),
            NullLogger<KisBrokerClient>.Instance,
            FakeTimeProvider.FromKst(2026, 12, 16, 10, 15));

        var result = await client.PlaceOrderAsync(
            new OrderRequest("005930", side, OrderType.Limit, 2, 71_000m),
            TestContext.Current.CancellationToken);

        Assert.True(result.Success);
        Assert.False(result.IsDryRun);
        Assert.Equal("0000117057", result.OrderId);
        Assert.Equal(1, handler.CallCount);
        Assert.Equal("/uapi/domestic-stock/v1/trading/order-cash", handler.Requests[0].RequestUri.AbsolutePath);
        Assert.Equal(expectedTrId, handler.Requests[0].Headers["tr_id"]);
    }

    [Fact]
    public async Task GetCurrentPriceAsync_SendsInquirePriceTrIdAndParsesQuote()
    {
        var handler = new StubHttpMessageHandler((_, _) =>
        {
            var json = """
                {
                  "rt_cd": "0",
                  "msg_cd": "MCA00000",
                  "msg1": "정상처리 되었습니다.",
                  "output": {
                    "stck_prpr": "72500",
                    "stck_oprc": "71000",
                    "stck_hgpr": "73000",
                    "stck_lwpr": "70500",
                    "stck_sdpr": "71200",
                    "prdy_ctrt": "1.83",
                    "acml_vol": "12345678"
                  }
                }
                """;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            });
        });

        using var httpClient = new HttpClient(handler);
        var client = new KisBrokerClient(
            httpClient,
            new StubTokenManager(),
            Options.Create(CreateOptions()),
            NullLogger<KisBrokerClient>.Instance,
            FakeTimeProvider.FromKst(2026, 12, 16, 10, 0));

        var quote = await client.GetCurrentPriceAsync("005930", TestContext.Current.CancellationToken);

        Assert.Equal("005930", quote.Symbol);
        Assert.Equal(72_500m, quote.CurrentPrice);
        Assert.Equal(71_000m, quote.OpenPrice);
        Assert.Equal(73_000m, quote.HighPrice);
        Assert.Equal(70_500m, quote.LowPrice);
        Assert.Equal(71_200m, quote.PreviousClosePrice);
        Assert.Equal(1.83m, quote.ChangeRate);
        Assert.Equal(12_345_678L, quote.AccumulatedVolume);
        Assert.Equal("FHKST01010100", handler.Requests[0].Headers["tr_id"]);
        Assert.Contains("FID_INPUT_ISCD=005930", handler.Requests[0].RequestUri.Query);
    }

    [Theory]
    [InlineData(true, "VTTC8434R")]
    [InlineData(false, "TTTC8434R")]
    public async Task GetAccountBalanceAsync_UsesEnvironmentTrIdAndParsesPositions(bool isPaper, string expectedTrId)
    {
        var handler = new StubHttpMessageHandler((_, _) =>
        {
            var json = """
                {
                  "rt_cd": "0",
                  "msg_cd": "KIOK0510",
                  "msg1": "조회가 완료되었습니다",
                  "output1": [
                    {
                      "pdno": "005930",
                      "prdt_name": "삼성전자",
                      "hldg_qty": "10",
                      "pchs_avg_pric": "70000.0000",
                      "prpr": "72000",
                      "evlu_amt": "720000",
                      "evlu_pfls_amt": "20000",
                      "evlu_pfls_rt": "2.86"
                    }
                  ],
                  "output2": [
                    {
                      "dnca_tot_amt": "5000000",
                      "prvs_rcdl_excc_amt": "4800000",
                      "tot_evlu_amt": "5520000",
                      "evlu_pfls_smtl_amt": "20000"
                    }
                  ]
                }
                """;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            });
        });

        using var httpClient = new HttpClient(handler);
        var client = new KisBrokerClient(
            httpClient,
            new StubTokenManager(),
            Options.Create(CreateOptions(isPaper: isPaper)),
            NullLogger<KisBrokerClient>.Instance,
            FakeTimeProvider.FromKst(2026, 12, 16, 10, 0));

        var balance = await client.GetAccountBalanceAsync(TestContext.Current.CancellationToken);

        Assert.Equal(5_000_000m, balance.TotalCash);
        Assert.Equal(4_800_000m, balance.OrderableCash);
        Assert.Equal(5_520_000m, balance.TotalEvaluationAmount);
        Assert.Equal(20_000m, balance.UnrealizedPnL);
        Assert.Single(balance.Positions);
        Assert.Equal("005930", balance.Positions[0].Symbol);
        Assert.Equal(10, balance.Positions[0].Quantity);
        Assert.Equal(expectedTrId, handler.Requests[0].Headers["tr_id"]);
    }
}
