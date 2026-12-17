using System.Globalization;
using Stonk.Core.Interfaces;
using Stonk.Core.Models;

namespace Stonk.Core.Rules;

/// <summary>One number a rule type takes, with the range a recipe may set it to.</summary>
/// <param name="Name">The name in a recipe (camelCase).</param>
/// <param name="Min">Smallest allowed value (inclusive).</param>
/// <param name="Max">Largest allowed value (inclusive).</param>
/// <param name="IsInteger">True when only whole numbers are allowed.</param>
/// <param name="Meaning">What the number does, for the docs and the error messages.</param>
public sealed record RuleNumber(string Name, decimal Min, decimal Max, bool IsInteger, string Meaning)
{
    /// <summary>Why <paramref name="value"/> is not allowed, or <c>null</c> when it is.</summary>
    public string? Check(decimal value)
    {
        if (IsInteger && value != decimal.Truncate(value))
        {
            return $"{Name} must be a whole number (got {value.ToString(CultureInfo.InvariantCulture)})";
        }

        if (value < Min || value > Max)
        {
            return $"{Name} must be between {Min.ToString(CultureInfo.InvariantCulture)} and {Max.ToString(CultureInfo.InvariantCulture)} " +
                   $"(got {value.ToString(CultureInfo.InvariantCulture)})";
        }

        return null;
    }
}

/// <summary>
/// What a rule gets from the server's own settings, never from a recipe: how much
/// one buy may spend and when the market opens. The live worker and the backtest
/// both build it from <see cref="RiskConfig"/>.
/// </summary>
/// <param name="BudgetPerBuy">
/// Most money one buy may spend: <c>Risk:MaxSingleOrderAmount</c>, the single-order
/// cap RiskGuard enforces. The rule also never asks for more than the orderable cash.
/// </param>
/// <param name="MarketOpen">Market time the session opens (<c>Risk:MarketSession:MarketOpenTime</c>).</param>
/// <param name="RecipeId">The recipe the rule was made from, written into every signal's reason; null outside a recipe.</param>
public sealed record RuleSettings(decimal BudgetPerBuy, TimeOnly MarketOpen, string? RecipeId = null)
{
    /// <summary>A rule's name: its type, and the recipe it came from when there is one.</summary>
    public string NameFor(string ruleType) => RecipeId is null ? ruleType : $"recipe {RecipeId} ({ruleType})";

    public static RuleSettings FromRisk(RiskConfig risk, string? recipeId = null)
    {
        ArgumentNullException.ThrowIfNull(risk);
        return new RuleSettings(risk.MaxSingleOrderAmount, risk.MarketSession.MarketOpenTime, recipeId);
    }
}

/// <summary>A rule type: a name, the numbers it takes, and how to make the rule from them.</summary>
public sealed class RuleType
{
    private readonly Func<IReadOnlyDictionary<string, decimal>, RuleSettings, ITradingStrategy> _create;
    private readonly Func<IReadOnlyDictionary<string, decimal>, string?> _crossCheck;

    public RuleType(
        string name,
        string description,
        IReadOnlyList<RuleNumber> numbers,
        Func<IReadOnlyDictionary<string, decimal>, RuleSettings, ITradingStrategy> create,
        Func<IReadOnlyDictionary<string, decimal>, string?>? crossCheck = null)
    {
        Name = name;
        Description = description;
        Numbers = numbers;
        _create = create;
        _crossCheck = crossCheck ?? (_ => null);
    }

    public string Name { get; }

    public string Description { get; }

    public IReadOnlyList<RuleNumber> Numbers { get; }

