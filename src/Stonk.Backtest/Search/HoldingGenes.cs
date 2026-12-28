using System.Globalization;
using Stonk.Core.Models;
using Stonk.Core.Rules;
using Stonk.Core.Rules.Blocks;

namespace Stonk.Backtest.Search;

/// <summary>
/// The holding genes of one candidate of the search with the holding dimension (docs/holding-period.md 8.1): the
/// holding style, its numbers and the multi-day exits. Every gene is always there; the style says which are expressed
/// in the combination (<see cref="Express"/>), so two candidates that differ only in genes their style does not use are
/// one candidate (the same key). When the style changes, the genes the old style did not express are drawn anew
/// (<see cref="SwitchStyle"/>): "바꾼 방식에 없는 칸은 버리고, 새 칸은 새로 뽑는다".
/// </summary>
/// <param name="Style">The holding style.</param>
/// <param name="Cadence">The rebalance cadence (expressed only by <see cref="HoldingStyle.Rebalance"/>).</param>
/// <param name="Numbers">One per <see cref="HoldingGene.NumberTypes"/>: <c>maxHoldDays</c>, <c>decisionMinute</c>, <c>targetPositions</c>, <c>positionWeightPercent</c>.</param>
/// <param name="WeightOn">Whether <c>positionWeightPercent</c> is given (else the server's <c>Risk:MaxPositionWeightPercent</c>, decision 18).</param>
/// <param name="Exits">One per <see cref="HoldingCatalog.MultiDayExitNumbers"/>: stop loss, trailing stop, exit rank, take profit.</param>
/// <param name="ExitsOn">Which of <paramref name="Exits"/> are on (all optional, 4.3).</param>
internal sealed record HoldingGene(
    HoldingStyle Style,
    RebalanceCadence Cadence,
    decimal[] Numbers,
    bool WeightOn,
    decimal[] Exits,
    bool[] ExitsOn)
{
    /// <summary>The holding numbers, in the order <see cref="Numbers"/> holds them.</summary>
    public static readonly IReadOnlyList<RuleNumber> NumberTypes =
        [HoldingCatalog.MaxHoldDays, HoldingCatalog.DecisionMinute, HoldingCatalog.TargetPositions, HoldingCatalog.PositionWeightPercent];

    /// <summary>The styles, in the order the first generation draws them from (evenly, 8.1).</summary>
    public static readonly IReadOnlyList<HoldingStyle> Styles = [HoldingStyle.SameDay, HoldingStyle.Days, HoldingStyle.Rebalance, HoldingStyle.Open];

    /// <summary>The multi-day styles for the daily-base search (docs/daily-base-search.md 2.1, D5): no same-day.</summary>
    public static readonly IReadOnlyList<HoldingStyle> MultiDayStyles = [HoldingStyle.Days, HoldingStyle.Rebalance, HoldingStyle.Open];

    private const int MaxHoldDaysIndex = 0;
    private const int DecisionMinuteIndex = 1;
    private const int TargetPositionsIndex = 2;
    private const int WeightIndex = 3;

    /// <summary>
    /// The combination these genes make with the entry blocks and the same-day exit genes. A same-day candidate of
    /// minute blocks only is format 2's combination (no holding): the same rule and key as in the search without the
    /// holding dimension. A same-day candidate with a daily block has a same-day holding with <c>decisionMinute</c>. A
    /// multi-day candidate has its style's numbers and the multi-day exits that are on, and no same-day exit.
    /// </summary>
    public BlockRuleSetting Express(
        IReadOnlyList<EntryBlockSetting> entries,
        bool hasDaily,
        IReadOnlyDictionary<string, decimal> sameDayExit,
        IReadOnlyList<string> sameDayOptional)
    {
        if (Style == HoldingStyle.SameDay)
        {
            var setting = new BlockRuleSetting(entries, sameDayExit, sameDayOptional);
            return hasDaily
                ? setting with
                {
                    Holding = new HoldingSetting(
                        HoldingStyle.SameDay,
                        new SortedDictionary<string, decimal>(StringComparer.Ordinal) { [HoldingCatalog.DecisionMinute.Name] = Numbers[DecisionMinuteIndex] })
                }
                : setting;
        }

        var numbers = new SortedDictionary<string, decimal>(StringComparer.Ordinal);
        if (Style == HoldingStyle.Days)
        {
            numbers[HoldingCatalog.MaxHoldDays.Name] = Numbers[MaxHoldDaysIndex];
        }

        numbers[HoldingCatalog.DecisionMinute.Name] = Numbers[DecisionMinuteIndex];
        numbers[HoldingCatalog.TargetPositions.Name] = Numbers[TargetPositionsIndex];
        if (WeightOn)
        {
            numbers[HoldingCatalog.PositionWeightPercent.Name] = Numbers[WeightIndex];
        }

        var exits = new SortedDictionary<string, decimal>(StringComparer.Ordinal);
        for (var i = 0; i < Exits.Length; i++)
        {
            if (ExitsOn[i])
            {
                exits[HoldingCatalog.MultiDayExitNumbers[i].Name] = Exits[i];
            }
        }

        return new BlockRuleSetting(entries, exits, [])
        {
            Holding = new HoldingSetting(Style, numbers, Style == HoldingStyle.Rebalance ? Cadence : null)
        };
    }

    /// <summary>
    /// The genes of a combination (for a candidate the search found: its run on the held-back stretch). Genes the
    /// combination does not express take their lowest values; they change neither its rule nor its key.
    /// </summary>
    public static HoldingGene Of(BlockRuleSetting setting)
    {
        var holding = setting.Holding;
        var numbers = NumberTypes.Select(n => holding is not null && holding.Numbers.TryGetValue(n.Name, out var v) ? v : n.Min).ToArray();
        var multiDay = holding is { IsMultiDay: true };
        var exits = HoldingCatalog.MultiDayExitNumbers.Select(n => multiDay && setting.ExitNumbers.TryGetValue(n.Name, out var v) ? v : n.Min).ToArray();
        var exitsOn = HoldingCatalog.MultiDayExitNumbers.Select(n => multiDay && setting.ExitNumbers.ContainsKey(n.Name)).ToArray();
        return new HoldingGene(
            holding?.Kind ?? HoldingStyle.SameDay,
            holding?.Rebalance ?? RebalanceCadence.Monthly,
            numbers,
            holding?.PositionWeightPercent is not null,
            exits,
            exitsOn);
    }

    /// <summary>Random genes of <paramref name="style"/>.</summary>
    public static HoldingGene Draw(HoldingStyle style, Random random, Func<RuleNumber, Random, decimal> draw) =>
        new(
            style,
            random.Next(2) == 0 ? RebalanceCadence.Monthly : RebalanceCadence.Weekly,
            NumberTypes.Select(n => draw(n, random)).ToArray(),
            random.Next(2) == 1,
            HoldingCatalog.MultiDayExitNumbers.Select(n => draw(n, random)).ToArray(),
            HoldingCatalog.MultiDayExitNumbers.Select(_ => random.Next(2) == 1).ToArray());

    /// <summary>
    /// The same genes with another style: what the old style expressed stays, what only the new one expresses is
    /// drawn anew (the multi-day numbers and exits when leaving same-day, <c>maxHoldDays</c> when coming to days, the
    /// cadence when coming to rebalance).
    /// </summary>
    public HoldingGene SwitchStyle(HoldingStyle style, Random random, Func<RuleNumber, Random, decimal> draw)
    {
        var numbers = (decimal[])Numbers.Clone();
        var exits = (decimal[])Exits.Clone();
        var exitsOn = (bool[])ExitsOn.Clone();
        var weightOn = WeightOn;
        var cadence = Cadence;
        var fromSameDay = Style == HoldingStyle.SameDay;
        if (fromSameDay && style != HoldingStyle.SameDay)
        {
            numbers[DecisionMinuteIndex] = draw(NumberTypes[DecisionMinuteIndex], random);
            numbers[TargetPositionsIndex] = draw(NumberTypes[TargetPositionsIndex], random);
            numbers[WeightIndex] = draw(NumberTypes[WeightIndex], random);
            weightOn = random.Next(2) == 1;
            for (var i = 0; i < exits.Length; i++)
            {
                exits[i] = draw(HoldingCatalog.MultiDayExitNumbers[i], random);
                exitsOn[i] = random.Next(2) == 1;
            }
        }

        if (style == HoldingStyle.Days && Style != HoldingStyle.Days)
        {
            numbers[MaxHoldDaysIndex] = draw(NumberTypes[MaxHoldDaysIndex], random);
        }

        if (style == HoldingStyle.Rebalance && Style != HoldingStyle.Rebalance)
        {
            cadence = random.Next(2) == 0 ? RebalanceCadence.Monthly : RebalanceCadence.Weekly;
        }

        return new HoldingGene(style, cadence, numbers, weightOn, exits, exitsOn);
    }
}

