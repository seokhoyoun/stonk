namespace Stonk.Worker.MarketData;

/// <summary>Recording of minute bars on the server (docs/market-data.md).</summary>
public sealed class MarketDataOptions
{
    public const string SectionName = "MarketData";

    /// <summary>
    /// On by default. Without broker credentials nothing is recorded whatever this says,
    /// and a missing or read-only folder only logs one warning.
    /// </summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Where the data goes. Its parent folder must already exist (on the server systemd
    /// creates it as the unit's StateDirectory); the worker does not create that parent.
    /// </summary>
    public string DataDirectory { get; set; } = "/var/lib/stonk-worker/market-data";

    /// <summary>
    /// Trading days older than this many calendar days are deleted (with the daily archives on:
    /// only once their archive is confirmed uploaded). It is also how far back the backfill goes
    /// at most. 0 keeps everything.
    /// </summary>
    public int RetentionDays { get; set; } = 1500;

    /// <summary>
    /// The size of the server's window of recorded bars. With the daily archives on
    /// (<c>DataOutbox:Enabled</c>), the oldest days whose archive is confirmed uploaded are freed
    /// to stay under it, a day not confirmed is never deleted, and the backfill waits while the
    /// folder is at this size. With the archives off, the oldest days are simply deleted.
    /// 0 means no cap. docs/market-data.md has the size math (calculated, not measured).
    /// </summary>
    public int MaxTotalMegabytes { get; set; } = 2048;

    /// <summary>
    /// With the daily archives on: days older than this many calendar days are freed from the
    /// server once their archive is confirmed uploaded (Google Drive and the research machine
    /// keep them). The last 7 days always stay. 0 frees by size only (<see cref="MaxTotalMegabytes"/>).
    /// </summary>
    public int KeepDays { get; set; } = 90;

    /// <summary>
    /// Below this much free disk, the backfill, the recording of the symbols that are not traded
    /// and their after-close fetch pause (said once). The trading list's bars are still recorded
    /// and trading is never affected. 0 turns this off.
    /// </summary>
    public int LowDiskFreeMegabytes { get; set; } = 1024;

    /// <summary>
    /// Last resort: nothing at all is written while the disk has less free room than this
    /// (the trading loop still trades). Keep it below <see cref="LowDiskFreeMegabytes"/>.
    /// </summary>
    public int MinFreeMegabytes { get; set; } = 200;

    /// <summary>
    /// After the close, fetch the whole day once more and replace the file collected
    /// during the session: minutes the program missed are filled in, and the closing
    /// bar gets its final values.
    /// </summary>
    public bool ExactBarsAfterClose { get; set; } = true;

    /// <summary>
    /// Minutes after the market close before the day is fetched again. The default
    /// waits until after 16:00: for a symbol that does not trade on NXT the closing
    /// bar can still change until then (after-hours closing-price trades are added to it).
    /// </summary>
    public int AfterCloseDelayMinutes { get; set; } = 40;

    /// <summary>Fetch minute bars of past days for the watched symbols, outside market hours, until done.</summary>
    public bool BackfillEnabled { get; set; } = true;

    /// <summary>
    /// How many calendar days back the backfill goes. It never goes back further than
    /// the broker has minute bars for, nor further than <see cref="RetentionDays"/>.
    /// </summary>
    public int BackfillDays { get; set; } = 1500;

    /// <summary>
    /// Pause between two symbol-days the backfill and the after-close fetch ask for,
    /// in milliseconds. These fetches are never urgent.
    /// </summary>
    public int FetchPauseMilliseconds { get; set; } = 300;

    /// <summary>
    /// How many of the Malphite feed's top symbols are recorded. The trading list
    /// (<c>MalphiteFeed:TopN</c>) is always recorded whatever this says, and trading itself
    /// never looks at this setting. Without a usable feed only the trading list is recorded.
    /// 0 records only the trading list.
    /// </summary>
    public int RecordTopN { get; set; } = 200;

    /// <summary>
    /// During the session, how many candle queries for the recording-only symbols may be in
    /// flight at once. All of them still wait for the same candle rate limit (half of the
    /// documented 20 per second); this only keeps a slow answer from leaving that limit unused.
    /// </summary>
    public int RecordParallelQueries { get; set; } = 3;

    /// <summary>
    /// Off by default. When on, the worker also fetches the minute bars of the research PC's list of
    /// missing bars (<see cref="ExtraRequestFile"/>, docs/bar-request-format.md) into <c>extra/</c>, never
    /// into <c>minute/</c>: only while the market is closed, only while the backfill has nothing to do
    /// (or waits for room), through the same candle client, token and rate limit as everything else.
    /// Needs the daily archives (<c>DataOutbox:Enabled</c>), the only way the bars leave the server.
    /// When off, the list is not even read.
    /// </summary>
    public bool ExtraBarsEnabled { get; set; }

