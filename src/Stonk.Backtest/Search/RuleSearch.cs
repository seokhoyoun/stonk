using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Stonk.Backtest.Data;
using Stonk.Backtest.LongHistory;
using Stonk.Core.Interfaces;
using Stonk.Core.MarketData;
using Stonk.Core.Models;
using Stonk.Core.Rules;
using Stonk.Core.Rules.Blocks;
using Stonk.Core.Strategies;

namespace Stonk.Backtest.Search;

/// <summary>How the search runs (docs/rule-search.md). None of these change how a backtest is calculated.</summary>
public sealed record SearchSettings
{
    /// <summary>Seed of the genetic search. The same seed, data and settings give the same ranking.</summary>
    public int Seed { get; init; } = 1;

    /// <summary>Candidates per generation, per rule type, per fold.</summary>
    public int Population { get; init; } = 40;

    /// <summary>Generations per rule type, per fold (the first is random).</summary>
    public int Generations { get; init; } = 15;

    /// <summary>Walk-forward folds wanted; fewer are used when the period is short (<see cref="FoldPlan"/>).</summary>
    public int Folds { get; init; } = 3;

    /// <summary>Share of the period's trading days, at its end, used only to check (0.3 = the last 30%).</summary>
    public decimal CheckShare { get; init; } = 0.3m;

    /// <summary>
    /// Share of the period's trading days, at its very end, held back (0.2 = the last 20%).
    /// Neither the search nor the ranking reads these days; only the chosen candidate runs
    /// on them, once, after the choice. The check share is taken from the days before.
    /// </summary>
    public decimal HoldoutShare { get; init; } = 0.2m;

    /// <summary>
    /// Fewest closed trades a candidate needs, on its search part to be kept, on its
    /// check part to be ranked, and on the held-back stretch to be written as a recipe.
    /// A result from a handful of trades is mostly luck (docs/rule-blocks.md 3.2).
    /// </summary>
    public int MinTrades { get; init; } = 30;

    /// <summary>
    /// Fewest different days with a closed trade a recipe needs, on the check part and on
    /// the held-back stretch each (docs/rule-blocks.md 3.2). Many trades on one lucky day are one bet.
    /// </summary>
    public int MinTradedDays { get; init; } = 5;

    /// <summary>
    /// Fewest different symbols with a closed trade a recipe needs, on the check part and on
    /// the held-back stretch each (docs/rule-blocks.md 3.2). Many trades in one symbol are one bet.
    /// </summary>
    public int MinTradedSymbols { get; init; } = 3;

    /// <summary>
    /// Search time after which no new generation starts (docs/rule-blocks.md 5.4, the owner's
    /// decision: 6 hours); <c>null</c> for no limit. Only the search itself counts, across
    /// resumed runs; the check, the held-back run and the time the process was not running do not.
    /// It is not part of the <see cref="RuleSearch.Fingerprint"/>, so a larger limit goes on from a saved state.
    /// </summary>
    public TimeSpan? TimeLimit { get; init; } = DefaultTimeLimit;

    public static readonly TimeSpan DefaultTimeLimit = TimeSpan.FromHours(6);

    /// <summary>
    /// Best candidates of each rule type (with <see cref="Blocks"/>, of each entry
    /// structure), per fold, that go on to be checked.
    /// </summary>
    public int KeepPerType { get; init; } = 5;

    /// <summary>
    /// A rule type's search in a fold stops early when its leader's score (the best of the
    /// generation) has not risen for this many generations in a row; 0 never stops early.
    /// It depends only on results, so the same seed still gives the same ranking.
    /// </summary>
    public int StallGenerations { get; init; } = 3;

    /// <summary>Backtests run at the same time. It does not change any result.</summary>
    public int Threads { get; init; } = CpuBudget.Detect().Threads;

    /// <summary>
    /// Skips calling a rule on a bar where its entry condition cannot hold
    /// (<see cref="EntryScreen"/>), and a backtest whose rule has no bar to buy on at all
    /// (<see cref="EntrySignals"/>). It changes no result, only the time; off is for checking that.
    /// </summary>
    public bool ScreenEntries { get; init; } = true;

    /// <summary>
    /// Rule types to search; <c>null</c> for every type in <see cref="RuleCatalog"/> that has numbers.
    /// With <see cref="Blocks"/>, the entry blocks the combinations may use; <c>null</c> for every block.
    /// </summary>
    public IReadOnlyList<string>? RuleTypes { get; init; }

    /// <summary>
    /// Searches block combinations, structure and numbers together (docs/rule-blocks.md 2.1,
    /// 2.2), instead of the numbers of each old rule type. Off by default; with it on the
    /// recipe is format 2 unless <see cref="RecipeFormat"/> says 1.
    /// </summary>
    public bool Blocks { get; init; }

    /// <summary>
    /// The recipe format the search writes (docs/rule-blocks.md 4.4, step 9): 1 (a rule type
    /// and its numbers; a chosen block combination no old type is the same as is then
    /// no-trade) or 2 (a block combination; an old rule type as its own block, 1.5).
    /// <c>null</c> for the search's own: 2 with <see cref="Blocks"/>, 1 without. It only
    /// changes what is written, not the search, so it is not in the fingerprint.
    /// </summary>
    public int? RecipeFormat { get; init; }

    /// <summary>
    /// The format the recipe is written in: <see cref="RecipeFormat"/>, or the search's own. With <see cref="Holding"/>
    /// and no format given it is 3, which writes a chosen same-day combination of minute blocks as format 2 and any
    /// other as format 3 (docs/holding-period.md 10, step 9).
    /// </summary>
    public int WrittenRecipeFormat => RecipeFormat ?? (Holding ? RecipeFile.HoldingFormatVersion : Blocks ? RecipeFile.BlocksFormatVersion : RecipeFile.FormatVersion);

    /// <summary>Most entry blocks a combination of the structure search has (<c>maxEntryBlocks</c>, the owner's decision: 2).</summary>
    public int MaxEntryBlocks { get; init; } = 2;

    /// <summary>
    /// The holding dimension (docs/holding-period.md 8, H10): with <see cref="Blocks"/>, every candidate also has a
    /// holding style (same-day, days, rebalance, open) and may use the daily blocks; the planted baselines are in the
    /// first generation; the period is cut by month with <see cref="HoldoutMonths"/> held back; every candidate is
    /// scored on its daily liquidation value, judged by holding intervals instead of trades, and run on the fast
    /// daily engine when it can be (8.3). Off by default: the search is then exactly what it was.
    /// </summary>
    public bool Holding { get; init; }

    /// <summary>
    /// The daily-base search (docs/daily-base-search.md D5): ranks only multi-day candidates of daily blocks (and
    /// baselines) on daily bars without a minute-bar folder, holds back 12 calendar months by default, records trials
    /// under ledger stage <see cref="TrialLedger.StageDaily"/>, and displays 2020/2022 stress regimes for reference.
    /// Off by default: the search is then byte-for-byte identical to before.
    /// </summary>
    public bool DailyBase { get; init; }

    private int? _holdoutMonths;

    /// <summary>
    /// Calendar months held back at the end with <see cref="Holding"/>: 6 by default for the minute-base holding search
    /// (decision 11), 12 by default for the daily-base search (owner's decision 2026-12-22, docs/daily-base-search.md 9).
    /// </summary>
    public int HoldoutMonths
    {
        get => _holdoutMonths ?? (DailyBase ? DefaultDailyHoldoutMonths : DefaultHoldoutMonths);
        init => _holdoutMonths = value;
    }

    public const int DefaultHoldoutMonths = 6;

    /// <summary>Held-back calendar months for the daily-base search (docs/daily-base-search.md 9절 결정 3).</summary>
    public const int DefaultDailyHoldoutMonths = 12;

    /// <summary>
    /// Default first traded day of the daily-base search when the daily folder starts earlier (2010 is lookback-only,
    /// docs/daily-base-search.md 2.1, 초안).
    /// </summary>
    public static readonly DateOnly DefaultDailyBaseFrom = new(2011, 1, 3);

    /// <summary>The feed ranks the planted baselines buy with <see cref="Holding"/> (<c>--top-n</c>, 30).</summary>
    public int BaselineTopN { get; init; } = 30;

    /// <summary>
    /// Minute entry blocks to search in the D6 minute-addon stage (<c>--addon-types</c>, docs/daily-base-search.md 3.1);
    /// <c>null</c> for every minute entry block in <see cref="BlockCatalog.Entries"/>. Only valid with <see cref="DailyBase"/>.
    /// </summary>
    public IReadOnlyList<string>? AddonTypes { get; init; }

    public void Validate()
    {
        if (Population < 2)
        {
            throw new ArgumentException("The population must be at least 2.");
        }

        if (Generations < 1)
        {
            throw new ArgumentException("There must be at least 1 generation.");
        }

        if (MinTrades < 1)
        {
            throw new ArgumentException("The minimum number of trades must be at least 1.");
        }

        if (MinTradedDays < 1 || MinTradedSymbols < 1)
        {
            throw new ArgumentException("The minimum traded days and traded symbols must each be at least 1.");
        }

        if (TimeLimit is { } limit && limit <= TimeSpan.Zero)
        {
            throw new ArgumentException("The time limit must be more than zero (or off).");
        }

        if (KeepPerType < 1)
        {
            throw new ArgumentException("At least 1 candidate per rule type must be kept.");
        }

        if (StallGenerations < 0)
        {
            throw new ArgumentException("The generations without a new leader before stopping must be 0 (off) or more.");
        }

        if (Threads < 1)
        {
            throw new ArgumentException("At least 1 thread is needed.");
        }

        if (RecipeFormat is { } format && format != RecipeFile.FormatVersion && format != RecipeFile.BlocksFormatVersion
            && !(Holding && format == RecipeFile.HoldingFormatVersion))
        {
            throw new ArgumentException(Holding
                ? $"The recipe format must be {RecipeFile.FormatVersion}, {RecipeFile.BlocksFormatVersion} or {RecipeFile.HoldingFormatVersion}."
                : $"The recipe format must be {RecipeFile.FormatVersion} or {RecipeFile.BlocksFormatVersion} (format {RecipeFile.HoldingFormatVersion} needs the holding dimension).");
        }

        if (DailyBase && !Holding)
        {
            throw new ArgumentException("The daily-base search needs the holding dimension (holding=true).");
        }

        if (Holding && !Blocks)
        {
            throw new ArgumentException("The holding dimension searches block combinations: it needs the structure search (blocks).");
        }

        var minHoldoutMonths = DailyBase ? DefaultDailyHoldoutMonths : DefaultHoldoutMonths;
        if (Holding && HoldoutMonths < minHoldoutMonths)
        {
            throw new ArgumentException(DailyBase
                ? $"The held-back stretch of the daily-base search must be at least {DefaultDailyHoldoutMonths} months (docs/daily-base-search.md 9절 결정 3)."
                : $"The held-back stretch of the holding search must be at least {DefaultHoldoutMonths} months (decision 11).");
        }

        if (Holding && (BaselineTopN < 1 || BaselineTopN > 1_000))
        {
            throw new ArgumentException("The baselines' feed ranks must be 1 or more.");
        }

        if (Blocks)
        {
            if (MaxEntryBlocks < 1 || MaxEntryBlocks > BlockCatalog.MaxEntryBlocks)
            {
                throw new ArgumentException($"The most entry blocks of a combination must be 1 to {BlockCatalog.MaxEntryBlocks}.");
            }

            foreach (var name in RuleTypes ?? [])
            {
                var allowed = DailyBase
                    ? BlockCatalog.DailyEntries.Any(t => string.Equals(t.Name, name, StringComparison.Ordinal))
                    : Holding
                        ? BlockCatalog.TryGetAnyEntry(name, out _)
                        : BlockCatalog.TryGetEntry(name, out _);
                if (!allowed)
                {
                    var hint = DailyBase && BlockCatalog.TryGetEntry(name, out _)
                        ? " (the daily-base search allows daily entry blocks only)"
                        : !Holding && BlockCatalog.TryGetAnyEntry(name, out _)
                            ? " (a daily block needs the holding dimension)"
                            : "";
                    throw new ArgumentException(
                        $"'{name}' is not an entry block. Blocks: {string.Join(", ", AllEntryBlocks().Select(t => t.Name))}{hint}");
                }
            }

            if (AddonTypes is not null)
            {
                if (!DailyBase)
                {
                    throw new ArgumentException("AddonTypes (--addon-types) can only be used with the daily-base search (dailyBase=true).");
                }

                if (AddonTypes.Count == 0)
                {
                    throw new ArgumentException("AddonTypes (--addon-types) must list at least one minute entry block.");
                }

                foreach (var name in AddonTypes)
                {
                    if (!BlockCatalog.TryGetEntry(name, out _))
                    {
                        var hint = BlockCatalog.DailyEntries.Any(t => string.Equals(t.Name, name, StringComparison.Ordinal))
                            ? " (daily blocks cannot be added in the minute-addon stage)"
                            : "";
                        throw new ArgumentException(
                            $"'{name}' is not a minute entry block. Minute blocks: {string.Join(", ", BlockCatalog.Entries.Select(t => t.Name))}{hint}");
                    }
                }
            }

            if (EntryBlocks().All(t => !t.StandsAlone))
            {
                throw new ArgumentException("The entry blocks to search need at least one that can be used alone (time-window cannot).");
            }

            return;
        }

        if (AddonTypes is not null)
        {
            throw new ArgumentException("AddonTypes (--addon-types) can only be used with the daily-base search (dailyBase=true).");
        }

        foreach (var name in RuleTypes ?? [])
        {
            if (!RuleCatalog.TryGet(name, out var type) || type.Numbers.Count == 0)
            {
                throw new ArgumentException(
                    $"'{name}' is not a rule type with numbers to search. Types: {string.Join(", ", Searchable().Select(t => t.Name))}");
            }
        }
    }

    /// <summary>The rule types this search covers, in catalog order.</summary>
    public IReadOnlyList<RuleType> Types() =>
        Searchable().Where(t => RuleTypes is null || RuleTypes.Contains(t.Name, StringComparer.Ordinal)).ToList();

    /// <summary>The entry blocks the structure search may use, in catalog order (with <see cref="DailyBase"/>, daily blocks only; with <see cref="Holding"/>, daily blocks after minute ones).</summary>
    public IReadOnlyList<EntryBlockType> EntryBlocks() =>
        AllEntryBlocks().Where(t => RuleTypes is null || RuleTypes.Contains(t.Name, StringComparer.Ordinal)).ToList();

    /// <summary>The minute entry blocks the D6 minute-addon stage may append to the winning daily recipe, in catalog order.</summary>
    public IReadOnlyList<EntryBlockType> AddonBlocks() =>
        BlockCatalog.Entries.Where(t => AddonTypes is null || AddonTypes.Contains(t.Name, StringComparer.Ordinal)).ToList();

    private IEnumerable<EntryBlockType> AllEntryBlocks() =>
        DailyBase ? BlockCatalog.DailyEntries : Holding ? BlockCatalog.Entries.Concat(BlockCatalog.DailyEntries) : BlockCatalog.Entries;

    private static IEnumerable<RuleType> Searchable() => RuleCatalog.All.Where(t => t.Numbers.Count > 0);
}

