using System.Globalization;
using Stonk.Core.Interfaces;
using Stonk.Core.Models;
using Stonk.Core.Rules;
using Stonk.Core.Rules.Blocks;

namespace Stonk.Backtest.Search;

/// <summary>
/// One candidate of the search: a rule the backtest engine can run, named by a key that
/// is the same for the same rule, and by the entry structure it belongs to.
/// </summary>
internal abstract class Genome
{
    /// <summary>Equal for the same rule and numbers; the checkpoint and the ranking use it.</summary>
    public abstract string Key { get; }

    /// <summary>
    /// The entry structure: an old rule type's name, or the entry blocks' names joined by
    /// <c>&amp;</c> in name order. <c>--keep</c> and the early stop count per structure.
    /// </summary>
    public abstract string Structure { get; }

    public abstract bool IsValid { get; }

    public abstract ITradingStrategy CreateRule(RuleSettings settings);

    public abstract SearchCandidate ToCandidate(int fold, PartResult search, PartResult? check, string? excluded);

    /// <summary>The genome of a candidate the search found (for its run on the held-back stretch).</summary>
    public static Genome Of(SearchCandidate candidate)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        if (candidate.Blocks is { } blocks)
        {
            return BlockGenome.Of(blocks);
        }

        var type = RuleCatalog.TryGet(candidate.RuleType, out var found)
            ? found
            : throw new InvalidOperationException($"Unknown rule type {candidate.RuleType}.");
        return new TypeGenome(type, type.Numbers.Select(n => candidate.Numbers[n.Name]).ToArray());
    }
}

/// <summary>An old rule type and its numbers (format 1 of a recipe).</summary>
internal sealed class TypeGenome : Genome
{
    public TypeGenome(RuleType type, decimal[] values)
    {
        Type = type;
        Values = values;
        Key = RuleSearch.KeyOf(type.Name, Numbers());
        IsValid = type.Check(Numbers()) is null;
    }

    public RuleType Type { get; }

    public decimal[] Values { get; }

    public override string Key { get; }

    public override string Structure => Type.Name;

    public override bool IsValid { get; }

    public IReadOnlyDictionary<string, decimal> Numbers()
    {
        var numbers = new SortedDictionary<string, decimal>(StringComparer.Ordinal);
        for (var i = 0; i < Values.Length; i++)
        {
            numbers[Type.Numbers[i].Name] = Values[i];
        }

        return numbers;
    }

    public override ITradingStrategy CreateRule(RuleSettings settings) => Type.Create(Numbers(), settings);

    public override SearchCandidate ToCandidate(int fold, PartResult search, PartResult? check, string? excluded) =>
        new(Type.Name, Numbers(), fold, search, check, excluded);
}

/// <summary>
/// A block combination (docs/rule-blocks.md 2.1): entry blocks in name order, each with
/// its numbers, the three exit numbers, and which optional exits are on.
/// </summary>
internal sealed class BlockGenome : Genome
{
    /// <summary>The exit numbers in the order a genome holds them: as the old rule types list them.</summary>
    public static readonly IReadOnlyList<RuleNumber> ExitNumbers = [BlockCatalog.TakeProfit, BlockCatalog.StopLoss, BlockCatalog.ExitBy];

    /// <param name="holding">
    /// The holding genes of the search with the holding dimension (docs/holding-period.md 8.1), or <c>null</c> for the
    /// structure search without it: then the combination is format 2's, exactly as before.
    /// </param>
    public BlockGenome(IEnumerable<(EntryBlockType Type, decimal[] Values)> entries, decimal[] exit, bool[] optionalExits, HoldingGene? holding = null)
    {
        Entries = entries.OrderBy(e => e.Type.Name, StringComparer.Ordinal).ToList();
        Exit = exit;
        OptionalExits = optionalExits;
        Holding = holding;
        var entrySettings = Entries.Select(e => new EntryBlockSetting(e.Type.Name, NumbersOf(e.Type.Numbers, e.Values))).ToList();
        var sameDayOptional = BlockCatalog.OptionalExits.Where((_, i) => optionalExits[i]).Select(t => t.Name).ToList();
        Setting = holding is null
            ? new BlockRuleSetting(entrySettings, NumbersOf(ExitNumbers, exit), sameDayOptional)
            : holding.Express(entrySettings, Entries.Any(e => e.Type.IsDaily), NumbersOf(ExitNumbers, exit), sameDayOptional);
        Structure = RuleSearch.StructureOf(Setting);
        Key = RuleSearch.KeyOf(Setting);
        IsValid = BlockCatalog.Check(Setting) is null;
    }

