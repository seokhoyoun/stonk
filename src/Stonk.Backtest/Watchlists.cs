using System.Globalization;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Stonk.Backtest.Data;
using Stonk.Core.Feeds;
using Stonk.Core.MarketData;

namespace Stonk.Backtest;

/// <summary>The symbols watched on one trading day and where the list came from.</summary>
/// <param name="Origin">Short text for the reports, e.g. <c>fixed</c> or <c>feed 2026-12-16</c>.</param>
public sealed record WatchlistSelection(IReadOnlyList<string> Symbols, string Origin)
{
    /// <summary>
    /// The rank of every symbol in the day's feed (not only the watched ones), or <c>null</c> when the list did not
    /// come from a feed. A rule sees it as <see cref="Core.Models.StrategyContext.Rank"/>.
    /// </summary>
    public IReadOnlyDictionary<string, int>? Ranks { get; init; }

    /// <summary>The as-of date of the feed the list came from, or <c>null</c> when it did not come from a feed.</summary>
    public DateOnly? FeedAsOf { get; init; }

    /// <summary>A feed older than this many calendar days is stale: its ranks are not used (docs/holding-period.md 4.3, 9).</summary>
    public const int MaxFeedAgeDays = 5;

    /// <summary>
    /// The ranks a rule may use on <paramref name="tradingDate"/>: <see cref="Ranks"/>, or <c>null</c> when the feed is
    /// more than <see cref="MaxFeedAgeDays"/> days old (nothing is bought by rank, nothing sold by rank).
    /// </summary>
    public IReadOnlyDictionary<string, int>? RanksOn(DateOnly tradingDate) =>
        FeedAsOf is { } asOf && tradingDate.DayNumber - asOf.DayNumber > MaxFeedAgeDays ? null : Ranks;
}

/// <summary>
/// How many of a day's watched symbols had bars. A watched symbol without bars is
/// never evaluated, so a list with holes (a rebuilt past list whose symbols the
/// server did not record) would otherwise be skipped without a word.
/// </summary>
public sealed record WatchlistDay(DateOnly Date, int Watched, int WithData, string Origin);

/// <summary>Totals of <see cref="WatchlistDay"/> over a period, for the report heads.</summary>
public sealed record WatchlistCoverage(int Days, long Watched, long WithData, int DaysWithMissing)
{
    /// <summary>Share of watched symbol-days that had bars; <c>null</c> when nothing was watched.</summary>
    public decimal? Share => Watched == 0 ? null : (decimal)WithData / Watched;

    public static WatchlistCoverage Of(IEnumerable<WatchlistDay> days)
    {
        ArgumentNullException.ThrowIfNull(days);
        int count = 0, missingDays = 0;
        long watched = 0, withData = 0;
        foreach (var day in days)
        {
            count++;
            watched += day.Watched;
            withData += day.WithData;
            if (day.WithData < day.Watched)
            {
                missingDays++;
            }
        }

        return new WatchlistCoverage(count, watched, withData, missingDays);
    }

    /// <summary>
    /// Each day's watchlist and how many of it had bars, counted as the engine counts:
    /// a watched symbol has data when its file for the day holds at least one bar.
    /// </summary>
    public static IReadOnlyList<WatchlistDay> Measure(IWatchlistSource watchlist, IMinuteBarSource source, IEnumerable<DateOnly> dates)
    {
        ArgumentNullException.ThrowIfNull(watchlist);
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(dates);
        var days = new List<WatchlistDay>();
        foreach (var date in dates)
        {
            var selection = watchlist.GetWatchlist(date, source.ListSymbols(date));
            var withData = selection.Symbols.Count(s => source.TryRead(date, s) is { Bars.Count: > 0 });
            days.Add(new WatchlistDay(date, selection.Symbols.Count, withData, selection.Origin));
        }

        return days.AsReadOnly();
    }