/// <summary>How one candidate did on one stretch of days, from the backtest engine's own result.</summary>
/// <param name="TotalReturnRate">Equity at the end over the starting cash, minus 1, after every cost.</param>
/// <param name="AverageDailyReturnRate">Mean of the daily returns: comparable between stretches of different lengths.</param>
/// <param name="MaxDrawdownRate">Largest fall of end-of-day equity from a peak, as a fraction of the peak.</param>
/// <param name="Trades">Closed trades (sales matched against purchases).</param>
public sealed record PartResult(
    DateOnly From,
    DateOnly To,
    int Days,
    decimal TotalReturnRate,
    decimal AverageDailyReturnRate,
    decimal NetPnL,
    decimal MaxDrawdownRate,
    int Trades,
    decimal WinRate)
{
    /// <summary>Different days with a closed trade (docs/rule-blocks.md 3.2).</summary>
    public int TradedDays { get; init; }

    /// <summary>Different symbols with a closed trade (docs/rule-blocks.md 3.2).</summary>
    public int TradedSymbols { get; init; }

    /// <summary>The shape of the daily returns, for the deflated Sharpe ratio (docs/rule-blocks.md 3.1).</summary>
    public ReturnShape Shape { get; init; } = ReturnShape.Empty;

    /// <summary>The whole result of one backtest of the stretch: its summary, its trades and its daily returns.</summary>
    public static PartResult Of(BacktestResult result, DateOnly from, DateOnly to)
    {
        ArgumentNullException.ThrowIfNull(result);
        return Of(BacktestSummary.From(result), from, to) with
        {
            TradedDays = result.Trades.Select(t => t.Date).Distinct().Count(),
            TradedSymbols = result.Trades.Select(t => t.Symbol).Distinct(StringComparer.Ordinal).Count(),
            Shape = ReturnShape.Of(result.Days.Select(d => d.ReturnRate).ToList())
        };
    }

    /// <summary>
    /// True when the numbers are measured on the daily liquidation value (docs/holding-period.md 8.2: the search with
    /// the holding dimension); false for the end-of-day equity of the search without it.
    /// </summary>
    public bool Liquidation { get; init; }

    /// <summary>Holding intervals (8.2, 6): a symbol from the fill that bought it to the one that sold it, or to the end. With <see cref="Liquidation"/> only.</summary>
    public int HoldingIntervals { get; init; }

    /// <summary>Holding intervals not sold by the end of the stretch (still held). With <see cref="Liquidation"/> only.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public int OpenIntervals { get; init; }

    /// <summary>Different symbols with a holding interval. With <see cref="Liquidation"/> only.</summary>
    public int HeldSymbols { get; init; }

    /// <summary>Trading days on which some holding interval was open (a same-day trade's day counts). With <see cref="Liquidation"/> only.</summary>
    public int HeldDays { get; init; }

    /// <summary>
    /// The over-night part of the result (docs/holding-period.md 7.2, <see cref="HoldingPeriodSummary.GapPnL"/>): what the
    /// market made while the holdings were carried. With <see cref="Liquidation"/> only.
    /// </summary>
    public decimal GapPnL { get; init; }

    /// <summary>The rest of the equity change: intraday moves and every cost (<see cref="HoldingPeriodSummary.IntradayPnL"/>). With <see cref="Liquidation"/> only.</summary>
    public decimal IntradayPnL { get; init; }

    /// <summary>After-tax cash dividends recognized (<see cref="HoldingPeriodSummary.DividendNet"/>). With <see cref="Liquidation"/> only.</summary>
    public decimal DividendNet { get; init; }

    /// <summary>
    /// (1 + <see cref="TotalReturnRate"/>)^(252 / <see cref="Days"/>) − 1: the return a year at this pace
    /// (<see cref="HoldingPeriodSummary.AnnualizedReturnRate"/>). A short stretch makes it large.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public decimal AnnualizedReturnRate => Annualize(TotalReturnRate, Days);

    /// <summary>The owner's goal: at least 20% a year after costs, tax and dividends, and a largest drawdown of no more than 30%.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool MeetsGoal =>
        Days > 0 && AnnualizedReturnRate >= HoldingPeriodSummary.GoalAnnualReturn && MaxDrawdownRate <= HoldingPeriodSummary.GoalMaxDrawdown;

    /// <summary>
    /// With the delisting rule (<see cref="SearchDelistings"/>): the holdings that could not be sold to the end of the
    /// stretch, delisted (worth 0) or halted (<see cref="BacktestResult.StuckHoldings"/>). <c>null</c> without it.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<StuckHolding>? StuckHoldings { get; init; }

    /// <summary>Which engine measured it: <c>minute</c>, or <c>daily</c> for the fast daily-only engine (8.3).</summary>
    public string Engine { get; init; } = "minute";

    /// <summary>
    /// For D6 minute-addon candidates (docs/daily-base-search.md 3.2): mean of daily return differences
    /// <c>d = r(R+A) − r(R)</c> against the base recipe <c>R</c> run on the same minute engine. <c>null</c> outside D6.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public decimal? DiffAverageDailyReturnRate { get; init; }

    /// <summary>Return shape of <c>d = r(R+A) − r(R)</c> for D6 deflated Sharpe; <c>null</c> outside D6.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ReturnShape? DiffShape { get; init; }

    private static decimal Annualize(decimal total, int days) =>
        days <= 0 ? 0m
        : total <= -1m ? -1m
        : Math.Round((decimal)(Math.Pow((double)(1m + total), (double)HoldingPeriodSummary.TradingDaysPerYear / days) - 1.0), 10);

    /// <summary>Daily liquidation returns for each day of <paramref name="result"/>.</summary>
    public static (DateOnly Date, decimal Return)[] DailyLiquidationReturns(BacktestResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        var initial = result.Settings.InitialCash;
        var returns = new (DateOnly Date, decimal Return)[result.Days.Count];
        var previous = initial;
        for (var i = 0; i < result.Days.Count; i++)
        {
            var value = result.Days[i].LiquidationValue ?? result.Days[i].EndEquity;
            returns[i] = (result.Days[i].Date, previous == 0m ? 0m : value / previous - 1m);
            previous = value;
        }

        return returns;
    }

    /// <summary>
    /// One stretch measured on the daily liquidation value (docs/holding-period.md 8.2, 2 to 4): what selling everything
    /// at each day's end would bring, after costs and tax, with recognized dividends; holdings left at the end are
    /// valued, not sold. The trades are still the closed ones; the holding intervals stand in for them in the conditions.
    /// </summary>
    public static PartResult OfLiquidation(BacktestResult result, DateOnly from, DateOnly to)
    {
        ArgumentNullException.ThrowIfNull(result);
        var summary = BacktestSummary.From(result);
        var parts = HoldingPeriodSummary.From(result);
        var initial = result.Settings.InitialCash;
        var values = result.Days.Select(d => d.LiquidationValue ?? d.EndEquity).ToList();
        var returns = new List<decimal>(values.Count);
        var previous = initial;
        foreach (var value in values)
        {
            returns.Add(previous == 0m ? 0m : value / previous - 1m);
            previous = value;
        }

        var end = values.Count == 0 ? initial : values[^1];
        var peak = initial;
        var drawdown = 0m;
        foreach (var value in values)
        {
            peak = Math.Max(peak, value);
            drawdown = Math.Max(drawdown, peak == 0m ? 0m : (peak - value) / peak);
        }

        var dates = result.Days.Select(d => d.Date).ToArray();
        var held = new bool[dates.Length];
        foreach (var interval in result.HoldingIntervals)
        {
            var first = Array.BinarySearch(dates, interval.BoughtOn);
            first = first >= 0 ? first : ~first;
            var last = interval.SoldOn is { } sold ? Array.BinarySearch(dates, sold) : dates.Length - 1;
            last = last >= 0 ? last : ~last - 1;
            for (var i = first; i <= last && i < held.Length; i++)
            {
                held[i] = true;
            }
        }

        return new PartResult(
            from,
            to,
            summary.TradingDays,
            initial == 0m ? 0m : end / initial - 1m,
            returns.Count == 0 ? 0m : returns.Sum() / returns.Count,
            end - initial,
            drawdown,
            summary.ClosedTradeCount,
            summary.WinRate)
        {
            TradedDays = result.Trades.Select(t => t.Date).Distinct().Count(),
            TradedSymbols = result.Trades.Select(t => t.Symbol).Distinct(StringComparer.Ordinal).Count(),
            Shape = ReturnShape.Of(returns),
            Liquidation = true,
            HoldingIntervals = result.HoldingIntervals.Count,
            OpenIntervals = result.HoldingIntervals.Count(i => i.SoldOn is null),
            HeldSymbols = result.HoldingIntervals.Select(i => i.Symbol).Distinct(StringComparer.Ordinal).Count(),
            HeldDays = held.Count(h => h),
            GapPnL = parts.GapPnL,
            IntradayPnL = parts.IntradayPnL,
            DividendNet = parts.DividendNet,
            StuckHoldings = result.StuckHoldings,
            Engine = result.Engine
        };
    }

    /// <summary>
    /// Liquidation-value result of a D6 minute-addon candidate <paramref name="addon"/> alongside the day-by-day return
    /// difference <c>d = r(R+A) − r(R)</c> against <paramref name="baselineReturns"/> on the same trading days.
    /// </summary>
    public static PartResult OfLiquidationWithDiff(
        BacktestResult addon,
        IReadOnlyList<(DateOnly Date, decimal Return)> baselineReturns,
        DateOnly from,
        DateOnly to)
    {
        ArgumentNullException.ThrowIfNull(addon);
        ArgumentNullException.ThrowIfNull(baselineReturns);
        var part = OfLiquidation(addon, from, to);
        var addonReturns = DailyLiquidationReturns(addon);
        if (addonReturns.Length != baselineReturns.Count)
        {
            throw new InvalidOperationException(
                $"Minute-addon candidate days ({addonReturns.Length}) did not match baseline R days ({baselineReturns.Count}) on {from:yyyy-MM-dd}..{to:yyyy-MM-dd}.");
        }

        var diffs = new decimal[addonReturns.Length];
        for (var i = 0; i < addonReturns.Length; i++)
        {
            if (addonReturns[i].Date != baselineReturns[i].Date)
            {
                throw new InvalidOperationException(
                    $"Minute-addon date mismatch at index {i}: {addonReturns[i].Date:yyyy-MM-dd} vs {baselineReturns[i].Date:yyyy-MM-dd}.");
            }

            diffs[i] = addonReturns[i].Return - baselineReturns[i].Return;
        }

        return part with
        {
            DiffAverageDailyReturnRate = diffs.Length == 0 ? 0m : diffs.Sum() / diffs.Length,
            DiffShape = ReturnShape.Of(diffs)
        };
    }

    /// <summary>The headline numbers only (no traded days, symbols or return shape).</summary>
    public static PartResult Of(BacktestSummary summary, DateOnly from, DateOnly to)
    {
        ArgumentNullException.ThrowIfNull(summary);
        return new PartResult(
            from,
            to,
            summary.TradingDays,
            summary.TotalReturnRate,
            summary.AverageDailyReturnRate,
            summary.NetPnL,
            summary.MaxDrawdownRate,
            summary.ClosedTradeCount,
            summary.WinRate);
    }
}

/// <summary>A rule type with numbers, and how it did where it was found and where it was checked.</summary>
/// <param name="Fold">The fold whose search found it; its check part is that fold's.</param>
/// <param name="Check">The result on the check part, or <c>null</c> when it was not checked.</param>
/// <param name="Excluded">Why it is left out of the ranking, or <c>null</c> when it is ranked.</param>
public sealed record SearchCandidate(
    string RuleType,
    IReadOnlyDictionary<string, decimal> Numbers,
    int Fold,
    PartResult Search,
    PartResult? Check,
    string? Excluded)
{
    /// <summary>
    /// The block combination when <see cref="RuleType"/> is <c>blocks</c> (then
    /// <see cref="Numbers"/> lists its numbers flat); <c>null</c> for an old rule type.
    /// </summary>
    public BlockRuleSetting? Blocks { get; init; }

    public string Key => Blocks is null ? RuleSearch.KeyOf(RuleType, Numbers) : RuleSearch.KeyOf(Blocks);

    /// <summary>The entry structure: the rule type, or the entry blocks' names joined by <c>&amp;</c>.</summary>
    public string Structure => Blocks is null ? RuleType : RuleSearch.StructureOf(Blocks);

    /// <summary>The name of the planted baseline this is (<see cref="SearchBaselines"/>), or <c>null</c>.</summary>
    public string? Baseline { get; init; }
}

/// <summary>What the structure search did for one entry structure in one fold.</summary>
/// <param name="Evaluated">Distinct combinations of this structure backtested on the fold's search part.</param>
public sealed record FoldStructureSummary(int Fold, string Structure, int Evaluated, int KeptForCheck, decimal? BestSearchReturnRate);

/// <summary>What one rule type's search in one fold did.</summary>
/// <param name="Generations">
/// Generations run: fewer than the setting when the leader stalled (<see cref="SearchSettings.StallGenerations"/>)
/// or the time limit was reached (<see cref="SearchSettings.TimeLimit"/>); 0 when the limit was reached before it started.
/// </param>
public sealed record FoldTypeSummary(int Fold, string RuleType, int Evaluated, int KeptForCheck, decimal? BestSearchReturnRate, int Generations)
{
    /// <summary>Why it ran fewer generations than the setting: <see cref="StoppedByStall"/>, <see cref="StoppedByTimeLimit"/>, or <c>null</c>.</summary>
    public string? StoppedBy { get; init; }

    public const string StoppedByStall = "stall";
    public const string StoppedByTimeLimit = "time-limit";
}

/// <summary>One of the conditions a recipe must meet (docs/rule-blocks.md 3.3).</summary>
/// <param name="Name">A fixed name, as in <c>search-ranking.json</c> and the recipe's evidence.</param>
/// <param name="Met"><c>null</c> when it was not looked at: an earlier condition was not met, so the held-back stretch was not read.</param>
/// <param name="Actual">The value found, as text; when <paramref name="Met"/> is <c>null</c>, why it was not looked at.</param>
/// <param name="Required">What it must be, as text.</param>
public sealed record ExportCriterion(string Name, string Korean, bool? Met, string Actual, string Required);

/// <summary>
/// A deflated Sharpe ratio (docs/rule-blocks.md 3.1): the stretch's Sharpe ratio against the
/// expected best of <paramref name="Trials"/> candidates without any edge.
/// </summary>
/// <param name="Trials">N.</param>
/// <param name="SharpeVariance">
/// How much the daily Sharpe ratio of a candidate without any edge spreads on a stretch this long:
/// 1 / (T - 1), T the stretch's trading days (docs/rule-blocks.md 3.1).
/// </param>
/// <param name="ExpectedMaxSharpe">The bar: the expected best Sharpe ratio of N trials without any edge.</param>
/// <param name="Sharpe">The stretch's own daily Sharpe ratio.</param>
/// <param name="Probability">The deflated Sharpe ratio: the probability the true Sharpe ratio is above the bar.</param>
public sealed record DeflatedSharpeResult(long Trials, double SharpeVariance, double ExpectedMaxSharpe, double Sharpe, double Probability)
{
    public bool Passes => Probability >= DeflatedSharpe.Threshold;
}

/// <summary>The whole outcome of a search.</summary>
/// <param name="Ranked">Candidates with enough trades on their check part, best first by the check part.</param>
/// <param name="Excluded">Candidates that were checked but left out, with the reason.</param>
/// <param name="CandidatesTried">Distinct rule-and-numbers settings backtested on a search part, over all folds.</param>
/// <param name="Picked">
/// The top ranked candidate when it met every condition on its check part (docs/rule-blocks.md 3.3:
/// money made, trades, traded days and symbols, deflated Sharpe ratio): the choice, made before the held-back stretch is read.
/// </param>
/// <param name="Holdout">The picked candidate's one run on the held-back stretch, or <c>null</c> when nothing was picked.</param>
/// <param name="Chosen">The picked candidate when it also met every condition on the held-back stretch; <c>null</c> means no-trade.</param>
public sealed record SearchOutcome(
    DateOnly From,
    DateOnly To,
    int TradingDays,
    SearchSettings Settings,
    BacktestSettings Backtest,
    IReadOnlyList<SearchFold> Folds,
    DateOnly HoldoutFrom,
    DateOnly HoldoutTo,
    int HoldoutDays,
    IReadOnlyList<FoldTypeSummary> FoldTypes,
    IReadOnlyList<SearchCandidate> Ranked,
    IReadOnlyList<SearchCandidate> Excluded,
    int CandidatesTried,
    int BacktestsRun,
    SearchCandidate? Picked,
    PartResult? Holdout,
    SearchCandidate? Chosen,
    bool UsesSyntheticData,
    string WatchlistDescription,
    TimeSpan Elapsed)
{
    /// <summary>With the structure search: per fold, each entry structure it tried, in name order. Empty otherwise.</summary>
    public IReadOnlyList<FoldStructureSummary> FoldStructures { get; init; } = [];

    /// <summary>
    /// Each day of the period (holdout included): the watched symbols and how many had bars.
    /// Counted after the holdout run, for the report and <c>daily.csv</c> only.
    /// </summary>
    public IReadOnlyList<WatchlistDay> WatchlistDays { get; init; } = [];

    /// <summary>Search time counted against the limit, this run and the runs it resumed together (docs/rule-blocks.md 5.4).</summary>
    public TimeSpan SearchTime { get; init; }

    /// <summary>True when the time limit kept at least one generation from starting.</summary>
    public bool TimeLimitReached { get; init; }

    /// <summary>
    /// Candidates tried by earlier searches with the same held-back stretch (the trial ledger,
    /// docs/rule-blocks.md 3.1); with <see cref="CandidatesTried"/>, the N of the check part's deflated Sharpe ratio.
    /// </summary>
    public int EarlierTrials { get; init; }

    /// <summary>Earlier searches with the same held-back stretch in the trial ledger.</summary>
    public int EarlierSearches { get; init; }

    /// <summary>
    /// How much the daily Sharpe ratios of every candidate tried spread on their search parts. For the
    /// report only: it is not the deflated Sharpe ratio's bar (<see cref="DeflatedSharpeResult.SharpeVariance"/>).
    /// </summary>
    public double TrialSharpeVariance { get; init; }

    /// <summary>The top ranked candidate's deflated Sharpe ratio on its check part; <c>null</c> when nothing was ranked.</summary>
    public DeflatedSharpeResult? CheckDeflatedSharpe { get; init; }

    /// <summary>
    /// The picked candidate's deflated Sharpe ratio on the held-back stretch, N being the times the
    /// ledger saw this stretch read (1 without a ledger); <c>null</c> when it was not read.
    /// </summary>
    public DeflatedSharpeResult? HoldoutDeflatedSharpe { get; init; }

    /// <summary>Every condition of docs/rule-blocks.md 3.3, in order, for the top ranked candidate.</summary>
    public IReadOnlyList<ExportCriterion> Criteria { get; init; } = [];

    /// <summary>
    /// With the holding dimension: each planted baseline (docs/holding-period.md 8.1) on the check part of the
    /// earliest fold it was checked in, for the report next to the top candidate. Empty without it.
    /// </summary>
    public IReadOnlyList<BaselineResult> Baselines { get; init; } = [];

    /// <summary>
    /// The long-history gate's verdict on the chosen candidate (docs/long-history.md), or <c>null</c> when no gate
    /// was given (<see cref="RuleSearch"/>'s <c>gate</c>) or nothing was chosen before it.
    /// </summary>
    public GateVerdict? Gate { get; init; }

    /// <summary>The candidate the held-back stretch passed, before the gate: <see cref="Chosen"/> unless the gate refused it.</summary>
    public SearchCandidate? PassedHoldout { get; init; }

    /// <summary>First day of the lookback-only stretch before <see cref="From"/> (daily-base search, docs/daily-base-search.md 2.1), or <c>null</c>.</summary>
    public DateOnly? LookbackFrom { get; init; }

    /// <summary>Last day of the lookback-only stretch before <see cref="From"/>, or <c>null</c>.</summary>
    public DateOnly? LookbackTo { get; init; }

    /// <summary>Trading days in the daily folder before <see cref="From"/> used only as lookback (never traded).</summary>
    public int LookbackDays { get; init; }

    /// <summary>
    /// Reference-only stress regimes (2020 crash, 2022 bear market) measured on the top ranked candidate in daily-base
    /// search (docs/daily-base-search.md 2.2, D5). Empty outside daily-base search; never used for ranking or criteria.
    /// </summary>
    public IReadOnlyList<SearchRegimeResult> Regimes { get; init; } = [];

    /// <summary>Summary metadata of the search daily folder when loaded from <c>long-daily join</c> (D5); <c>null</c> otherwise.</summary>
    public SearchDailyInfo? DailyInfo { get; init; }

    /// <summary>Outcome of the D6 minute-addon stage (docs/daily-base-search.md 3, D6), or <c>null</c> when not run.</summary>
    public MinuteAddonOutcome? Addon { get; init; }

    /// <summary>
    /// The daily-base winning candidate <c>R</c> before minute-addon promotion: equals <see cref="Chosen"/> unless the
    /// D6 minute-addon stage accepted <c>R+A</c> (then <see cref="Chosen"/> is <c>R+A</c> and <see cref="BaseChosen"/> is <c>R</c>).
    /// </summary>
    public SearchCandidate? BaseChosen { get; init; }

    /// <summary>This search's deterministic fingerprint when tracked by a trial ledger or chosen-candidate gate.</summary>
    public string? SearchFingerprint { get; init; }
}