    /// <summary>The list stonk-bar-request-fetch puts in place (read only).</summary>
    public string ExtraRequestFile { get; set; } = "/var/lib/stonk/bar-requests/current.json";

    /// <summary>
    /// Room for extra bars not yet confirmed uploaded (the files in <c>extra/</c> and their archives in the
    /// outbox). At this size fetching waits until stonk-data-sync confirms uploads. 0 means no cap.
    /// </summary>
    public int ExtraMaxMegabytes { get; set; } = 512;

    /// <summary>
    /// Off by default. When on, the worker also fetches Toss daily candles (<c>interval=1d</c>, <c>adjusted=false</c>)
    /// of the recording list (the trading list and the feed's top <see cref="RecordTopN"/>) and the symbols held,
    /// into <c>daily/YYYY-MM-DD.csv</c> (docs/daily-bar-format.md), and the daily archive of a day that has one
    /// carries it (archive version 3). Only while the market is closed and the clock is outside
    /// [<see cref="Stonk.Core.Models.MarketSessionConfig.MarketOpenTime"/> − <see cref="DailyBarsQuietMinutesBeforeOpen"/>,
    /// <see cref="DailyBarsFetchAfter"/>), one query at a time through the same candle client, token and rate limit
    /// as everything else. A failure is logged and skipped; it never reaches the trading loop.
    /// When off, nothing is fetched, read or written for it.
    /// </summary>
    public bool DailyBarsEnabled { get; set; }

    /// <summary>
    /// Market time from which today's daily candle counts as final. A domestic daily candle holds KRX and NXT
    /// together, and NXT trades until 20:00, so the default waits half an hour past that. Before it the
    /// fetch goes up to the day before.
    /// </summary>
    public TimeOnly DailyBarsFetchAfter { get; set; } = new(20, 30);

    /// <summary>
    /// No daily-bar query from this many minutes before the session opens: the morning belongs to the trading loop.
    /// </summary>
    public int DailyBarsQuietMinutesBeforeOpen { get; set; } = 60;

    /// <summary>How many trading days are fetched for a symbol the first time (about a year; two queries).</summary>
    public int DailyBarsHistoryDays { get; set; } = 260;

    /// <summary>
    /// Daily-bar files older than this many calendar days are deleted from the server (about 300 trading days).
    /// Apart from <see cref="KeepDays"/>: the minute window does not touch them. 0 keeps everything.
    /// </summary>
    public int DailyBarsKeepDays { get; set; } = 450;

    /// <summary>
    /// Off by default. When on, every trading morning before the open the worker queries Toss
    /// <c>GET /api/v1/price-limits</c> for <c>trading watchlist ∪ held symbols</c>, estimates today's base price
    /// by inverting the KRX ±30% tick-size rule into <c>base-prices/YYYY-MM-DD.csv</c> (packed into the day's
    /// version 3 archive), and blocks new buys for any symbol whose morning query did not succeed while still
    /// allowing exits for already-held positions (docs/holding-period.md 5.4, H3). Never runs during the session;
    /// failures only log and skip.
    /// </summary>
    public bool BasePriceEstimateEnabled { get; set; }

    /// <summary>Where <c>stonk-adjustments-fetch</c> places the research PC's factor table (read only).</summary>
    public string AdjustmentsFile { get; set; } = "/var/lib/stonk/adjustments/factors.csv";

    /// <summary>Minutes before the market open when the morning price-limit query window begins.</summary>
    public int BasePriceQueryStartMinutesBeforeOpen { get; set; } = 30;

    /// <summary>Minutes before the market open when the morning price-limit query window ends (strictly before open).</summary>
    public int BasePriceQueryCutoffMinutesBeforeOpen { get; set; } = 1;

    /// <summary>Morning base-price estimate files older than this many calendar days are deleted. 0 keeps everything.</summary>
    public int BasePriceKeepDays { get; set; } = 90;

    /// <summary>
    /// Off by default. When on, the previous close a rule receives is the day's base price (기준가) when the server knows
    /// it (the fetched factor table, or this morning's estimate under <see cref="BasePriceEstimateEnabled"/>), and the
    /// recorded last close otherwise, withheld for the day when the day opens more than 30% away from it: the same as
    /// the backtest (docs/holding-period.md 5.5, H4). Off: the recorded last close, unchecked, as before.
    /// </summary>
    public bool PreviousCloseBasePriceEnabled { get; set; }

    /// <summary>Seconds between two checks for work while there is none.</summary>
    public int IdleSeconds { get; set; } = 5;
}
