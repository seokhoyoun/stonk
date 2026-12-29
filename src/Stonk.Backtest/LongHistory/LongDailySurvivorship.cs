using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Stonk.Core.MarketData;
using Stonk.Core.Models;
using Stonk.Core.Rules;
using Stonk.Core.Strategies;

namespace Stonk.Backtest.LongHistory;

/// <summary>A holding still held at the end of a part B run whose symbol has no daily bar on the last day.</summary>
/// <param name="Delisted"><c>true</c> when it counts as delisted (<see cref="DelistedHoldings.IsDelisted"/>: KIND's list has a delisting of it on or after its last bar, or without the list it is not in today's listed list); <c>false</c> for a halt over the period's end.</param>
/// <param name="LastBar">The last day the symbol had a daily bar in part B.</param>
/// <param name="ValueShare">Its liquidation value at the last close, as a share of the run's last liquidation value.</param>
public sealed record SurvivorshipStuckHolding(string Symbol, bool Delisted, DateOnly? BoughtOn, DateOnly LastBar, decimal ValueShare);

/// <summary>The numbers of one run over part B (one universe).</summary>
/// <param name="ClosedTrades">Sells that closed shares (a sell over the single-order limit counts once per part, as in <c>trades.csv</c>).</param>
/// <param name="BuyFills">Buy fills.</param>
/// <param name="HoldingIntervals">Intervals from a buy of a symbol not held to the sale of its last share (open ones counted).</param>
/// <param name="DaysWithFeedRanks">Days the watchlist gave ranks a rule may use (a feed at most five days old); 0 without a feed.</param>
/// <param name="DaysWatching">Days the watchlist watched at least one symbol.</param>
/// <param name="ZeroTotalReturn">The total return when every delisted holding (<see cref="Stuck"/> with <c>Delisted</c>) is worth 0 from the day after its last bar (decision 14).</param>
public sealed record SurvivorshipRun(
    string Universe,
    int TradingDays,
    decimal TotalReturn,
    decimal AnnualizedReturn,
    decimal MaxDrawdown,
    DateOnly? DrawdownPeak,
    DateOnly? DrawdownTrough,
    int ClosedTrades,
    int BuyFills,
    int HoldingIntervals,
    int DaysWithFills,
    int DaysWatching,
    int DaysWithFeedRanks,
    IReadOnlyList<SurvivorshipStuckHolding> Stuck,
    decimal ZeroTotalReturn,
    decimal ZeroAnnualizedReturn,
    decimal ZeroMaxDrawdown);

/// <summary>One recipe measured on both universes, or why it was not.</summary>
public sealed record SurvivorshipRecipe(
    string Label,
    string Sha256,
    string? NotApplicable,
    SurvivorshipRun? AllSymbols,
    SurvivorshipRun? SurvivorsOnly)
{
    /// <summary>(나) − (가) of the annualized return: how much better the survivors-only universe looks.</summary>
    public decimal? AnnualizedDifference => SurvivorsOnly is null || AllSymbols is null ? null : SurvivorsOnly.AnnualizedReturn - AllSymbols.AnnualizedReturn;

    /// <summary>(나) − (가) of the total return.</summary>
    public decimal? TotalDifference => SurvivorsOnly is null || AllSymbols is null ? null : SurvivorsOnly.TotalReturn - AllSymbols.TotalReturn;

    /// <summary>(나) − (가) of the largest drop: negative when the survivors-only universe looks shallower.</summary>
    public decimal? DrawdownDifference => SurvivorsOnly is null || AllSymbols is null ? null : SurvivorsOnly.MaxDrawdown - AllSymbols.MaxDrawdown;

    /// <summary>(나) − (가) of the annualized return with the delisted holdings of (가) at 0.</summary>
    public decimal? ZeroAnnualizedDifference => SurvivorsOnly is null || AllSymbols is null ? null : SurvivorsOnly.AnnualizedReturn - AllSymbols.ZeroAnnualizedReturn;
}

