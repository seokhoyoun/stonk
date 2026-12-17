using Stonk.Core.MarketData;

namespace Stonk.Broker.Toss;

/// <summary>The API's rate limit groups this adapter calls.</summary>
public enum TossRateLimitGroup
{
    Auth,
    Account,
    Asset,
    MarketInfo,
    MarketData,
    MarketDataChart,
    Order,
    OrderHistory,
    OrderInfo
}

/// <summary>
/// Spaces requests so that each rate limit group stays under its per-second
/// limit, with room to spare. The limits are per client and per group, so a
/// slow group never holds back another one (candle queries do not delay orders).
///
/// Limits as documented in the API overview (version 1.2.32, read 2026-12-17):
/// AUTH 5/s, ACCOUNT 1/s, ASSET 5/s, MARKET_INFO 3/s, MARKET_DATA 15/s,
/// MARKET_DATA_CHART 20/s, ORDER 10/s, ORDER_HISTORY 5/s, ORDER_INFO 6/s
/// (3/s between 09:00 and 09:10 KST). The API may change them without notice;
/// a 429 answer is handled by the caller with its Retry-After header.
/// </summary>
public sealed class TossRateLimiter
{
    private static readonly TimeOnly PeakStart = new(9, 0);
    private static readonly TimeOnly PeakEnd = new(9, 10);

    private readonly TimeProvider _timeProvider;
    private readonly double _share;
    private readonly Dictionary<TossRateLimitGroup, GroupState> _groups = [];

    /// <param name="share">Part of each documented limit to use, e.g. 0.5 for half.</param>
    public TossRateLimiter(TimeProvider timeProvider, double share)
    {
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _share = share is > 0 and <= 1 ? share : 0.5;
        foreach (var group in Enum.GetValues<TossRateLimitGroup>())
        {
            _groups[group] = new GroupState();
        }
    }

    /// <summary>The documented requests per second of a group at a given time.</summary>
    public static int DocumentedLimit(TossRateLimitGroup group, DateTimeOffset now)
    {
        var local = TimeOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, MarketTimeZone.Seoul).DateTime);
        var isPeak = local >= PeakStart && local < PeakEnd;
        return group switch
        {
            TossRateLimitGroup.Auth => 5,
            TossRateLimitGroup.Account => 1,
            TossRateLimitGroup.Asset => 5,
            TossRateLimitGroup.MarketInfo => 3,
            TossRateLimitGroup.MarketData => 15,
            TossRateLimitGroup.MarketDataChart => 20,
            TossRateLimitGroup.Order => 10,
            TossRateLimitGroup.OrderHistory => 5,
            TossRateLimitGroup.OrderInfo => isPeak ? 3 : 6,
            _ => 1
        };
    }

    /// <summary>The time this limiter leaves between two requests of a group.</summary>
    public TimeSpan IntervalFor(TossRateLimitGroup group, DateTimeOffset now) =>
        TimeSpan.FromSeconds(1.0 / Math.Max(0.1, DocumentedLimit(group, now) * _share));

    /// <summary>Waits until the next request of <paramref name="group"/> may go.</summary>
    public async Task WaitAsync(TossRateLimitGroup group, CancellationToken cancellationToken)
    {
        var state = _groups[group];
        TimeSpan wait;
        lock (state)
        {
            var now = _timeProvider.GetUtcNow();
            var start = state.NextAllowed > now ? state.NextAllowed : now;
            state.NextAllowed = start + IntervalFor(group, start);
            wait = start - now;
        }

        if (wait > TimeSpan.Zero)
        {
            await Task.Delay(wait, _timeProvider, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>After a 429: nothing of this group goes out before the time the API asked to wait is over.</summary>
    public void PauseFor(TossRateLimitGroup group, TimeSpan pause)
    {
        var state = _groups[group];
        lock (state)
        {
            var until = _timeProvider.GetUtcNow() + pause;
            if (until > state.NextAllowed)
            {
                state.NextAllowed = until;
            }
        }
    }

    private sealed class GroupState
    {
        public DateTimeOffset NextAllowed = DateTimeOffset.MinValue;
    }
}
