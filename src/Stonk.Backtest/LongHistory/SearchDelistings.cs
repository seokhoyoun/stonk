using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Stonk.Core.MarketData;
using Stonk.Core.Strategies;

namespace Stonk.Backtest.LongHistory;

/// <summary>A symbol the search values at 0 from the trading day after <paramref name="LastBar"/>.</summary>
/// <param name="LastBar">Its last daily bar in the whole daily folder.</param>
/// <param name="DelistedOn">KIND's delisting date on or after <paramref name="LastBar"/>, or <c>null</c> when it counts as delisted without a KIND record.</param>
public sealed record SearchDelisting(string Symbol, DateOnly LastBar, DateOnly? DelistedOn);

/// <summary>
/// The search's delisting rule (docs/daily-base-search.md 5절, D4) as both engines read it: a holding of a symbol whose
/// daily bars ended <b>before the end of the daily folder</b> and that counts as delisted
/// (<see cref="DelistedHoldings.IsDelistedForSearch"/>) is worth 0 from the trading day after its last bar.
/// <para>The last bars are those of the whole folder, never of the stretch a backtest runs on: a symbol that still has
/// bars after a fold's end is not delisted there. The rule changes only the liquidation value; no rule, order, cash or
/// slot reads it, so the trades are the same with and without it.</para>
/// </summary>
public sealed class SearchDelistings
{
    /// <summary>Hashed into the search's resume check, with the delisted symbols, when there are any.</summary>
    public const string Revision = "delisted-to-zero 1";

    private readonly SortedDictionary<string, SearchDelisting> _delisted = new(StringComparer.Ordinal);

    /// <param name="lastBars">Every symbol's last daily bar in the whole folder.</param>
    /// <param name="dataTo">The folder's last day.</param>
    /// <param name="list">KIND's list, or <c>null</c> without one.</param>
    /// <param name="listed">Today's listed symbols.</param>
    public SearchDelistings(IReadOnlyDictionary<string, DateOnly> lastBars, DateOnly dataTo, DelistingList? list, IReadOnlySet<string> listed)
    {
        ArgumentNullException.ThrowIfNull(lastBars);
        ArgumentNullException.ThrowIfNull(listed);
        DataTo = dataTo;
        foreach (var (symbol, last) in lastBars)
        {
            if (last < dataTo && DelistedHoldings.IsDelistedForSearch(symbol, last, list, listed))
            {
                _delisted[symbol] = new SearchDelisting(symbol, last, list?.DelistedOnOrAfter(symbol, last));
            }
        }
    }

    /// <summary>The last day of the daily bars the rule was made from: a delisting after it is not known.</summary>
    public DateOnly DataTo { get; }

    /// <summary>The delisted symbols, by code. Empty: the rule changes nothing.</summary>
    public IReadOnlyCollection<SearchDelisting> Delisted => _delisted.Values;

    /// <summary>The delisting of <paramref name="symbol"/> when a holding of it is worth 0 at the end of <paramref name="date"/>, or <c>null</c>.</summary>
    public SearchDelisting? WorthlessOn(string symbol, DateOnly date) =>
        _delisted.TryGetValue(symbol, out var delisting) && date > delisting.LastBar ? delisting : null;

    /// <summary>What the resume check hashes: the rule's revision and every delisted symbol with its last bar.</summary>
    public string Digest()
    {
        var text = new StringBuilder(Revision);
        foreach (var d in _delisted.Values)
        {
            text.Append(CultureInfo.InvariantCulture, $";{d.Symbol} {d.LastBar:yyyyMMdd} {d.DelistedOn:yyyyMMdd}");
        }

        return Revision + " " + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
    }

    /// <summary>The rule from daily bars in memory. <paramref name="wholeFolder"/> must hold every day of the folder.</summary>
    public static SearchDelistings FromHistory(DailyBarHistory wholeFolder, DelistingList? list, IReadOnlySet<string> listed)
    {
        ArgumentNullException.ThrowIfNull(wholeFolder);
        return Of(wholeFolder.Dates, date => wholeFolder.RawDay(date)?.Keys, list, listed);
    }

    /// <summary>
    /// The rule of a search daily folder (<see cref="SearchDailyJoin"/>, docs/long-history.md 7.3): its day files, its
    /// <c>delisted.csv</c> and the listed symbols of its <c>search-daily.json</c>. A folder missing days or the list its
    /// <c>search-daily.json</c> tells of is refused: a symbol would wrongly look ended, or its record be missed.
    /// </summary>
    public static SearchDelistings FromSearchFolder(string folder)
    {
        var meta = SearchDailyJoin.ReadMeta(folder);
        var store = new DailyBarStore(Path.Combine(folder, LongDailyBuild.DailyFolder), DailyBarFile.SourceDataGoKr);
        var dates = store.ListDates();
        if (dates.Count != meta.Days || dates.Count == 0 || dates[0] != meta.From || dates[^1] != meta.To)
        {
            throw new InvalidDataException($"'{folder}'의 일봉 날들이 {SearchDailyJoin.MetaFile}과 다릅니다. long-daily join으로 다시 만드십시오.");
        }

        var list = DelistingList.Load(folder);
        if (list is null && meta.DelistingEvents is not null)
        {
            throw new InvalidDataException($"'{folder}'에 {DelistingList.FileName}이 없습니다 ({SearchDailyJoin.MetaFile}에는 있다고 적혀 있음). long-daily join으로 다시 만드십시오.");
        }

        // The files' own source is kept (KRX and data.go.kr days), as the gate reads them.
        return Of(
            dates,
            date =>
            {
                var content = DailyBarFile.TryRead(store.GetPath(date)) ?? throw new InvalidDataException($"{date:yyyy-MM-dd} 일봉 파일을 읽을 수 없습니다.");
                SyntheticDelisted.Refuse(content.Source, store.GetPath(date));
                return content.Bars.Select(b => b.Symbol);
            },
            list,
            meta.Listed.ToHashSet(StringComparer.Ordinal));
    }

    private static SearchDelistings Of(IReadOnlyList<DateOnly> dates, Func<DateOnly, IEnumerable<string>?> symbols, DelistingList? list, IReadOnlySet<string> listed)
    {
        if (dates.Count == 0)
        {
            throw new ArgumentException("There is no daily bar to take the last bars from.", nameof(dates));
        }

        var last = new Dictionary<string, DateOnly>(StringComparer.Ordinal);
        foreach (var date in dates)
        {
            foreach (var symbol in symbols(date) ?? [])
            {
                last[symbol] = date;
            }
        }

        return new SearchDelistings(last, dates[^1], list, listed);
    }
}