/// <summary>
/// The candidates planted in the first generation of the search with the holding dimension (docs/holding-period.md 8.1,
/// decisions 15 and 17): what the market alone makes. They are candidates like any other: counted in N, bred, ranked
/// and judged by the same conditions; with the same score they win over a combination of more blocks. The report
/// always shows their scores next to the top candidate. Staying in cash (<c>no-trade</c>) is the first of them; it is
/// not run (its liquidation value is the starting cash every day) and is what the recipe says when nothing passes.
/// </summary>
public static class SearchBaselines
{
    /// <summary>Staying in cash: no buy, a return of 0 every day.</summary>
    public const string Cash = "cash";

    /// <summary>Buying the watched range (feed rank <c>topN</c> or better) and never selling.</summary>
    public const string BuyAndHold = "buy-and-hold";

    /// <summary>The same range, set right again on the first trading day of each month.</summary>
    public const string MonthlyRebalance = "monthly-rebalance";

    /// <summary>The magic-formula recipe of docs/holding-period.md 9 (recipe-examples/holding/mf-monthly.json).</summary>
    public const string MagicFormula = "magic-formula";

    /// <summary>The decision minute of the planted candidates (09:30, as the example recipes).</summary>
    public const int DecisionMinute = 30;

    /// <summary>The planted combinations, by name, for a watched range of <paramref name="topN"/> feed ranks.</summary>
    public static IReadOnlyList<(string Name, BlockRuleSetting Setting)> Settings(int topN)
    {
        var range = Math.Clamp(topN, 5, 50);
        var positions = Math.Min(range, 30);
        static EntryBlockSetting Rank(int n) =>
            new(BlockCatalog.MfRank, new SortedDictionary<string, decimal>(StringComparer.Ordinal) { ["topN"] = n });
        static SortedDictionary<string, decimal> Numbers(params (string Name, decimal Value)[] values)
        {
            var numbers = new SortedDictionary<string, decimal>(StringComparer.Ordinal);
            foreach (var (name, value) in values)
            {
                numbers[name] = value;
            }

            return numbers;
        }

        return
        [
            (BuyAndHold, new BlockRuleSetting([Rank(range)], Numbers(), [])
            {
                Holding = new HoldingSetting(HoldingStyle.Open, Numbers(("decisionMinute", DecisionMinute), ("targetPositions", positions)))
            }),
            (MonthlyRebalance, new BlockRuleSetting([Rank(range)], Numbers(), [])
            {
                Holding = new HoldingSetting(HoldingStyle.Rebalance, Numbers(("decisionMinute", DecisionMinute), ("targetPositions", positions)), RebalanceCadence.Monthly)
            }),
            (MagicFormula, new BlockRuleSetting([Rank(20)], Numbers(("stopLossPercent", 30m), ("exitRank", 40m)), [])
            {
                Holding = new HoldingSetting(HoldingStyle.Rebalance, Numbers(("decisionMinute", DecisionMinute), ("targetPositions", 20m)), RebalanceCadence.Monthly)
            })
        ];
    }

    /// <summary>The Korean name of a baseline, for the report.</summary>
    public static string Korean(string name) => name switch
    {
        Cash => "현금으로 있기 (no-trade)",
        BuyAndHold => "사서 들고 있기",
        MonthlyRebalance => "달마다 다시 맞추기",
        MagicFormula => "마법공식 레시피 (9절)",
        _ => name
    };

    internal static string Describe(int topN) =>
        string.Join(";", Settings(topN).Select(s => s.Name + "=" + RuleSearch.KeyOf(s.Setting)))
        + string.Create(CultureInfo.InvariantCulture, $" topN={topN}");
}