    public IReadOnlyList<(EntryBlockType Type, decimal[] Values)> Entries { get; }

    /// <summary><c>takeProfitPercent</c>, <c>stopLossPercent</c>, <c>exitByMinute</c>.</summary>
    public decimal[] Exit { get; }

    /// <summary>One per <see cref="BlockCatalog.OptionalExits"/>, in its order.</summary>
    public bool[] OptionalExits { get; }

    public BlockRuleSetting Setting { get; }

    /// <summary>The holding genes, or <c>null</c> without the holding dimension.</summary>
    public HoldingGene? Holding { get; }

    public override string Key { get; }

    public override string Structure { get; }

    public override bool IsValid { get; }

    /// <param name="holdingSearch">
    /// True for a candidate of the search with the holding dimension: a format 2 combination (same-day, minute blocks)
    /// gets same-day holding genes, so it is the same candidate, key and rule either way.
    /// </param>
    public static BlockGenome Of(BlockRuleSetting setting, bool holdingSearch = false)
    {
        var entries = setting.Entry.Select(e =>
        {
            var type = BlockCatalog.TryGetAnyEntry(e.Block, out var found) ? found : throw new InvalidOperationException($"Unknown entry block {e.Block}.");
            return (type, type.Numbers.Select(n => e.Numbers[n.Name]).ToArray());
        }).ToList();
        if (setting.Holding is null && !holdingSearch)
        {
            return new BlockGenome(
                entries,
                ExitNumbers.Select(n => setting.ExitNumbers[n.Name]).ToArray(),
                BlockCatalog.OptionalExits.Select(t => setting.OptionalExits.Contains(t.Name, StringComparer.Ordinal)).ToArray());
        }

        // The genes a multi-day setting does not express (the same-day exit numbers) take their lowest values: they
        // change neither the rule nor the key.
        var multiDay = setting.Holding is { IsMultiDay: true };
        return new BlockGenome(
            entries,
            ExitNumbers.Select(n => multiDay ? n.Min : setting.ExitNumbers[n.Name]).ToArray(),
            BlockCatalog.OptionalExits.Select(t => setting.OptionalExits.Contains(t.Name, StringComparer.Ordinal)).ToArray(),
            HoldingGene.Of(setting));
    }

    public override ITradingStrategy CreateRule(RuleSettings settings) => BlockCatalog.Create(Setting, settings);

    public override SearchCandidate ToCandidate(int fold, PartResult search, PartResult? check, string? excluded) =>
        new(BlockCatalog.RuleType, RuleSearch.FlatNumbers(Setting), fold, search, check, excluded) { Blocks = Setting };

    private static SortedDictionary<string, decimal> NumbersOf(IReadOnlyList<RuleNumber> numbers, decimal[] values)
    {
        var result = new SortedDictionary<string, decimal>(StringComparer.Ordinal);
        for (var i = 0; i < values.Length; i++)
        {
            result[numbers[i].Name] = values[i];
        }

        return result;
    }
}

/// <summary>
/// What one population of the search may hold and how it makes candidates: random ones
/// for the first generation, and children of two parents after that.
/// </summary>
internal abstract class SearchSpace
{
    private const double MutationChance = 0.3;
    private const double MutationScale = 0.15;
    private const decimal DecimalStep = 0.1m;

    /// <summary>Names the population in progress lines and in the summary (a rule type, or <c>blocks</c>).</summary>
    public abstract string Name { get; }

    public abstract Genome Random(Random random);

    /// <summary>A child of <paramref name="a"/> and <paramref name="b"/>; it may be invalid, and the caller then draws again.</summary>
    public abstract Genome Child(Genome a, Genome b, Random random);

