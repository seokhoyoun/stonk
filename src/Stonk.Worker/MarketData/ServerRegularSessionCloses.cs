using Microsoft.Extensions.Options;
using Stonk.Core.Interfaces;
using Stonk.Core.MarketData;
using Stonk.Core.Models;

namespace Stonk.Worker.MarketData;

/// <summary>
/// The server's answer to "when did the regular session of this day end" (issue #85), in one place: the close the
/// exchange calendar reported for the day (recorded in <c>state/days/</c> by <see cref="TradingDayLog"/>, or still in the
/// calendar's memory), else the day's close from the table of days with other hours (<see cref="KrxSessionDays"/>
/// through <see cref="MarketSessionConfig.HoursOn"/>: a CSAT day 16:30, the year's first trading day 15:30), which is
/// the configured <see cref="MarketSessionConfig.MarketCloseTime"/> on every other day or when other hours are set.
/// A CSAT day is 16:30 this way whether or not the worker saw it (docs/market-data.md, "장 시간이 다른 날").
/// </summary>
public sealed class ServerRegularSessionCloses : IRegularSessionCloses
{
    private readonly MarketSessionConfig _session;
    private readonly TradingDayLog? _log;
    private readonly IMarketCalendar? _calendar;

    public ServerRegularSessionCloses(IOptions<RiskConfig> riskConfig, TradingDayLog? log = null, IMarketCalendar? calendar = null)
    {
        _session = (riskConfig ?? throw new ArgumentNullException(nameof(riskConfig))).Value.MarketSession;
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

        return _session.HoursOn(date).Close;
    }
}
