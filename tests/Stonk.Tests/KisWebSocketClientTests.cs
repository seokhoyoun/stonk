using Stonk.Broker.Kis;

namespace Stonk.Tests;

public sealed class KisWebSocketClientTests
{
    [Fact]
    public void ParseExecutionFrame_ValidH0Stcnt0Frame_ReturnsMarketTick()
    {
        // Minimal 14+ ^-separated fields matching H0STCNT0 layout:
        // [0]=symbol, [1]=HHmmss, [2]=price, [5]=changeRate, [12]=execVol, [13]=acmlVol
        var fields = new string[46];
        Array.Fill(fields, "0");
        fields[0] = "005930";
        fields[1] = "093015";
        fields[2] = "72500";
        fields[5] = "1.25";
        fields[12] = "150";
        fields[13] = "2500000";

        var frame = $"0|H0STCNT0|001|{string.Join('^', fields)}";
        var receivedAt = new DateTimeOffset(2026, 12, 16, 0, 30, 15, TimeSpan.Zero);

        var ticks = KisWebSocketClient.ParseExecutionFrame(frame, receivedAt);

        Assert.Single(ticks);
        Assert.Equal("005930", ticks[0].Symbol);
        Assert.Equal("093015", ticks[0].ExecutionTimeKst);
        Assert.Equal(72_500m, ticks[0].Price);
        Assert.Equal(1.25m, ticks[0].ChangeRate);
        Assert.Equal(150L, ticks[0].ExecutionVolume);
        Assert.Equal(2_500_000L, ticks[0].AccumulatedVolume);
    }

    [Fact]
    public void ParseExecutionFrame_ControlJsonFrame_ReturnsEmpty()
    {
        var jsonFrame = """{"header":{"tr_id":"PINGPONG","datetime":"20261216093015"}}""";
        var ticks = KisWebSocketClient.ParseExecutionFrame(jsonFrame, DateTimeOffset.UtcNow);
        Assert.Empty(ticks);
    }
}
