using System.Globalization;
using Stonk.Backtest.Baselines;
using Stonk.Core.Interfaces;

namespace Stonk.Backtest;

/// <summary>A rule the command line can run, by name.</summary>
/// <param name="IsFrameworkCheck">True for baselines that exist to check the backtest and are not trading rules.</param>
public sealed record StrategyRegistration(
    string Name,
    string Description,
    bool IsFrameworkCheck,
    Func<IReadOnlyDictionary<string, string>, ITradingStrategy> Create);

/// <summary>
/// The rules the backtest command line knows. A real rule is one class used by
/// both the live worker and this registry; the two baselines here are not rules.
/// </summary>
public sealed class StrategyRegistry
{
    private readonly Dictionary<string, StrategyRegistration> _registrations = new(StringComparer.Ordinal);

    public IReadOnlyCollection<StrategyRegistration> All =>
        _registrations.Values.OrderBy(r => r.Name, StringComparer.Ordinal).ToList().AsReadOnly();

    /// <summary>A registry holding only the two framework-check baselines.</summary>
    public static StrategyRegistry CreateDefault()
    {
        var registry = new StrategyRegistry();
        registry.Register(new StrategyRegistration(
            FrameworkCheckDoNothingStrategy.RegistryName,
            "틀 시험용 기준 (매매 규칙 아님): 아무것도 하지 않는다. 수익 0, 비용 0이 나와야 한다.",
            IsFrameworkCheck: true,
            _ => new FrameworkCheckDoNothingStrategy()));
        registry.Register(new StrategyRegistration(
            FrameworkCheckOpenToCloseStrategy.RegistryName,
            "틀 시험용 기준 (매매 규칙 아님): 감시 종목마다 그날 첫 기회에 사서 장 끝 무렵에 판다. " +
            "--param budget=<종목당 원> 필수, --param exit-from=HH:mm 선택(기본 15:00).",
            IsFrameworkCheck: true,
            parameters =>
            {
                if (!parameters.TryGetValue("budget", out var budgetText)
                    || !decimal.TryParse(budgetText, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var budget)
                    || budget <= 0m)
                {
                    throw new ArgumentException(
                        $"{FrameworkCheckOpenToCloseStrategy.RegistryName} needs --param budget=<won per symbol>.");
                }

                TimeOnly? exitFrom = null;
                if (parameters.TryGetValue("exit-from", out var exitText))
                {
                    if (!TimeOnly.TryParseExact(exitText, "HH\\:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
                    {
                        throw new ArgumentException("--param exit-from must be HH:mm.");
                    }

                    exitFrom = parsed;
                }

                return new FrameworkCheckOpenToCloseStrategy(budget, exitFrom);
            }));
        return registry;
    }

    public void Register(StrategyRegistration registration)
    {
        ArgumentNullException.ThrowIfNull(registration);
        if (!_registrations.TryAdd(registration.Name, registration))
        {
            throw new ArgumentException($"A strategy named '{registration.Name}' is already registered.");
        }
    }

    public bool TryGet(string name, out StrategyRegistration registration) =>
        _registrations.TryGetValue(name, out registration!);
}
