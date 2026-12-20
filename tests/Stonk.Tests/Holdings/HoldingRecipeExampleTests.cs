using Microsoft.Extensions.DependencyInjection;
using Stonk.Backtest.Cli;
using Stonk.Core.MarketData;
using Stonk.Core.Models;
using Stonk.Core.Rules;
using Stonk.Core.Rules.Blocks;
using Stonk.Tests.Rules;
using Stonk.Tests.TestDoubles;
using Stonk.Worker.Recipes;

namespace Stonk.Tests.Holdings;

/// <summary>
/// The format 3 example of docs/holding-period.md 9 (the magic formula bought, held and rebalanced monthly), as the file
/// in docs/recipe-examples/holding: read by <c>recipe verify</c> of the worker and the research tool alike (H8), and
/// run by <c>run --engine daily</c> on made-up daily bars and past feeds. Every price and rank here is made up.
/// </summary>
public sealed class HoldingRecipeExampleTests : IDisposable
{
    private const string A = "005930";
    private const string B = "000660";
    private const string C = "035420";

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"stonk-holding-example-{Guid.NewGuid():N}");

    public HoldingRecipeExampleTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private static string ExamplePath =>
        Path.Combine(RecipeFileTests.RepositoryRoot(), "docs", "recipe-examples", "holding", "mf-monthly.json");

    [Fact]
    public void TheExampleFile_IsTheRecipeOfSection9()
    {
        var read = RecipeFile.Read(ExamplePath, acceptHoldingFormat: true);
        Assert.True(read.Recipe is not null, read.Problem);
        var recipe = read.Recipe;
        Assert.Equal(RecipeFile.HoldingFormatVersion, recipe.FormatVersion);
        Assert.Equal("example-mf-monthly-0001", recipe.Id);
        Assert.Contains("made-up", recipe.Evidence, StringComparison.Ordinal);

        var rule = Assert.IsType<BlockRule>(recipe.CreateRule(new RuleSettings(1_000_000m, new TimeOnly(9, 0))));
        Assert.Equal(HoldingStyle.Rebalance, rule.Style);
        Assert.Equal(RebalanceCadence.Monthly, rule.Holding!.Rebalance);
        Assert.Equal(20, rule.Holding.TargetPositions);
        Assert.Equal(40, rule.ExitRank);
        Assert.Null(Stonk.Backtest.DailyBacktest.WhyNot(rule));

        // The JSON in the design doc is the file, byte for byte apart from line endings and indentation.
        var docs = File.ReadAllText(Path.Combine(RecipeFileTests.RepositoryRoot(), "docs", "holding-period.md")).ReplaceLineEndings("\n");
        var file = File.ReadAllText(ExamplePath).ReplaceLineEndings("\n").TrimEnd();
        Assert.Contains(file, docs, StringComparison.Ordinal);
    }

    [Fact]
    public void RecipeVerify_ReadsTheExample_InTheServerAndTheResearchTool_WithTheSameLine()
    {
        var time = FakeTimeProvider.FromKst(2026, 12, 28, 20, 0);
        var sha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(ExamplePath)));
        var expected = $"ok id=example-mf-monthly-0001 sha256={sha} rule=blocks valid=2027-01-04..2027-06-30 format=3";

        // Since H8 the server's check (what stonk-recipe-fetch runs) takes format 3; the research tool's is the same line.
        var services = new ServiceCollection().AddSingleton<TimeProvider>(time).BuildServiceProvider();
        var worker = new StringWriter();
        Assert.Equal(RecipeCommand.ExitOk, RecipeCommand.Run(["verify", ExamplePath], worker, new StringWriter(), services));
        Assert.Equal(expected, worker.ToString().TrimEnd());
        var plain = new StringWriter();
        Assert.Equal(RecipeVerifyCommand.ExitOk, RecipeVerifyCommand.Run(["verify", ExamplePath], plain, new StringWriter(), time));
        Assert.Equal(worker.ToString(), plain.ToString());

        // --research is kept from before H8 and is the same check.
        var research = new StringWriter();
        Assert.Equal(RecipeVerifyCommand.ExitOk, RecipeVerifyCommand.Run(["verify", RecipeVerifyCommand.ResearchOption, ExamplePath], research, new StringWriter(), time));
        Assert.Equal(worker.ToString(), research.ToString());

        // An unknown option is a usage error.
        Assert.Equal(RecipeVerifyCommand.ExitUsage, RecipeVerifyCommand.Run(["verify", "--format3", ExamplePath], new StringWriter(), new StringWriter(), time));
    }

    [Fact]
    public void EveryHoldingExample_PassesTheServersVerify_AndSaysFormat3()
    {
        var time = FakeTimeProvider.FromKst(2026, 12, 28, 20, 0);
        var services = new ServiceCollection().AddSingleton<TimeProvider>(time).BuildServiceProvider();
        var files = Directory.GetFiles(Path.Combine(RecipeFileTests.RepositoryRoot(), "docs", "recipe-examples", "holding"), "*.json");
        Assert.True(files.Length >= 2);
        foreach (var file in files)
        {
            var output = new StringWriter();
            var error = new StringWriter();
            Assert.True(RecipeCommand.ExitOk == RecipeCommand.Run(["verify", file], output, error, services), file + ": " + output + error);
            Assert.EndsWith(" format=3", output.ToString().TrimEnd(), StringComparison.Ordinal);
            Assert.Contains("made-up", RecipeFile.Read(file, acceptHoldingFormat: true).Recipe!.Evidence, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task RunEngineDaily_RunsTheExample_OnDailyBarsAndPastFeeds()
    {
        // Weekdays from December (the day before the first rebalance day must be known) to mid-February, flat prices.
        var daily = Path.Combine(_root, "daily");
        var feeds = Path.Combine(_root, "feeds");
        var bars = Path.Combine(_root, "bars");
        Directory.CreateDirectory(feeds);
        Directory.CreateDirectory(bars);
        var store = new DailyBarStore(daily, DailyBarFile.SourceDataGoKr);
        for (var day = new DateOnly(2026, 12, 1); day <= new DateOnly(2027, 2, 12); day = day.AddDays(1))
        {
            // Weekends and New Year's Day (a market holiday) have no bars: Jan 4 is January's first trading day.
            if (day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday || day == new DateOnly(2027, 1, 1))
            {
                continue;
            }

            var d = day;
            store.Write(d, new[] { A, B, C }.Select(s => new DailyBar(s, d, 10_000m, 10_000m, 10_000m, 10_000m, 1_000_000)));

            // The evening feed of each day is the next day's list. A falls to 45th for the feeds of Jan 14-20.
            var aRank = d >= new DateOnly(2027, 1, 14) && d <= new DateOnly(2027, 1, 20) ? 45 : 1;
            WriteFeed(feeds, d, [(A, aRank), (B, 2), (C, 30)]);
        }

        var outDir = Path.Combine(_root, "out");
        var output = new StringWriter();
        var error = new StringWriter();
        var exit = await BacktestCommandLine.RunAsync(
            [
                "run", "--data", bars, "--out", outDir, "--recipe", ExamplePath, "--cash", "10000000",
                "--daily", daily, "--feed-history", feeds, "--top-n", "50", "--engine", "daily",
                "--from", "2027-01-04", "--to", "2027-02-12"
            ],
            output,
            error,
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(exit == BacktestCommandLine.ExitOk, error.ToString() + output);

        var signals = File.ReadAllLines(Path.Combine(outDir, "signals.csv")).Skip(1)
            .Select(l => l.Split(','))
            .Select(f => (Date: f[0], Symbol: f[3], Side: f[4]))
            .ToList();

        // The first trading day of January buys the top 20 it does not hold (A and B; C is 30th).
        // A falls out of the top 40 in the feed used on Jan 15 and is sold that day; back at 1st, it is bought again
        // only on the next rebalance day, the first trading day of February.
        Assert.Equal(
            [("2027-01-04", A, "Buy"), ("2027-01-04", B, "Buy"), ("2027-01-15", A, "Sell"), ("2027-02-01", A, "Buy")],
            signals.OrderBy(s => s.Date, StringComparer.Ordinal).ThenBy(s => s.Side, StringComparer.Ordinal).ThenBy(s => s.Symbol == A ? 0 : 1).ToArray());

        var summary = File.ReadAllText(Path.Combine(outDir, "summary.json"));
        Assert.Contains("\"engine\": \"daily\"", summary, StringComparison.Ordinal);
        Assert.Contains("보유 기간과 목표", output.ToString(), StringComparison.Ordinal);
        // Holding intervals: A Jan 4 - Jan 15 (sold), B from Jan 4 and A from Feb 1, both still held at the end.
        var holdings = File.ReadAllLines(Path.Combine(outDir, "holdings.csv")).Skip(1).Select(l => l.Split(',')[..4]).ToArray();
        Assert.Equal(
            [[A, "rebalance", "2027-01-04", "2027-01-15"], [B, "rebalance", "2027-01-04", ""], [A, "rebalance", "2027-02-01", ""]],
            holdings);
        Assert.Contains("기간 끝에 남은 보유 2종목", output.ToString(), StringComparison.Ordinal);
    }

    private static void WriteFeed(string folder, DateOnly asOf, (string Symbol, int Rank)[] ranks)
    {
        var items = string.Join(",\n", ranks.OrderBy(r => r.Rank).Select(r => $$"""
            {
              "rank": {{r.Rank}},
              "symbol": "{{r.Symbol}}",
              "name": "종목{{r.Rank}}",
              "market": "KOSPI",
              "combinedScore": {{r.Rank * 10}},
              "rocRank": {{r.Rank}},
              "eyRank": {{r.Rank}},
              "rocPercent": 25.0,
              "eyPercent": 12.5,
              "adjustedEbitKrw": 1000000000000,
              "investedTangibleCapitalKrw": 4000000000000,
              "enterpriseValueKrw": 8000000000000,
              "marketCapKrw": 9000000000000
            }
            """));
        File.WriteAllText(Path.Combine(folder, $"{asOf:yyyy-MM-dd}.json"), $$"""
            {
              "schemaVersion": "1.0",
              "producer": "stonk-pit",
              "methodology": "selffund-4196-classic-magic-formula",
              "asOfDate": "{{asOf:yyyy-MM-dd}}",
              "generatedAt": "{{asOf:yyyy-MM-dd}}T23:59:00+09:00",
              "items": [
            {{items}}
              ]
            }
            """);
    }
}