    /// <summary>
    /// Why these numbers are not a valid setting of this type, or <c>null</c> when
    /// they are: every number present, none unknown, each in its range.
    /// </summary>
    public string? Check(IReadOnlyDictionary<string, decimal> numbers)
    {
        ArgumentNullException.ThrowIfNull(numbers);
        var unknown = numbers.Keys.Where(k => Numbers.All(n => n.Name != k)).Order(StringComparer.Ordinal).ToList();
        if (unknown.Count > 0)
        {
            return $"rule type {Name} has no number(s) {string.Join(", ", unknown)}";
        }

        var missing = Numbers.Where(n => !numbers.ContainsKey(n.Name)).Select(n => n.Name).ToList();
        if (missing.Count > 0)
        {
            return $"rule type {Name} needs the number(s) {string.Join(", ", missing)}";
        }

        foreach (var number in Numbers)
        {
            if (number.Check(numbers[number.Name]) is { } problem)
            {
                return problem;
            }
        }

        return _crossCheck(numbers);
    }

    /// <summary>The rule, for numbers that passed <see cref="Check"/>.</summary>
    public ITradingStrategy Create(IReadOnlyDictionary<string, decimal> numbers, RuleSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (Check(numbers) is { } problem)
        {
            throw new ArgumentException(problem, nameof(numbers));
        }

        return _create(numbers, settings);
    }
}

/// <summary>
/// The rule types this program knows. A recipe can only pick one of these and set
/// its numbers; it carries no code. The live worker and the backtest use the same
/// classes (docs/recipes.md).
/// </summary>
public static class RuleCatalog
{
    public const string OpeningRangeBreakout = "opening-range-breakout";
    public const string OversoldRebound = "oversold-rebound";
    public const string NoTrade = "no-trade";

    private static readonly RuleNumber TakeProfit = new(
        "takeProfitPercent", 0.2m, 20m, false,
        "sell when the last close is this many percent above the average purchase price");

    private static readonly RuleNumber StopLoss = new(
        "stopLossPercent", 0.2m, 20m, false,
        "sell when the last close is this many percent below the average purchase price");

    private static readonly RuleNumber ExitBy = new(
        "exitByMinute", 10m, 375m, true,
        "minutes after the market open from which a holding is sold and nothing new is bought (375 = 15:15, the flatten time)");

    private static readonly IReadOnlyList<RuleType> Types =
    [
        new RuleType(
            OpeningRangeBreakout,
            "장 초반 고가 돌파: 장 시작부터 rangeMinutes분 동안의 고가를 그 뒤 처음으로 넘어 끝난 봉에서 산다.",
            [
                new RuleNumber("rangeMinutes", 5m, 120m, true, "length of the opening range in minutes from the market open"),
                TakeProfit,
                StopLoss,
                ExitBy
            ],
            (n, s) => new OpeningRangeBreakoutRule(
                (int)n["rangeMinutes"], n["takeProfitPercent"], n["stopLossPercent"], (int)n["exitByMinute"], s),
            n => n["exitByMinute"] <= n["rangeMinutes"]
                ? "exitByMinute must be later than rangeMinutes (otherwise the rule can never buy)"
                : null),
        new RuleType(
            OversoldRebound,
            "과하게 빠진 뒤의 반등: 그날의 고가에서 dropPercent% 넘게 빠진 뒤 그 바닥에서 reboundPercent% 올라 끝난 첫 봉에서 산다.",
            [
                new RuleNumber("dropPercent", 0.5m, 15m, false, "fall from the day's high so far to the low after it, in percent"),
                new RuleNumber("reboundPercent", 0.1m, 5m, false, "rise of the last close above that low, in percent"),
                TakeProfit,
                StopLoss,
                ExitBy
            ],
            (n, s) => new OversoldReboundRule(
                n["dropPercent"], n["reboundPercent"], n["takeProfitPercent"], n["stopLossPercent"], (int)n["exitByMinute"], s)),
        new RuleType(
            NoTrade,
            "매매하지 않음: 탐색이 아무것도 하지 않는 것보다 나은 규칙을 찾지 못했을 때 내는 레시피. 숫자가 없다.",
            [],
            (_, s) => new NoTradeRule(s))
    ];

    public static IReadOnlyList<RuleType> All => Types;

    public static bool TryGet(string name, out RuleType type)
    {
        type = Types.FirstOrDefault(t => string.Equals(t.Name, name, StringComparison.Ordinal))!;
        return type is not null;
    }
}