    /// <summary>Candidates planted at the head of every fold's first generation, by name (none by default).</summary>
    public virtual IReadOnlyList<(string Name, Genome Genome)> Seeds() => [];

    /// <summary>
    /// The numbers of a child: each taken from either parent where both have it (else from
    /// the first), then shaken with <see cref="MutationChance"/>. For two parents of one old
    /// rule type this draws exactly the random numbers the search drew before step 6.
    /// </summary>
    protected static decimal[] Mix(IReadOnlyList<RuleNumber> numbers, decimal[] first, decimal[]? second, Random random)
    {
        var values = new decimal[numbers.Count];
        for (var i = 0; i < values.Length; i++)
        {
            values[i] = second is null || random.Next(2) == 0 ? first[i] : second[i];
            if (random.NextDouble() < MutationChance)
            {
                values[i] = Mutate(numbers[i], values[i], random);
            }
        }

        return values;
    }

    /// <summary>
    /// A random value in the number's range. Whole numbers are drawn evenly; percentages
    /// evenly on a log scale, so 0.5% and 1% are as likely as 10% and 20%.
    /// </summary>
    protected static decimal Draw(RuleNumber number, Random random)
    {
        if (number.IsInteger)
        {
            return random.Next((int)number.Min, (int)number.Max + 1);
        }

        if (number.Min <= 0m)
        {
            // A range from 0 (a daily block's minReturnPercent) has no log scale: drawn evenly.
            return Snap(number, (double)number.Min + random.NextDouble() * (double)(number.Max - number.Min));
        }

        var low = Math.Log((double)number.Min);
        var high = Math.Log((double)number.Max);
        return Snap(number, Math.Exp(low + random.NextDouble() * (high - low)));
    }

    protected static decimal[] DrawAll(IReadOnlyList<RuleNumber> numbers, Random random) => numbers.Select(n => Draw(n, random)).ToArray();

    private static decimal Mutate(RuleNumber number, decimal value, Random random)
    {
        // A normal step (Box-Muller) of MutationScale of the range, on the same scale Draw uses.
        var gaussian = Math.Sqrt(-2.0 * Math.Log(1.0 - random.NextDouble())) * Math.Cos(2.0 * Math.PI * random.NextDouble());
        if (number.IsInteger || number.Min <= 0m)
        {
            var step = gaussian * MutationScale * (double)(number.Max - number.Min);
            return Snap(number, (double)value + step);
        }

        var low = Math.Log((double)number.Min);
        var high = Math.Log((double)number.Max);
        return Snap(number, Math.Exp(Math.Log((double)value) + gaussian * MutationScale * (high - low)));
    }

    /// <summary>Onto the number's grid (whole numbers, or steps of 0.1) and inside its range.</summary>
    private static decimal Snap(RuleNumber number, double value)
    {
        var step = number.IsInteger ? 1m : DecimalStep;
        var snapped = Math.Round((decimal)value / step, MidpointRounding.AwayFromZero) * step;
        return Math.Clamp(snapped, number.Min, number.Max);
    }
}

/// <summary>One old rule type: only its numbers change (the search before step 6, unchanged).</summary>
internal sealed class TypeSpace(RuleType type) : SearchSpace
{
    public override string Name => type.Name;

    public override Genome Random(Random random)
    {
        for (var attempt = 0; ; attempt++)
        {
            var genome = new TypeGenome(type, DrawAll(type.Numbers, random));
            if (genome.IsValid || attempt >= 1_000)
            {
                return genome.IsValid
                    ? genome
                    : throw new InvalidOperationException($"No valid numbers found for {type.Name}.");
            }
        }
    }

    public override Genome Child(Genome a, Genome b, Random random) =>
        new TypeGenome(type, Mix(type.Numbers, ((TypeGenome)a).Values, ((TypeGenome)b).Values, random));
}

/// <summary>
/// Block combinations (docs/rule-blocks.md 2.1 and 2.2): one to <c>maxEntryBlocks</c> of
/// the allowed entry blocks, the exit numbers and the optional exits. A child mixes its
/// parents' numbers, may switch an optional exit, and with <see cref="StructureChance"/>
/// changes its entry structure: one block swapped for one of another family, one added,
/// or one removed.
/// </summary>
internal sealed class BlockSpace : SearchSpace
{
    /// <summary>Chance a child's entry structure changes (swap, add or remove), a draft (docs/rule-blocks.md 2.2).</summary>
    public const double StructureChance = 0.2;

