using Stonk.Core.Interfaces;

namespace Stonk.Core.Rules.Blocks;

/// <summary>One entry block of a combination: the block's name and its numbers.</summary>
public sealed record EntryBlockSetting(string Block, IReadOnlyDictionary<string, decimal> Numbers);

/// <summary>
/// A block combination as a recipe would carry it (docs/rule-blocks.md 4.1): one to
/// <see cref="BlockCatalog.MaxEntryBlocks"/> entry blocks joined by AND, the three
/// exit numbers every combination has, and the optional exits that are on.
/// Names and numbers only; no code.
/// </summary>
/// <param name="Entry">The entry blocks, in the order they are written.</param>
/// <param name="ExitNumbers"><c>takeProfitPercent</c>, <c>stopLossPercent</c> and <c>exitByMinute</c>.</param>
/// <param name="OptionalExits">Names of the optional exit blocks that are on, in the order they are asked after the three.</param>
public sealed record BlockRuleSetting(
    IReadOnlyList<EntryBlockSetting> Entry,
    IReadOnlyDictionary<string, decimal> ExitNumbers,
    IReadOnlyList<string> OptionalExits);

/// <summary>An entry block type: its name, family, numbers and how to make it.</summary>
public sealed class EntryBlockType
{
    private readonly Func<IReadOnlyDictionary<string, decimal>, RuleSettings, EntryBlock> _create;
    private readonly Func<IReadOnlyDictionary<string, decimal>, int, string?> _checkWithExit;

    /// <param name="family">Blocks of one family cannot be combined with each other (e.g. a gap down and a gap up).</param>
    /// <param name="standsAlone">False for a block that only narrows others (a time window): a combination of only such blocks is refused.</param>
    /// <param name="checkWithExit">Why these numbers cannot go with this <c>exitByMinute</c>, or <c>null</c>.</param>
    public EntryBlockType(
        string name,
        string family,
        string description,
        IReadOnlyList<RuleNumber> numbers,
        Func<IReadOnlyDictionary<string, decimal>, RuleSettings, EntryBlock> create,
        bool standsAlone = true,
        Func<IReadOnlyDictionary<string, decimal>, int, string?>? checkWithExit = null)
    {
        Name = name;
        Family = family;
        Description = description;
        Numbers = numbers;
        StandsAlone = standsAlone;
        _create = create;
        _checkWithExit = checkWithExit ?? ((_, _) => null);
    }

    public string Name { get; }

    public string Family { get; }

    public string Description { get; }

    public IReadOnlyList<RuleNumber> Numbers { get; }

    public bool StandsAlone { get; }

    /// <summary>Why the numbers are not a valid setting of this block, or <c>null</c>.</summary>
    public string? Check(IReadOnlyDictionary<string, decimal> numbers) => BlockCatalog.CheckNumbers($"block {Name}", Numbers, numbers);

    /// <summary>Why the block's numbers cannot go with this latest holding time, or <c>null</c>.</summary>
    public string? CheckWithExit(IReadOnlyDictionary<string, decimal> numbers, int exitByMinute) => _checkWithExit(numbers, exitByMinute);

    internal EntryBlock Create(IReadOnlyDictionary<string, decimal> numbers, RuleSettings settings) => _create(numbers, settings);
}

/// <summary>An optional exit block type (no numbers; on or off).</summary>
public sealed class ExitBlockType(string name, string description, Func<RuleSettings, ExitBlock> create)
{
    public string Name { get; } = name;

    public string Description { get; } = description;

    internal ExitBlock Create(RuleSettings settings) => create(settings);
}

/// <summary>
/// The blocks this program knows and the rules for combining them
/// (docs/rule-blocks.md). A combination can only name these blocks and set their
/// numbers.
///
/// Steps 1 to 3 of the plan: the frame and the reference interpreter, the two old
/// rule types as blocks, the gap and VWAP blocks and the two optional exits, and
/// the RSI, volume surge and time window blocks. Nothing reads a combination from a
/// recipe yet (step 4).
/// </summary>
public static class BlockCatalog
{
    /// <summary>The rule type of a block combination, in a rule's name and in a recipe's <c>rule.type</c>.</summary>
    public const string RuleType = "blocks";

    public const string OpeningRangeBreakout = RuleCatalog.OpeningRangeBreakout;
    public const string OversoldRebound = RuleCatalog.OversoldRebound;
    public const string GapDown = "gap-down";
    public const string GapUp = "gap-up";
    public const string VwapBelow = "vwap-below";
    public const string VwapAbove = "vwap-above";
    public const string RsiRebound = "rsi-rebound";
    public const string VolumeSurge = "volume-surge";
    public const string TimeWindow = "time-window";