/// <summary>
/// One historical stress regime (2020 crash, 2022 bear market) shown for reference on the top ranked candidate
/// of a daily-base search (docs/daily-base-search.md 2.2, D5). Never affects ranking or export criteria.
/// </summary>
public sealed record SearchRegimeResult(
    string Key,
    string Name,
    DateOnly From,
    DateOnly To,
    DateOnly? CoveredFrom,
    DateOnly? CoveredTo,
    int TradingDays,
    string Scope,
    decimal TotalReturnRate,
    decimal AnnualizedReturnRate,
    decimal MaxDrawdownRate,
    DateOnly? DrawdownPeak,
    DateOnly? DrawdownTrough,
    int HoldingIntervals,
    int DaysWithFills,
    string? NotAvailable);

/// <summary>Non-sensitive metadata of a <c>long-daily join</c> folder used in a daily-base search, for reports and JSON.</summary>
public sealed record SearchDailyInfo(
    string DataVersion,
    DateOnly? CashDividendFrom,
    IReadOnlyList<SearchDailySegment> Segments,
    int LoadedSymbols,
    int TotalFolderSymbols);

/// <summary>A planted baseline (<see cref="SearchBaselines"/>) as the search measured it.</summary>
/// <param name="Fold">The fold whose check part <paramref name="Check"/> is (the earliest it was checked in).</param>
/// <param name="Rank">Its place in the ranking, or <c>null</c> when it is not ranked (not kept, or excluded).</param>
public sealed record BaselineResult(string Name, string Key, int Fold, PartResult Search, PartResult? Check, int? Rank);

/// <summary>What a gate after the held-back stretch said about the chosen candidate (docs/long-history.md 4, D7).</summary>
/// <param name="Name">The gate's name, as in the report and the recipe's evidence.</param>
/// <param name="Passed">False (when <paramref name="Applicable"/> is true) makes the recipe no-trade; the ranking does not change.</param>
/// <param name="Summary">One deterministic line for the report and evidence.</param>
public sealed record GateVerdict(
    string Name,
    bool Passed,
    string Summary,
    bool Applicable = true,
    string? Verdict = null,
    DateOnly? GateFrom = null,
    DateOnly? GateTo = null,
    DateOnly? ReadFrom = null,
    DateOnly? ReadTo = null,
    bool? HasSurvivorBias = null,
    int? GateReads = null,
    string? DataVersion = null,
    string? CriteriaVersion = null,
    bool? AlreadyRead = null,
    bool? UsedSynthetic = null,
    bool? MeasuredOnDailyBaseOnly = null,
    string? ReportDirectory = null);

/// <summary>
/// The place for the long-history gate (docs/long-history.md 7, L7; docs/daily-base-search.md D7): run once per search
/// on the candidate that passed the held-back stretch, after the choice, never on another. It records its own read in
/// the trial ledger before it reads (4.2). The search only calls it and writes its verdict.
/// </summary>
public interface IChosenCandidateGate
{
    string Name { get; }

    /// <summary>Optional deterministic identity folded into <see cref="RuleSearch.Fingerprint"/> (long-daily data version and criteria version, L7).</summary>
    string? FingerprintToken => null;

    Task<GateVerdict> RunAsync(SearchCandidate chosen, SearchOutcome outcome, CancellationToken cancellationToken);
}

public enum SearchEventKind
{
    FoldSearchStarted = 0,
    GenerationDone = 1,
    FoldSearchFinished = 2,
    FoldCheckStarted = 3,
    FoldCheckFinished = 4,

    /// <summary>The choice is made; only now is the held-back stretch read, by the picked candidate alone.</summary>
    HoldoutStarted = 5,
    HoldoutFinished = 6,

    /// <summary>A rule type's search in a fold stopped before its last generation: the leader stalled.</summary>
    StoppedEarly = 7,

    /// <summary>The search time reached the limit: no new generation starts, in this fold or any later one.</summary>
    TimeLimitReached = 8
}

/// <summary>Progress of a search, reported on the calling thread between batches of backtests.</summary>
public sealed record SearchEvent(SearchEventKind Kind, int Fold, string? RuleType, int Generation, string Message);

/// <summary>
/// Searches the numbers of the known rule types with a genetic algorithm, each
/// candidate judged by the backtest engine as it is, and ranks what it found by the
/// days its search never saw (walk-forward). docs/rule-search.md explains the method
/// and its limits. It only reads bars; it places no order and changes no setting.
/// </summary>
public sealed class RuleSearch
{
    private const int TournamentSize = 3;

    private readonly IMinuteBarSource? _source;
    private readonly IWatchlistSource _watchlist;
    private readonly BacktestSettings _backtest;
    private readonly SearchSettings _settings;
    private readonly RuleSettings _ruleSettings;
    private readonly SearchCheckpoint? _checkpoint;
    private readonly TrialLedger? _ledger;
    private readonly TimeProvider _clock;
    private readonly PriceAdjustments? _adjustments;
    private readonly DailyBarHistory? _dailyBars;
    private readonly IChosenCandidateGate? _gate;
    private readonly SearchDelistings? _delistings;
    private readonly SearchDailyInfo? _dailyInfo;

    // The planted baselines' keys and names (docs/holding-period.md 8.1); empty without the holding dimension.
    private readonly Dictionary<string, string> _baselines = new(StringComparer.Ordinal);

    // The fast engine's skeleton bars (docs/holding-period.md 7.3), one per decision minute, shared by every run.
    private readonly ConcurrentDictionary<TimeOnly, Lazy<IMinuteBarSource>> _skeletons = new();

    // Search time after each generation run so far, in order over every fold and rule type
    // (docs/rule-blocks.md 5.4); taken from the checkpoint for the generations it already holds.
    private readonly List<TimeSpan> _searchTimes = [];

    // Counted entry bars (EntrySignals), shared by the candidates with the same entry on the same
    // stretch, and the result of a backtest without a signal on each stretch (docs/rule-blocks.md 5.2).
    private readonly ConcurrentDictionary<(IMinuteBarSource Source, DateOnly From, DateOnly To, string Entry), Lazy<TimeOnly?>> _entryCloses = new();
    private readonly ConcurrentDictionary<(IMinuteBarSource Source, DateOnly From, DateOnly To), Lazy<Task<BacktestResult>>> _noSignalResults = new();
    // Backtest time per structure so far, for starting the longest first (it changes the order, never a result).
    private readonly ConcurrentDictionary<string, (double Seconds, int Count)> _costs = new(StringComparer.Ordinal);
    private int _skippedWithoutSignal;
    private int _backtestsRun;
    private int _reused;
    private bool _synthetic;
    private bool _limitReached;

    /// <param name="source">The minute bars, best loaded once (<see cref="PreloadedMinuteBarSource"/>); may be <c>null</c> when <see cref="SearchSettings.DailyBase"/> is true.</param>
    /// <param name="backtest">Cash, costs, fills, flatten and risk limits, as for any backtest. Its period is the search period.</param>
    /// <param name="checkpoint">
    /// Where finished backtests and the search time are saved after every generation and taken from
    /// instead of running them again; opened with this search's <see cref="Fingerprint"/>. <c>null</c> saves nothing.
    /// </param>
    /// <param name="ledger">
    /// The trial ledger of the output folder (docs/rule-blocks.md 3.1): earlier searches of the same
    /// held-back stretch raise N. <c>null</c> counts this search alone.
    /// </param>
    /// <param name="clock">Measures the search time against the limit; tests give a clock that ticks per call.</param>
    /// <param name="dailyBars">
    /// With the holding dimension: the daily bars rules see (daily blocks, multi-day exits) and the fast engine runs
    /// on (docs/holding-period.md 7.3, 8.3). Required with <see cref="SearchSettings.DailyBase"/>.
    /// </param>
    /// <param name="gate">The long-history gate (docs/long-history.md), or <c>null</c> for none yet.</param>
    /// <param name="delistings">
    /// With the holding dimension: the delisting rule of the liquidation value (docs/daily-base-search.md D4), made from
    /// the whole daily folder. <c>null</c>, or no delisted symbol in it: every result, file and the resume check are as without it.
    /// </param>
    /// <param name="dailyInfo">Optional metadata of the <c>long-daily join</c> folder (D5), for reports only.</param>
    public RuleSearch(
        IMinuteBarSource? source,
        IWatchlistSource watchlist,
        BacktestSettings backtest,
        SearchSettings settings,
        SearchCheckpoint? checkpoint = null,
        TrialLedger? ledger = null,
        TimeProvider? clock = null,
        PriceAdjustments? adjustments = null,
        DailyBarHistory? dailyBars = null,
        IChosenCandidateGate? gate = null,
        SearchDelistings? delistings = null,
        SearchDailyInfo? dailyInfo = null)
    {
        _adjustments = adjustments;
        _dailyBars = dailyBars;
        _gate = gate;
        _checkpoint = checkpoint;
        _ledger = ledger;
        _clock = clock ?? TimeProvider.System;
        _watchlist = watchlist ?? throw new ArgumentNullException(nameof(watchlist));
        _backtest = backtest ?? throw new ArgumentNullException(nameof(backtest));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _dailyInfo = dailyInfo;
        _backtest.Validate();
        _settings.Validate();
        if (_settings.DailyBase)
        {
            if (_dailyBars is null)
            {
                throw new ArgumentException("The daily-base search requires daily bars.", nameof(dailyBars));
            }

            _source = source;
        }
        else
        {
            _source = source ?? throw new ArgumentNullException(nameof(source));
        }

        // A same-day search holds nothing over night, so only the holding dimension values a delisted holding.
        _delistings = _settings.Holding && delistings is { Delisted.Count: > 0 } ? delistings : null;

        // The size of a buy comes from the risk settings, as for the worker; the search does not tune it.
        _ruleSettings = RuleSettings.FromRisk(backtest.Risk);
        if (_settings.Holding)
        {
            foreach (var (name, setting) in SearchBaselines.Settings(_settings.BaselineTopN))
            {
                _baselines[KeyOf(setting)] = name;
            }
        }
    }

    /// <summary>
    /// Splits <paramref name="allDates"/> into active trading dates and the lookback-only prefix for the daily-base
    /// search (docs/daily-base-search.md 2.1): when <paramref name="from"/> is omitted and the folder spans across
    /// <see cref="SearchSettings.DefaultDailyBaseFrom"/> (2011-01-03), 2010 stays lookback-only.
    /// </summary>
    public static (DateOnly EffectiveFrom, IReadOnlyList<DateOnly> Active, IReadOnlyList<DateOnly> Lookback) SplitDailyDates(
        IReadOnlyList<DateOnly> allDates,
        DateOnly? from,
        DateOnly? to)
    {
        ArgumentNullException.ThrowIfNull(allDates);
        if (allDates.Count == 0)
        {
            return (from ?? SearchSettings.DefaultDailyBaseFrom, [], []);
        }

        var effectiveFrom = from
            ?? (allDates[0] < SearchSettings.DefaultDailyBaseFrom && allDates[^1] >= SearchSettings.DefaultDailyBaseFrom
                ? SearchSettings.DefaultDailyBaseFrom
                : allDates[0]);
        var active = allDates.Where(d => d >= effectiveFrom && (to is null || d <= to)).ToList();
        var lookback = active.Count == 0 ? [] : allDates.Where(d => d < active[0]).ToList();
        return (effectiveFrom, active, lookback);
    }

    /// <summary>Backtests whose result came from the checkpoint instead of being run (they still count in <see cref="SearchOutcome.BacktestsRun"/>).</summary>
    public int BacktestsReused => Volatile.Read(ref _reused);

    /// <summary>
    /// Backtests not run because the rule had no bar to buy on (<see cref="EntrySignals"/>): their
    /// result is the stretch's backtest without a signal. They count in <see cref="SearchOutcome.BacktestsRun"/>.
    /// </summary>
    public int BacktestsWithoutSignal => Volatile.Read(ref _skippedWithoutSignal);