    /// <summary>Chance each optional exit of a child is switched on or off.</summary>
    public const double ExitSwitchChance = 0.1;

    /// <summary>Chance a child's holding style changes (docs/holding-period.md 8.1, 초안), with the holding dimension only.</summary>
    public const double StyleChance = 0.15;

    /// <summary>Chance each optional holding gene of a child (a multi-day exit, the weight limit) is switched on or off.</summary>
    public const double HoldingSwitchChance = 0.1;

    private readonly IReadOnlyList<EntryBlockType> _allowed;
    private readonly int _maxEntryBlocks;
    private readonly bool _holding;
    private readonly int _baselineTopN;
    private readonly IReadOnlyList<HoldingStyle> _styles;

    /// <param name="holding">
    /// The holding dimension (docs/holding-period.md 8.1): every candidate has holding genes, the first generation
    /// draws the style evenly and holds the planted baselines, and a child may change its style. Without it the
    /// space draws exactly the same random numbers as before.
    /// </param>
    /// <param name="baselineTopN">The feed ranks the planted baselines buy (<c>--top-n</c>).</param>
    /// <param name="dailyBase">
    /// The daily-base search (docs/daily-base-search.md D5): multi-day holding styles only (no same-day).
    /// </param>
    public BlockSpace(IReadOnlyList<EntryBlockType> allowed, int maxEntryBlocks, bool holding = false, int baselineTopN = 30, bool dailyBase = false)
    {
        if (allowed.Count == 0 || allowed.All(t => !t.StandsAlone))
        {
            throw new ArgumentException("The structure search needs at least one entry block that can be used alone.");
        }

        _allowed = allowed;
        _maxEntryBlocks = maxEntryBlocks;
        _holding = holding;
        _baselineTopN = baselineTopN;
        _styles = dailyBase ? HoldingGene.MultiDayStyles : HoldingGene.Styles;
    }

    /// <summary>
    /// The planted baselines (docs/holding-period.md 8.1), by name: first in every fold's first generation. Empty
    /// without the holding dimension.
    /// </summary>
    public override IReadOnlyList<(string Name, Genome Genome)> Seeds() =>
        _holding
            ? SearchBaselines.Settings(_baselineTopN).Select(s => (s.Name, (Genome)BlockGenome.Of(s.Setting))).ToList()
            : [];

    public override string Name => BlockCatalog.RuleType;

    public override Genome Random(Random random)
    {
        for (var attempt = 0; attempt < 1_000; attempt++)
        {
            var count = random.Next(1, _maxEntryBlocks + 1);
            var entries = new List<(EntryBlockType Type, decimal[] Values)>();
            for (var k = 0; k < count; k++)
            {
                var open = _allowed.Where(t => entries.All(e => e.Type.Family != t.Family)).ToList();
                if (open.Count == 0)
                {
                    break;
                }

                var type = open[random.Next(open.Count)];
                entries.Add((type, DrawAll(type.Numbers, random)));
            }

            var exit = DrawAll(BlockGenome.ExitNumbers, random);
            var optional = BlockCatalog.OptionalExits.Select(_ => random.Next(2) == 1).ToArray();
            var holding = _holding ? HoldingGene.Draw(_styles[random.Next(_styles.Count)], random, Draw) : null;
            var genome = new BlockGenome(entries, exit, optional, holding);
            if (Fits(genome))
            {
                return genome;
            }
        }

        throw new InvalidOperationException("No valid block combination found.");
    }

