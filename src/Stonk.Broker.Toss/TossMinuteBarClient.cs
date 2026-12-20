using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Stonk.Core.Interfaces;
using Stonk.Core.MarketData;
using Stonk.Core.Models;

namespace Stonk.Broker.Toss;

/// <summary>
/// One-minute bars from <c>GET /api/v1/candles?interval=1m</c>. Read-only market
/// data: no account header, no order code.
///
/// What the API documents (OpenAPI 1.2.32 and FAQ, read 2026-12-17):
///   - at most 200 candles per call, newest first; an older page is asked for
///     with <c>before</c> (inclusive), using the answer's <c>nextBefore</c>;
///   - the candle of the minute that is still trading is part of the answer;
///   - Korean one-minute candles exist from 2022-11-23 on;
///   - <c>adjusted</c> defaults to true. This client always asks for
///     <c>adjusted=false</c>: a backtest of intraday trading needs the prices
///     that really traded (tick sizes, order amounts), not prices rescaled for a
///     later split;
///   - a minute without a trade still has a candle, filled with the previous
///     close and a volume of 0.
///
/// Only finished bars of the regular session leave this class.
/// </summary>
public sealed class TossMinuteBarClient : IMinuteBarClient
{
    /// <summary>The first date Korean one-minute candles exist for (API FAQ).</summary>
    public static readonly DateOnly EarliestDomesticMinuteBarDate = new(2022, 11, 23);

    private const int MaxCandlesPerCall = 200;

    // A regular session is 391 minutes; a symbol on NXT has up to 720 candles a day.
    private const int MaxPagesPerDay = 6;

    private const int MaxPagesPerRecentRequest = 4;

    private readonly TossApiClient _api;
    private readonly TossOptions _options;
    private readonly ILogger<TossMinuteBarClient> _logger;
    private readonly TimeProvider _timeProvider;

    internal TossMinuteBarClient(
        TossApiClient api,
        IOptions<TossOptions> options,
        ILogger<TossMinuteBarClient> logger,
        TimeProvider? timeProvider = null)
    {
        _api = api ?? throw new ArgumentNullException(nameof(api));
        _options = (options ?? throw new ArgumentNullException(nameof(options))).Value;
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public DateOnly? EarliestAvailableDate => EarliestDomesticMinuteBarDate;

    public async Task<IReadOnlyList<MinuteBar>> GetRecentMinuteBarsAsync(
        string symbol,
        int count,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(symbol);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(count);
        var normalized = symbol.Trim();

        // One more than asked for: the newest candle is usually the unfinished minute.
        var target = Math.Min(count, LiveBarTracker.MaxBarsPerRequest) + 1;
        var bars = new SortedDictionary<DateTimeOffset, MinuteBar>();
        var seen = new HashSet<DateTimeOffset>();
        string? before = null;
        DateTimeOffset? oldestSeen = null;

        for (var pageNumber = 0; pageNumber < MaxPagesPerRecentRequest && seen.Count < target; pageNumber++)
        {
            // "before" is inclusive, so a following page may begin with the candle the
            // page before it ended with: ask for one more, and count distinct candles.
            var ask = Math.Min(MaxCandlesPerCall, target - seen.Count + (before is null ? 0 : 1));
            var page = await RequestAsync(normalized, ask, before, cancellationToken).ConfigureAwait(false);
            if (page.Candles.Count == 0)
            {
                break;
            }

            AddFinishedSessionBars(normalized, page, bars);
            foreach (var candle in page.Candles)
            {
                if (TossCandleConverter.EndOf(candle) is { } end)
                {
                    seen.Add(end);
                }
            }

            var oldest = page.Candles.Min(c => TossCandleConverter.EndOf(c));
            if (page.NextBefore is null || oldest is null || (oldestSeen is not null && oldest >= oldestSeen))
            {
                break; // the last page, or an answer that did not move back in time
            }

            oldestSeen = oldest;
            before = page.NextBefore;
        }

        return bars.Values.TakeLast(count).ToList().AsReadOnly();
    }

    public async Task<IReadOnlyList<MinuteBar>> GetMinuteBarsAsync(
        string symbol,
        DateOnly date,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(symbol);
        var normalized = symbol.Trim();
        if (date < EarliestDomesticMinuteBarDate)
        {
            return [];
        }

        // Candles are stamped with their end: the session's bars are the candles
        // stamped 09:01 to 15:31 of that date (on a CSAT day 10:01 to 16:31).
        var (firstBar, lastBar) = TossCandleConverter.SessionBars(date);
        var firstEnd = MarketTimeZone.ToInstant(MarketTimeZone.Seoul, date, firstBar).AddMinutes(1);
        var lastEnd = MarketTimeZone.ToInstant(MarketTimeZone.Seoul, date, lastBar).AddMinutes(1);

        var bars = new SortedDictionary<DateTimeOffset, MinuteBar>();
        var before = lastEnd.ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture);
        DateTimeOffset? oldestSeen = null;

        for (var pageNumber = 0; pageNumber < MaxPagesPerDay; pageNumber++)
        {
            var page = await RequestAsync(normalized, MaxCandlesPerCall, before, cancellationToken).ConfigureAwait(false);
            if (page.Candles.Count == 0)
            {
                break;
            }

            AddFinishedSessionBars(normalized, page, bars, onlyDate: date);

            var oldest = page.Candles.Min(c => TossCandleConverter.EndOf(c));
            if (page.NextBefore is null
                || oldest is null
                || oldest <= firstEnd
                || (oldestSeen is not null && oldest >= oldestSeen))
            {
                break; // reached the open, the last page, or an answer that did not move back
            }

            oldestSeen = oldest;
            before = page.NextBefore;
        }

        return bars.Values.ToList().AsReadOnly();
    }

