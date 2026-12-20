using System.Text.Json;
using Stonk.Core.MarketData;
using Stonk.Core.Models;

namespace Stonk.Broker.Toss;

/// <summary>
/// The one place where a Toss one-minute candle becomes a <see cref="MinuteBar"/>.
///
/// A candle's <c>timestamp</c> is the END of its minute: the candle stamped 09:01
/// holds the trades of 09:00:00.000 to 09:00:59.999 (API FAQ, "캔들의 timestamp 는
/// 봉 시작 시각인가요, 종료 시각인가요?"; OpenAPI: "1m: 봉 종료 시각. 해당 봉은
/// [timestamp - 1분, timestamp) 구간의 체결을 집계합니다"). A <see cref="MinuteBar"/>
/// is stamped with the START of its minute (docs/minute-bar-format.md). So:
///
///     bar start = candle timestamp - 1 minute
///
/// Getting this wrong shifts a whole day by a minute and every backtest with it,
/// so nothing else in the code converts candle times.
/// </summary>
internal static class TossCandleConverter
{
    /// <summary>First minute of an ordinary day's regular session (the candle stamped 09:01).</summary>
    public static readonly TimeOnly SessionFirstBar = KrxSessionDays.StandardOpen;

    /// <summary>
    /// Last minute kept on an ordinary day: the bar starting 15:30 (the candle stamped 15:31), which
    /// holds the closing auction of a symbol that also trades on NXT. For a symbol
    /// that does not, the closing auction is in the candle stamped 15:30 (the bar
    /// starting 15:29), and it can still change until 16:00 (API FAQ).
    /// </summary>
    public static readonly TimeOnly SessionLastBar = KrxSessionDays.StandardClose;

    /// <summary>
    /// The first and the last minute kept on <paramref name="date"/>: <see cref="SessionFirstBar"/> to
    /// <see cref="SessionLastBar"/>, or the day's own hours from <see cref="KrxSessionDays"/> (a CSAT day 10:00 to
    /// 16:30, its closing auction in the bar starting 16:30; the year's first trading day 10:00 to 15:30).
    /// </summary>
    public static (TimeOnly First, TimeOnly Last) SessionBars(DateOnly date)
    {
        var hours = KrxSessionDays.For(date);
        return (hours.Open, hours.Close);
    }

    /// <summary>The end of a candle as an instant, or <c>null</c> when the candle has no readable timestamp.</summary>
    public static DateTimeOffset? EndOf(JsonElement candle) => TossApiClient.GetDateTime(candle, "timestamp");

    /// <summary>
    /// The bar for a candle, or <c>null</c> when the candle is unusable (no time, or
    /// prices that do not form a bar).
    /// </summary>
    public static MinuteBar? ToBar(string symbol, JsonElement candle)
    {
        var end = EndOf(candle);
        if (end is null)
        {
            return null;
        }

        // In market time, whatever offset the API wrote the timestamp with.
        var start = TimeZoneInfo.ConvertTime(end.Value, MarketTimeZone.Seoul).AddMinutes(-1);

        var open = TossApiClient.GetDecimal(candle, "openPrice");
        var high = TossApiClient.GetDecimal(candle, "highPrice");
        var low = TossApiClient.GetDecimal(candle, "lowPrice");
        var close = TossApiClient.GetDecimal(candle, "closePrice");
        var volume = TossApiClient.GetDecimal(candle, "volume");
        if (open is null || high is null || low is null || close is null || volume is null
            || open <= 0m || high <= 0m || low <= 0m || close <= 0m || volume < 0m
            || low > high || open < low || open > high || close < low || close > high)
        {
            return null;
        }

        return new MinuteBar(
            symbol,
            DateOnly.FromDateTime(start.DateTime),
            new TimeOnly(start.Hour, start.Minute),
            open.Value,
            high.Value,
            low.Value,
            close.Value,
            (long)decimal.Truncate(volume.Value));
    }

    /// <summary>
    /// Whether a bar belongs to its day's regular session (<see cref="SessionBars"/>: 09:00 to 15:30 on an
    /// ordinary day). Symbols that trade on NXT also have bars from 08:00 and until 20:00; those are dropped:
    /// this program trades the regular session only, and a rule must not see them.
    /// </summary>
    public static bool IsRegularSession(MinuteBar bar)
    {
        var (first, last) = SessionBars(bar.Date);
        return bar.Time >= first && bar.Time <= last;
    }
}