    public override Genome Child(Genome a, Genome b, Random random)
    {
        var first = (BlockGenome)a;
        var second = (BlockGenome)b;

        // The child takes one parent's structure (the same, when both have it); the other
        // parent gives numbers for the blocks they share. New structures come only from
        // the structure change below.
        if (first.Structure != second.Structure && random.Next(2) == 1)
        {
            (first, second) = (second, first);
        }

        var entries = new List<(EntryBlockType Type, decimal[] Values)>();
        foreach (var (type, values) in first.Entries)
        {
            var other = second.Entries.FirstOrDefault(e => e.Type == type).Values;
            entries.Add((type, Mix(type.Numbers, values, other, random)));
        }

        var exit = Mix(BlockGenome.ExitNumbers, first.Exit, second.Exit, random);
        var optional = new bool[first.OptionalExits.Length];
        for (var i = 0; i < optional.Length; i++)
        {
            optional[i] = random.Next(2) == 0 ? first.OptionalExits[i] : second.OptionalExits[i];
            if (random.NextDouble() < ExitSwitchChance)
            {
                optional[i] = !optional[i];
            }
        }

        if (random.NextDouble() < StructureChance)
        {
            ChangeStructure(entries, random);
        }

        var holding = _holding ? ChildHolding(first.Holding!, second.Holding!, _styles, random) : null;
        var child = new BlockGenome(entries, exit, optional, holding);
        return Fits(child) ? child : Invalid;
    }

    /// <summary>
    /// The holding genes of a child: the style of the parent whose structure it took, the numbers mixed and shaken as
    /// any other, optional genes switched with <see cref="HoldingSwitchChance"/>, and with <see cref="StyleChance"/>
    /// another style ("보유 방식 바꾸기", docs/holding-period.md 8.1).
    /// </summary>
    private static HoldingGene ChildHolding(HoldingGene first, HoldingGene second, IReadOnlyList<HoldingStyle> styles, Random random)
    {
        var cadence = random.Next(2) == 0 ? first.Cadence : second.Cadence;
        var numbers = Mix(HoldingGene.NumberTypes, first.Numbers, second.Numbers, random);
        var weightOn = random.Next(2) == 0 ? first.WeightOn : second.WeightOn;
        if (random.NextDouble() < HoldingSwitchChance)
        {
            weightOn = !weightOn;
        }

        var exits = Mix(HoldingCatalog.MultiDayExitNumbers, first.Exits, second.Exits, random);
        var exitsOn = new bool[first.ExitsOn.Length];
        for (var i = 0; i < exitsOn.Length; i++)
        {
            exitsOn[i] = random.Next(2) == 0 ? first.ExitsOn[i] : second.ExitsOn[i];
            if (random.NextDouble() < HoldingSwitchChance)
            {
                exitsOn[i] = !exitsOn[i];
            }
        }

        var gene = new HoldingGene(first.Style, cadence, numbers, weightOn, exits, exitsOn);
        if (random.NextDouble() < StyleChance)
        {
            var others = styles.Where(s => s != gene.Style).ToList();
            if (others.Count > 0)
            {
                gene = gene.SwitchStyle(others[random.Next(others.Count)], random, Draw);
            }
        }

        return gene;
    }

    /// <summary>Swaps, adds or removes one entry block, each equally likely among those that can be done.</summary>
    private void ChangeStructure(List<(EntryBlockType Type, decimal[] Values)> entries, Random random)
    {
        List<EntryBlockType> Open(int skip) =>
            _allowed.Where(t => entries.Where((_, i) => i != skip).All(e => e.Type.Family != t.Family) && (skip < 0 || t.Family != entries[skip].Type.Family)).ToList();

        var changes = new List<int> { 0 };
        if (entries.Count < _maxEntryBlocks)
        {
            changes.Add(1);
        }

        if (entries.Count >= 2)
        {
            changes.Add(2);
        }

        switch (changes[random.Next(changes.Count)])
        {
            case 0:
            {
                // Swap one block for one of another family, with new numbers.
                var index = random.Next(entries.Count);
                var open = Open(index);
                if (open.Count > 0)
                {
                    var type = open[random.Next(open.Count)];
                    entries[index] = (type, DrawAll(type.Numbers, random));
                }

                break;
            }

            case 1:
            {
                var open = Open(-1);
                if (open.Count > 0)
                {
                    var type = open[random.Next(open.Count)];
                    entries.Add((type, DrawAll(type.Numbers, random)));
                }

                break;
            }

            default:
                entries.RemoveAt(random.Next(entries.Count));
                break;
        }
    }

    private bool Fits(BlockGenome genome) =>
        genome.IsValid && genome.Entries.Count <= _maxEntryBlocks && genome.Entries.All(e => _allowed.Contains(e.Type));

