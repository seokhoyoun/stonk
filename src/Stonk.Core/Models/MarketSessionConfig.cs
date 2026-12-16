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

    /// <summary>Whether trading is allowed on weekends (default false).</summary>
    public bool AllowWeekends { get; set; } = false;
}
