using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Stonk.Core.Interfaces;
using Stonk.Core.MarketData;

namespace Stonk.Broker.Toss;

/// <summary>
/// The exchange calendar from <c>GET /api/v1/market-calendar/KR?date=YYYY-MM-DD</c>:
/// the asked day, the business day before it and the one after it, each with the
/// times of the integrated (KRX + NXT) sessions, or <c>integrated: null</c> on a
/// holiday (OpenAPI 1.2.32; FAQ "휴장일은 어떻게 구분하나요?").
///
/// A day is a trading day here when it has a regular session. What could not be
/// asked or read stays unknown, and unknown means: do not trade.
/// </summary>
public sealed class TossMarketCalendar : IMarketCalendar
{
    private readonly TossApiClient _api;
    private readonly TossOptions _options;
    private readonly ILogger<TossMarketCalendar> _logger;
    private readonly TimeProvider _timeProvider;
    private readonly ConcurrentDictionary<DateOnly, TradingDay> _days = new();
    private readonly ConcurrentDictionary<DateOnly, (DateTimeOffset At, int Count)> _lastFailure = new();
    private readonly SemaphoreSlim _gate = new(1, 1);

    internal TossMarketCalendar(
        TossApiClient api,
        IOptions<TossOptions> options,
        ILogger<TossMarketCalendar> logger,
        TimeProvider? timeProvider = null)
    {
        _api = api ?? throw new ArgumentNullException(nameof(api));
        _options = (options ?? throw new ArgumentNullException(nameof(options))).Value;
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public TradingDay GetDay(DateOnly marketDate) =>
        _days.TryGetValue(marketDate, out var day) ? day : TradingDay.Unknown(marketDate);

    public async Task RefreshAsync(DateOnly marketDate, CancellationToken cancellationToken = default)
    {
        if (_days.ContainsKey(marketDate) || !_options.HasCredentials || IsWaitingAfterFailure(marketDate))
        {
            return;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_days.ContainsKey(marketDate) || IsWaitingAfterFailure(marketDate))
            {
                return;
            }

            var response = await _api
                .GetAsync(
                    TossRateLimitGroup.MarketInfo,
                    "market calendar query",
                    "/api/v1/market-calendar/KR?date=" + marketDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    accountSeq: null,
                    cancellationToken)
                .ConfigureAwait(false);

            DateOnly? previous = null;
            if (response.Result.TryGetProperty("previousBusinessDay", out var previousDay) && ReadDay(previousDay, null) is { } p)
            {
                _days[p.Date] = p;
                previous = p.Date;
            }

            if (response.Result.TryGetProperty("nextBusinessDay", out var nextDay) && ReadDay(nextDay, null) is { } n)
            {
                _days.TryAdd(n.Date, n);
            }

            if (response.Result.TryGetProperty("today", out var today) && ReadDay(today, previous) is { } t)
            {
                _days[t.Date] = t;
                if (t.Date == marketDate)
                {
                    _logger.LogInformation(
                        "Exchange calendar for {Date:yyyy-MM-dd}: {Status}{Hours}.",
                        t.Date,
                        t.Status == TradingDayStatus.Open ? "trading day" : "no regular session (holiday)",
                        t.Status == TradingDayStatus.Open ? $", regular session {t.RegularOpen:HH\\:mm}-{t.RegularClose:HH\\:mm}" : string.Empty);
                }
            }

            if (!_days.ContainsKey(marketDate))
            {
                throw new InvalidOperationException("the answer did not describe the asked date");
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            var failures = _lastFailure.TryGetValue(marketDate, out var before) ? before.Count + 1 : 1;
            _lastFailure[marketDate] = (_timeProvider.GetUtcNow(), failures);
            _logger.LogWarning(
                "Could not read the exchange calendar for {Date:yyyy-MM-dd}: {Error} Until it is known the day counts as closed: no trading. Trying again in {Seconds}s.",
                marketDate, ex.Message, (int)RetryInterval(failures).TotalSeconds);
        }
        finally
        {
            _gate.Release();
        }
    }

    private bool IsWaitingAfterFailure(DateOnly date) =>
        _lastFailure.TryGetValue(date, out var failure)
        && _timeProvider.GetUtcNow() - failure.At < RetryInterval(failure.Count);

    /// <summary>
    /// One interval after the first failure, then twice as long each time, up to
    /// fifteen minutes: a server whose key or IP is wrong must not ask all day long.
    /// </summary>
    private TimeSpan RetryInterval(int failures)
    {
        var interval = _options.CalendarRetryInterval * Math.Pow(2, Math.Min(Math.Max(failures, 1) - 1, 10));
        var longest = TimeSpan.FromMinutes(15);
        return interval < longest ? interval : longest;
    }

    /// <summary>One day object of the answer: <c>{ "date": "...", "integrated": { "regularMarket": {...} } | null }</c>.</summary>
    private static TradingDay? ReadDay(JsonElement element, DateOnly? previousBusinessDay)
    {
        var dateText = TossApiClient.GetString(element, "date");
        if (!DateOnly.TryParseExact(dateText, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
        {
            return null;
        }

        // integrated == null: both exchanges closed. regularMarket == null: no regular session.
        if (!element.TryGetProperty("integrated", out var integrated)
            || integrated.ValueKind != JsonValueKind.Object
            || !integrated.TryGetProperty("regularMarket", out var regular)
            || regular.ValueKind != JsonValueKind.Object)
        {
            return new TradingDay(date, TradingDayStatus.Closed, PreviousBusinessDay: previousBusinessDay);
        }

        var start = TossApiClient.GetDateTime(regular, "startTime");
        var end = TossApiClient.GetDateTime(regular, "endTime");
        if (start is null || end is null)
        {
            return null; // a session without times cannot be trusted: stays unknown
        }

        return new TradingDay(
            date,
            TradingDayStatus.Open,
            TimeOnly.FromDateTime(TimeZoneInfo.ConvertTime(start.Value, MarketTimeZone.Seoul).DateTime),
            TimeOnly.FromDateTime(TimeZoneInfo.ConvertTime(end.Value, MarketTimeZone.Seoul).DateTime),
            previousBusinessDay);
    }
}
