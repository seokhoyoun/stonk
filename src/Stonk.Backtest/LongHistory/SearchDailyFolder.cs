using Stonk.Core.MarketData;
using Stonk.Core.Models;
using Stonk.Core.Strategies;

namespace Stonk.Backtest.LongHistory;

/// <summary>
/// A search daily folder (<see cref="SearchDailyJoin"/>, docs/long-history.md 7.3) loaded in memory for the daily-base
/// search (docs/daily-base-search.md D5): its daily bars (optionally narrowed to the symbols the watchlist ever watches,
/// docs/daily-base-search.md 6.2), its unified v2 factor table, and its D4 delisting rule (<see cref="SearchDelistings"/>).
/// </summary>
public sealed record LoadedSearchDailyFolder(
    SearchDailyMeta Meta,
    DailyBarHistory DailyBars,
    PriceAdjustments Adjustments,
    SearchDelistings Delistings,
    int LoadedSymbols,
    int TotalFolderSymbols,
    long BarCount);

/// <summary>
/// Reads a <c>long-daily join</c> folder once into memory: verifies <c>search-daily.json</c>, refuses
/// <c>source=synthetic</c>, checks <c>delisted.csv</c> and <c>factors.csv</c>, computes <see cref="SearchDelistings"/>
/// over every symbol in the folder, and optionally retains only the bars of <c>keepSymbols</c> to cut RAM usage
/// (docs/daily-base-search.md 6.2) without changing any backtest result.
/// </summary>
public static class SearchDailyFolder
{
    /// <summary>
    /// Reads the trading dates of <paramref name="folder"/> after verifying <c>search-daily.json</c> and its day count.
    /// Does not read the CSV bodies yet, so the caller can determine which symbols a watchlist ever watches first.
    /// </summary>
    public static (SearchDailyMeta Meta, IReadOnlyList<DateOnly> Dates) Inspect(string folder)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        var meta = SearchDailyJoin.ReadMeta(folder);
        var store = new DailyBarStore(Path.Combine(folder, LongDailyBuild.DailyFolder), DailyBarFile.SourceDataGoKr);
        var dates = store.ListDates();
        if (dates.Count != meta.Days || dates.Count == 0 || dates[0] != meta.From || dates[^1] != meta.To)
        {
            throw new InvalidDataException($"'{folder}'의 일봉 날들이 {SearchDailyJoin.MetaFile}과 다릅니다. long-daily join으로 다시 만드십시오.");
        }

        return (meta, dates);
    }

    /// <param name="folder">Folder written by <c>stonk-research long-daily join</c>.</param>
    /// <param name="keepSymbols">
    /// Optional set of symbols whose daily bars are kept in memory (for example, every symbol that ever appears in the
    /// search's watchlist). <c>null</c> keeps every symbol in the folder. <see cref="SearchDelistings"/> is always built
    /// from every symbol's last bar in the whole folder.
    /// </param>
    public static LoadedSearchDailyFolder Load(string folder, IReadOnlySet<string>? keepSymbols = null)
    {
        var (meta, dates) = Inspect(folder);
        var factorsPath = Path.Combine(folder, LongDailyBuild.FactorsFile);
        if (!File.Exists(factorsPath))
        {
            throw new InvalidDataException($"'{folder}'에 {LongDailyBuild.FactorsFile}가 없습니다. long-daily join으로 다시 만드십시오.");
        }

        var adjustments = PriceAdjustments.Load(factorsPath);
        var list = DelistingList.Load(folder);
        if (list is null && meta.DelistingEvents is not null)
        {
            throw new InvalidDataException($"'{folder}'에 {DelistingList.FileName}이 없습니다 ({SearchDailyJoin.MetaFile}에는 있다고 적혀 있음). long-daily join으로 다시 만드십시오.");
        }

        var store = new DailyBarStore(Path.Combine(folder, LongDailyBuild.DailyFolder), DailyBarFile.SourceDataGoKr);
        var lastBars = new Dictionary<string, DateOnly>(StringComparer.Ordinal);
        var days = new Dictionary<DateOnly, IReadOnlyDictionary<string, DailyBar>>(dates.Count);
        var interned = new Dictionary<string, string>(StringComparer.Ordinal);
        var loadedSymbols = new HashSet<string>(StringComparer.Ordinal);
        long barCount = 0;

        string Intern(string code) => interned.TryGetValue(code, out var known) ? known : interned[code] = code;

        foreach (var date in dates)
        {
            var path = store.GetPath(date);
            var content = DailyBarFile.TryRead(path) ?? throw new InvalidDataException($"{date:yyyy-MM-dd} 일봉 파일을 읽을 수 없습니다.");
            if (content.Date != date)
            {
                throw new InvalidDataException($"{path}: 파일 안 날짜({content.Date:yyyy-MM-dd})가 파일 이름({date:yyyy-MM-dd})과 다릅니다.");
            }

            SyntheticDelisted.Refuse(content.Source, path);
            var dayBars = new Dictionary<string, DailyBar>(keepSymbols is null ? content.Bars.Count : Math.Min(content.Bars.Count, keepSymbols.Count), StringComparer.Ordinal);
            foreach (var bar in content.Bars)
            {
                var symbol = Intern(bar.Symbol);
                lastBars[symbol] = date;
                if (keepSymbols is not null && !keepSymbols.Contains(symbol))
                {
                    continue;
                }

                var stored = ReferenceEquals(symbol, bar.Symbol) ? bar : bar with { Symbol = symbol };
                if (dayBars.TryAdd(symbol, stored))
                {
                    loadedSymbols.Add(symbol);
                    barCount++;
                }
            }

            days[date] = dayBars;
        }

        var delistings = new SearchDelistings(lastBars, dates[^1], list, meta.Listed.ToHashSet(StringComparer.Ordinal));
        var history = new DailyBarHistory(dates, d => days.TryGetValue(d, out var b) ? b : null, adjustments);
        return new LoadedSearchDailyFolder(meta, history, adjustments, delistings, loadedSymbols.Count, lastBars.Count, barCount);
    }
}
