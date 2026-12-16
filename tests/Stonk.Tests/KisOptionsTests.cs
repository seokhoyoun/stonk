using Stonk.Broker.Kis;
using Stonk.Core.Models;

namespace Stonk.Tests;

public sealed class KisOptionsTests
{
    [Fact]
    public void Defaults_AreSafePaperAndDryRun()
    {
        var options = new KisOptions();

        Assert.True(options.IsPaper);
        Assert.True(options.DryRun);
        Assert.Equal("01", options.AccountProductCode);
        Assert.Equal("https://openapivts.koreainvestment.com:29443", options.BaseUrl);
        Assert.Equal("ws://ops.koreainvestment.com:31000", options.WebSocketUrl);
    }

    [Fact]
    public void PaperMode_SelectsPaperEndpointsAndTrIds()
    {
        var options = new KisOptions { IsPaper = true };

        Assert.Equal("https://openapivts.koreainvestment.com:29443", options.BaseUrl);
        Assert.Equal("ws://ops.koreainvestment.com:31000", options.WebSocketUrl);
        Assert.Equal("FHKST01010100", options.CurrentPriceTrId);
        Assert.Equal("VTTC8434R", options.AccountBalanceTrId);
        Assert.Equal("VTTC0802U", options.BuyOrderTrId);
        Assert.Equal("VTTC0801U", options.SellOrderTrId);
        Assert.Equal("VTTC0802U", options.GetOrderTrId(OrderSide.Buy));
        Assert.Equal("VTTC0801U", options.GetOrderTrId(OrderSide.Sell));
    }

    [Fact]
    public void LiveMode_SelectsLiveEndpointsAndTrIds()
    {
        var options = new KisOptions { IsPaper = false };

        Assert.Equal("https://openapi.koreainvestment.com:9443", options.BaseUrl);
        Assert.Equal("ws://ops.koreainvestment.com:21000", options.WebSocketUrl);
        Assert.Equal("FHKST01010100", options.CurrentPriceTrId);
        Assert.Equal("TTTC8434R", options.AccountBalanceTrId);
        Assert.Equal("TTTC0802U", options.BuyOrderTrId);
        Assert.Equal("TTTC0801U", options.SellOrderTrId);
        Assert.Equal("TTTC0802U", options.GetOrderTrId(OrderSide.Buy));
        Assert.Equal("TTTC0801U", options.GetOrderTrId(OrderSide.Sell));
    }
}
