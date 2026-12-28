using System.Globalization;
using Stonk.Core.Interfaces;
using Stonk.Core.Rules;
using Stonk.Core.Rules.Blocks;

namespace Stonk.Backtest.Search;

/// <summary>
/// Outcome of the minute-addon stage (docs/daily-base-search.md 3, D6): takes the daily-base search's winning recipe
/// <c>R</c>, searches at most one minute entry block <c>A</c> + <c>decisionMinute</c> on the minute-bar period using the
/// minute engine, scores every candidate by the daily return difference <c>d = r(R+A) − r(R)</c> against <c>R</c> run on
/// the same minute engine, and accepts <c>R+A</c> only when <c>d</c> clears deflated Sharpe ≥ 0.95 (using <c>N₂</c> on
/// check and <c>K₂</c> on holdout) and <c>R+A</c> itself passes all check and holdout criteria.
/// </summary>
public sealed record MinuteAddonOutcome(
    string BaseKey,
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
    SearchCandidate? Picked,
    PartResult? BaseHoldout,
    PartResult? AddonHoldout,
    DeflatedSharpeResult? HoldoutDiffDeflatedSharpe,
    DeflatedSharpeResult? HoldoutSelfDeflatedSharpe,
    int HoldoutReads,
    IReadOnlyList<ExportCriterion> Criteria,
    bool Accepted,
    string DecisionReason,
    SearchCandidate? Chosen);

/// <summary>
/// One candidate of the D6 minute-addon stage (docs/daily-base-search.md 3.1): keeps the base daily recipe <c>R</c>'s
/// daily entry blocks, holding style, targetPositions, positionWeightPercent, maxHoldDays/rebalance and multi-day exits
/// untouched, adds exactly one minute entry block <c>A</c> with its numbers, and sets <c>decisionMinute</c>.
/// </summary>
internal sealed class AddonGenome : Genome
{
    public AddonGenome(BlockRuleSetting baseSetting, EntryBlockType minuteBlock, decimal[] minuteNumbers, decimal decisionMinute)
    {
        BaseSetting = baseSetting ?? throw new ArgumentNullException(nameof(baseSetting));
        MinuteBlock = minuteBlock ?? throw new ArgumentNullException(nameof(minuteBlock));
        MinuteNumbers = minuteNumbers ?? throw new ArgumentNullException(nameof(minuteNumbers));
        DecisionMinute = decisionMinute;

        var entryDict = new SortedDictionary<string, decimal>(StringComparer.Ordinal);
        for (var i = 0; i < minuteBlock.Numbers.Count; i++)
        {
            entryDict[minuteBlock.Numbers[i].Name] = minuteNumbers[i];
        }

        var entries = baseSetting.Entry
            .Concat([new EntryBlockSetting(minuteBlock.Name, entryDict)])
            .OrderBy(e => e.Block, StringComparer.Ordinal)
            .ToList();

        var holdingNumbers = new SortedDictionary<string, decimal>(StringComparer.Ordinal);
        foreach (var (name, value) in baseSetting.Holding!.Numbers)
        {
            holdingNumbers[name] = value;
        }

        holdingNumbers[HoldingCatalog.DecisionMinute.Name] = decisionMinute;
        var holding = baseSetting.Holding with { Numbers = holdingNumbers };

        Setting = new BlockRuleSetting(entries, baseSetting.ExitNumbers, baseSetting.OptionalExits)
        {
            Holding = holding
        };
        Structure = minuteBlock.Name;
        Key = RuleSearch.KeyOf(Setting);
        IsValid = BlockCatalog.Check(Setting) is null;
    }

    public BlockRuleSetting BaseSetting { get; }

    public EntryBlockType MinuteBlock { get; }

    public decimal[] MinuteNumbers { get; }

    public decimal DecisionMinute { get; }

    public BlockRuleSetting Setting { get; }

    public override string Key { get; }