    /// <summary>The optional exits' names.</summary>
    public const string PreviousCloseTarget = "previous-close-target";
    public const string VwapTarget = "vwap-target";

    private const string GapFamily = "gap";
    private const string VwapFamily = "vwap";

    /// <summary>
    /// Most entry blocks a combination may have. The research search makes fewer
    /// (its own <c>maxEntryBlocks</c>, 2 by default); this is what a reader accepts.
    /// </summary>
    public const int MaxEntryBlocks = 3;

    public static readonly RuleNumber TakeProfit = new(
        "takeProfitPercent", 0.2m, 20m, false,
        "sell when the last close is this many percent above the average purchase price");

    public static readonly RuleNumber StopLoss = new(
        "stopLossPercent", 0.2m, 20m, false,
        "sell when the last close is this many percent below the average purchase price");

    public static readonly RuleNumber ExitBy = new(
        "exitByMinute", 10m, 375m, true,
        "minutes after the market open from which a holding is sold and nothing new is bought (375 = 15:15, the flatten time)");

    private static readonly RuleNumber GapPercent = new(
        "gapPercent", 0.5m, 10m, false,
        "gap between the previous close and the day's open, in percent of the previous close");

    private static readonly RuleNumber DistancePercent = new(
        "distancePercent", 0.3m, 5m, false,
        "distance of the last close from the day's VWAP so far, in percent of the VWAP");

    /// <summary>The three exit numbers every combination has, in the order they are asked.</summary>
    public static IReadOnlyList<RuleNumber> ExitNumbers { get; } = [ExitBy, TakeProfit, StopLoss];

    private static readonly IReadOnlyList<EntryBlockType> EntryTypes =
    [
        new EntryBlockType(
            OpeningRangeBreakout,
            OpeningRangeBreakout,
            "장 초반 고가 돌파: 장 시작부터 rangeMinutes분 동안의 고가를 그 뒤 처음으로 넘어 끝난 봉에서만 참.",
            [new RuleNumber("rangeMinutes", 5m, 120m, true, "length of the opening range in minutes from the market open")],
            (n, s) => new OpeningRangeBreakoutBlock((int)n["rangeMinutes"], s.MarketOpen),
            checkWithExit: (n, exitBy) => exitBy <= n["rangeMinutes"]
                ? "exitByMinute must be later than rangeMinutes (otherwise the rule can never buy)"
                : null),
        new EntryBlockType(
            OversoldRebound,
            OversoldRebound,
            "과하게 빠진 뒤의 반등: 그날의 고가에서 dropPercent% 넘게 빠진 뒤 그 바닥에서 reboundPercent% 올라 끝난 봉에서 참.",
            [
                new RuleNumber("dropPercent", 0.5m, 15m, false, "fall from the day's high so far to the low after it, in percent"),
                new RuleNumber("reboundPercent", 0.1m, 5m, false, "rise of the last close above that low, in percent")
            ],
            (n, _) => new OversoldReboundBlock(n["dropPercent"], n["reboundPercent"])),
        new EntryBlockType(
            GapDown,
            GapFamily,
            "갭 하락: 그날 시가가 전일 종가보다 gapPercent% 이상 낮게 시작했고, 방금 끝난 봉의 종가가 아직 전일 종가보다 낮을 때 참 (갭을 메우지 않음). 전일 종가를 모르면 거짓.",
            [GapPercent],
            (n, _) => new GapBlock(down: true, n["gapPercent"])),
        new EntryBlockType(
            GapUp,
            GapFamily,
            "갭 상승: 그날 시가가 전일 종가보다 gapPercent% 이상 높게 시작했고, 방금 끝난 봉의 종가가 아직 전일 종가보다 높을 때 참. 전일 종가를 모르면 거짓.",
            [GapPercent],
            (n, _) => new GapBlock(down: false, n["gapPercent"])),
        new EntryBlockType(
            VwapBelow,
            VwapFamily,
            "VWAP 아래: 방금 끝난 봉의 종가가 장 시작부터 그 봉까지의 VWAP보다 distancePercent% 이상 낮을 때 참. 거래량이 0이면 거짓.",
            [DistancePercent],
            (n, _) => new VwapDistanceBlock(below: true, n["distancePercent"])),
        new EntryBlockType(
            VwapAbove,
            VwapFamily,
            "VWAP 위: 방금 끝난 봉의 종가가 장 시작부터 그 봉까지의 VWAP보다 distancePercent% 이상 높을 때 참. 거래량이 0이면 거짓.",
            [DistancePercent],
            (n, _) => new VwapDistanceBlock(below: false, n["distancePercent"])),
        new EntryBlockType(
            RsiRebound,
            RsiRebound,
            "과매도 탈출 (RSI): 그날 종가들의 RSI(와일더 방식, period봉)가 바로 앞 봉에서 level 아래였다가 방금 끝난 봉에서 level 이상이 될 때만 참. 그날 봉이 period+2개 쌓이기 전에는 거짓.",
            [
                new RuleNumber("period", 5m, 30m, true, "number of bars of the RSI (Wilder's smoothing), counted within the day"),
                new RuleNumber("level", 15m, 45m, false, "RSI level the day's RSI must rise through, from under it on the bar before to at or above it")
            ],
            (n, _) => new RsiReboundBlock((int)n["period"], n["level"])),
        new EntryBlockType(
            VolumeSurge,
            VolumeSurge,
            "거래량 급증: 방금 끝난 봉의 거래량이 그 앞 lookbackMinutes봉의 평균 거래량의 surgeMultiple배 이상이고, 그 봉이 올랐을 때(종가 > 시가) 참. 앞 봉이 lookbackMinutes개 쌓이기 전이나 그 봉들의 거래량이 0이면 거짓.",
            [
                new RuleNumber("surgeMultiple", 2m, 20m, false, "how many times the average volume of the bars before the last bar must trade"),
                new RuleNumber("lookbackMinutes", 5m, 60m, true, "number of the day's bars right before the last bar that make the average volume")
            ],
            (n, _) => new VolumeSurgeBlock(n["surgeMultiple"], (int)n["lookbackMinutes"])),
        new EntryBlockType(
            TimeWindow,
            TimeWindow,
            "시간대: 방금 끝난 봉이 장 시작 뒤 startMinute분부터 startMinute + lengthMinutes분 전까지에 시작한 봉일 때 참. 다른 블록을 좁히기만 하므로 혼자 쓸 수 없다.",
            [
                new RuleNumber("startMinute", 0m, 360m, true, "minutes after the market open the window starts"),
                new RuleNumber("lengthMinutes", 15m, 240m, true, "length of the window in minutes")
            ],
            (n, s) => new TimeWindowBlock((int)n["startMinute"], (int)n["lengthMinutes"], s.MarketOpen),
            standsAlone: false,
            checkWithExit: (n, exitBy) => exitBy <= n["startMinute"] + 1
                ? "exitByMinute must be later than startMinute + 1 (the window's first bar must close before it, otherwise the rule can never buy)"
                : null)
    ];

