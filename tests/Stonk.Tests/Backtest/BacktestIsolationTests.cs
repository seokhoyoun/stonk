using Stonk.Backtest;
using Stonk.Backtest.Baselines;
using Stonk.Core.Interfaces;
using Stonk.Core.Models;
using Stonk.Core.Risk;

namespace Stonk.Tests.Backtest;

/// <summary>What the backtest project is allowed to depend on, and what its baselines are called.</summary>
public sealed class BacktestIsolationTests
{
    [Fact]
    public void TheBacktestAssembly_HasNoBrokerOrNetworkDependency()
    {
        var references = typeof(BacktestEngine).Assembly
            .GetReferencedAssemblies()
            .Select(a => a.Name!)
            .ToList();

        Assert.Contains("Stonk.Core", references);
        Assert.DoesNotContain(references, r => r.StartsWith("Stonk.Broker", StringComparison.Ordinal));
        Assert.DoesNotContain("Stonk.Worker", references);
        Assert.DoesNotContain(references, r => r.StartsWith("System.Net", StringComparison.Ordinal));
    }

    [Fact]
    public void TheBacktest_UsesTheSameRiskGuardAndStrategyTypesAsTheWorker()
    {
        // One RiskGuard class and one strategy interface, both in Stonk.Core.
        Assert.Equal("Stonk.Core", typeof(RiskGuard).Assembly.GetName().Name);
        Assert.Equal("Stonk.Core", typeof(ITradingStrategy).Assembly.GetName().Name);
        Assert.Equal("Stonk.Core", typeof(StrategyContext).Assembly.GetName().Name);
        Assert.True(typeof(ITradingStrategy).IsAssignableFrom(typeof(Stonk.Worker.Strategies.NoOpIntradayStrategy)));
        Assert.True(typeof(ITradingStrategy).IsAssignableFrom(typeof(FrameworkCheckDoNothingStrategy)));
    }

    [Fact]
    public void BaselineStrategies_AreNamedAsFrameworkChecks()
    {
        var strategies = typeof(BacktestEngine).Assembly.GetTypes()
            .Where(t => typeof(ITradingStrategy).IsAssignableFrom(t) && !t.IsAbstract)
            .ToList();

        // The search's entry screen is not a rule of its own: it wraps a Stonk.Core rule and
        // leaves every signal to it (RuleSearchTests.TheEntryScreen_ChangesNoBacktest_AndNoRanking).
        var screens = strategies.Where(t => t.DeclaringType == typeof(Stonk.Backtest.Search.EntryScreen)).ToList();
        Assert.Single(screens);
        strategies = strategies.Except(screens).ToList();

        // Nor is the search's fast block interpreter: every signal it hands over is made by the
        // Stonk.Core reference interpreter (FastBlockRuleTests compares the two to the byte).
        Assert.Contains(typeof(Stonk.Backtest.Search.FastBlockRule), strategies);
        strategies.Remove(typeof(Stonk.Backtest.Search.FastBlockRule));

        // Nor is the search's rule that never trades: it stands for a candidate with no bar to
        // buy on (EntrySignals), whose backtest has no signal (FastBlockRuleTests compares them).
        var never = strategies.Where(t => t.DeclaringType == typeof(Stonk.Backtest.Search.RuleSearch)).ToList();
        Assert.Single(never);
        strategies = strategies.Except(never).ToList();

        Assert.Equal(2, strategies.Count);
        Assert.All(strategies, t => Assert.StartsWith("FrameworkCheck", t.Name, StringComparison.Ordinal));
        Assert.StartsWith("framework-check-", new FrameworkCheckDoNothingStrategy().Name, StringComparison.Ordinal);
        Assert.StartsWith("framework-check-", new FrameworkCheckOpenToCloseStrategy(1m).Name, StringComparison.Ordinal);
    }
}
