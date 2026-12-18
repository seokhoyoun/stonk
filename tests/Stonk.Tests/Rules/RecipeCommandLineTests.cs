using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Stonk.Backtest.Cli;
using Stonk.Backtest.Reporting;
using Stonk.Core.MarketData;
using Stonk.Tests.TestDoubles;
using Stonk.Worker;
using Stonk.Worker.Recipes;
using static Stonk.Tests.Backtest.BacktestTestKit;
using static Stonk.Tests.Rules.RecipeTestKit;

namespace Stonk.Tests.Rules;

/// <summary>The backtest's <c>run --recipe</c> and the worker's <c>recipe check</c>.</summary>
public sealed class RecipeCommandLineTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"stonk-recipe-cli-{Guid.NewGuid():N}");

    public RecipeCommandLineTests()
    {
        Directory.CreateDirectory(_root);
    }

    private string Data => Path.Combine(_root, "bars");

    private string Out => Path.Combine(_root, "out");

    public void Dispose()
    {
        Directory.Delete(_root, recursive: true);
    }

    private string Recipe(string text)
    {
        var path = Path.Combine(_root, $"recipe-{Guid.NewGuid():N}.json");
        File.WriteAllText(path, text);
        return path;
    }

    private static async Task<(int ExitCode, string Output, string Error)> Cli(params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var exitCode = await BacktestCommandLine.RunAsync(args, output, error, cancellationToken: TestContext.Current.CancellationToken);
        return (exitCode, output.ToString(), error.ToString());
    }

    private void WriteBars()
    {
        var store = new MinuteBarStore(Data);
        store.Write(Wednesday, A, "test", WaveDay(A, Wednesday, 10_000m, 10m));
        store.Write(Wednesday, B, "test", WaveDay(B, Wednesday, 60_000m, 100m, phase: 1.6));
    }

    [Fact]
    public async Task Run_WithARecipe_RunsItsRule_AndNamesTheRecipeInTheReport()
    {
        WriteBars();
        var recipe = Recipe(Json(validFrom: "2027-01-01", validTo: "2027-01-31")); // its dates do not matter here

        var (exitCode, output, error) = await Cli("run", "--data", Data, "--out", Out, "--recipe", recipe, "--cash", "3000000");

        Assert.Equal(string.Empty, error);
        Assert.Equal(BacktestCommandLine.ExitOk, exitCode);
        Assert.Contains("레시피: id=test-recipe-1, rule=opening-range-breakout", output, StringComparison.Ordinal);
        Assert.DoesNotContain(ReportWriter.FrameworkCheckWarning, output, StringComparison.Ordinal);
        using var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(Out, ReportWriter.SummaryJsonFile)));
        Assert.StartsWith("recipe test-recipe-1 (opening-range-breakout", json.RootElement.GetProperty("strategy").GetString(), StringComparison.Ordinal);
        Assert.True(json.RootElement.GetProperty("summary").GetProperty("fillCount").GetInt32() > 0);
    }

    [Fact]
    public async Task Run_RefusesARecipeTheWorkerWouldRefuse_AndAmbiguousArguments()
    {
        WriteBars();
        var bad = Recipe(Json(numbers: OrbNumbers.With("rangeMinutes", 500)));
        var good = Recipe(Json());

        var refused = await Cli("run", "--data", Data, "--out", Out, "--recipe", bad, "--cash", "3000000");
        Assert.Equal(BacktestCommandLine.ExitFailed, refused.ExitCode);
        Assert.Contains("rangeMinutes must be between", refused.Error, StringComparison.Ordinal);

        var both = await Cli("run", "--data", Data, "--out", Out, "--recipe", good, "--strategy", "framework-check-do-nothing", "--cash", "1");
        Assert.Equal(BacktestCommandLine.ExitUsage, both.ExitCode);
        var neither = await Cli("run", "--data", Data, "--out", Out, "--cash", "1");
        Assert.Equal(BacktestCommandLine.ExitUsage, neither.ExitCode);
        var param = await Cli("run", "--data", Data, "--out", Out, "--recipe", good, "--cash", "1", "--param", "rangeMinutes=5");
        Assert.Equal(BacktestCommandLine.ExitUsage, param.ExitCode);
        Assert.Contains("레시피에서만", param.Error, StringComparison.Ordinal);
    }

    private ServiceProvider Worker(string? recipePath, string dryRun)
    {
        var configuration = new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(RecipeFileTests.RepositoryRoot(), "src", "Stonk.Worker", "appsettings.json"))
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Recipes:FilePath"] = recipePath,
                ["Trading:DryRun"] = dryRun
            })
            .Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(FakeTimeProvider.FromKst(2026, 12, 16, 20, 0));
        services.AddStonkWorkerCore(configuration);
        return services.BuildServiceProvider();
    }

    private static (int ExitCode, string Output) Check(ServiceProvider services, params string[] args)
    {
        var output = new StringWriter();
        var exitCode = RecipeCommand.Run(args, output, new StringWriter(), services);
        return (exitCode, output.ToString());
    }

    [Fact]
    public void RecipeCheck_SaysWhetherTheWorkerWouldTradeByIt_AndWhyNot()
    {
        var good = Recipe(Json());
        using (var services = Worker(good, "true"))
        {
            var (exitCode, output) = Check(services, "check");
            Assert.Equal(RecipeCommand.ExitOk, exitCode);
            Assert.Contains("가상 매매합니다", output, StringComparison.Ordinal);
            Assert.Contains("Risk:MaxSingleOrderAmount (1,000,000원)", output, StringComparison.Ordinal);
            Assert.Equal(good, services.GetRequiredService<IOptions<RecipeOptions>>().Value.FilePath);
        }

        using (var services = Worker(good, "false"))
        {
            var (exitCode, output) = Check(services, "check");
            Assert.Equal(RecipeCommand.ExitNotUsable, exitCode);
            Assert.Contains("DryRun이 꺼져 있습니다", output, StringComparison.Ordinal);
        }

        using (var services = Worker(null, "true"))
        {
            Assert.Equal(RecipeCommand.ExitNotUsable, Check(services, "check").ExitCode); // no path set: the default is none
            var expired = Check(services, "check", Recipe(Json(validFrom: "2026-11-01", validTo: "2026-11-30")));
            Assert.Equal(RecipeCommand.ExitNotUsable, expired.ExitCode);
            Assert.Contains("오늘(2026-12-16) 쓸 수 없음", expired.Output, StringComparison.Ordinal);
            var unknown = Check(services, "check", Recipe(Json("follow-the-volume")));
            Assert.Equal(RecipeCommand.ExitNotUsable, unknown.ExitCode);
            Assert.Contains("is not known", unknown.Output, StringComparison.Ordinal);
            Assert.Equal(RecipeCommand.ExitUsage, Check(services, "validate").ExitCode);
        }
    }

    [Fact]
    public void Verify_IsTheFetchsCheck_TheWorkersOwnRecipeFileCheck_AndNotEnded_WithoutAnySettings()
    {
        // No settings at all: the fetch cannot see the worker's. DryRun does not matter here.
        var services = new ServiceCollection()
            .AddSingleton<TimeProvider>(FakeTimeProvider.FromKst(2026, 12, 16, 20, 0))
            .BuildServiceProvider();
        (int ExitCode, string Output) Verify(string path)
        {
            var output = new StringWriter();
            var exitCode = RecipeCommand.Run(["verify", path], output, new StringWriter(), services);
            return (exitCode, output.ToString());
        }

        var goodPath = Recipe(Json());
        var good = Verify(goodPath);
        Assert.Equal(RecipeCommand.ExitOk, good.ExitCode);
        var sha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(goodPath)));
        Assert.Equal($"ok id=test-recipe-1 sha256={sha} rule=opening-range-breakout valid=2026-12-01..2026-12-31", good.Output.TrimEnd());

        // Starts later: accepted (the worker waits for its first day). Already ended: refused.
        Assert.Equal(RecipeCommand.ExitOk, Verify(Recipe(Json(validFrom: "2027-01-04", validTo: "2027-01-15"))).ExitCode);
        var ended = Verify(Recipe(Json(validFrom: "2026-12-01", validTo: "2026-12-15")));
        Assert.Equal(RecipeCommand.ExitNotUsable, ended.ExitCode);
        Assert.StartsWith("refused: recipe test-recipe-1 ended on 2026-12-15", ended.Output, StringComparison.Ordinal);

        // Whatever RecipeFile refuses: one line, exit 1.
        var refused = new[]
        {
            Recipe(Json(numbers: OrbNumbers.With("rangeMinutes", 500))),
            Recipe(Json("follow-the-volume")),
            Recipe(Json(edit: r => r["dryRun"] = false)),
            Recipe("{ not json"),
            Recipe(new string(' ', 64 * 1024) + Json()),
            Path.Combine(_root, "missing.json")
        };
        foreach (var path in refused)
        {
            var result = Verify(path);
            Assert.Equal(RecipeCommand.ExitNotUsable, result.ExitCode);
            Assert.StartsWith("refused: ", result.Output, StringComparison.Ordinal);
            Assert.Single(result.Output.TrimEnd().Split('\n'));
        }

        Assert.Equal(RecipeCommand.ExitUsage, RecipeCommand.Run(["verify"], new StringWriter(), new StringWriter(), services));
    }

    [Fact]
    public async Task TheWorker_RegistersTheRecipeRule_WithNoRecipeByDefault()
    {
        var collection = new ServiceCollection();
        var configuration = new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(RecipeFileTests.RepositoryRoot(), "src", "Stonk.Worker", "appsettings.json"))
            .Build();
        collection.AddLogging();
        collection.AddSingleton(TimeProvider.System);
        collection.AddStonkWorkerCore(configuration);
        collection.AddSingleton<Core.Interfaces.ITradingStrategy, RecipeStrategy>();
        await using var provider = collection.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true });

        var strategy = Assert.IsType<RecipeStrategy>(provider.GetRequiredService<Core.Interfaces.ITradingStrategy>());
        Assert.Equal(RecipeStrategy.StrategyName, strategy.Name);
        Assert.Equal(string.Empty, provider.GetRequiredService<IOptions<RecipeOptions>>().Value.FilePath);
        Assert.Contains("AddSingleton<ITradingStrategy, RecipeStrategy>", File.ReadAllText(
            Path.Combine(RecipeFileTests.RepositoryRoot(), "src", "Stonk.Worker", "Program.cs")), StringComparison.Ordinal);
    }
}
