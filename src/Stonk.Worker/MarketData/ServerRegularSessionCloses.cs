using Microsoft.Extensions.Options;
using Stonk.Core.Interfaces;
using Stonk.Core.MarketData;
using Stonk.Core.Models;

namespace Stonk.Worker.MarketData;

/// <summary>
/// The server's answer to "when did the regular session of this day end" (issue #85), in one place: the close the
/// exchange calendar reported for the day (recorded in <c>state/days/</c> by <see cref="TradingDayLog"/>, or still in the
/// calendar's memory), else the configured <see cref="MarketSessionConfig.MarketCloseTime"/>. A CSAT day the worker saw
/// is 16:30 this way. A table of days with other hours (docs/market-data.md, "장 시간이 다른 날") belongs here too.
/// </summary>
public sealed class ServerRegularSessionCloses : IRegularSessionCloses
{
    private readonly TimeOnly _configured;
    private readonly TradingDayLog? _log;
    private readonly IMarketCalendar? _calendar;

    public ServerRegularSessionCloses(IOptions<RiskConfig> riskConfig, TradingDayLog? log = null, IMarketCalendar? calendar = null)
    {
        _configured = (riskConfig ?? throw new ArgumentNullException(nameof(riskConfig))).Value.MarketSession.MarketCloseTime;
        _log = log;
        _calendar = calendar;
    }

    public TimeOnly CloseOf(DateOnly date)
    {
        if (_log?.RecordedRegularClose(date) is { } recorded)
        {
            return recorded;
        }

        try
        {
            if (_calendar?.GetDay(date) is { Status: TradingDayStatus.Open, RegularClose: { } known })
            {
                return known;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The calendar never throws by contract; a broken one is the same as not knowing.
        }

        return _configured;
    }
}