    private static readonly IReadOnlyList<ExitBlockType> ExitTypes =
    [
        new ExitBlockType(
            PreviousCloseTarget,
            "전일 종가 목표: 종가가 전일 종가에 닿으면 판다 (전일 종가 이하에서 샀으면 그 이상, 위에서 샀으면 그 이하). 전일 종가를 모르면 쓰이지 않는다.",
            _ => new PreviousCloseTargetExit()),
        new ExitBlockType(
            VwapTarget,
            "VWAP 목표: 종가가 그날 VWAP에 닿으면 판다 (평균 매수가가 VWAP 이하면 그 이상, 위면 그 이하).",
            _ => new VwapTargetExit())
    ];

    public static IReadOnlyList<EntryBlockType> Entries => EntryTypes;

    public static IReadOnlyList<ExitBlockType> OptionalExits => ExitTypes;

    public static bool TryGetEntry(string name, out EntryBlockType type)
    {
        type = EntryTypes.FirstOrDefault(t => string.Equals(t.Name, name, StringComparison.Ordinal))!;
        return type is not null;
    }

    public static bool TryGetExit(string name, out ExitBlockType type)
    {
        type = ExitTypes.FirstOrDefault(t => string.Equals(t.Name, name, StringComparison.Ordinal))!;
        return type is not null;
    }