    /// <summary>Grouped by the added minute block so each minute block type gets its own check quota.</summary>
    public override string Structure { get; }

    public override bool IsValid { get; }

    public override ITradingStrategy CreateRule(RuleSettings settings) => BlockCatalog.Create(Setting, settings);

    public override SearchCandidate ToCandidate(int fold, PartResult search, PartResult? check, string? excluded) =>
        new(BlockCatalog.RuleType, RuleSearch.FlatNumbers(Setting), fold, search, check, excluded) { Blocks = Setting };
}

/// <summary>
/// Genetic search space for the D6 minute-addon stage (docs/daily-base-search.md 3.1): fixes the winning daily recipe
/// <c>R</c> and evolves 1 minute entry block (from <see cref="BlockCatalog.Entries"/>) + its numbers + <c>decisionMinute</c>.
/// </summary>
internal sealed class AddonSpace : SearchSpace
{
    public const double BlockSwitchChance = 0.25;

    private readonly BlockRuleSetting _baseSetting;
    private readonly IReadOnlyList<EntryBlockType> _minuteBlocks;
    private static readonly IReadOnlyList<RuleNumber> DecisionNumber = [HoldingCatalog.DecisionMinute];

    public AddonSpace(BlockRuleSetting baseSetting, IReadOnlyList<EntryBlockType> minuteBlocks)
    {
        ArgumentNullException.ThrowIfNull(baseSetting);
        ArgumentNullException.ThrowIfNull(minuteBlocks);
        if (baseSetting.Holding is not { IsMultiDay: true })
        {
            throw new ArgumentException("The base recipe for the minute-addon stage must be a multi-day holding combination.", nameof(baseSetting));
        }

        if (baseSetting.Entry.Count >= BlockCatalog.MaxEntryBlocks)
        {
            throw new ArgumentException(
                string.Create(CultureInfo.InvariantCulture, $"The base recipe already has {baseSetting.Entry.Count} entry blocks (max {BlockCatalog.MaxEntryBlocks})."),
                nameof(baseSetting));
        }

        if (minuteBlocks.Count == 0 || minuteBlocks.Any(b => b.IsDaily))
        {
            throw new ArgumentException("The minute-addon stage requires at least one minute entry block.", nameof(minuteBlocks));
        }

        _baseSetting = baseSetting;
        _minuteBlocks = minuteBlocks;
    }

    public override string Name => "minute-addon";

    public override Genome Random(Random random)
    {
        var block = _minuteBlocks[random.Next(_minuteBlocks.Count)];
        var numbers = DrawAll(block.Numbers, random);
        var decisionMinute = Draw(HoldingCatalog.DecisionMinute, random);
        return new AddonGenome(_baseSetting, block, numbers, decisionMinute);
    }

    public override Genome Child(Genome first, Genome second, Random random)
    {
        var a = (AddonGenome)first;
        var b = (AddonGenome)second;
        var chosen = random.Next(2) == 0 ? a : b;
        var other = ReferenceEquals(chosen, a) ? b : a;

        EntryBlockType block;
        decimal[] numbers;
        if (_minuteBlocks.Count > 1 && random.NextDouble() < BlockSwitchChance)
        {
            var alternatives = _minuteBlocks.Where(t => !ReferenceEquals(t, chosen.MinuteBlock)).ToList();
            block = alternatives[random.Next(alternatives.Count)];
            numbers = DrawAll(block.Numbers, random);
        }
        else
        {
            block = chosen.MinuteBlock;
            var secondNumbers = ReferenceEquals(other.MinuteBlock, block) ? other.MinuteNumbers : null;
            numbers = Mix(block.Numbers, chosen.MinuteNumbers, secondNumbers, random);
        }

        var decisionMinute = Mix(DecisionNumber, [a.DecisionMinute], [b.DecisionMinute], random)[0];
        return new AddonGenome(_baseSetting, block, numbers, decisionMinute);
    }
}
