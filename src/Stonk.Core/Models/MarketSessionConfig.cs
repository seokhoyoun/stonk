using Stonk.Core.MarketData;

namespace Stonk.Core.Models;

public sealed class MarketSessionConfig
{
    public string TimeZoneId { get; set; } = "Asia/Seoul";

    /// <summary>KRX regular market open time (default 09:00 KST).</summary>
    public TimeOnly MarketOpenTime { get; set; } = new(9, 0);

    /// <summary>Cutoff time after which new buy entries are blocked (default 15:10 KST).</summary>
    public TimeOnly NewEntryCutoffTime { get; set; } = new(15, 10);

    /// <summary>KRX regular market close time (default 15:30 KST).</summary>
    public TimeOnly MarketCloseTime { get; set; } = new(15, 30);

    /// <summary>
    /// Whether positions are closed before the market closes (default true). From
    /// <see cref="FlattenTime"/> on the trading rule is no longer asked, open orders
    /// are cancelled and what the program bought is sold. The live worker and the
    /// backtest read the same two settings.
    /// </summary>
    public bool FlattenBeforeClose { get; set; } = true;

    /// <summary>Market time from which positions are closed (default 15:15 KST).</summary>
    public TimeOnly FlattenTime { get; set; } = new(15, 15);

    /// <summary>The flatten time, or <c>null</c> when positions are carried overnight.</summary>
    public TimeOnly? EffectiveFlattenTime => FlattenBeforeClose ? FlattenTime : null;

    /// <summary>
    /// The regular session of <paramref name="date"/> (market date): with the ordinary 09:00~15:30 configured, the
    /// day's own hours from <see cref="KrxSessionDays"/> (a CSAT day 10:00~16:30, the year's first trading day
    /// 10:00~15:30); with other hours configured, those. Every other day it is <see cref="MarketOpenTime"/> to
    /// <see cref="MarketCloseTime"/>, exactly as before. <see cref="NewEntryCutoffTime"/> and <see cref="FlattenTime"/>
    /// do not move with it (the backtest keeps them too). RiskGuard takes the close from here; a late open is left to
    /// the exchange calendar, as the backtest leaves it to the files.
    /// </summary>
    public (TimeOnly Open, TimeOnly Close) HoursOn(DateOnly date) =>
        KrxSessionDays.ForConfigured(date, MarketOpenTime, MarketCloseTime);

    /// <summary>Whether trading is allowed on weekends (default false).</summary>
    public bool AllowWeekends { get; set; } = false;
}