    /// <summary>
    /// Why the combination is not valid, or <c>null</c> when it is: one to
    /// <see cref="MaxEntryBlocks"/> known entry blocks with valid numbers, no two of
    /// one family, not only blocks that cannot stand alone, valid exit numbers that
    /// go with every block, and known optional exits named once each.
    /// </summary>
    public static string? Check(BlockRuleSetting setting)
    {
        ArgumentNullException.ThrowIfNull(setting);
        ArgumentNullException.ThrowIfNull(setting.Entry);
        ArgumentNullException.ThrowIfNull(setting.ExitNumbers);
        ArgumentNullException.ThrowIfNull(setting.OptionalExits);
        if (setting.Entry.Count == 0 || setting.Entry.Count > MaxEntryBlocks)
        {
            return $"a block combination needs 1 to {MaxEntryBlocks} entry blocks (got {setting.Entry.Count})";
        }

        var types = new List<EntryBlockType>();
        foreach (var entry in setting.Entry)
        {
            if (entry?.Block is null || entry.Numbers is null)
            {
                return "an entry block needs a name and numbers";
            }

            if (!TryGetEntry(entry.Block, out var type))
            {
                return $"unknown entry block {entry.Block}";
            }

            if (type.Check(entry.Numbers) is { } problem)
            {
                return problem;
            }

            if (types.FirstOrDefault(t => t.Family == type.Family) is { } same)
            {
                return $"entry blocks {same.Name} and {type.Name} are of one family and cannot be combined";
            }

            types.Add(type);
        }

        if (types.All(t => !t.StandsAlone))
        {
            return $"entry block(s) {string.Join(", ", types.Select(t => t.Name))} cannot be used alone";
        }

        if (CheckNumbers("the exit", ExitNumbers, setting.ExitNumbers) is { } exitProblem)
        {
            return exitProblem;
        }

        var exitBy = (int)setting.ExitNumbers[ExitBy.Name];
        for (var i = 0; i < types.Count; i++)
        {
            if (types[i].CheckWithExit(setting.Entry[i].Numbers, exitBy) is { } problem)
            {
                return problem;
            }
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in setting.OptionalExits)
        {
            if (name is null || !TryGetExit(name, out _))
            {
                return $"unknown exit block {name}";
            }

            if (!seen.Add(name))
            {
                return $"exit block {name} is named twice";
            }
        }

        return null;
    }

    /// <summary>The reference interpreter's rule for a combination that passed <see cref="Check"/>.</summary>
    public static ITradingStrategy Create(BlockRuleSetting setting, RuleSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (Check(setting) is { } problem)
        {
            throw new ArgumentException(problem, nameof(setting));
        }

        var entries = setting.Entry.Select(e =>
        {
            TryGetEntry(e.Block, out var type);
            return type.Create(e.Numbers, settings);
        }).ToList();
        var exits = setting.OptionalExits.Select(name =>
        {
            TryGetExit(name, out var type);
            return type.Create(settings);
        }).ToList();

        return new BlockRule(
            entries,
            setting.ExitNumbers[TakeProfit.Name],
            setting.ExitNumbers[StopLoss.Name],
            (int)setting.ExitNumbers[ExitBy.Name],
            exits,
            settings);
    }

    /// <summary>
    /// The combination that does what an old rule type does (docs/rule-blocks.md
    /// 1.5): its entry as one block of the same name, its exit numbers as the
    /// combination's exit. <c>null</c> for a type that has no entry (<c>no-trade</c>)
    /// or that is unknown.
    /// </summary>
    public static BlockRuleSetting? FromRuleType(string ruleType, IReadOnlyDictionary<string, decimal> numbers)
    {
        ArgumentNullException.ThrowIfNull(numbers);
        if (!TryGetEntry(ruleType, out var type))
        {
            return null;
        }

        var entryNumbers = numbers.Where(n => type.Numbers.Any(t => t.Name == n.Key)).ToDictionary(n => n.Key, n => n.Value);
        var exitNumbers = numbers.Where(n => ExitNumbers.Any(t => t.Name == n.Key)).ToDictionary(n => n.Key, n => n.Value);
        return new BlockRuleSetting([new EntryBlockSetting(ruleType, entryNumbers)], exitNumbers, []);
    }

    internal static string? CheckNumbers(string what, IReadOnlyList<RuleNumber> allowed, IReadOnlyDictionary<string, decimal> numbers)
    {
        var unknown = numbers.Keys.Where(k => allowed.All(n => n.Name != k)).Order(StringComparer.Ordinal).ToList();
        if (unknown.Count > 0)
        {
            return $"{what} has no number(s) {string.Join(", ", unknown)}";
        }

        var missing = allowed.Where(n => !numbers.ContainsKey(n.Name)).Select(n => n.Name).ToList();
        if (missing.Count > 0)
        {
            return $"{what} needs the number(s) {string.Join(", ", missing)}";
        }

        foreach (var number in allowed)
        {
            if (number.Check(numbers[number.Name]) is { } problem)
            {
                return problem;
            }
        }

        return null;
    }
}