    /// <summary>
    /// Each day's watchlist and how many of it had a daily bar (positive open and close, as
    /// <see cref="DailyBacktest"/> requires), for the daily-base search without minute bars (docs/daily-base-search.md D5).
    /// </summary>
    public static IReadOnlyList<WatchlistDay> Measure(IWatchlistSource watchlist, Core.Strategies.DailyBarHistory daily, IEnumerable<DateOnly> dates)
    {
        ArgumentNullException.ThrowIfNull(watchlist);
        ArgumentNullException.ThrowIfNull(daily);
        ArgumentNullException.ThrowIfNull(dates);
        var days = new List<WatchlistDay>();
        foreach (var date in dates)
        {
            var raw = daily.RawDay(date);
            var available = raw is null ? (IReadOnlyList<string>)[] : raw.Keys.Order(StringComparer.Ordinal).ToList().AsReadOnly();
            var selection = watchlist.GetWatchlist(date, available);
            var withData = raw is null ? 0 : selection.Symbols.Count(s => raw.TryGetValue(s, out var bar) && bar.Open > 0m && bar.Close > 0m);
            days.Add(new WatchlistDay(date, selection.Symbols.Count, withData, selection.Origin));
        }

        return days.AsReadOnly();
    }

    /// <summary>The report-head line, the same in the backtest and the search reports.</summary>
    public string Describe()
    {
        if (Share is not { } share)
        {
            return "감시 종목 가운데 시세가 있는 몫: 감시한 종목이 없음";
        }

        return string.Create(
            CultureInfo.InvariantCulture,
            $"감시 종목 가운데 시세가 있는 몫: {WithData:N0} / {Watched:N0} (종목·날, {share * 100m:0.0}%), " +
            $"시세가 빠진 종목이 있는 날 {DaysWithMissing}일 / {Days}일. 시세가 없는 종목은 규칙이 보지 않습니다 (daily.csv의 watched_symbols_with_data).");
    }
}

/// <summary>Chooses the watched symbols for a trading day using only what was known that morning.</summary>
public interface IWatchlistSource
{
    /// <param name="symbolsWithData">Symbols that have bars on <paramref name="tradingDate"/>.</param>
    WatchlistSelection GetWatchlist(DateOnly tradingDate, IReadOnlyList<string> symbolsWithData);

    /// <summary>One line for the report on how the watchlist is chosen, with its caveats.</summary>
    string Describe();
}

/// <summary>The same symbols every day.</summary>
public sealed class FixedWatchlist : IWatchlistSource
{
    private readonly IReadOnlyList<string> _symbols;

    public FixedWatchlist(IEnumerable<string> symbols)
    {
        ArgumentNullException.ThrowIfNull(symbols);
        _symbols = symbols.Select(s => s.Trim()).Where(s => s.Length > 0).Distinct(StringComparer.Ordinal).ToList().AsReadOnly();
        var invalid = _symbols.FirstOrDefault(s => !MinuteBarFile.IsValidSymbol(s));
        if (invalid is not null)
        {
            throw new ArgumentException($"'{invalid}' is not a 6-character KRX stock code.", nameof(symbols));
        }
    }

    public WatchlistSelection GetWatchlist(DateOnly tradingDate, IReadOnlyList<string> symbolsWithData) =>
        new(_symbols, "fixed");

    public string Describe() =>
        $"고정 목록 {_symbols.Count}종목. 이 목록이 돌리는 기간보다 나중에 정해진 것이면 결과가 실제보다 좋게 보일 수 있습니다.";
}

/// <summary>Every symbol that has data on the day.</summary>
public sealed class AllDataSymbolsWatchlist : IWatchlistSource
{
    public WatchlistSelection GetWatchlist(DateOnly tradingDate, IReadOnlyList<string> symbolsWithData) =>
        new(symbolsWithData, "all-data");

    public string Describe() =>
        "그날 시세 파일이 있는 모든 종목. 어떤 종목의 시세를 모을지를 나중에 정했다면 결과가 실제보다 좋게 보일 수 있습니다.";
}

