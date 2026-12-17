namespace Stonk.Core.MarketData;

/// <summary>Resolves the market time zone on Linux (IANA id) and Windows alike.</summary>
public static class MarketTimeZone
{
    public const string SeoulId = "Asia/Seoul";

    /// <summary>Korea Standard Time (UTC+9, no daylight saving).</summary>
    public static TimeZoneInfo Seoul { get; } = Resolve(SeoulId);

    public static TimeZoneInfo Resolve(string timeZoneId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(timeZoneId);
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(timeZoneId);
        }
        catch (TimeZoneNotFoundException) when (timeZoneId == SeoulId)
        {
            try
            {
                return TimeZoneInfo.FindSystemTimeZoneById("Korea Standard Time");
            }
            catch (TimeZoneNotFoundException)
            {
                return TimeZoneInfo.CreateCustomTimeZone("KST", TimeSpan.FromHours(9), "Korea Standard Time", "KST");
            }
        }
    }

    /// <summary>The instant of a market-local date and time.</summary>
    public static DateTimeOffset ToInstant(TimeZoneInfo zone, DateOnly date, TimeOnly time)
    {
        ArgumentNullException.ThrowIfNull(zone);
        var local = date.ToDateTime(time, DateTimeKind.Unspecified);
        return new DateTimeOffset(local, zone.GetUtcOffset(local));
    }
}
