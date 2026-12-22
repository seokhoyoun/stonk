using Stonk.Core.MarketData;

namespace Stonk.Backtest.LongHistory;

/// <summary>A holding still held at the end of a run whose symbol has no daily bar on the run's last day.</summary>
/// <param name="LastBar">The symbol's last daily bar on or before the run's last day.</param>
/// <param name="DelistedOn">KIND's delisting date of the code on or after <paramref name="LastBar"/>, or <c>null</c>.</param>
/// <param name="Delisted">Whether it counts as delisted (worth 0 from the trading day after <paramref name="LastBar"/>).</param>
/// <param name="LiquidationValue">Its value at the last close (what the engine keeps it at to the end).</param>
public sealed record StuckHolding(string Symbol, DateOnly? BoughtOn, DateOnly LastBar, DateOnly? DelistedOn, bool Delisted, decimal LiquidationValue);

/// <summary>
/// The delisting rule of the gate (docs/long-history.md 2.5, holding-period.md decision 14). A symbol's daily bars stop
/// at its last trading day (the last day of 정리매매 when the source has it); until then a rule may sell it. A holding
/// still held after that cannot be sold, and the engine keeps it at the last close to the end. The gate judges on the
/// conservative side: a delisted holding is worth <b>0 from the trading day after its last bar</b>, its money lost and
/// its slot still taken. Delisted means: with KIND's list, the list has a delisting of the code on or after the last
/// bar (a merger, a move to the other market whose code stops, any reason alike); without the list, the code is not in
/// today's listed list (Toss). Other stuck holdings are a trading halt over the end and stay at the last close.
/// </summary>
public static class DelistedHoldings
{
    public const string RuleWithList =
        "KIND 상장폐지 목록에 마지막 일봉 날이나 그 뒤의 폐지가 있는 종목의 못 판 보유는 마지막 일봉 다음 거래일부터 0원 (폐지 사유를 가리지 않음)";

    public const string RuleWithoutList =
        "상장폐지 목록이 없어, 지금 상장 목록(토스)에 없는 종목의 못 판 보유를 마지막 일봉 다음 거래일부터 0원으로 봄";

    /// <summary>Whether a symbol whose bars end at <paramref name="lastBar"/> counts as delisted.</summary>
    public static bool IsDelisted(string symbol, DateOnly lastBar, DelistingList? list, IReadOnlySet<string> survivors) =>
        list is null ? !survivors.Contains(symbol) : list.DelistedOnOrAfter(symbol, lastBar) is not null;

    public const string RuleForSearch =
        "일봉이 일봉 폴더의 끝 전에 끝난 종목 가운데 KIND 상장폐지 목록에 있거나, 목록에 없어도 지금 상장 목록에 없는 종목의 못 판 보유는 마지막 일봉 다음 거래일부터 0원. " +
        "그 밖(지금 상장 중)은 거래 정지로 보고 마지막 종가";

    /// <summary>
    /// The search's rule (docs/daily-base-search.md 5절, D4) for a symbol whose bars end at <paramref name="lastBar"/>:
    /// the gate's with KIND's list, and without a KIND record the gate's rule without a list. It can only call more
    /// symbols delisted than the gate does.
    /// </summary>
    public static bool IsDelistedForSearch(string symbol, DateOnly lastBar, DelistingList? list, IReadOnlySet<string> listed) =>
        (list is not null && IsDelisted(symbol, lastBar, list, listed)) || IsDelisted(symbol, lastBar, null, listed);

    /// <summary>The run's ending holdings without a bar on its last day, by <paramref name="lastBars"/> (symbols → last bar).</summary>
    public static IReadOnlyList<StuckHolding> Find(
        BacktestResult result,
        Func<IReadOnlyCollection<string>, IReadOnlyDictionary<string, DateOnly>> lastBars,
        DelistingList? list,
        IReadOnlySet<string> survivors)
    {
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(lastBars);
        ArgumentNullException.ThrowIfNull(survivors);
        if (result.Days.Count == 0 || result.EndingHoldings.Count == 0)
        {
            return [];
        }

        var lastDay = result.Days[^1].Date;
        var seen = lastBars(result.EndingHoldings.Select(h => h.Symbol).Distinct(StringComparer.Ordinal).ToList());
        return result.EndingHoldings
            .Where(h => seen.TryGetValue(h.Symbol, out var last) && last < lastDay)
            .Select(h =>
            {
                var last = seen[h.Symbol];
                return new StuckHolding(h.Symbol, h.BoughtOn, last, list?.DelistedOnOrAfter(h.Symbol, last), IsDelisted(h.Symbol, last, list, survivors), h.LiquidationValue);
            })
            .OrderBy(s => s.LastBar)
            .ThenBy(s => s.Symbol, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>What the delisted holdings take off a day's value: each one's value from the day after its last bar.</summary>
    public static decimal Deduction(IReadOnlyList<StuckHolding> stuck, DateOnly date)
    {
        var sum = 0m;
        foreach (var s in stuck)
        {
            if (s.Delisted && date > s.LastBar)
            {
                sum += s.LiquidationValue;
            }
        }

        return sum;
    }

    /// <summary>Each symbol's last bar on or before the last of <paramref name="dates"/>, read from the end backwards until all are found.</summary>
    public static IReadOnlyDictionary<string, DateOnly> LastBarsBackward(DailyBarStore store, IReadOnlyList<DateOnly> dates, IReadOnlyCollection<string> symbols)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(dates);
        ArgumentNullException.ThrowIfNull(symbols);
        var wanted = symbols.ToHashSet(StringComparer.Ordinal);
        var found = new Dictionary<string, DateOnly>(StringComparer.Ordinal);
        for (var i = dates.Count - 1; i >= 0 && wanted.Count > 0; i--)
        {
            if (DailyBarFile.TryRead(store.GetPath(dates[i])) is not { } content)
            {
                continue;
            }

            foreach (var bar in content.Bars)
            {
                if (wanted.Remove(bar.Symbol))
                {
                    found[bar.Symbol] = dates[i];
                }
            }
        }

        return found;
    }
}