    /// <summary>Stands for a child that does not fit; its key is never a real one.</summary>
    private static readonly Genome Invalid = new InvalidGenome();

    private sealed class InvalidGenome : Genome
    {
        public override string Key => "invalid";

        public override string Structure => "invalid";

        public override bool IsValid => false;

        public override ITradingStrategy CreateRule(RuleSettings settings) => throw new InvalidOperationException();

        public override SearchCandidate ToCandidate(int fold, PartResult search, PartResult? check, string? excluded) => throw new InvalidOperationException();
    }
}

/// <summary>Text of the block definitions, for the checkpoint's fingerprint ("블록 정의의 판").</summary>
internal static class BlockDefinitions
{
    /// <summary>Raised when what a block does changes without its names or ranges changing.</summary>
    public const int Version = 1;

    public static string Describe()
    {
        static string Numbers(IEnumerable<RuleNumber> numbers) =>
            string.Join(",", numbers.Select(n => string.Create(CultureInfo.InvariantCulture, $"{n.Name}:{n.Min}..{n.Max}{(n.IsInteger ? "i" : "")}")));

        return string.Create(CultureInfo.InvariantCulture, $"blocks v{Version} ") +
               string.Join(";", BlockCatalog.Entries.Select(t => $"{t.Name}/{t.Family}/{(t.StandsAlone ? "alone" : "narrows")}/{Numbers(t.Numbers)}")) +
               " | exit " + Numbers(BlockCatalog.ExitNumbers) +
               " | optional " + string.Join(",", BlockCatalog.OptionalExits.Select(t => t.Name));
    }

    /// <summary>Raised when what a daily block, a holding style or a multi-day exit does changes without its names or ranges changing.</summary>
    public const int HoldingVersion = 1;

    /// <summary>The daily blocks, the holding numbers and the multi-day exits (the holding dimension, docs/holding-period.md 8.1).</summary>
    public static string DescribeHolding()
    {
        static string Numbers(IEnumerable<RuleNumber> numbers) =>
            string.Join(",", numbers.Select(n => string.Create(CultureInfo.InvariantCulture, $"{n.Name}:{n.Min}..{n.Max}{(n.IsInteger ? "i" : "")}")));

        return string.Create(CultureInfo.InvariantCulture, $"holding v{HoldingVersion} ") +
               string.Join(";", BlockCatalog.DailyEntries.Select(t => $"{t.Name}/{t.Family}/{Numbers(t.Numbers)}")) +
               " | styles " + string.Join(",", HoldingGene.Styles.Select(HoldingCatalog.NameOf)) +
               " | numbers " + Numbers(HoldingGene.NumberTypes) +
               " | exits " + Numbers(HoldingCatalog.MultiDayExitNumbers) +
               string.Create(CultureInfo.InvariantCulture, $" | styleChance {BlockSpace.StyleChance} switchChance {BlockSpace.HoldingSwitchChance}");
    }

    /// <summary>Raised when the daily-base search's candidate space changes (docs/daily-base-search.md D5).</summary>
    public const int DailyBaseVersion = 1;

    /// <summary>Multi-day styles for the daily-base search (no same-day, daily blocks only).</summary>
    public static string DescribeDailyBase() =>
        string.Create(CultureInfo.InvariantCulture, $"daily-base v{DailyBaseVersion} styles ") +
        string.Join(",", HoldingGene.MultiDayStyles.Select(HoldingCatalog.NameOf));

    /// <summary>Raised when the D6 minute-addon candidate space changes (docs/daily-base-search.md 3.1, D6).</summary>
    public const int AddonVersion = 1;

    /// <summary>The minute entry blocks and decisionMinute range used by the D6 minute-addon stage.</summary>
    public static string DescribeAddon(IReadOnlyList<EntryBlockType> blocks) =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"minute-addon v{AddonVersion} blocks={string.Join(",", blocks.Select(b => b.Name))} " +
            $"decisionMinute={HoldingCatalog.DecisionMinute.Min}..{HoldingCatalog.DecisionMinute.Max} switchChance={AddonSpace.BlockSwitchChance}");
}