/// <summary>What <c>survivorship.json</c> holds.</summary>
public sealed record SurvivorshipReport(
    string Format,
    int Version,
    DateOnly From,
    DateOnly To,
    int TradingDays,
    string DataVersion,
    long SymbolDays,
    long MissingSymbolDays,
    int SymbolsNotListed,
    int SymbolsNotListedEndingEarly,
    string Watchlist,
    IReadOnlyList<SurvivorshipRecipe> Recipes,
    IReadOnlyList<string> Notes);

/// <summary>
/// The survivor-bias measurement on part B (docs/long-history.md 2.3 point 3, 7.2): each recipe runs twice with the fast
/// daily engine over part B of a long daily folder (its first day through <see cref="LongHistoryRules.LongDailyTo"/>), once on
/// every symbol data.go.kr had that day (delisted ones included) and once on the symbols listed today only (the Toss
/// list: the condition part A is built under). The difference is the yardstick for how optimistic part A is. It ranks
/// nothing and writes no ledger line: it is a measurement of the data, not a choice of a candidate.
/// </summary>
public static class LongDailySurvivorship
{
    public const string FormatName = "stonk-long-daily-survivorship";
    public const int FormatVersion = 1;
    public const string ReportFile = "survivorship.md";
    public const string JsonFile = "survivorship.json";
    public const string AllSymbolsUniverse = "전 종목 (상장폐지 포함, 구간 B)";
    public const string SurvivorsUniverse = "지금 상장 종목만 (토스 목록, 같은 구간 B 일봉)";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    /// <param name="settings">Cash, costs, fills and risk; <see cref="BacktestSettings.From"/> and <see cref="BacktestSettings.To"/> are set here.</param>
    /// <param name="watchlist">The (가) side's watchlist; the (나) side wraps it in <see cref="SurvivorsOnlyWatchlist"/>.</param>
    public static async Task<SurvivorshipReport> RunAsync(
        IReadOnlyList<GateCandidate> recipes,
        string longDailyFolder,
        BacktestSettings settings,
        IWatchlistSource watchlist,
        string outFolder,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(recipes);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(watchlist);
        var meta = LongDailyBuild.ReadMeta(longDailyFolder);
        if (meta.Boundary is not { } boundary)
        {
            throw new InvalidOperationException($"'{longDailyFolder}' has no part B (no data.go.kr day): there is nothing to measure the survivor bias on.");
        }

        var store = new DailyBarStore(Path.Combine(longDailyFolder, LongDailyBuild.DailyFolder), DailyBarFile.SourceTossDaily);
        var dates = store.ListDates().Where(d => d >= boundary && d <= LongHistoryRules.LongDailyTo).ToList();
        if (dates.Count == 0)
        {
            throw new InvalidOperationException($"'{longDailyFolder}' has no daily bar between {boundary:yyyy-MM-dd} and {LongHistoryRules.LongDailyTo:yyyy-MM-dd}.");
        }

        var factorsPath = Path.Combine(longDailyFolder, LongDailyBuild.FactorsFile);
        var adjustments = File.Exists(factorsPath) ? PriceAdjustments.Load(factorsPath) : PriceAdjustments.Empty;
        var survivors = meta.Survivors.ToHashSet(StringComparer.Ordinal);
        var delistingList = DelistingList.Load(longDailyFolder);
        var first = dates[0];
        var last = dates[^1];

        // One pass over part B: the symbol-days, the ones not listed today, and each symbol's last bar.
        long symbolDays = 0, missing = 0;
        var lastBar = new Dictionary<string, DateOnly>(StringComparer.Ordinal);
        foreach (var date in dates)
        {
            if (DailyBarFile.TryRead(store.GetPath(date)) is not { } content)
            {
                continue;
            }

            SyntheticDelisted.Refuse(content.Source, store.GetPath(date));

            foreach (var bar in content.Bars)
            {
                symbolDays++;
                missing += survivors.Contains(bar.Symbol) ? 0 : 1;
                lastBar[bar.Symbol] = date;
            }
        }

        var notListed = lastBar.Keys.Where(s => !survivors.Contains(s)).ToList();
        IReadOnlyDictionary<string, DailyBar>? Read(DateOnly date, bool survivorsOnly)
        {
            if (date > LongHistoryRules.LongDailyTo)
            {
                throw new InvalidOperationException($"The measurement asked for {date:yyyy-MM-dd}, after the long daily folder's last day {LongHistoryRules.LongDailyTo:yyyy-MM-dd}.");
            }

            return DailyBarFile.TryRead(store.GetPath(date))?.Bars
                .Where(b => !survivorsOnly || survivors.Contains(b.Symbol))
                .ToDictionary(b => b.Symbol, StringComparer.Ordinal);
        }

        var run = settings with { From = first, To = last };
        var onlyWatchlist = new SurvivorsOnlyWatchlist(watchlist, survivors);
        var results = new List<SurvivorshipRecipe>();
        foreach (var recipe in recipes)
        {
            var rule = recipe.Recipe.CreateRule(RuleSettings.FromRisk(settings.Risk));
            if (DailyBacktest.WhyNot(rule) is { } why)
            {
                results.Add(new SurvivorshipRecipe(recipe.Label, recipe.Sha256, $"일봉만으로 돌 수 없는 레시피 ({why})", null, null));
                continue;
            }

            var allHistory = new DailyBarHistory(dates, d => Read(d, survivorsOnly: false), adjustments);
            var all = await DailyBacktest.RunAsync(allHistory, watchlist, run, rule, adjustments, cancellationToken: cancellationToken).ConfigureAwait(false);
            var onlyHistory = new DailyBarHistory(dates, d => Read(d, survivorsOnly: true), adjustments);
            var only = await DailyBacktest.RunAsync(
                    onlyHistory, onlyWatchlist, run, recipe.Recipe.CreateRule(RuleSettings.FromRisk(settings.Risk)), adjustments, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            results.Add(new SurvivorshipRecipe(
                recipe.Label,
                recipe.Sha256,
                null,
                Measure(all, AllSymbolsUniverse, settings.InitialCash, survivors, delistingList, lastBar, last, watchlist, allHistory),
                Measure(only, SurvivorsUniverse, settings.InitialCash, survivors, delistingList, lastBar, last, onlyWatchlist, onlyHistory)));
        }

        var notes = new List<string>
        {
            "두 쪽 모두 구간 B 첫날에 현금으로 시작한다 (구간 A의 날을 앞 기록으로 쓰지 않음: 상장폐지 종목에는 구간 A 일봉이 없어 두 쪽이 달라지지 않게).",
            delistingList is null ? $"상장폐지 가름: {DelistedHoldings.RuleWithoutList}." : $"상장폐지 가름: {DelistedHoldings.RuleWithList}.",
            "상장폐지 종목의 보유: 그 종목의 마지막 일봉(KRX·공공데이터포털에 정리매매 날이 있으면 정리매매 마지막 날) 뒤로는 팔 수 없고, 엔진은 그 마지막 종가로 기간 끝까지 평가한다(그 돈은 묶이고 그 자리는 차 있다). 0원으로 한 셈을 함께 적는다 (holding-period.md 결정 14). 마지막 일봉 전, 정리매매 날에도 일봉이 있으면 규칙대로 팔 수 있다.",
            "(나)는 그날 목록(피드)에서 지금 상장돼 있지 않은 종목을 빼고 순서를 당긴다. 마법공식 순위를 남은 회사로 다시 계산하지는 않는다 (가까운 두 회사의 순서가 바뀔 수 있는 정도의 차이).",
            "이 측정은 순위를 매기거나 후보를 고르지 않고, 탐색 장부(search-ledger.json)에 적지 않는다. 결과를 보고 레시피를 고치거나 고르는 데 쓰지 않는다 (long-history.md 7.2).",
            "구간 A(2000 ~ 구간 B 앞날)에 같은 크기가 맞는다는 보장은 없다 (2000년 무렵은 퇴출이 더 많았을 수 있다).",
            "과거의 좋은 성적은 앞으로의 성적을 약속하지 않는다."
        };
        var report = new SurvivorshipReport(
            FormatName, FormatVersion, first, last, dates.Count, meta.DataVersion, symbolDays, missing,
            notListed.Count, notListed.Count(s => lastBar[s] < last), watchlist.Describe(), results, notes);
        Directory.CreateDirectory(outFolder);
        File.WriteAllBytes(Path.Combine(outFolder, JsonFile), Utf8NoBom.GetBytes(JsonSerializer.Serialize(report, JsonOptions) + "\n"));
        File.WriteAllBytes(Path.Combine(outFolder, ReportFile), Utf8NoBom.GetBytes(Markdown(report)));
        return report;
    }

    private static SurvivorshipRun Measure(
        BacktestResult result,
        string universe,
        decimal cash,
        IReadOnlySet<string> survivors,
        DelistingList? delistingList,
        IReadOnlyDictionary<string, DateOnly> lastBar,
        DateOnly last,
        IWatchlistSource watchlist,
        DailyBarHistory history)
    {
        var endValue = result.Days.Count == 0 ? cash : Value(result.Days[^1]);
        var stuck = result.EndingHoldings
            .Where(h => lastBar.TryGetValue(h.Symbol, out var seen) && seen < last)
            .Select(h => (Holding: h, Row: new SurvivorshipStuckHolding(
                h.Symbol,
                DelistedHoldings.IsDelisted(h.Symbol, lastBar[h.Symbol], delistingList, survivors),
                h.BoughtOn,
                lastBar[h.Symbol],
                endValue == 0m ? 0m : Math.Round(h.LiquidationValue / endValue, 10))))
            .OrderBy(x => x.Row.LastBar)
            .ThenBy(x => x.Row.Symbol, StringComparer.Ordinal)
            .ToList();

        // Decision 14: the same days with each delisted holding worth 0 from the day after its last bar.
        var delisted = stuck.Where(x => x.Row.Delisted).ToList();
        var values = result.Days.Select(d => (d.Date, Value: Value(d))).ToList();
        var zeroValues = values
            .Select(v => (v.Date, Value: v.Value - delisted.Where(x => v.Date > x.Row.LastBar).Sum(x => x.Holding.LiquidationValue)))
            .ToList();
        var (total, annualized, drawdown, peak, trough) = Numbers(values, cash);
        var (zeroTotal, zeroAnnualized, zeroDrawdown, _, _) = Numbers(zeroValues, cash);

        int watching = 0, ranked = 0;
        foreach (var date in history.Dates)
        {
            var symbols = history.RawDay(date) is { } day ? day.Keys.Order(StringComparer.Ordinal).ToList() : [];
            var selection = watchlist.GetWatchlist(date, symbols);
            watching += selection.Symbols.Count > 0 ? 1 : 0;
            ranked += selection.RanksOn(date) is not null ? 1 : 0;
        }

        return new SurvivorshipRun(
            universe,
            result.Days.Count,
            total,
            annualized,
            drawdown,
            peak,
            trough,
            result.Trades.Count,
            result.Fills.Count(f => f.Side == OrderSide.Buy),
            result.HoldingIntervals.Count,
            result.Days.Count(d => d.FillCount > 0),
            watching,
            ranked,
            stuck.Select(x => x.Row).ToList().AsReadOnly(),
            zeroTotal,
            zeroAnnualized,
            zeroDrawdown);
    }

    /// <summary>Total, annualized (holding-period.md 7.4) and the largest drop of a value series that starts from <paramref name="cash"/>.</summary>
    private static (decimal Total, decimal Annualized, decimal Drawdown, DateOnly? Peak, DateOnly? Trough) Numbers(
        IReadOnlyList<(DateOnly Date, decimal Value)> values, decimal cash)
    {
        var peak = cash;
        DateOnly? peakDate = null;
        var drawdown = 0m;
        DateOnly? ddPeak = null, ddTrough = null;
        foreach (var (date, value) in values)
        {
            if (value > peak)
            {
                peak = value;
                peakDate = date;
                continue;
            }

            var rate = peak == 0m ? 0m : (peak - value) / peak;
            if (rate > drawdown)
            {
                drawdown = rate;
                ddPeak = peakDate;
                ddTrough = date;
            }
        }

        var end = values.Count == 0 ? cash : values[^1].Value;
        var total = cash == 0m ? 0m : end / cash - 1m;
        var annualized = values.Count == 0 ? 0m
            : total <= -1m ? -1m
            : (decimal)(Math.Pow((double)(1m + total), (double)HoldingPeriodSummary.TradingDaysPerYear / values.Count) - 1.0);
        return (Math.Round(total, 10), Math.Round(annualized, 10), Math.Round(drawdown, 10), ddPeak, ddTrough);
    }

    private static decimal Value(DayResult day) => day.LiquidationValue ?? day.EndEquity;

    private static string Percent(decimal rate) => rate.ToString("0.00%", CultureInfo.InvariantCulture);

    private static string Points(decimal? rate) => rate is null ? "-" : (rate.Value * 100m).ToString("+0.00;-0.00;0.00", CultureInfo.InvariantCulture) + "%p";

    private static string Date(DateOnly? date) => date is null ? "-" : date.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>The human report. No time stamp: the same inputs give the same bytes.</summary>
    public static string Markdown(SurvivorshipReport r)
    {
        ArgumentNullException.ThrowIfNull(r);
        var b = new StringBuilder();
        b.Append("# 생존 편향 재기 (구간 B, 상장폐지 포함 / 제외)\n\n");
        b.Append("docs/long-history.md 2.3의 3, 7.2. 같은 레시피를 구간 B에서 두 번 잰다: (가) 그날 구간 B 일봉(KRX·공공데이터포털)에 있던 전 종목(상장폐지 포함), (나) 지금 상장 종목만(토스 목록, 구간 A를 만드는 조건). **(나) − (가)가 구간 A의 생존 편향을 가늠하는 기준점이다.** 과거의 좋은 성적은 앞으로의 성적을 약속하지 않는다.\n\n");
        b.Append("| 항목 | 값 |\n| --- | --- |\n");
        b.Append($"| 기간 | {Date(r.From)} ~ {Date(r.To)} ({r.TradingDays}거래일) |\n");
        b.Append($"| 자료의 판 | `{r.DataVersion[..Math.Min(12, r.DataVersion.Length)]}` |\n");
        var share = r.SymbolDays == 0 ? "-" : (r.MissingSymbolDays / (decimal)r.SymbolDays).ToString("0.00%", CultureInfo.InvariantCulture);
        b.Append($"| 지금 상장 목록에 없는 종목·날 | {r.MissingSymbolDays:N0} / {r.SymbolDays:N0} ({share}) |\n");
        b.Append($"| 지금 상장 목록에 없는 종목 | {r.SymbolsNotListed:N0} (그 가운데 기간 끝 전에 일봉이 끝난 것 {r.SymbolsNotListedEndingEarly:N0}) |\n");
        b.Append($"| 감시 종목 | {r.Watchlist} |\n\n");

        b.Append("## 레시피마다\n\n");
        b.Append("| 레시피 | 유니버스 | 총수익 | 연 환산 | 최대 낙폭 (정점 → 바닥) | 끝난 거래 (매도) | 매수 체결 | 보유 구간 | 거래한 날 | 감시한 날 | 순위가 있던 날 | 끝까지 못 판 보유 (상장폐지 / 거래 정지) | 상장폐지 보유 0원: 총수익 · 연 환산 · 최대 낙폭 |\n");
        b.Append("| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |\n");
        foreach (var recipe in r.Recipes)
        {
            if (recipe.NotApplicable is not null)
            {
                b.Append($"| {recipe.Label} | - | - | - | - | - | - | - | - | - | - | - | {recipe.NotApplicable} |\n");
                continue;
            }

            foreach (var run in new[] { recipe.AllSymbols!, recipe.SurvivorsOnly! })
            {
                var delisted = run.Stuck.Count(s => s.Delisted);
                var halted = run.Stuck.Count - delisted;
                b.Append($"| {recipe.Label} | {run.Universe} | {Percent(run.TotalReturn)} | {Percent(run.AnnualizedReturn)} | {Percent(run.MaxDrawdown)} ({Date(run.DrawdownPeak)} → {Date(run.DrawdownTrough)}) | {run.ClosedTrades} | {run.BuyFills} | {run.HoldingIntervals} | {run.DaysWithFills} | {run.DaysWatching} / {run.TradingDays} | {run.DaysWithFeedRanks} / {run.TradingDays} | {delisted} / {halted} | {Percent(run.ZeroTotalReturn)} · {Percent(run.ZeroAnnualizedReturn)} · {Percent(run.ZeroMaxDrawdown)} |\n");
            }
        }

        b.Append("\n## 생존 편향 어림 ((나) − (가))\n\n");
        b.Append("| 레시피 | 총수익 | 연 환산 | 최대 낙폭 | 연 환산, (가)의 상장폐지 보유를 0원으로 |\n| --- | --- | --- | --- | --- |\n");
        foreach (var recipe in r.Recipes.Where(x => x.NotApplicable is null))
        {
            b.Append($"| {recipe.Label} | {Points(recipe.TotalDifference)} | {Points(recipe.AnnualizedDifference)} | {Points(recipe.DrawdownDifference)} | {Points(recipe.ZeroAnnualizedDifference)} |\n");
        }

        b.Append("\n+면 지금 상장 종목만으로 잰 쪽이 더 좋게(낙폭은 더 깊게) 나온 것이다. 낙폭이 −면 지금 상장 종목만으로 잰 쪽이 더 얕다.\n\n");

        var stuck = r.Recipes.Where(x => x.AllSymbols is not null)
            .SelectMany(x => new[] { (x.Label, Run: x.AllSymbols!), (x.Label, Run: x.SurvivorsOnly!) })
            .SelectMany(x => x.Run.Stuck.Select(s => (x.Label, x.Run.Universe, s)))
            .ToList();
        b.Append("## 끝까지 못 판 보유\n\n");
        if (stuck.Count == 0)
        {
            b.Append("없음. 기간 끝에 들고 있던 종목은 모두 마지막 날 일봉이 있었다.\n\n");
        }
        else
        {
            b.Append("기간 끝에 들고 있었는데 마지막 날 일봉이 없는 종목. 상장폐지(KIND 목록에 폐지가 있음, 목록이 없으면 지금 상장 목록에 없음)는 마지막 일봉 뒤로 팔 수 없어 마지막 종가로 평가했고, 0원 셈에서는 마지막 일봉 다음 날부터 0원이다. 거래 정지(그 밖)는 마지막 종가로만 평가한다.\n\n");
            b.Append("| 레시피 | 유니버스 | 종목 | 구분 | 산 날 | 마지막 일봉 | 끝 청산 가치에서의 몫 |\n| --- | --- | --- | --- | --- | --- | --- |\n");
            foreach (var (label, universe, s) in stuck)
            {
                b.Append($"| {label} | {universe} | {s.Symbol} | {(s.Delisted ? "상장폐지" : "거래 정지")} | {Date(s.BoughtOn)} | {Date(s.LastBar)} | {Percent(s.ValueShare)} |\n");
            }

            b.Append('\n');
        }

        b.Append("## 알아 둘 것\n\n");
        foreach (var note in r.Notes)
        {
            b.Append("- ").Append(note).Append('\n');
        }

        return b.ToString();
    }
}