/// <summary>
/// Feed ranks given per trading day (a made-up feed for tests and probes): the watched symbols are the ranked ones of
/// rank <c>topN</c> or better, best first, and a rule sees every rank of the day. A day without ranks watches nothing.
/// </summary>
public sealed class RankedWatchlist(IReadOnlyDictionary<DateOnly, IReadOnlyDictionary<string, int>> ranks, int topN) : IWatchlistSource
{
    public WatchlistSelection GetWatchlist(DateOnly tradingDate, IReadOnlyList<string> symbolsWithData)
    {
        if (!ranks.TryGetValue(tradingDate, out var day))
        {
            return new WatchlistSelection([], "no-feed");
        }

        var symbols = day.Where(r => r.Value <= topN).OrderBy(r => r.Value).ThenBy(r => r.Key, StringComparer.Ordinal).Select(r => r.Key).ToList();
        return new WatchlistSelection(symbols.AsReadOnly(), "ranks") { Ranks = day, FeedAsOf = tradingDate };
    }

    public string Describe() => $"날짜별 순위 {ranks.Count}일의 상위 {topN}종목.";
}

/// <summary>
/// The Malphite feed as it stood on the morning of each trading day: of the feed
/// files in a folder, the newest one generated before that day's market open.
/// A feed generated later is never used for an earlier day.
/// </summary>
public sealed class DatedFeedWatchlist : IWatchlistSource
{
    private readonly IReadOnlyList<MagicFormulaFeed> _feeds;
    private readonly int _topN;
    private readonly IWatchlistSource? _fallback;
    private readonly TimeZoneInfo _marketTimeZone;
    private readonly TimeOnly _marketOpen;
    private readonly string _directory;
    private readonly Dictionary<MagicFormulaFeed, IReadOnlyDictionary<string, int>> _ranks = new(ReferenceEqualityComparer.Instance);

    private DatedFeedWatchlist(
        string directory,
        IReadOnlyList<MagicFormulaFeed> feeds,
        int topN,
        IWatchlistSource? fallback,
        TimeZoneInfo marketTimeZone,
        TimeOnly marketOpen)
    {
        _directory = directory;
        _feeds = feeds;
        _topN = topN;
        _fallback = fallback;
        _marketTimeZone = marketTimeZone;
        _marketOpen = marketOpen;
    }

    public int FeedCount => _feeds.Count;

    /// <summary>
    /// Loads every <c>*.json</c> feed file in <paramref name="directory"/> with the same
    /// loader and validation the live worker uses. A file that fails validation stops the load.
    /// </summary>
    public static async Task<DatedFeedWatchlist> LoadAsync(
        string directory,
        int topN,
        IWatchlistSource? fallback,
        TimeZoneInfo marketTimeZone,
        TimeOnly marketOpen,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(topN);
        ArgumentNullException.ThrowIfNull(marketTimeZone);
        if (!Directory.Exists(directory))
        {
            throw new DirectoryNotFoundException($"Feed history folder '{directory}' does not exist.");
        }

        var feeds = new List<MagicFormulaFeed>();
        foreach (var file in Directory.EnumerateFiles(directory, "*.json").OrderBy(f => f, StringComparer.Ordinal))
        {
            var provider = new JsonMagicFormulaFeedProvider(
                Options.Create(new MagicFormulaFeedOptions { FeedFilePath = file, MaxStaleDays = -1 }),
                NullLogger<JsonMagicFormulaFeedProvider>.Instance);
            var feed = await provider.LoadLatestAsync(cancellationToken).ConfigureAwait(false);
            if (feed is not null)
            {
                feeds.Add(feed);
            }
        }

        feeds.Sort((a, b) => a.GeneratedAt.CompareTo(b.GeneratedAt));
        return new DatedFeedWatchlist(directory, feeds.AsReadOnly(), topN, fallback, marketTimeZone, marketOpen);
    }

    public WatchlistSelection GetWatchlist(DateOnly tradingDate, IReadOnlyList<string> symbolsWithData)
    {
        var open = MarketTimeZone.ToInstant(_marketTimeZone, tradingDate, _marketOpen);

        // Newest feed that already existed when the market opened that day (_feeds is sorted by GeneratedAt).
        MagicFormulaFeed? chosen = null;
        foreach (var feed in _feeds)
        {
            if (feed.GeneratedAt >= open)
            {
                break;
            }

            if (feed.AsOfDate <= tradingDate)
            {
                chosen = feed;
            }
        }

        if (chosen is null)
        {
            if (_fallback is null)
            {
                return new WatchlistSelection([], "no-feed");
            }

            var fallback = _fallback.GetWatchlist(tradingDate, symbolsWithData);
            return fallback with { Origin = $"no-feed/{fallback.Origin}" };
        }

        var symbols = chosen.Items.Take(_topN).Select(i => i.Symbol).ToList().AsReadOnly();
        // The producer says whose list it is: a rebuilt past list (stonk-pit) or the live feed's maker.
        return new WatchlistSelection(
            symbols,
            "feed " + chosen.AsOfDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + " (" + chosen.Producer + ")")
        {
            Ranks = RanksOf(chosen),
            FeedAsOf = chosen.AsOfDate
        };
    }