    private void AddFinishedSessionBars(
        string symbol,
        CandlePage page,
        SortedDictionary<DateTimeOffset, MinuteBar> bars,
        DateOnly? onlyDate = null)
    {
        // "Finished" is judged against the server's own clock when the answer carries
        // one, and against the earlier of the two clocks when both are known, minus a
        // margin: a wrong local clock must not make a trading minute look finished.
        var localNow = _timeProvider.GetUtcNow();
        var reference = page.ServerDate is { } serverNow && serverNow < localNow ? serverNow : localNow;
        var finishedBy = reference - _options.CandleCompletionMargin;

        foreach (var candle in page.Candles)
        {
            var end = TossCandleConverter.EndOf(candle);
            if (end is null || end > finishedBy)
            {
                continue; // no time, or the minute is not over yet
            }

            var bar = TossCandleConverter.ToBar(symbol, candle);
            if (bar is null)
            {
                _logger.LogWarning("Ignoring an unusable Toss candle for {Symbol} at {End:O}.", symbol, end);
                continue;
            }

            if (!TossCandleConverter.IsRegularSession(bar) || (onlyDate is not null && bar.Date != onlyDate))
            {
                continue;
            }

            bars[end.Value] = bar;
        }
    }

    private async Task<CandlePage> RequestAsync(string symbol, int count, string? before, CancellationToken cancellationToken)
    {
        // "+" of the offset must travel as %2B (OpenAPI, parameter "before"; its example
        // is before=2026-03-25T09:00:00%2B09:00). An ISO 8601 time holds nothing else to escape.
        var query = $"/api/v1/candles?symbol={Uri.EscapeDataString(symbol)}&interval=1m&count={count.ToString(CultureInfo.InvariantCulture)}&adjusted=false"
                    + (before is null ? string.Empty : "&before=" + before.Replace("+", "%2B", StringComparison.Ordinal));
        var response = await _api
            .GetAsync(TossRateLimitGroup.MarketDataChart, "candle query", query, accountSeq: null, cancellationToken)
            .ConfigureAwait(false);

        var candles = new List<JsonElement>();
        if (response.Result.TryGetProperty("candles", out var array) && array.ValueKind == JsonValueKind.Array)
        {
            candles.AddRange(array.EnumerateArray());
        }

        return new CandlePage(candles, TossApiClient.GetString(response.Result, "nextBefore"), response.ServerDate);
    }

    private sealed record CandlePage(List<JsonElement> Candles, string? NextBefore, DateTimeOffset? ServerDate);
}