    /// <summary>
    /// What a saved state must match to be used (<see cref="SearchCheckpoint"/>): every
    /// setting that can change a backtest or a step of the search (all but the number of
    /// threads, the entry screen, the time limit, and the traded days and symbols a recipe
    /// needs, which only judge results already there), every bar and watchlist the search
    /// can read, and the build of the tool. It also names the search in the trial ledger.
    /// </summary>
    public string Fingerprint()
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        void Text(string text)
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            Span<byte> length = stackalloc byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(length, bytes.Length);
            hash.AppendData(length);
            hash.AppendData(bytes);
        }

        Text("stonk-search-fingerprint 1");
        Text(typeof(RuleSearch).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "?");
        Text(string.Create(
            CultureInfo.InvariantCulture,
            $"seed={_settings.Seed} population={_settings.Population} generations={_settings.Generations} folds={_settings.Folds} " +
            $"check={_settings.CheckShare} holdout={_settings.HoldoutShare} minTrades={_settings.MinTrades} keep={_settings.KeepPerType} " +
            $"stall={_settings.StallGenerations} types={string.Join(",", _settings.Blocks ? [] : _settings.Types().Select(t => t.Name))}"));
        if (_settings.Blocks)
        {
            // Only with the structure search, so the old search's state stays usable.
            Text(string.Create(
                CultureInfo.InvariantCulture,
                $"blocks maxEntryBlocks={_settings.MaxEntryBlocks} entryBlocks={string.Join(",", _settings.EntryBlocks().Select(t => t.Name))}"));
            Text(BlockDefinitions.Describe());
        }

        if (_settings.Holding)
        {
            // Only with the holding dimension, so the structure search's state stays usable.
            Text(string.Create(
                CultureInfo.InvariantCulture,
                $"holding holdoutMonths={_settings.HoldoutMonths} fastExtraTicks={DailyBacktest.DefaultExtraTicks}"));
            Text(BlockDefinitions.DescribeHolding());
            Text(SearchBaselines.Describe(_settings.BaselineTopN));
            Text(_dailyBars is null ? "daily none" : DailyDigest(_dailyBars));
            if (_delistings is not null)
            {
                // Only when some symbol is delisted, so a search without the rule keeps its state.
                Text(_delistings.Digest());
            }

            if (_settings.DailyBase)
            {
                // Only with the daily-base search (D5), so existing searches keep their fingerprint.
                var (effectiveFrom, _, _) = SplitDailyDates(_dailyBars!.Dates, _backtest.From, _backtest.To);
                Text(string.Create(CultureInfo.InvariantCulture, $"dailyBase from={effectiveFrom:yyyyMMdd}"));
                Text(BlockDefinitions.DescribeDailyBase());
            }
        }

        Text(JsonSerializer.Serialize(_backtest));
        Text(_watchlist.Describe());

        // How the previous close is worked out (H4), and the factor table it reads, if any.
        Text(BasePriceBook.Revision);
        var allDates = _settings.DailyBase ? _dailyBars!.Dates : _source!.ListDates();
        if (allDates.Any(d => d < LongHistory.LongHistoryRules.ThirtyPercentLimitFrom))
        {
            // The ±15% band before 2015-06-15 (D3): only a search reaching those days depends on it.
            Text(DatedGuardBand.Revision);
        }

        Text(_adjustments is null ? "adjustments none" : PriceAdjustmentDigest(_adjustments));
        if (_gate?.FingerprintToken is { Length: > 0 } gateToken)
        {
            // Only when a gate is attached (docs/long-history.md L7, D7), so searches without a gate keep their fingerprint.
            Text(gateToken);
        }

        if (_settings.DailyBase)
        {
            // Daily bars are already hashed by DailyDigest above; hash each active day's watchlist and feed ranks.
            var (_, active, _) = SplitDailyDates(_dailyBars!.Dates, _backtest.From, _backtest.To);
            foreach (var date in active)
            {
                var raw = _dailyBars.RawDay(date);
                var symbols = raw is null ? (IReadOnlyList<string>)[] : raw.Keys.Order(StringComparer.Ordinal).ToList();
                var selection = _watchlist.GetWatchlist(date, symbols);
                Text(string.Create(CultureInfo.InvariantCulture, $"{date:yyyyMMdd} | {selection.Origin} {string.Join(",", selection.Symbols)}"));
                var ranks = selection.RanksOn(date);
                Text(ranks is null
                    ? "ranks none"
                    : "ranks " + string.Join(",", ranks.OrderBy(r => r.Key, StringComparer.Ordinal).Select(r => r.Key + ":" + r.Value.ToString(CultureInfo.InvariantCulture))));
            }

            if (_source is null)
            {
                return Convert.ToHexStringLower(hash.GetHashAndReset());
            }

            // D6 minute-addon stage: include minute-block space and all minute bars in the fingerprint.
            Text(BlockDefinitions.DescribeAddon(_settings.AddonBlocks()));
        }

        Span<byte> buffer = stackalloc byte[8 + 5 * 16 + 8];
        Span<int> bits = stackalloc int[4];
        foreach (var date in _source!.ListDates())
        {
            var symbols = _source.ListSymbols(date);
            var selection = _watchlist.GetWatchlist(date, symbols);
            Text(string.Create(CultureInfo.InvariantCulture, $"{date:yyyyMMdd} {string.Join(",", symbols)} | {selection.Origin} {string.Join(",", selection.Symbols)}"));
            if (_settings.Holding)
            {
                // mf-rank and exitRank read every rank of the day's feed (docs/holding-period.md 4.2, 4.3).
                var ranks = selection.RanksOn(date);
                Text(ranks is null
                    ? "ranks none"
                    : "ranks " + string.Join(",", ranks.OrderBy(r => r.Key, StringComparer.Ordinal).Select(r => r.Key + ":" + r.Value.ToString(CultureInfo.InvariantCulture))));
            }
            foreach (var symbol in symbols)
            {
                if (_source.TryRead(date, symbol) is not { } content)
                {
                    Text("-");
                    continue;
                }

                Text(string.Create(CultureInfo.InvariantCulture, $"{content.Source} {content.HadIncompleteLastLine} {content.Bars.Count}"));
                foreach (var bar in content.Bars)
                {
                    BinaryPrimitives.WriteInt64LittleEndian(buffer, bar.Time.Ticks);
                    var offset = 8;
                    foreach (var value in (ReadOnlySpan<decimal>)[bar.Open, bar.High, bar.Low, bar.Close])
                    {
                        decimal.GetBits(value, bits);
                        for (var i = 0; i < 4; i++)
                        {
                            BinaryPrimitives.WriteInt32LittleEndian(buffer[offset..], bits[i]);
                            offset += 4;
                        }
                    }

                    BinaryPrimitives.WriteInt64LittleEndian(buffer[offset..], bar.Volume);
                    offset += 8;
                    hash.AppendData(buffer[..offset]);
                }
            }
        }

        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    /// <summary>Every daily bar the rules and the fast engine can read, as they traded (the factor table is hashed apart).</summary>
    private static string DailyDigest(DailyBarHistory daily)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var date in daily.Dates)
        {
            var bars = daily.RawDay(date);
            var text = new StringBuilder(string.Create(CultureInfo.InvariantCulture, $"{date:yyyyMMdd}"));
            foreach (var bar in bars?.Values.OrderBy(b => b.Symbol, StringComparer.Ordinal) ?? Enumerable.Empty<DailyBar>())
            {
                text.Append(CultureInfo.InvariantCulture, $" {bar.Symbol} {bar.Open} {bar.High} {bar.Low} {bar.Close} {bar.Volume}");
            }

            hash.AppendData(Encoding.UTF8.GetBytes(text.Append('\n').ToString()));
        }

        return "daily " + Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    private static string PriceAdjustmentDigest(PriceAdjustments table)
    {
        var text = new StringBuilder("adjustments ");
        foreach (var row in table.AllRows())
        {
            text.Append(CultureInfo.InvariantCulture, $"{row.Symbol} {row.Date:yyyyMMdd} {row.PreviousDate:yyyyMMdd} {row.PreviousClose} {row.BasePrice} {row.Factor};");
        }

        return text.ToString();
    }

    public static string KeyOf(string ruleType, IReadOnlyDictionary<string, decimal> numbers) =>
        ruleType + "|" + string.Join(
            ",",
            numbers.OrderBy(n => n.Key, StringComparer.Ordinal).Select(n => n.Key + "=" + n.Value.ToString("0.###", CultureInfo.InvariantCulture)));

    /// <summary>
    /// A block combination's key: <c>blocks|</c>, its numbers flat (<c>&lt;block&gt;.&lt;number&gt;</c>
    /// and the exit numbers) as for a rule type, and the optional exits that are on.
    /// The same for the same blocks whatever order they are written in.
    /// </summary>
    public static string KeyOf(BlockRuleSetting setting)
    {
        ArgumentNullException.ThrowIfNull(setting);
        var key = KeyOf(BlockCatalog.RuleType, FlatNumbers(setting));
        var exits = BlockCatalog.OptionalExits.Where(t => setting.OptionalExits.Contains(t.Name, StringComparer.Ordinal)).Select(t => t.Name).ToList();
        key = exits.Count == 0 ? key : key + "|" + string.Join("+", exits);

        // Format 3 (docs/holding-period.md 4.1): the holding style and cadence; its numbers are among the flat ones.
        // A combination without a holding keeps the key it had before the holding dimension.
        return setting.Holding is { } holding
            ? key + "|holding=" + HoldingCatalog.NameOf(holding.Kind) + (holding.Rebalance is { } cadence ? "/" + HoldingCatalog.NameOf(cadence) : "")
            : key;
    }

    /// <summary>An entry structure's name: the entry blocks' names in name order, joined by <c>&amp;</c>.</summary>
    public static string StructureOf(IEnumerable<string> blocks) => string.Join("&", blocks.Order(StringComparer.Ordinal));

    /// <summary>
    /// A combination's structure (docs/holding-period.md 8.1: "구조 = 진입 블록 묶음 + 보유 방식"): its entry structure,
    /// and with a holding <c>@</c> and the style's name. A combination without a holding (format 2) is its entry structure alone.
    /// </summary>
    public static string StructureOf(BlockRuleSetting setting)
    {
        ArgumentNullException.ThrowIfNull(setting);
        var entry = StructureOf(setting.Entry.Select(e => e.Block));
        return setting.Holding is { } holding ? entry + "@" + HoldingCatalog.NameOf(holding.Kind) : entry;
    }

    /// <summary>
    /// A combination's numbers as one list: <c>&lt;block&gt;.&lt;number&gt;</c> and the exit
    /// numbers, as a format 2 recipe's numbers are logged.
    /// </summary>
    public static IReadOnlyDictionary<string, decimal> FlatNumbers(BlockRuleSetting setting)
    {
        ArgumentNullException.ThrowIfNull(setting);
        var flat = new SortedDictionary<string, decimal>(StringComparer.Ordinal);
        foreach (var entry in setting.Entry)
        {
            foreach (var (name, value) in entry.Numbers)
            {
                flat[$"{entry.Block}.{name}"] = value;
            }
        }

        foreach (var (name, value) in setting.ExitNumbers)
        {
            flat[name] = value;
        }

        // As a format 3 recipe's numbers are logged (RecipeFile).
        foreach (var (name, value) in setting.Holding?.Numbers ?? new Dictionary<string, decimal>())
        {
            flat[$"holding.{name}"] = value;
        }

        return flat;
    }

    public async Task<SearchOutcome> RunAsync(Action<SearchEvent>? progress = null, CancellationToken cancellationToken = default)
    {
        var stopwatch = Stopwatch.StartNew();
        IReadOnlyList<DateOnly> dates;
        IReadOnlyList<DateOnly> lookback = [];
        if (_settings.DailyBase)
        {
            (_, dates, lookback) = SplitDailyDates(_dailyBars!.Dates, _backtest.From, _backtest.To);
        }
        else
        {
            dates = _source!.ListDates()
                .Where(d => (_backtest.From is null || d >= _backtest.From) && (_backtest.To is null || d <= _backtest.To))
                .ToList();
        }

        CheckDelistings(dates);

        // With the holding dimension the period is cut by month, the last months held back (docs/holding-period.md 8.2, 7).
        var plan = _settings.Holding
            ? FoldPlan.PlanByMonths(dates, _settings.Folds, _settings.CheckShare, _settings.HoldoutMonths)
            : FoldPlan.Plan(dates, _settings.Folds, _settings.CheckShare, _settings.HoldoutShare);
        var folds = plan.Folds;
        var periodEnd = dates[^1];

        // The search and the ranking never see a day after this one.
        var rankingEnd = plan.RankingEnd;
        // One population per old rule type, or one of block combinations for the structure search.
        IReadOnlyList<SearchSpace> spaces = _settings.Blocks
            ? [new BlockSpace(_settings.EntryBlocks(), _settings.MaxEntryBlocks, _settings.Holding, _settings.BaselineTopN, _settings.DailyBase)]
            : _settings.Types().Select(t => (SearchSpace)new TypeSpace(t)).ToList();
        var foldTypes = new List<FoldTypeSummary>();
        var foldStructures = new List<FoldStructureSummary>();
        var checkedCandidates = new List<SearchCandidate>();
        var trialSharpes = new List<double>();
        var tried = 0;
        var baselineChecks = new List<(string Name, string Key, int Fold, PartResult Search, PartResult? Check)>();

        foreach (var fold in folds)
        {
            // Everything after the search part is out of reach while searching.
            var searchSource = _settings.DailyBase ? null : new DateLimitedMinuteBarSource(_source!, fold.SearchTo);
            progress?.Invoke(new SearchEvent(
                SearchEventKind.FoldSearchStarted, fold.Number, null, 0,
                $"접기 {fold.Number}/{folds.Count}: 찾는 기간 {Day(fold.SearchFrom)} ~ {Day(fold.SearchTo)} ({fold.SearchDays}일)"));

            var kept = new List<Scored>();
            for (var t = 0; t < spaces.Count; t++)
            {
                var space = spaces[t];
                var (evaluated, generations, stoppedBy) = await SearchSpaceAsync(fold, folds.Count, t, space, searchSource, progress, cancellationToken).ConfigureAwait(false);
                tried += evaluated.Count;
                foreach (var (name, seed) in space.Seeds())
                {
                    if (evaluated.TryGetValue(seed.Key, out var found))
                    {
                        baselineChecks.Add((name, seed.Key, fold.Number, found.Result, null));
                    }
                }

                // Every trial's Sharpe ratio on its search part: how much they spread is reported, not used for the bar (see Deflate).
                trialSharpes.AddRange(evaluated.Values.OrderBy(s => s.Genome.Key, StringComparer.Ordinal).Select(s => s.Result.Shape.Sharpe));

                // The best of each entry structure go on, so one structure cannot take every place.
                var keptHere = 0;
                foreach (var structure in evaluated.Values.GroupBy(s => s.Genome.Structure, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal))
                {
                    var best = structure
                        .Where(Qualifies)
                        .OrderByDescending(s => s.Score)
                        // A planted baseline first among equals (docs/holding-period.md 8.1); none without the holding dimension.
                        .ThenBy(s => _baselines.ContainsKey(s.Genome.Key) ? 0 : 1)
                        .ThenBy(s => s.Genome.Key, StringComparer.Ordinal)
                        .Take(_settings.KeepPerType)
                        .ToList();

                    // A planted baseline that qualifies always goes on to the check part too: the report puts its
                    // check-part score next to the first's, and with the same score it wins (docs/holding-period.md 8.1).
                    best.AddRange(structure.Where(s => _baselines.ContainsKey(s.Genome.Key) && Qualifies(s) && !best.Contains(s)).OrderBy(s => s.Genome.Key, StringComparer.Ordinal));
                    kept.AddRange(best);
                    keptHere += best.Count;
                    if (_settings.Blocks)
                    {
                        foldStructures.Add(new FoldStructureSummary(
                            fold.Number, structure.Key, structure.Count(), best.Count, structure.Max(s => s.Result.TotalReturnRate)));
                    }
                }

                foldTypes.Add(new FoldTypeSummary(
                    fold.Number, space.Name, evaluated.Count, keptHere,
                    evaluated.Count == 0 ? null : evaluated.Values.Max(s => s.Result.TotalReturnRate),
                    generations)
                {
                    StoppedBy = stoppedBy
                });
            }

            progress?.Invoke(new SearchEvent(
                SearchEventKind.FoldSearchFinished, fold.Number, null, 0,
                $"접기 {fold.Number}/{folds.Count}: 찾기 끝. 거래 {_settings.MinTrades}번 이상으로 돈을 번 후보 {kept.Count}개를 확인합니다"));

            // Only now are the later days used: each kept candidate once on its check part.
            progress?.Invoke(new SearchEvent(
                SearchEventKind.FoldCheckStarted, fold.Number, null, 0,
                $"접기 {fold.Number}/{folds.Count}: 확인 기간 {Day(fold.CheckFrom)} ~ {Day(fold.CheckTo)} ({fold.CheckDays}일)"));
            var checkSource = _settings.DailyBase ? null : new DateLimitedMinuteBarSource(_source!, rankingEnd);
            var checkMeter = CpuMeter.Start();
            var checks = await EvaluateAllAsync(kept.Select(k => k.Genome).ToList(), checkSource, rankingEnd, fold.CheckFrom, fold.CheckTo, cancellationToken)
                .ConfigureAwait(false);
            _checkpoint?.Save();
            for (var i = 0; i < kept.Count; i++)
            {
                var check = checks[i];
                var excluded = Samples(check) < _settings.MinTrades
                    ? _settings.Holding
                        ? $"{check.HoldingIntervals} holding interval(s) on the check part, fewer than {_settings.MinTrades}"
                        : $"{check.Trades} trade(s) on the check part, fewer than {_settings.MinTrades}"
                    : null;
                var candidate = kept[i].Genome.ToCandidate(fold.Number, kept[i].Result, check, excluded);
                checkedCandidates.Add(_baselines.TryGetValue(candidate.Key, out var baseline) ? candidate with { Baseline = baseline } : candidate);
            }

            // The planted baselines on this fold's check part, for the report only (docs/holding-period.md 8.1): those
            // kept above already have it; the others are run here and do not enter the ranking.
            for (var i = 0; i < baselineChecks.Count; i++)
            {
                var b = baselineChecks[i];
                if (b.Fold != fold.Number || b.Check is not null)
                {
                    continue;
                }

                var keptIndex = kept.FindIndex(k => k.Genome.Key == b.Key);
                var baselineCheck = keptIndex >= 0
                    ? checks[keptIndex]
                    : (await EvaluateAllAsync([BlockGenome.Of(SearchBaselines.Settings(_settings.BaselineTopN).First(x => x.Name == b.Name).Setting)], checkSource, rankingEnd, fold.CheckFrom, fold.CheckTo, cancellationToken).ConfigureAwait(false))[0];
                baselineChecks[i] = b with { Check = baselineCheck };
            }

            _checkpoint?.Save();

            progress?.Invoke(new SearchEvent(
                SearchEventKind.FoldCheckFinished, fold.Number, null, 0, $"접기 {fold.Number}/{folds.Count}: 확인 끝" + checkMeter.Stop().Describe(_settings.Threads)));
        }

        // The trial ledger (docs/rule-blocks.md 3.1, docs/daily-base-search.md 3.3): every candidate tried on these days
        // by any search of the same held-back stretch and stage counts in N, this one's as soon as its search is done.
        var ledgerStage = _settings.DailyBase ? TrialLedger.StageDaily : null;
        var fingerprint = _ledger is null && _gate is null ? null : _checkpoint?.Fingerprint ?? Fingerprint();
        var earlierTrials = 0;
        var earlierSearches = 0;
        if (_ledger is not null)
        {
            earlierTrials = _ledger.EarlierTrials(fingerprint!, plan.HoldoutFrom, plan.HoldoutTo, ledgerStage);
            earlierSearches = _ledger.EarlierSearches(fingerprint!, plan.HoldoutFrom, plan.HoldoutTo, ledgerStage);
            _ledger.RecordTrials(fingerprint!, dates[0], periodEnd, plan.HoldoutFrom, plan.HoldoutTo, tried, ledgerStage);
            _ledger.Save();
        }

        // The same numbers found by several folds count once, with the earliest fold (the longest check).
        var unique = checkedCandidates
            .GroupBy(c => c.Key, StringComparer.Ordinal)
            .Select(g => g.OrderBy(c => c.Fold).First())
            .ToList();
        var ranked = unique
            .Where(c => c.Excluded is null)
            .OrderByDescending(c => RankScore(c.Check!))
            // The same score: fewer entry blocks first (docs/rule-blocks.md 3.3, item 5). Old rule types are all one.
            .ThenBy(BlockCount)
            // Then a planted baseline (docs/holding-period.md 8.1: with the same result, what the market alone makes wins).
            .ThenBy(c => c.Baseline is null ? 1 : 0)
            .ThenByDescending(c => c.Check!.TotalReturnRate)
            .ThenBy(c => c.Check!.MaxDrawdownRate)
            .ThenBy(c => c.Fold)
            .ThenBy(c => c.Key, StringComparer.Ordinal)
            .ToList();
        var excludedList = unique.Where(c => c.Excluded is not null).OrderBy(c => c.Fold).ThenBy(c => c.Key, StringComparer.Ordinal).ToList();

        // The conditions on the check part (docs/rule-blocks.md 3.3, items 1 and 2). Doing nothing
        // makes exactly zero; the top candidate must do better than that on days it never saw, on
        // enough trades, days and symbols, and better than the best of N candidates without any edge would by luck.
        var top = ranked.FirstOrDefault();
        DeflatedSharpeResult? checkDeflated = top is null ? null : Deflate(top.Check!, (long)tried + earlierTrials);
        var criteria = new List<ExportCriterion>();
        criteria.AddRange(PartCriteria("check", "확인 기간", top?.Check, checkDeflated, "순위에 든 후보가 없습니다"));
        var picked = top is not null && criteria.All(c => c.Met == true) ? top : null;

        // Reference-only stress regimes (2020 crash, 2022 bear market) on the search+check stretch (never reads holdout).
        var regimes = _settings.DailyBase && top is not null
            ? await MeasureRegimesAsync(top, folds, dates[0], rankingEnd, cancellationToken).ConfigureAwait(false)
            : [];

        // D6 minute-addon stage (docs/daily-base-search.md 3): only when daily-base picked R and minute bars are given.
        // Searches R + 1 minute entry block on minute days up to rankingEnd (never reading holdout), records N2 in ledger.
        AddonSearchDraft? addonDraft = null;
        if (picked is not null && _settings.DailyBase && _source is not null)
        {
            addonDraft = await RunMinuteAddonSearchAsync(picked, dates[0], periodEnd, plan, fingerprint, progress, cancellationToken)
                .ConfigureAwait(false);
        }

        // The check part also chose the winner, so its check result flatters it. Only now,
        // with the choice made, is the held-back stretch read: by the picked candidate, once.
        PartResult? holdout = null;
        DeflatedSharpeResult? holdoutDeflated = null;
        if (picked is not null)
        {
            // Counted before it is read, so a search cut off right after still counts the look.
            var reads = 1;
            if (_ledger is not null)
            {
                reads = _ledger.RecordHoldoutRead(fingerprint!, dates[0], periodEnd, plan.HoldoutFrom, plan.HoldoutTo, picked.Key, ledgerStage);
                _ledger.Save();
            }

            progress?.Invoke(new SearchEvent(
                SearchEventKind.HoldoutStarted, 0, picked.RuleType, 0,
                $"남겨 둔 기간 {Day(plan.HoldoutFrom)} ~ {Day(plan.HoldoutTo)} ({plan.HoldoutDays}일): 고른 후보 하나만 한 번 돌립니다"));
            var genome = Genome.Of(picked);
            var holdoutSource = _settings.DailyBase ? null : new DateLimitedMinuteBarSource(_source!, periodEnd);
            holdout = (await EvaluateAllAsync([genome], holdoutSource, periodEnd, plan.HoldoutFrom, plan.HoldoutTo, cancellationToken)
                .ConfigureAwait(false))[0];
            _checkpoint?.Save();
            holdoutDeflated = Deflate(holdout, reads);
            progress?.Invoke(new SearchEvent(
                SearchEventKind.HoldoutFinished, 0, picked.RuleType, 0,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"남겨 둔 기간: 합계 {holdout.TotalReturnRate:P2}, 거래 {holdout.Trades}번")));
        }

        // Items 3 and 4: the same conditions on the held-back stretch; not looked at when it was not read.
        var holdoutCriteria = PartCriteria(
            "holdout",
            "남겨 둔 기간",
            holdout,
            holdoutDeflated,
            top is null ? "순위에 든 후보가 없습니다" : "1등이 확인 기간의 기준을 못 넘어 남겨 둔 기간을 읽지 않았습니다");
        criteria.AddRange(holdoutCriteria);
        var dailyChosen = picked is not null && holdoutCriteria.All(c => c.Met == true) ? picked : null;

        // D6 holdout evaluation (docs/daily-base-search.md 2.3, 3.2): only when R passed holdout AND R+A passed check.
        MinuteAddonOutcome? addon = null;
        if (addonDraft is not null)
        {
            addon = await FinalizeMinuteAddonAsync(addonDraft, dailyChosen, dates[0], periodEnd, plan, fingerprint, progress, cancellationToken)
                .ConfigureAwait(false);
        }

        var chosen = addon is { Accepted: true, Chosen: not null } ? addon.Chosen : dailyChosen;
        var baseChosen = addon is not null ? dailyChosen : null;

        // Each baseline once: on the check part of the earliest fold it was checked in, with its rank if it has one.
        var baselines = baselineChecks
            .Where(b => b.Check is not null)
            .GroupBy(b => b.Name, StringComparer.Ordinal)
            .Select(g => g.OrderBy(b => b.Fold).First())
            .Select(b =>
            {
                var rank = ranked.FindIndex(c => c.Key == b.Key);
                return new BaselineResult(b.Name, b.Key, b.Fold, b.Search, b.Check, rank < 0 ? null : rank + 1);
            })
            .ToList();

        stopwatch.Stop();
        var outcome = new SearchOutcome(
            dates[0],
            periodEnd,
            dates.Count,
            _settings,
            _backtest,
            folds,
            plan.HoldoutFrom,
            plan.HoldoutTo,
            plan.HoldoutDays,
            foldTypes,
            ranked,
            excludedList,
            tried,
            _backtestsRun,
            picked,
            holdout,
            chosen,
            _synthetic,
            _watchlist.Describe(),
            stopwatch.Elapsed)
        {
            WatchlistDays = _settings.DailyBase
                ? WatchlistCoverage.Measure(_watchlist, _dailyBars!, dates)
                : WatchlistCoverage.Measure(_watchlist, _source!, dates),
            FoldStructures = foldStructures,
            SearchTime = SearchTime,
            TimeLimitReached = _limitReached,
            EarlierTrials = earlierTrials,
            EarlierSearches = earlierSearches,
            TrialSharpeVariance = DeflatedSharpe.Variance(trialSharpes),
            CheckDeflatedSharpe = checkDeflated,
            HoldoutDeflatedSharpe = holdoutDeflated,
            Criteria = criteria,
            Baselines = baselines,
            PassedHoldout = chosen,
            LookbackFrom = lookback.Count == 0 ? null : lookback[0],
            LookbackTo = lookback.Count == 0 ? null : lookback[^1],
            LookbackDays = lookback.Count,
            Regimes = regimes,
            DailyInfo = _dailyInfo,
            Addon = addon,
            BaseChosen = baseChosen,
            SearchFingerprint = fingerprint
        };

        // The long-history gate (docs/long-history.md 4, daily-base-search 2.2, D7): once, on the daily recipe R that passed
        // the held-back stretch (even when R+A was accepted, the gate runs on R since part A has no minute bars).
        // A refusal makes the recipe no-trade; it never brings up the next candidate. Not-applicable candidates (same-day
        // or minute-only rules outside daily-base mode) keep their recipe and are not written to the gate ledger.
        if (chosen is not null && _gate is not null)
        {
            var gateTarget = dailyChosen ?? chosen;
            var verdict = await _gate.RunAsync(gateTarget, outcome, cancellationToken).ConfigureAwait(false);
            var rejected = verdict.Applicable && !verdict.Passed;
            outcome = outcome with { Gate = verdict, Chosen = rejected ? null : chosen };
        }

        return outcome;
    }

    /// <summary>
    /// The delisting rule must come from the daily bars of this search's days: it must reach the last of them (a later
    /// delisting would be missed), and no symbol it calls delisted may have a bar after its last one.
    /// </summary>
    private void CheckDelistings(IReadOnlyList<DateOnly> dates)
    {
        if (_delistings is null || dates.Count == 0)
        {
            return;
        }

        if (_delistings.DataTo < dates[^1])
        {
            throw new InvalidOperationException(
                $"상장폐지를 가른 일봉이 {Day(_delistings.DataTo)}에 끝나 탐색의 끝({Day(dates[^1])})보다 이릅니다. 그 뒤의 상장폐지를 놓치므로 멈춥니다. 일봉 폴더를 새로 만들거나 탐색의 끝을 앞당기십시오.");
        }

        var traded = dates
            .SelectMany(d => (_settings.DailyBase ? (_dailyBars!.RawDay(d)?.Keys ?? Enumerable.Empty<string>()) : _source!.ListSymbols(d))
                .Where(s => _delistings.WorthlessOn(s, d) is not null))
            .Distinct(StringComparer.Ordinal)
            .Count();
        if (traded > 0)
        {
            throw new InvalidOperationException(
                $"상장폐지로 본 종목 {traded}개가 마지막 일봉 뒤에도 시세가 있습니다. 상장폐지를 가른 일봉과 탐색의 시세가 서로 다른 자료이므로 멈춥니다.");
        }
    }

    /// <summary>The samples the conditions count: holding intervals with the holding dimension (8.2, 6), closed trades without.</summary>
    private int Samples(PartResult part) => _settings.Holding ? part.HoldingIntervals : part.Trades;

    private static int BlockCount(SearchCandidate candidate) => candidate.Blocks?.Entry.Count ?? 1;

    /// <summary>
    /// The check-part score the ranking orders by. With the holding dimension it is the average daily return to the
    /// precision the report shows (0.001 %p), so that "the same score" (docs/rule-blocks.md 3.3, item 5) holds for
    /// candidates whose days differ only by how many whole shares the money bought; fewer blocks and then a planted
    /// baseline win among those (docs/holding-period.md 8.1). Without it, the exact average as before.
    /// </summary>
    private decimal RankScore(PartResult check) =>
        _settings.Holding ? Math.Round(check.AverageDailyReturnRate, RankDecimals, MidpointRounding.AwayFromZero) : check.AverageDailyReturnRate;

    /// <summary>Decimals of a daily return rate the holding ranking compares (0.001 %p).</summary>
    public const int RankDecimals = 5;

    /// <summary>
    /// The deflated Sharpe ratio of <paramref name="part"/> against the expected best of <paramref name="trials"/>
    /// candidates without any edge run on the same days. Their Sharpe ratios would spread by the estimation
    /// noise alone, 1 / (T - 1). The spread of the trials the search actually ran is not used: the genetic
    /// search gathers its trials around whatever works, so that spread measures the edge found, not luck,
    /// and would set the bar above any pattern it finds (docs/rule-blocks.md 3.1).
    /// </summary>
    private static DeflatedSharpeResult Deflate(PartResult part, long trials) => DeflateShape(part.Shape, trials);

    private static DeflatedSharpeResult DeflateShape(ReturnShape shape, long trials)
    {
        var variance = DeflatedSharpe.NullVariance(shape.Days);
        var bar = DeflatedSharpe.ExpectedMaxSharpe(trials, variance);
        return new DeflatedSharpeResult(trials, variance, bar, shape.Sharpe, DeflatedSharpe.Probability(shape, bar));
    }

    /// <summary>
    /// The conditions on one stretch (docs/rule-blocks.md 3.3): money made, trades, traded days,
    /// traded symbols, deflated Sharpe ratio. <paramref name="part"/> <c>null</c>: not looked at, for <paramref name="notLookedAt"/>.
    /// </summary>
    private List<ExportCriterion> PartCriteria(string prefix, string korean, PartResult? part, DeflatedSharpeResult? deflated, string notLookedAt)
    {
        string Text(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);
        ExportCriterion Of(string name, string what, bool? met, string actual, string required) =>
            new($"{prefix}-{name}", $"{korean}의 {what}", met, actual, required);

        if (_settings.Holding)
        {
            // Holding intervals, days with a holding and symbols held instead of trades (docs/holding-period.md 8.2, 6).
            if (part is null)
            {
                return
                [
                    Of("return", "세후 수익", null, notLookedAt, "> 0"),
                    Of("holding-intervals", "보유 구간", null, notLookedAt, Text($">= {_settings.MinTrades}")),
                    Of("held-days", "보유가 있던 날", null, notLookedAt, Text($">= {_settings.MinTradedDays}")),
                    Of("held-symbols", "보유한 종목", null, notLookedAt, Text($">= {_settings.MinTradedSymbols}")),
                    Of("deflated-sharpe", "deflated Sharpe", null, notLookedAt, Text($">= {DeflatedSharpe.Threshold:0.00}"))
                ];
            }

            return
            [
                Of("return", "세후 수익", part.TotalReturnRate > 0m && part.AverageDailyReturnRate > 0m,
                    Text($"total {part.TotalReturnRate:P2}, daily mean {part.AverageDailyReturnRate:P3} (liquidation value)"), "> 0"),
                Of("holding-intervals", "보유 구간", part.HoldingIntervals >= _settings.MinTrades, Text($"{part.HoldingIntervals}"), Text($">= {_settings.MinTrades}")),
                Of("held-days", "보유가 있던 날", part.HeldDays >= _settings.MinTradedDays, Text($"{part.HeldDays}"), Text($">= {_settings.MinTradedDays}")),
                Of("held-symbols", "보유한 종목", part.HeldSymbols >= _settings.MinTradedSymbols, Text($"{part.HeldSymbols}"), Text($">= {_settings.MinTradedSymbols}")),
                Of("deflated-sharpe", "deflated Sharpe", deflated!.Passes, Text($"{deflated.Probability:0.0000}"), Text($">= {DeflatedSharpe.Threshold:0.00}"))
            ];
        }

        if (part is null)
        {
            return
            [
                Of("return", "세후 수익", null, notLookedAt, "> 0"),
                Of("trades", "거래 수", null, notLookedAt, Text($">= {_settings.MinTrades}")),
                Of("traded-days", "거래한 날", null, notLookedAt, Text($">= {_settings.MinTradedDays}")),
                Of("traded-symbols", "거래한 종목", null, notLookedAt, Text($">= {_settings.MinTradedSymbols}")),
                Of("deflated-sharpe", "deflated Sharpe", null, notLookedAt, Text($">= {DeflatedSharpe.Threshold:0.00}"))
            ];
        }

        return
        [
            Of("return", "세후 수익", part.TotalReturnRate > 0m && part.AverageDailyReturnRate > 0m,
                Text($"total {part.TotalReturnRate:P2}, daily mean {part.AverageDailyReturnRate:P3}"), "> 0"),
            Of("trades", "거래 수", part.Trades >= _settings.MinTrades, Text($"{part.Trades}"), Text($">= {_settings.MinTrades}")),
            Of("traded-days", "거래한 날", part.TradedDays >= _settings.MinTradedDays, Text($"{part.TradedDays}"), Text($">= {_settings.MinTradedDays}")),
            Of("traded-symbols", "거래한 종목", part.TradedSymbols >= _settings.MinTradedSymbols, Text($"{part.TradedSymbols}"), Text($">= {_settings.MinTradedSymbols}")),
            Of("deflated-sharpe", "deflated Sharpe", deflated!.Passes, Text($"{deflated.Probability:0.0000}"), Text($">= {DeflatedSharpe.Threshold:0.00}"))
        ];
    }

    /// <summary>Search time so far, this run and the runs it resumed together (docs/rule-blocks.md 5.4).</summary>
    private TimeSpan SearchTime => _searchTimes.Count == 0 ? TimeSpan.Zero : _searchTimes[^1];

    private async Task<(Dictionary<string, Scored> Evaluated, int Generations, string? StoppedBy)> SearchSpaceAsync(
        SearchFold fold,
        int foldCount,
        int typeIndex,
        SearchSpace space,
        IMinuteBarSource? searchSource,
        Action<SearchEvent>? progress,
        CancellationToken cancellationToken)
    {
        // One stream of random numbers per fold and type, so the result does not depend on thread timing.
        var random = new Random(unchecked(_settings.Seed * 486_187_739 + fold.Number * 7_919 + typeIndex * 104_729));
        var evaluated = new Dictionary<string, Scored>(StringComparer.Ordinal);
        // The planted baselines first (docs/holding-period.md 8.1; none without the holding dimension), then random ones.
        var population = space.Seeds().Select(s => s.Genome).Take(_settings.Population).ToList();
        while (population.Count < _settings.Population)
        {
            population.Add(space.Random(random));
        }

        List<Scored> scored = [];
        decimal? bestScore = null;
        var bestByStructure = new Dictionary<string, decimal>(StringComparer.Ordinal);
        var unchanged = 0;
        var done = 0;
        string? stoppedBy = null;
        for (var generation = 1; generation <= _settings.Generations; generation++)
        {
            // The time limit (docs/rule-blocks.md 5.4): no new generation once the search time reached it.
            if (LimitReached())
            {
                stoppedBy = FoldTypeSummary.StoppedByTimeLimit;
                if (!_limitReached)
                {
                    _limitReached = true;
                    progress?.Invoke(new SearchEvent(
                        SearchEventKind.TimeLimitReached, fold.Number, space.Name, generation - 1,
                        string.Create(
                            CultureInfo.InvariantCulture,
                            $"탐색 시간이 한도 {SearchReportWriter.Duration(_settings.TimeLimit!.Value)}에 닿아 (탐색 시간 {SearchReportWriter.Duration(SearchTime)}) 새 세대를 시작하지 않습니다 " +
                            $"(접기 {fold.Number}/{foldCount} {space.Name}, 세대 {generation - 1}/{_settings.Generations}까지). 그때까지 찾은 것으로 끝냅니다")));
                }

                break;
            }

            var started = _clock.GetTimestamp();
            var meter = CpuMeter.Start();
            var fresh = population.Where(g => !evaluated.ContainsKey(g.Key)).DistinctBy(g => g.Key).ToList();
            var results = await EvaluateAllAsync(fresh, searchSource, fold.SearchTo, fold.SearchFrom, fold.SearchTo, cancellationToken).ConfigureAwait(false);
            var used = meter.Stop();
            // A structure's leader among the candidates that could go on to the check rising
            // (or a structure getting its first such candidate) is progress too.
            var structureRose = false;
            for (var i = 0; i < fresh.Count; i++)
            {
                var item = new Scored(fresh[i], results[i], Score(results[i]));
                evaluated[fresh[i].Key] = item;
                if (Qualifies(item) && (!bestByStructure.TryGetValue(item.Genome.Structure, out var was) || item.Score > was))
                {
                    bestByStructure[item.Genome.Structure] = item.Score;
                    structureRose = true;
                }
            }

            scored = population
                .Select(g => evaluated[g.Key])
                .OrderByDescending(s => s.Score)
                .ThenBy(s => s.Genome.Key, StringComparer.Ordinal)
                .ToList();
            CountSearchTime(_clock.GetElapsedTime(started));
            done = generation;
            _checkpoint?.Save();

            var leader = scored[0];
            // The leader's score, not its numbers: other numbers that do exactly as well
            // (an exit that never triggers, say) are not progress.
            // With one structure (an old rule type) this is the leader's score alone: a structure's
            // qualifying leader cannot rise without the leader rising (it scores above every other).
            if (bestScore is { } before && leader.Score <= before && !structureRose)
            {
                unchanged++;
            }
            else
            {
                bestScore = leader.Score;
                unchanged = 0;
            }

            progress?.Invoke(new SearchEvent(
                SearchEventKind.GenerationDone, fold.Number, space.Name, generation,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"접기 {fold.Number}/{foldCount} {space.Name} 세대 {generation}/{_settings.Generations}: " +
                    $"시도 {evaluated.Count}개{StructuresText(evaluated)}, 찾는 기간의 1등 {leader.Result.TotalReturnRate:P2} (거래 {leader.Result.Trades}번){LeaderText(leader)}") +
                used.Describe(_settings.Threads)));

            if (generation == _settings.Generations)
            {
                break;
            }

            // The elite carries the leader over, so the best score never falls; when it has not risen
            // for so many generations, more of the same is unlikely to find better.
            if (_settings.StallGenerations > 0 && unchanged >= _settings.StallGenerations)
            {
                stoppedBy = FoldTypeSummary.StoppedByStall;
                progress?.Invoke(new SearchEvent(
                    SearchEventKind.StoppedEarly, fold.Number, space.Name, generation,
                    $"접기 {fold.Number}/{foldCount} {space.Name}: 1등의 성적이 {_settings.StallGenerations}세대 동안 나아지지 않아 여기서 멈춥니다 " +
                    $"(세대 {generation}/{_settings.Generations})"));
                break;
            }

            population = Breed(space, scored, random);
        }

        return (evaluated, done, stoppedBy);
    }

    private bool LimitReached() => _settings.TimeLimit is { } limit && SearchTime >= limit;

    /// <summary>
    /// Adds one generation's search time. A generation the checkpoint already holds keeps its saved
    /// time: the resumed run only took its results from the file, and where the first run stopped
    /// for the limit, the resumed one stops too (docs/rule-blocks.md 5.4).
    /// </summary>
    private void CountSearchTime(TimeSpan spent)
    {
        var index = _searchTimes.Count;
        if (_checkpoint is not null && _checkpoint.TryGetSearchTime(index, out var saved))
        {
            _searchTimes.Add(saved);
            return;
        }

        var total = SearchTime + (spent < TimeSpan.Zero ? TimeSpan.Zero : spent);
        _searchTimes.Add(total);
        _checkpoint?.AddSearchTime(index, total);
    }

    private string StructuresText(Dictionary<string, Scored> evaluated) =>
        _settings.Blocks
            ? string.Create(CultureInfo.InvariantCulture, $" (구조 {evaluated.Values.Select(s => s.Genome.Structure).Distinct(StringComparer.Ordinal).Count()}가지)")
            : "";

    private string LeaderText(Scored leader) => _settings.Blocks ? " " + leader.Genome.Structure : "";

    /// <summary>Could go on to the check: enough trades, and money made on the search part.</summary>
    private bool Qualifies(Scored s) => Samples(s.Result) >= _settings.MinTrades && s.Result.TotalReturnRate > 0m;

    /// <summary>Higher is better. A candidate with too few trades ranks below every candidate with enough.</summary>
    private decimal Score(PartResult result) =>
        Samples(result) >= _settings.MinTrades
            ? result.TotalReturnRate
            : -1m - (decimal)(_settings.MinTrades - Samples(result)) / _settings.MinTrades;

    private List<Genome> Breed(SearchSpace space, List<Scored> ranked, Random random)
    {
        var next = new List<Genome>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var elite = Math.Max(1, _settings.Population / 10);
        foreach (var s in ranked.Take(elite))
        {
            if (seen.Add(s.Genome.Key))
            {
                next.Add(s.Genome);
            }
        }

        while (next.Count < _settings.Population)
        {
            Genome? child = null;
            for (var attempt = 0; attempt < 20 && child is null; attempt++)
            {
                var a = Tournament(ranked, random);
                var b = Tournament(ranked, random);
                var candidate = space.Child(a, b, random);
                if (candidate.IsValid && seen.Add(candidate.Key))
                {
                    child = candidate;
                }
            }

            // A small space can run out of new children; a random one keeps the population full.
            next.Add(child ?? space.Random(random));
        }

        return next;
    }

    private static Genome Tournament(List<Scored> ranked, Random random)
    {
        var best = ranked.Count - 1;
        for (var i = 0; i < TournamentSize; i++)
        {
            best = Math.Min(best, random.Next(ranked.Count));
        }

        return ranked[best].Genome;
    }

    private async Task<PartResult[]> EvaluateAllAsync(
        IReadOnlyList<Genome> genomes,
        IMinuteBarSource? source,
        DateOnly limitDate,
        DateOnly from,
        DateOnly to,
        CancellationToken cancellationToken)
    {
        var results = new PartResult[genomes.Count];
        var toRun = new List<int>();
        for (var i = 0; i < genomes.Count; i++)
        {
            // Already run before the search was cut off: the same backtest gives the same result.
            if (_checkpoint is not null && _checkpoint.TryGet(from, to, genomes[i].Key, out var saved, out var synthetic))
            {
                results[i] = saved;
                Interlocked.Increment(ref _backtestsRun);
                Interlocked.Increment(ref _reused);
                if (synthetic)
                {
                    Volatile.Write(ref _synthetic, true);
                }
            }
            else
            {
                toRun.Add(i);
            }
        }

        // The longest first, so the last backtests of a batch do not run alone while the other threads wait
        // (issue #129). Each result goes to its own place, so the order changes the time only.
        var ordered = LongestFirst(genomes, toRun);
        var options = new ParallelOptions { MaxDegreeOfParallelism = _settings.Threads, CancellationToken = cancellationToken };
        try
        {
            await Parallel.ForEachAsync(ordered, options, async (i, ct) =>
            {
                var started = Stopwatch.GetTimestamp();
                var (result, synthetic) = await EvaluateAsync(genomes[i], source, limitDate, from, to, ct).ConfigureAwait(false);
                results[i] = result;
                _checkpoint?.Add(genomes[i].Key, result, synthetic);
                var seconds = Stopwatch.GetElapsedTime(started).TotalSeconds;
                _costs.AddOrUpdate(genomes[i].Structure, (seconds, 1), (_, c) => (c.Seconds + seconds, c.Count + 1));
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Stopped by hand (Ctrl+C): keep what finished in this batch too.
            _checkpoint?.Save();
            throw;
        }

        return results;
    }

    /// <summary>
    /// <paramref name="toRun"/> in the order to start them: structures not timed yet first (minute-engine ones before
    /// fast daily-engine ones), then the rest by their structure's mean time so far, longest first; ties keep their order.
    /// </summary>
    private List<int> LongestFirst(IReadOnlyList<Genome> genomes, List<int> toRun)
    {
        if (toRun.Count < 2 || _settings.Threads < 2)
        {
            return toRun;
        }

        return toRun
            .Select((index, position) =>
            {
                var genome = genomes[index];
                var known = _costs.TryGetValue(genome.Structure, out var cost) && cost.Count > 0;
                return (index, position, known, mean: known ? cost.Seconds / cost.Count : 0.0, minute: !RunsOnDailyEngine(genome));
            })
            .OrderBy(c => c.known)
            .ThenByDescending(c => c.known ? 0 : c.minute ? 1 : 0)
            .ThenByDescending(c => c.mean)
            .ThenBy(c => c.position)
            .Select(c => c.index)
            .ToList();
    }

    private bool RunsOnDailyEngine(Genome genome) =>
        _settings.Holding && _dailyBars is not null && genome.IsValid && DailyBacktest.WhyNot(genome.CreateRule(_ruleSettings)) is null;

    /// <summary>One candidate on one stretch of days: an ordinary backtest, nothing calculated twice.</summary>
    private async Task<(PartResult Result, bool Synthetic)> EvaluateAsync(
        Genome genome,
        IMinuteBarSource? source,
        DateOnly limitDate,
        DateOnly from,
        DateOnly to,
        CancellationToken cancellationToken)
    {
        var settings = _backtest with { From = from, To = to };
        var rule = genome.CreateRule(_ruleSettings);
        BacktestResult result;
        if (_settings.Holding && _dailyBars is not null && DailyBacktest.WhyNot(rule) is null)
        {
            // Daily blocks only and a multi-day holding: the fast daily engine (docs/holding-period.md 8.3, daily-base-search D5).
            var skeleton = _settings.DailyBase ? DailySkeleton((BlockRule)rule, limitDate) : Skeleton((BlockRule)rule, source!);
            var dailyStrategy = _settings.ScreenEntries ? EntryScreen.Wrap(rule) : rule;
            result = await DailyBacktest.RunOnAsync(skeleton, _dailyBars, _watchlist, settings, dailyStrategy, _adjustments, DailyBacktest.DefaultExtraTicks, _delistings, cancellationToken)
                .ConfigureAwait(false);
            Interlocked.Increment(ref _backtestsRun);
            return (PartResult.OfLiquidation(result, from, to), false);
        }

        if (_settings.DailyBase)
        {
            throw new InvalidOperationException($"Daily-base search cannot run candidate '{genome.Key}' on the fast daily engine: {DailyBacktest.WhyNot(rule)}.");
        }

        var engine = new BacktestEngine(source!, _watchlist, settings, _settings.Holding ? _dailyBars : null, _adjustments, _delistings);
        var strategy = _settings.ScreenEntries ? EntryScreen.Wrap(rule) : rule;
        if (strategy is IFlatScreen screen && !MaySignal(genome, screen, source!, settings))
        {
            // No bar to buy on: the same backtest as a rule that never trades (EntrySignals).
            result = await _noSignalResults.GetOrAdd(
                (source!, from, to),
                _ => new Lazy<Task<BacktestResult>>(() => engine.RunAsync(NeverSignal.Instance, CancellationToken.None))).Value.ConfigureAwait(false);
            Interlocked.Increment(ref _skippedWithoutSignal);
        }
        else
        {
            result = await engine.RunAsync(strategy, cancellationToken).ConfigureAwait(false);
        }

        Interlocked.Increment(ref _backtestsRun);
        if (result.UsesSyntheticData)
        {
            Volatile.Write(ref _synthetic, true);
        }

        return (_settings.Holding ? PartResult.OfLiquidation(result, from, to) : PartResult.Of(result, from, to), result.UsesSyntheticData);
    }

    /// <summary>
    /// The fast engine's skeleton bars for the rule's decision minute, on the days of <paramref name="source"/> only: the
    /// common period of every candidate (docs/holding-period.md 8.2, 7), never a day the minute engine would not see.
    /// </summary>
    private IMinuteBarSource Skeleton(BlockRule rule, IMinuteBarSource source)
    {
        var decision = rule.DecisionBar!.Value;
        var skeleton = _skeletons.GetOrAdd(
            decision,
            d => new Lazy<IMinuteBarSource>(() => DailyBacktest.SkeletonSource(_dailyBars!, _backtest.Risk.MarketSession, d))).Value;
        return new DaySetMinuteBarSource(skeleton, source.ListDates());
    }

    /// <summary>
    /// The fast engine's skeleton bars for the daily-base search (D5): every daily-bar day up to
    /// <paramref name="limitDate"/> (including the lookback stretch for previous-close lookup, never past the limit).
    /// </summary>
    private IMinuteBarSource DailySkeleton(BlockRule rule, DateOnly limitDate)
    {
        var decision = rule.DecisionBar!.Value;
        var skeleton = _skeletons.GetOrAdd(
            decision,
            d => new Lazy<IMinuteBarSource>(() => DailyBacktest.SkeletonSource(_dailyBars!, _backtest.Risk.MarketSession, d))).Value;
        return new DateLimitedMinuteBarSource(skeleton, limitDate);
    }

    /// <summary>
    /// Reference-only stress regimes (2020 crash, 2022 bear market) on the top ranked candidate over
    /// [<paramref name="from"/>, <paramref name="rankingEnd"/>] (docs/daily-base-search.md 2.2, D5).
    /// Never reads the held-back stretch and never changes the ranking, N or criteria.
    /// </summary>
    private async Task<IReadOnlyList<SearchRegimeResult>> MeasureRegimesAsync(
        SearchCandidate top,
        IReadOnlyList<SearchFold> folds,
        DateOnly from,
        DateOnly rankingEnd,
        CancellationToken cancellationToken)
    {
        var regimes = LongHistoryRules.SearchRegimes;
        var rule = (BlockRule)Genome.Of(top).CreateRule(_ruleSettings);
        var result = await DailyBacktest.RunOnAsync(
                DailySkeleton(rule, rankingEnd),
                _dailyBars!,
                _watchlist,
                _backtest with { From = from, To = rankingEnd },
                _settings.ScreenEntries ? EntryScreen.Wrap(rule) : rule,
                _adjustments,
                DailyBacktest.DefaultExtraTicks,
                _delistings,
                cancellationToken)
            .ConfigureAwait(false);
        var fold = folds.First(f => f.Number == top.Fold);
        var list = new List<SearchRegimeResult>(regimes.Count);
        foreach (var regime in regimes)
        {
            var days = result.Days.Where(d => d.Date >= regime.From && d.Date <= regime.To).ToList();
            if (days.Count == 0)
            {
                list.Add(new SearchRegimeResult(
                    regime.Key, regime.Name, regime.From, regime.To,
                    null, null, 0, "", 0m, 0m, 0m, null, null, 0, 0,
                    "자료 없음 (탐색·확인 기간에 그 날들이 없음)"));
                continue;
            }

            var before = result.Days.LastOrDefault(d => d.Date < regime.From);
            var start = before is null ? _backtest.InitialCash : before.LiquidationValue ?? before.EndEquity;
            var peak = start;
            DateOnly? peakDate = before?.Date;
            var drawdown = 0m;
            DateOnly? ddPeak = null;
            DateOnly? ddTrough = null;
            foreach (var day in days)
            {
                var value = day.LiquidationValue ?? day.EndEquity;
                if (value > peak)
                {
                    peak = value;
                    peakDate = day.Date;
                    continue;
                }

                var rate = peak == 0m ? 0m : (peak - value) / peak;
                if (rate > drawdown)
                {
                    drawdown = rate;
                    ddPeak = peakDate;
                    ddTrough = day.Date;
                }
            }

            var end = days[^1].LiquidationValue ?? days[^1].EndEquity;
            var total = start == 0m ? 0m : end / start - 1m;
            var annualized = total <= -1m
                ? -1m
                : (decimal)(Math.Pow((double)(1m + total), (double)HoldingPeriodSummary.TradingDaysPerYear / days.Count) - 1.0);
            var lastDay = result.Days[^1].Date;
            var coveredFrom = days[0].Date;
            var coveredTo = days[^1].Date;
            var intervals = result.HoldingIntervals.Count(i => i.BoughtOn <= regime.To && (i.SoldOn ?? lastDay) >= regime.From);
            var scope = coveredTo <= fold.SearchTo
                ? "찾는 기간"
                : coveredFrom >= fold.CheckFrom
                    ? "확인 기간"
                    : "찾는 기간·확인 기간 걸침";
            list.Add(new SearchRegimeResult(
                regime.Key,
                regime.Name,
                regime.From,
                regime.To,
                coveredFrom,
                coveredTo,
                days.Count,
                scope,
                Math.Round(total, 10),
                Math.Round(annualized, 10),
                Math.Round(drawdown, 10),
                ddPeak,
                ddTrough,
                intervals,
                days.Count(d => d.FillCount > 0),
                null));
        }

        return list.AsReadOnly();
    }

    private sealed record AddonSearchDraft(
        SearchCandidate BaseCandidate,
        DateOnly From,
        DateOnly To,
        int TradingDays,
        IReadOnlyList<SearchFold> Folds,
        DateOnly HoldoutFrom,
        DateOnly HoldoutTo,
        int HoldoutDays,
        int CandidatesTried,
        int EarlierTrials,
        int EarlierSearches,
        int BacktestsRun,
        IReadOnlyList<SearchCandidate> Ranked,
        IReadOnlyList<SearchCandidate> Excluded,
        PartResult? BaseCheck,
        DeflatedSharpeResult? CheckDiffDeflatedSharpe,
        IReadOnlyList<ExportCriterion> CheckCriteria,
        SearchCandidate? Picked,
        string? SkipReason);

    private static string AddonCacheKey(string baseKey, string addonKey) => $"addon|{baseKey}|{addonKey}";

    /// <summary>
    /// Runs the search and check parts of the D6 minute-addon stage (docs/daily-base-search.md 3.1–3.3):
    /// fixes the daily winning recipe <c>R</c> (<paramref name="baseCandidate"/>), evolves 1 minute entry block +
    /// <c>decisionMinute</c> on minute-bar days up to <see cref="SearchPlan.RankingEnd"/>, scores every candidate by
    /// <c>d = r(R+A) − r(R)</c> against <c>R</c> run on the same minute engine, and records <c>N₂</c> in the trial
    /// ledger under stage <see cref="TrialLedger.StageAddon"/>. Never reads the held-back stretch.
    /// </summary>
    private async Task<AddonSearchDraft> RunMinuteAddonSearchAsync(
        SearchCandidate baseCandidate,
        DateOnly dailyFrom,
        DateOnly periodEnd,
        SearchPlan dailyPlan,
        string? fingerprint,
        Action<SearchEvent>? progress,
        CancellationToken cancellationToken)
    {
        var allMinuteDates = _source!.ListDates();
        var rankingDates = allMinuteDates.Where(d => d >= dailyFrom && d <= dailyPlan.RankingEnd).ToList();
        var holdoutDates = allMinuteDates.Where(d => d >= dailyPlan.HoldoutFrom && d <= dailyPlan.HoldoutTo).ToList();
        if (rankingDates.Count == 0)
        {
            throw new InvalidOperationException(
                $"분봉 덧붙이기 단계(D6): 남겨 둔 기간 앞({Day(dailyFrom)}~{Day(dailyPlan.RankingEnd)})에 분봉 거래일이 없습니다.");
        }

        if (holdoutDates.Count < FoldPlan.MinHoldoutDays)
        {
            throw new InvalidOperationException(
                $"분봉 덧붙이기 단계(D6): 남겨 둔 기간({Day(dailyPlan.HoldoutFrom)}~{Day(dailyPlan.HoldoutTo)})의 분봉 거래일이 {holdoutDates.Count}일뿐입니다 (최소 {FoldPlan.MinHoldoutDays}일 필요).");
        }

        IReadOnlyList<SearchFold> addonFolds;
        try
        {
            addonFolds = FoldPlan.PlanFoldsByMonths(rankingDates, _settings.Folds, _settings.CheckShare);
        }
        catch (ArgumentException ex)
        {
            throw new InvalidOperationException("분봉 덧붙이기 단계(D6) 기간이 너무 짧습니다: " + ex.Message, ex);
        }

        var addonFrom = rankingDates[0];
        var addonTo = holdoutDates[^1];
        var addonTradingDays = rankingDates.Count + holdoutDates.Count;
        var baseSetting = baseCandidate.Blocks;
        if (baseSetting is null || baseSetting.Entry.Count >= BlockCatalog.MaxEntryBlocks)
        {
            var reason = $"일봉 1등이 이미 진입 블록 {BlockCatalog.MaxEntryBlocks}개(한도)를 쓰고 있어 분봉 블록을 덧붙일 수 없습니다";
            return new AddonSearchDraft(
                baseCandidate, addonFrom, addonTo, addonTradingDays, addonFolds,
                holdoutDates[0], holdoutDates[^1], holdoutDates.Count,
                0, 0, 0, 0, [], [], null, null,
                AddonCheckCriteria(null, null, reason), null, reason);
        }

        var space = new AddonSpace(baseSetting, _settings.AddonBlocks());
        var addonBacktests = 0;
        var addonTried = 0;
        var checkedCandidates = new List<SearchCandidate>();
        var baseCheckByFold = new Dictionary<int, PartResult>();

        foreach (var fold in addonFolds)
        {
            var searchSource = new DateLimitedMinuteBarSource(_source!, fold.SearchTo);
            progress?.Invoke(new SearchEvent(
                SearchEventKind.FoldSearchStarted, fold.Number, space.Name, 0,
                $"분봉 덧붙이기(D6) 접기 {fold.Number}/{addonFolds.Count}: 찾는 기간 {Day(fold.SearchFrom)} ~ {Day(fold.SearchTo)} ({fold.SearchDays}일)"));

            Lazy<Task<(PartResult Part, (DateOnly Date, decimal Return)[] Returns)>> searchBase = new(() =>
                EvaluateMinuteBaselineAsync(baseSetting, searchSource, fold.SearchFrom, fold.SearchTo, () => Interlocked.Increment(ref addonBacktests), cancellationToken));

            var evaluated = await SearchAddonSpaceAsync(
                    fold, addonFolds.Count, space, baseCandidate.Key, searchSource, searchBase,
                    () => Interlocked.Increment(ref addonBacktests), progress, cancellationToken)
                .ConfigureAwait(false);
            addonTried += evaluated.Count;

            var kept = new List<Scored>();
            foreach (var structure in evaluated.Values.GroupBy(s => s.Genome.Structure, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal))
            {
                var best = structure
                    .Where(AddonQualifies)
                    .OrderByDescending(s => s.Score)
                    .ThenByDescending(s => s.Result.TotalReturnRate)
                    .ThenBy(s => s.Genome.Key, StringComparer.Ordinal)
                    .Take(_settings.KeepPerType)
                    .ToList();
                kept.AddRange(best);
            }

            progress?.Invoke(new SearchEvent(
                SearchEventKind.FoldSearchFinished, fold.Number, space.Name, 0,
                $"분봉 덧붙이기(D6) 접기 {fold.Number}/{addonFolds.Count}: 찾기 끝. 기준선 R보다 나은 후보 {kept.Count}개를 확인합니다"));

            progress?.Invoke(new SearchEvent(
                SearchEventKind.FoldCheckStarted, fold.Number, space.Name, 0,
                $"분봉 덧붙이기(D6) 접기 {fold.Number}/{addonFolds.Count}: 확인 기간 {Day(fold.CheckFrom)} ~ {Day(fold.CheckTo)} ({fold.CheckDays}일)"));

            var checkSource = new DateLimitedMinuteBarSource(_source!, dailyPlan.RankingEnd);
            var checkMeter = CpuMeter.Start();
            var (baseCheckPart, baseCheckReturns) = await EvaluateMinuteBaselineAsync(
                    baseSetting, checkSource, fold.CheckFrom, fold.CheckTo, () => Interlocked.Increment(ref addonBacktests), cancellationToken)
                .ConfigureAwait(false);
            baseCheckByFold[fold.Number] = baseCheckPart;

            var checks = await EvaluateAddonAllAsync(
                    kept.Select(k => (AddonGenome)k.Genome).ToList(),
                    baseCandidate.Key,
                    new Lazy<Task<(PartResult Part, (DateOnly Date, decimal Return)[] Returns)>>(() => Task.FromResult((baseCheckPart, baseCheckReturns))),
                    checkSource,
                    fold.CheckFrom,
                    fold.CheckTo,
                    () => Interlocked.Increment(ref addonBacktests),
                    cancellationToken)
                .ConfigureAwait(false);
            _checkpoint?.Save();

            for (var i = 0; i < kept.Count; i++)
            {
                var check = checks[i];
                var excluded = Samples(check) < _settings.MinTrades
                    ? $"{check.HoldingIntervals} holding interval(s) on the check part, fewer than {_settings.MinTrades}"
                    : null;
                checkedCandidates.Add(kept[i].Genome.ToCandidate(fold.Number, kept[i].Result, check, excluded));
            }

            progress?.Invoke(new SearchEvent(
                SearchEventKind.FoldCheckFinished, fold.Number, space.Name, 0,
                $"분봉 덧붙이기(D6) 접기 {fold.Number}/{addonFolds.Count}: 확인 끝" + checkMeter.Stop().Describe(_settings.Threads)));
        }

        // Record N₂ in the trial ledger under stage="addon" (accumulated across any R on the same holdout, §3.3).
        var earlierTrials = 0;
        var earlierSearches = 0;
        if (_ledger is not null)
        {
            earlierTrials = _ledger.EarlierTrials(fingerprint!, dailyPlan.HoldoutFrom, dailyPlan.HoldoutTo, TrialLedger.StageAddon);
            earlierSearches = _ledger.EarlierSearches(fingerprint!, dailyPlan.HoldoutFrom, dailyPlan.HoldoutTo, TrialLedger.StageAddon);
            _ledger.RecordTrials(fingerprint!, dailyFrom, periodEnd, dailyPlan.HoldoutFrom, dailyPlan.HoldoutTo, addonTried, TrialLedger.StageAddon);
            _ledger.Save();
        }

        var unique = checkedCandidates
            .GroupBy(c => c.Key, StringComparer.Ordinal)
            .Select(g => g.OrderBy(c => c.Fold).First())
            .ToList();
        var ranked = unique
            .Where(c => c.Excluded is null)
            .OrderByDescending(c => Math.Round(c.Check!.DiffAverageDailyReturnRate ?? 0m, RankDecimals, MidpointRounding.AwayFromZero))
            .ThenByDescending(c => c.Check!.TotalReturnRate)
            .ThenBy(c => c.Check!.MaxDrawdownRate)
            .ThenBy(c => c.Fold)
            .ThenBy(c => c.Key, StringComparer.Ordinal)
            .ToList();
        var excludedList = unique.Where(c => c.Excluded is not null).OrderBy(c => c.Fold).ThenBy(c => c.Key, StringComparer.Ordinal).ToList();

        var addonTop = ranked.FirstOrDefault();
        var baseCheck = addonTop is not null
            ? baseCheckByFold[addonTop.Fold]
            : baseCheckByFold.GetValueOrDefault(addonFolds[0].Number);
        DeflatedSharpeResult? checkDiffDeflated = addonTop?.Check?.DiffShape is { } diffShape
            ? DeflateShape(diffShape, (long)addonTried + earlierTrials)
            : null;
        var checkCriteria = AddonCheckCriteria(addonTop?.Check, checkDiffDeflated, "순위에 든 분봉 덧붙이기 후보가 없습니다");
        var addonPicked = addonTop is not null && checkCriteria.All(c => c.Met == true) ? addonTop : null;

        return new AddonSearchDraft(
            baseCandidate,
            addonFrom,
            addonTo,
            addonTradingDays,
            addonFolds,
            holdoutDates[0],
            holdoutDates[^1],
            holdoutDates.Count,
            addonTried,
            earlierTrials,
            earlierSearches,
            addonBacktests,
            ranked,
            excludedList,
            baseCheck,
            checkDiffDeflated,
            checkCriteria,
            addonPicked,
            null);
    }

    /// <summary>
    /// Runs the shared-holdout comparison of <c>R</c> vs <c>R+A</c> on the minute engine (docs/daily-base-search.md 2.3,
    /// 3.2 item 3, 3.3) only when <c>R</c> passed its own holdout AND <c>R+A</c> cleared all check criteria.
    /// </summary>
    private async Task<MinuteAddonOutcome> FinalizeMinuteAddonAsync(
        AddonSearchDraft draft,
        SearchCandidate? dailyChosen,
        DateOnly dailyFrom,
        DateOnly periodEnd,
        SearchPlan dailyPlan,
        string? fingerprint,
        Action<SearchEvent>? progress,
        CancellationToken cancellationToken)
    {
        var criteria = new List<ExportCriterion>(draft.CheckCriteria);
        if (draft.SkipReason is not null)
        {
            criteria.AddRange(AddonHoldoutCriteria(null, null, null, draft.SkipReason));
            return new MinuteAddonOutcome(
                draft.BaseCandidate.Key, draft.From, draft.To, draft.TradingDays, draft.Folds,
                draft.HoldoutFrom, draft.HoldoutTo, draft.HoldoutDays,
                draft.CandidatesTried, draft.EarlierTrials, draft.EarlierSearches, draft.BacktestsRun,
                draft.Ranked, draft.Excluded, draft.BaseCheck, draft.CheckDiffDeflatedSharpe, null,
                null, null, null, null, 0, criteria, false, draft.SkipReason, null);
        }

        if (draft.Picked is null)
        {
            var reason = draft.Ranked.Count == 0
                ? "분봉 덧붙이기 확인 기간에서 순위에 든 후보가 없어 R만 씁니다 (남겨 둔 기간을 읽지 않음)"
                : "분봉 덧붙이기 1등이 확인 기간 기준을 못 넘어 R만 씁니다 (남겨 둔 기간을 읽지 않음)";
            criteria.AddRange(AddonHoldoutCriteria(null, null, null, reason));
            return new MinuteAddonOutcome(
                draft.BaseCandidate.Key, draft.From, draft.To, draft.TradingDays, draft.Folds,
                draft.HoldoutFrom, draft.HoldoutTo, draft.HoldoutDays,
                draft.CandidatesTried, draft.EarlierTrials, draft.EarlierSearches, draft.BacktestsRun,
                draft.Ranked, draft.Excluded, draft.BaseCheck, draft.CheckDiffDeflatedSharpe, null,
                null, null, null, null, 0, criteria, false, reason, null);
        }

        if (dailyChosen is null)
        {
            const string reason = "일봉 1등 R이 남겨 둔 기간 기준을 못 넘어 덧붙이기 남겨 둔 기간을 읽지 않았습니다";
            criteria.AddRange(AddonHoldoutCriteria(null, null, null, reason));
            return new MinuteAddonOutcome(
                draft.BaseCandidate.Key, draft.From, draft.To, draft.TradingDays, draft.Folds,
                draft.HoldoutFrom, draft.HoldoutTo, draft.HoldoutDays,
                draft.CandidatesTried, draft.EarlierTrials, draft.EarlierSearches, draft.BacktestsRun,
                draft.Ranked, draft.Excluded, draft.BaseCheck, draft.CheckDiffDeflatedSharpe, draft.Picked,
                null, null, null, null, 0, criteria, false, reason, null);
        }

        // Count K₂ before reading the held-back stretch (docs/daily-base-search.md 3.3).
        var reads = 1;
        if (_ledger is not null)
        {
            reads = _ledger.RecordHoldoutRead(
                fingerprint!, dailyFrom, periodEnd, dailyPlan.HoldoutFrom, dailyPlan.HoldoutTo, draft.Picked.Key, TrialLedger.StageAddon);
            _ledger.Save();
        }

        progress?.Invoke(new SearchEvent(
            SearchEventKind.HoldoutStarted, 0, "minute-addon", 0,
            $"분봉 덧붙이기(D6) 남겨 둔 기간 {Day(draft.HoldoutFrom)} ~ {Day(draft.HoldoutTo)} ({draft.HoldoutDays}일): R과 R+A를 분봉 엔진으로 한 번씩 돌립니다"));

        var addonBacktests = draft.BacktestsRun;
        var holdoutSource = new DateLimitedMinuteBarSource(_source!, periodEnd);
        var (baseHoldout, baseHoldoutReturns) = await EvaluateMinuteBaselineAsync(
                draft.BaseCandidate.Blocks!, holdoutSource, draft.HoldoutFrom, draft.HoldoutTo,
                () => Interlocked.Increment(ref addonBacktests), cancellationToken)
            .ConfigureAwait(false);

        var pickedBlocks = draft.Picked.Blocks!;
        var minuteEntry = pickedBlocks.Entry.First(e => BlockCatalog.TryGetEntry(e.Block, out _));
        BlockCatalog.TryGetEntry(minuteEntry.Block, out var minuteType);
        var addonGenome = new AddonGenome(
            draft.BaseCandidate.Blocks!,
            minuteType,
            minuteType.Numbers.Select(n => minuteEntry.Numbers[n.Name]).ToArray(),
            pickedBlocks.Holding!.Numbers[HoldingCatalog.DecisionMinute.Name]);
        var addonHoldout = (await EvaluateAddonAllAsync(
                [addonGenome],
                draft.BaseCandidate.Key,
                new Lazy<Task<(PartResult Part, (DateOnly Date, decimal Return)[] Returns)>>(() => Task.FromResult((baseHoldout, baseHoldoutReturns))),
                holdoutSource,
                draft.HoldoutFrom,
                draft.HoldoutTo,
                () => Interlocked.Increment(ref addonBacktests),
                cancellationToken)
            .ConfigureAwait(false))[0];
        _checkpoint?.Save();

        var holdoutDiffDeflated = DeflateShape(addonHoldout.DiffShape!, reads);
        var holdoutSelfDeflated = Deflate(addonHoldout, reads);
        var holdoutCriteria = AddonHoldoutCriteria(addonHoldout, holdoutDiffDeflated, holdoutSelfDeflated, "");
        criteria.AddRange(holdoutCriteria);
        var accepted = holdoutCriteria.All(c => c.Met == true);
        var decisionReason = accepted
            ? "확인 기간과 남겨 둔 기간 모두에서 분봉 덧붙이기 기준(차이 d > 0, 차이 deflated Sharpe >= 0.95, R+A 자체 기준)을 만족해 R+A를 레시피로 씁니다"
            : "남겨 둔 기간에서 분봉 덧붙이기 기준을 못 넘어 R만 레시피로 씁니다";

        progress?.Invoke(new SearchEvent(
            SearchEventKind.HoldoutFinished, 0, "minute-addon", 0,
            string.Create(
                CultureInfo.InvariantCulture,
                $"분봉 덧붙이기(D6) 남겨 둔 기간: R {baseHoldout.TotalReturnRate:P2} vs R+A {addonHoldout.TotalReturnRate:P2}, 차이 d 하루 평균 {addonHoldout.DiffAverageDailyReturnRate:P3}, 차이 DSR {holdoutDiffDeflated.Probability:0.0000} -> {(accepted ? "받음(R+A)" : "못 받음(R만)")}")));

        return new MinuteAddonOutcome(
            draft.BaseCandidate.Key,
            draft.From,
            draft.To,
            draft.TradingDays,
            draft.Folds,
            draft.HoldoutFrom,
            draft.HoldoutTo,
            draft.HoldoutDays,
            draft.CandidatesTried,
            draft.EarlierTrials,
            draft.EarlierSearches,
            addonBacktests,
            draft.Ranked,
            draft.Excluded,
            draft.BaseCheck,
            draft.CheckDiffDeflatedSharpe,
            draft.Picked,
            baseHoldout,
            addonHoldout,
            holdoutDiffDeflated,
            holdoutSelfDeflated,
            reads,
            criteria,
            accepted,
            decisionReason,
            accepted ? draft.Picked : null);
    }

    private async Task<Dictionary<string, Scored>> SearchAddonSpaceAsync(
        SearchFold fold,
        int foldCount,
        AddonSpace space,
        string baseKey,
        IMinuteBarSource searchSource,
        Lazy<Task<(PartResult Part, (DateOnly Date, decimal Return)[] Returns)>> searchBase,
        Action countBacktest,
        Action<SearchEvent>? progress,
        CancellationToken cancellationToken)
    {
        var random = new Random(unchecked(_settings.Seed * 733_129_357 + fold.Number * 12_979 + 31_337));
        var evaluated = new Dictionary<string, Scored>(StringComparer.Ordinal);
        var population = new List<Genome>(_settings.Population);
        while (population.Count < _settings.Population)
        {
            population.Add(space.Random(random));
        }

        List<Scored> scored = [];
        decimal? bestScore = null;
        var bestByStructure = new Dictionary<string, decimal>(StringComparer.Ordinal);
        var unchanged = 0;

        for (var generation = 1; generation <= _settings.Generations; generation++)
        {
            if (LimitReached())
            {
                if (!_limitReached)
                {
                    _limitReached = true;
                    progress?.Invoke(new SearchEvent(
                        SearchEventKind.TimeLimitReached, fold.Number, space.Name, generation - 1,
                        string.Create(
                            CultureInfo.InvariantCulture,
                            $"탐색 시간이 한도 {SearchReportWriter.Duration(_settings.TimeLimit!.Value)}에 닿아 분봉 덧붙이기 새 세대를 시작하지 않습니다 " +
                            $"(접기 {fold.Number}/{foldCount}, 세대 {generation - 1}/{_settings.Generations}까지)")));
                }

                break;
            }

            var started = _clock.GetTimestamp();
            var meter = CpuMeter.Start();
            var fresh = population.Where(g => !evaluated.ContainsKey(g.Key)).DistinctBy(g => g.Key).Cast<AddonGenome>().ToList();
            var results = await EvaluateAddonAllAsync(fresh, baseKey, searchBase, searchSource, fold.SearchFrom, fold.SearchTo, countBacktest, cancellationToken)
                .ConfigureAwait(false);
            var used = meter.Stop();

            var structureRose = false;
            for (var i = 0; i < fresh.Count; i++)
            {
                var item = new Scored(fresh[i], results[i], AddonScore(results[i]));
                evaluated[fresh[i].Key] = item;
                if (AddonQualifies(item) && (!bestByStructure.TryGetValue(item.Genome.Structure, out var was) || item.Score > was))
                {
                    bestByStructure[item.Genome.Structure] = item.Score;
                    structureRose = true;
                }
            }

            scored = population
                .Select(g => evaluated[g.Key])
                .OrderByDescending(s => s.Score)
                .ThenBy(s => s.Genome.Key, StringComparer.Ordinal)
                .ToList();
            CountSearchTime(_clock.GetElapsedTime(started));
            _checkpoint?.Save();

            var leader = scored[0];
            if (bestScore is { } before && leader.Score <= before && !structureRose)
            {
                unchanged++;
            }
            else
            {
                bestScore = leader.Score;
                unchanged = 0;
            }

            progress?.Invoke(new SearchEvent(
                SearchEventKind.GenerationDone, fold.Number, space.Name, generation,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"분봉 덧붙이기(D6) 접기 {fold.Number}/{foldCount} 세대 {generation}/{_settings.Generations}: " +
                    $"시도 {evaluated.Count}개, 찾는 기간 1등 차이 d {leader.Result.DiffAverageDailyReturnRate:P3} (합계 {leader.Result.TotalReturnRate:P2}, 보유 {leader.Result.HoldingIntervals}개) {leader.Genome.Structure}") +
                used.Describe(_settings.Threads)));

            if (generation == _settings.Generations)
            {
                break;
            }

            if (_settings.StallGenerations > 0 && unchanged >= _settings.StallGenerations)
            {
                progress?.Invoke(new SearchEvent(
                    SearchEventKind.StoppedEarly, fold.Number, space.Name, generation,
                    $"분봉 덧붙이기(D6) 접기 {fold.Number}/{foldCount}: 1등의 성적이 {_settings.StallGenerations}세대 동안 나아지지 않아 멈춥니다 (세대 {generation}/{_settings.Generations})"));
                break;
            }

            population = Breed(space, scored, random);
        }

        return evaluated;
    }

    private async Task<(PartResult Part, (DateOnly Date, decimal Return)[] Returns)> EvaluateMinuteBaselineAsync(
        BlockRuleSetting baseSetting,
        IMinuteBarSource source,
        DateOnly from,
        DateOnly to,
        Action countBacktest,
        CancellationToken cancellationToken)
    {
        var settings = _backtest with { From = from, To = to };
        var rule = BlockCatalog.Create(baseSetting, _ruleSettings);
        var strategy = _settings.ScreenEntries ? EntryScreen.Wrap(rule) : rule;
        var engine = new BacktestEngine(source, _watchlist, settings, _dailyBars, _adjustments, _delistings);
        var result = await engine.RunAsync(strategy, cancellationToken).ConfigureAwait(false);
        Interlocked.Increment(ref _backtestsRun);
        countBacktest();
        if (result.UsesSyntheticData)
        {
            Volatile.Write(ref _synthetic, true);
        }

        return (PartResult.OfLiquidation(result, from, to), PartResult.DailyLiquidationReturns(result));
    }

    private async Task<PartResult[]> EvaluateAddonAllAsync(
        IReadOnlyList<AddonGenome> genomes,
        string baseKey,
        Lazy<Task<(PartResult Part, (DateOnly Date, decimal Return)[] Returns)>> baseline,
        IMinuteBarSource source,
        DateOnly from,
        DateOnly to,
        Action countBacktest,
        CancellationToken cancellationToken)
    {
        var results = new PartResult[genomes.Count];
        var toRun = new List<int>();
        for (var i = 0; i < genomes.Count; i++)
        {
            var cacheKey = AddonCacheKey(baseKey, genomes[i].Key);
            if (_checkpoint is not null && _checkpoint.TryGet(from, to, cacheKey, out var saved, out var savedSynthetic))
            {
                results[i] = saved;
                Interlocked.Increment(ref _backtestsRun);
                Interlocked.Increment(ref _reused);
                countBacktest();
                if (savedSynthetic)
                {
                    Volatile.Write(ref _synthetic, true);
                }
            }
            else
            {
                toRun.Add(i);
            }
        }

        if (toRun.Count == 0)
        {
            return results;
        }

        var (_, baseReturns) = await baseline.Value.ConfigureAwait(false);
        var options = new ParallelOptions { MaxDegreeOfParallelism = _settings.Threads, CancellationToken = cancellationToken };
        try
        {
            await Parallel.ForEachAsync(toRun, options, async (i, ct) =>
            {
                var genome = genomes[i];
                var settings = _backtest with { From = from, To = to };
                var rule = genome.CreateRule(_ruleSettings);
                var strategy = _settings.ScreenEntries ? EntryScreen.Wrap(rule) : rule;
                var engine = new BacktestEngine(source, _watchlist, settings, _dailyBars, _adjustments, _delistings);
                var backtest = await engine.RunAsync(strategy, ct).ConfigureAwait(false);
                var part = PartResult.OfLiquidationWithDiff(backtest, baseReturns, from, to);
                results[i] = part;
                Interlocked.Increment(ref _backtestsRun);
                countBacktest();
                if (backtest.UsesSyntheticData)
                {
                    Volatile.Write(ref _synthetic, true);
                }

                _checkpoint?.Add(AddonCacheKey(baseKey, genome.Key), part, backtest.UsesSyntheticData);
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            _checkpoint?.Save();
            throw;
        }

        return results;
    }

    private bool AddonQualifies(Scored s) =>
        Samples(s.Result) >= _settings.MinTrades
        && s.Result.TotalReturnRate > 0m
        && (s.Result.DiffAverageDailyReturnRate ?? 0m) > 0m;

    private decimal AddonScore(PartResult result) =>
        Samples(result) >= _settings.MinTrades && result.TotalReturnRate > 0m
            ? result.DiffAverageDailyReturnRate ?? 0m
            : -1m - (decimal)Math.Max(0, _settings.MinTrades - Samples(result)) / _settings.MinTrades + Math.Min(result.TotalReturnRate, 0m) / 10m;

    private List<ExportCriterion> AddonCheckCriteria(PartResult? part, DeflatedSharpeResult? diffDeflated, string notLookedAt)
    {
        string Text(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);
        ExportCriterion Of(string name, string what, bool? met, string actual, string required) =>
            new($"addon-check-{name}", $"덧붙이기 확인 기간의 {what}", met, actual, required);

        if (part is null)
        {
            return
            [
                Of("diff-mean", "차이 d 하루 평균", null, notLookedAt, "> 0"),
                Of("diff-deflated-sharpe", "차이 d deflated Sharpe", null, notLookedAt, Text($">= {DeflatedSharpe.Threshold:0.00}")),
                Of("return", "R+A 세후 수익", null, notLookedAt, "> 0"),
                Of("holding-intervals", "R+A 보유 구간", null, notLookedAt, Text($">= {_settings.MinTrades}")),
                Of("held-days", "R+A 보유가 있던 날", null, notLookedAt, Text($">= {_settings.MinTradedDays}")),
                Of("held-symbols", "R+A 보유한 종목", null, notLookedAt, Text($">= {_settings.MinTradedSymbols}"))
            ];
        }

        var diffMean = part.DiffAverageDailyReturnRate ?? 0m;
        return
        [
            Of("diff-mean", "차이 d 하루 평균", diffMean > 0m, Text($"{diffMean:P3}"), "> 0"),
            Of("diff-deflated-sharpe", "차이 d deflated Sharpe", diffDeflated!.Passes, Text($"{diffDeflated.Probability:0.0000}"), Text($">= {DeflatedSharpe.Threshold:0.00}")),
            Of("return", "R+A 세후 수익", part.TotalReturnRate > 0m && part.AverageDailyReturnRate > 0m,
                Text($"total {part.TotalReturnRate:P2}, daily mean {part.AverageDailyReturnRate:P3}"), "> 0"),
            Of("holding-intervals", "R+A 보유 구간", part.HoldingIntervals >= _settings.MinTrades, Text($"{part.HoldingIntervals}"), Text($">= {_settings.MinTrades}")),
            Of("held-days", "R+A 보유가 있던 날", part.HeldDays >= _settings.MinTradedDays, Text($"{part.HeldDays}"), Text($">= {_settings.MinTradedDays}")),
            Of("held-symbols", "R+A 보유한 종목", part.HeldSymbols >= _settings.MinTradedSymbols, Text($"{part.HeldSymbols}"), Text($">= {_settings.MinTradedSymbols}"))
        ];
    }

    private List<ExportCriterion> AddonHoldoutCriteria(
        PartResult? part,
        DeflatedSharpeResult? diffDeflated,
        DeflatedSharpeResult? selfDeflated,
        string notLookedAt)
    {
        string Text(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);
        ExportCriterion Of(string name, string what, bool? met, string actual, string required) =>
            new($"addon-holdout-{name}", $"덧붙이기 남겨 둔 기간의 {what}", met, actual, required);

        if (part is null)
        {
            return
            [
                Of("diff-mean", "차이 d 하루 평균", null, notLookedAt, "> 0"),
                Of("diff-deflated-sharpe", "차이 d deflated Sharpe", null, notLookedAt, Text($">= {DeflatedSharpe.Threshold:0.00}")),
                Of("return", "R+A 세후 수익", null, notLookedAt, "> 0"),
                Of("holding-intervals", "R+A 보유 구간", null, notLookedAt, Text($">= {_settings.MinTrades}")),
                Of("held-days", "R+A 보유가 있던 날", null, notLookedAt, Text($">= {_settings.MinTradedDays}")),
                Of("held-symbols", "R+A 보유한 종목", null, notLookedAt, Text($">= {_settings.MinTradedSymbols}")),
                Of("deflated-sharpe", "R+A deflated Sharpe", null, notLookedAt, Text($">= {DeflatedSharpe.Threshold:0.00}"))
            ];
        }

        var diffMean = part.DiffAverageDailyReturnRate ?? 0m;
        return
        [
            Of("diff-mean", "차이 d 하루 평균", diffMean > 0m, Text($"{diffMean:P3}"), "> 0"),
            Of("diff-deflated-sharpe", "차이 d deflated Sharpe", diffDeflated!.Passes, Text($"{diffDeflated.Probability:0.0000}"), Text($">= {DeflatedSharpe.Threshold:0.00}")),
            Of("return", "R+A 세후 수익", part.TotalReturnRate > 0m && part.AverageDailyReturnRate > 0m,
                Text($"total {part.TotalReturnRate:P2}, daily mean {part.AverageDailyReturnRate:P3}"), "> 0"),
            Of("holding-intervals", "R+A 보유 구간", part.HoldingIntervals >= _settings.MinTrades, Text($"{part.HoldingIntervals}"), Text($">= {_settings.MinTrades}")),
            Of("held-days", "R+A 보유가 있던 날", part.HeldDays >= _settings.MinTradedDays, Text($"{part.HeldDays}"), Text($">= {_settings.MinTradedDays}")),
            Of("held-symbols", "R+A 보유한 종목", part.HeldSymbols >= _settings.MinTradedSymbols, Text($"{part.HeldSymbols}"), Text($">= {_settings.MinTradedSymbols}")),
            Of("deflated-sharpe", "R+A deflated Sharpe", selfDeflated!.Passes, Text($"{selfDeflated.Probability:0.0000}"), Text($">= {DeflatedSharpe.Threshold:0.00}"))
        ];
    }

    /// <summary>Whether the candidate's rule may make any signal on the stretch, from its entry bars counted once per entry.</summary>
    private bool MaySignal(Genome genome, IFlatScreen screen, IMinuteBarSource source, BacktestSettings settings)
    {
        var earliest = _entryCloses.GetOrAdd(
            (source, settings.From!.Value, settings.To!.Value, screen.EntryKey),
            _ => new Lazy<TimeOnly?>(() =>
            {
                // A screen of its own: the counting moves its figures over every day.
                var fresh = (IFlatScreen)EntryScreen.Wrap(genome.CreateRule(_ruleSettings));
                return EntrySignals.EarliestEntryClose(fresh, source, _watchlist, settings, CancellationToken.None, _adjustments);
            })).Value;
        return EntrySignals.MaySignal(earliest, screen.LatestEntryClose);
    }

    /// <summary>A rule that never makes a signal, for the backtest of a stretch without one.</summary>
    private sealed class NeverSignal : ITradingStrategy, IFlatScreen
    {
        public static readonly NeverSignal Instance = new();

        public string Name => "no-signal";

        public string EntryKey => Name;

        public TimeOnly? LatestEntryClose => null;

        public bool MayEnter(IReadOnlyList<MinuteBar> bars, decimal? previousClose) => false;

        public Task<TradeSignal?> EvaluateAsync(StrategyContext context, CancellationToken cancellationToken = default) =>
            Task.FromResult<TradeSignal?>(null);
    }

    private static string Day(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private sealed record Scored(Genome Genome, PartResult Result, decimal Score);

    /// <summary>
    /// The wall time and the process's CPU time of one batch of backtests, for the log line (issue #129): CPU time over
    /// wall time is how many cores the batch really kept busy. It is never part of a result.
    /// </summary>
    private readonly record struct CpuMeter(long StartedAt, TimeSpan CpuAtStart)
    {
        public static CpuMeter Start() => new(Stopwatch.GetTimestamp(), Environment.CpuUsage.TotalTime);

        public CpuUse Stop() => new(Stopwatch.GetElapsedTime(StartedAt), Environment.CpuUsage.TotalTime - CpuAtStart);
    }

    private readonly record struct CpuUse(TimeSpan Wall, TimeSpan Cpu)
    {
        /// <summary>
        /// <c> · 벽시계 12.3초, CPU 45.6초, 실효 코어 3.7/4</c>. A batch of well under a second (taken from a saved state)
        /// shows no core figure.
        /// </summary>
        public string Describe(int threads) => string.Create(
            CultureInfo.InvariantCulture,
            $" · 벽시계 {Wall.TotalSeconds:0.0}초, CPU {Cpu.TotalSeconds:0.0}초, 실효 코어 ") +
            (Wall.TotalSeconds < 0.5 ? "-" : string.Create(CultureInfo.InvariantCulture, $"{Cpu.TotalSeconds / Wall.TotalSeconds:0.0}")) +
            string.Create(CultureInfo.InvariantCulture, $"/{threads}");
    }
}