    private IReadOnlyDictionary<string, int> RanksOf(MagicFormulaFeed feed)
    {
        lock (_ranks)
        {
            if (!_ranks.TryGetValue(feed, out var ranks))
            {
                var map = new Dictionary<string, int>(StringComparer.Ordinal);
                foreach (var item in feed.Items)
                {
                    map.TryAdd(item.Symbol, item.Rank);
                }

                ranks = map;
                _ranks[feed] = ranks;
            }

            return ranks;
        }
    }

    public string Describe()
    {
        var fallback = _fallback is null
            ? "그날 아침까지 나온 피드가 없는 날은 감시 종목이 없습니다."
            : "그날 아침까지 나온 피드가 없는 날은 다음을 씁니다: " + _fallback.Describe();
        return $"날짜별 피드 {_feeds.Count}개 ('{Path.GetFileName(Path.TrimEndingDirectorySeparator(_directory))}' 폴더), " +
               $"그날 장 시작 전에 만들어진 가장 새 피드의 상위 {_topN}종목. {fallback}";
    }
}

/// <summary>
/// The watchlist the worker recorded on each day (<c>&lt;data&gt;/YYYY-MM-DD/day.json</c>,
/// carried by the daily archives, docs/data-sync.md): the symbols it watched from the
/// start of that day's session. Days without a record use the fallback.
/// </summary>
public sealed class RecordedDayWatchlist : IWatchlistSource
{
    private readonly string _barsDirectory;
    private readonly IWatchlistSource _fallback;
    private readonly int _recordedDays;

    private RecordedDayWatchlist(string barsDirectory, IWatchlistSource fallback, int recordedDays)
    {
        _barsDirectory = barsDirectory;
        _fallback = fallback;
        _recordedDays = recordedDays;
    }

    public int RecordedDays => _recordedDays;

    /// <summary>
    /// The recorded watchlists of the bar folder, or <c>null</c> when no day in it has one.
    /// A record that cannot be read stops the run, as a broken bar file does.
    /// </summary>
    public static RecordedDayWatchlist? TryLoad(string barsDirectory, IWatchlistSource fallback)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(barsDirectory);
        ArgumentNullException.ThrowIfNull(fallback);
        var store = new MinuteBarStore(barsDirectory);
        var recorded = store.ListDates().Count(date => Read(barsDirectory, date)?.Watchlist is not null);
        return recorded == 0 ? null : new RecordedDayWatchlist(barsDirectory, fallback, recorded);
    }

    public WatchlistSelection GetWatchlist(DateOnly tradingDate, IReadOnlyList<string> symbolsWithData)
    {
        if (Read(_barsDirectory, tradingDate)?.Watchlist is { } watchlist)
        {
            return new WatchlistSelection(watchlist.Symbols, "recorded " + watchlist.Origin);
        }

        var fallback = _fallback.GetWatchlist(tradingDate, symbolsWithData);
        return fallback with { Origin = $"no-record/{fallback.Origin}" };
    }

    public string Describe() =>
        $"서버가 기록한 그날의 감시 종목 ({_recordedDays}일): 그날 장이 열릴 때 워커가 보던 종목. " +
        "기록이 없는 날은 다음을 씁니다: " + _fallback.Describe();

    private static TradingDayRecord? Read(string barsDirectory, DateOnly date)
    {
        var path = Path.Combine(barsDirectory, date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), TradingDayRecord.FileName);
        try
        {
            return TradingDayRecordFile.TryRead(path, date);
        }
        catch (FormatException ex)
        {
            throw new InvalidOperationException($"그날의 기록 '{path}'를 읽을 수 없습니다: {ex.Message}", ex);
        }
    }
}
