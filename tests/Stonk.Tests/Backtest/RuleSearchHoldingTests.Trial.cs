using System.Text;
using Microsoft.Extensions.DependencyInjection;
using System.Text.Json;
using Stonk.Backtest.Cli;
using Stonk.Backtest.Search;
using Stonk.Core.Models;
using Stonk.Core.Rules;
using Stonk.Core.Rules.Blocks;
using Stonk.Tests.Rules;
using Stonk.Tests.TestDoubles;
using Stonk.Worker.Recipes;

namespace Stonk.Tests.Backtest;

/// <summary>
/// <c>stonk-research recipe from-ranking</c> (docs/recipes.md, "기준을 넘지 못한 후보를 가상 체결로 시험하기"): a candidate
/// that did not pass is written by the search's own writer as a recipe the worker's check accepts, marked as a trial in
/// its id and evidence, with the criteria it missed. Made-up prices only.
/// </summary>
public sealed partial class RuleSearchHoldingTests
{
    private static RecipeStamp TrialStamp(string suffix = "r1-test") =>
        new(TrialRecipe.IdPrefix + suffix, new DateTimeOffset(2026, 12, 21, 18, 0, 0, TimeSpan.FromHours(9)), new DateOnly(2026, 12, 22), new DateOnly(2027, 1, 4));

    private static byte[] Bytes(string text) => Encoding.UTF8.GetBytes(text);

    /// <summary>The <c>rule</c> object of a recipe, as text.</summary>
    private static string RuleOf(byte[] recipe)
    {
        using var document = JsonDocument.Parse(recipe);
        return document.RootElement.GetProperty("rule").GetRawText();
    }

    private static JsonElement EvidenceOf(byte[] recipe) =>
        JsonDocument.Parse(recipe).RootElement.GetProperty("evidence").Clone();

    /// <summary>
    /// The search as it ended in issue #111: a ranking, the top candidate run on the held-back stretch, and one export
    /// criterion (the held-back deflated Sharpe ratio) not met, so no-trade. The figure is made up.
    /// </summary>
    private static SearchOutcome NotPassed(SearchOutcome outcome)
    {
        var flip = outcome.Criteria.LastOrDefault(c => c.Met == true && c.Name.Contains("holdout", StringComparison.OrdinalIgnoreCase))
            ?? outcome.Criteria.Last(c => c.Met == true);
        return outcome with
        {
            Chosen = null,
            Criteria = outcome.Criteria.Select(c => ReferenceEquals(c, flip) ? c with { Met = false, Actual = "0.10" } : c).ToList()
        };
    }

    [Fact]
    public async Task ANoTradeSearch_TopCandidate_IsWrittenAsTheSearchWouldHave_AndMarkedAsATrial()
    {
        var outcome = await Search(HoldOnly(), Settings());
        var chosen = Assert.IsType<SearchCandidate>(outcome.Chosen);
        Assert.True(chosen.Blocks!.Holding is { IsMultiDay: true });
        Assert.True(outcome.Ranked.Count >= 2);

        // The search passed it: its ranking's top candidate and its recipe are refused (upload the search's recipe.json).
        var refused = Assert.Throws<TrialRecipeException>(
            () => TrialRecipe.Make(Bytes(SearchReportWriter.FormatRanking(outcome)), SearchReportWriter.RankingFile, 1, null, TrialStamp()));
        Assert.Contains("passed", refused.Message, StringComparison.Ordinal);
        Assert.Throws<TrialRecipeException>(() => TrialRecipe.Make(SearchReportWriter.FormatRecipe(outcome, Stamp()), SearchReportWriter.RecipeFileName, 1, null, TrialStamp()));

        // Had it not passed: no-trade, the top candidate only in the evidence.
        var notPassed = NotPassed(outcome);
        var ranking = Bytes(SearchReportWriter.FormatRanking(notPassed));
        var noTrade = SearchReportWriter.FormatRecipe(notPassed, Stamp());
        Assert.Equal(RuleCatalog.NoTrade, RecipeFile.Parse(noTrade).Recipe!.RuleType);

        var fromRanking = TrialRecipe.Make(ranking, SearchReportWriter.RankingFile, 1, null, TrialStamp());
        var fromRecipe = TrialRecipe.Make(noTrade, SearchReportWriter.RecipeFileName, 1, null, TrialStamp());

        // The same rule from either file, and the very rule the search wrote when the candidate passed.
        var asPassed = SearchReportWriter.FormatRecipe(outcome, Stamp());
        Assert.Equal(RuleOf(asPassed), RuleOf(fromRanking.Bytes));
        Assert.Equal(RuleOf(asPassed), RuleOf(fromRecipe.Bytes));

        // The worker's check accepts it as format 3; it reads back as the candidate.
        var recipe = RecipeFile.Parse(fromRanking.Bytes, acceptHoldingFormat: true).Recipe!;
        Assert.StartsWith(TrialRecipe.IdPrefix, recipe.Id, StringComparison.Ordinal);
        Assert.Equal(RecipeFile.HoldingFormatVersion, recipe.FormatVersion);
        Assert.Equal(RuleSearch.KeyOf(chosen.Blocks), RuleSearch.KeyOf(recipe.Blocks!));

        // The evidence says it did not pass, and which criteria it missed.
        var missedNames = notPassed.Criteria.Where(c => c.Met == false).Select(c => c.Name).ToList();
        Assert.Single(missedNames);
        foreach (var bytes in new[] { fromRanking.Bytes, fromRecipe.Bytes })
        {
            var evidence = EvidenceOf(bytes);
            Assert.False(evidence.GetProperty("passedExportCriteria").GetBoolean());
            Assert.Contains("did NOT pass", evidence.GetProperty("trial").GetString(), StringComparison.Ordinal);
            Assert.Equal(1, evidence.GetProperty("rank").GetInt32());
            var missed = evidence.GetProperty("criteriaNotMet").EnumerateArray().Select(c => c.GetProperty("name").GetString()!).ToList();
            Assert.Equal(missedNames, missed);
            Assert.Equal(chosen.Key, ReadBack(evidence.GetProperty("candidate")));
            Assert.True(evidence.TryGetProperty("deflatedSharpe", out _));
            Assert.True(evidence.TryGetProperty("holdout", out _)); // the picked one's held-back result
            Assert.Contains("did not meet", evidence.GetProperty("searchNoTradeReason").GetString(), StringComparison.Ordinal);
        }

        Assert.Contains("0.10", Assert.Single(fromRanking.CriteriaNotMet), StringComparison.Ordinal);

        // No field that could turn on real orders: the top level is the recipe's usual eight.
        using (var document = JsonDocument.Parse(fromRanking.Bytes))
        {
            Assert.Equal(
                ["kind", "formatVersion", "id", "createdAt", "validFrom", "validTo", "rule", "evidence"],
                document.RootElement.EnumerateObject().Select(p => p.Name).ToList());
        }

        // Format 2 cannot carry a multi-day holding; format 1 cannot carry a combination.
        Assert.Throws<TrialRecipeException>(() => TrialRecipe.Make(ranking, SearchReportWriter.RankingFile, 1, RecipeFile.BlocksFormatVersion, TrialStamp()));
        Assert.Throws<TrialRecipeException>(() => TrialRecipe.Make(ranking, SearchReportWriter.RankingFile, 1, RecipeFile.FormatVersion, TrialStamp()));

        // A candidate below the top: the criterion it misses is its rank; the top's misses are kept apart.
        var second = TrialRecipe.Make(ranking, SearchReportWriter.RankingFile, 2, null, TrialStamp("r2-test"));
        var secondEvidence = EvidenceOf(second.Bytes);
        var rankMissed = Assert.Single(secondEvidence.GetProperty("criteriaNotMet").EnumerateArray());
        Assert.Equal(TrialRecipe.RankCriterion, rankMissed.GetProperty("name").GetString());
        Assert.True(secondEvidence.TryGetProperty("topRankedCriteriaNotMet", out _));
        Assert.False(secondEvidence.TryGetProperty("holdout", out _)); // the held-back stretch was the top one's
        Assert.Equal(outcome.Ranked[1].Key, ReadBack(secondEvidence.GetProperty("candidate")));
        var secondRule = SearchReportWriter.RuleToWrite(outcome.Ranked[1], outcome.Settings)!;
        var secondRecipe = RecipeFile.Parse(second.Bytes, acceptHoldingFormat: true).Recipe!;
        Assert.Equal(secondRule.FormatVersion, secondRecipe.FormatVersion);
        Assert.Equal(RuleSearch.KeyOf(secondRule.Blocks!), RuleSearch.KeyOf(secondRecipe.Blocks!));

        // A no-trade recipe keeps only the top one; there is no rank 99.
        Assert.Throws<TrialRecipeException>(() => TrialRecipe.Make(noTrade, SearchReportWriter.RecipeFileName, 2, null, TrialStamp()));
        Assert.Throws<TrialRecipeException>(() => TrialRecipe.Make(ranking, SearchReportWriter.RankingFile, 99, null, TrialStamp()));

        // The command: writes the file, then the worker's check prints its line; then the way back, no-trade.
        var rankingPath = Path.Combine(_root, SearchReportWriter.RankingFile);
        File.WriteAllBytes(rankingPath, ranking);
        var outPath = Path.Combine(_root, "trial", "recipe.json");
        var (code, output, error) = await Research(["recipe", "from-ranking", "--ranking", rankingPath, "--rank", "1", "--out", outPath]);
        Assert.True(code == 0, output + error);
        Assert.Contains("ok id=" + TrialRecipe.IdPrefix + "r1-", output, StringComparison.Ordinal);
        Assert.Contains("rule=blocks valid=2026-12-21..2027-01-03 format=3", output, StringComparison.Ordinal);
        Assert.Contains("통과한 레시피가 아닙니다", output, StringComparison.Ordinal);
        Assert.NotNull(RecipeFile.Read(outPath, acceptHoldingFormat: true).Recipe);

        // The server's own check (what stonk-recipe-fetch runs) takes it, with the same line.
        var services = new ServiceCollection().AddSingleton<TimeProvider>(FakeTimeProvider.FromKst(2026, 12, 21, 18, 0)).BuildServiceProvider();
        var worker = new StringWriter();
        Assert.Equal(RecipeCommand.ExitOk, RecipeCommand.Run(["verify", outPath], worker, new StringWriter(), services));
        Assert.Contains(worker.ToString().TrimEnd(), output, StringComparison.Ordinal);

        var noTradePath = Path.Combine(_root, "no-trade.json");
        (code, output, error) = await Research(["recipe", "no-trade", "--out", noTradePath, "--valid-to", "2027-03-31"]);
        Assert.True(code == 0, output + error);
        Assert.Contains("rule=no-trade valid=2026-12-21..2027-03-31", output, StringComparison.Ordinal);
        Assert.Equal(RuleCatalog.NoTrade, RecipeFile.Read(noTradePath).Recipe!.RuleType);

        // Usage and refusals.
        (code, _, _) = await Research(["recipe", "from-ranking", "--ranking", rankingPath]);
        Assert.Equal(RecipeVerifyCommand.ExitUsage, code);
        (code, _, error) = await Research(["recipe", "from-ranking", "--ranking", rankingPath, "--out", outPath, "--recipe-format", "1"]);
        Assert.Equal(RecipeVerifyCommand.ExitNotUsable, code);
        Assert.Contains("format 2 or 3", error, StringComparison.Ordinal);
    }

    [Fact]
    public void WhatIsNotANoTradeSearchOutput_IsRefused()
    {
        Assert.Throws<TrialRecipeException>(() => TrialRecipe.Make(Bytes("not json"), "x.json", 1, null, TrialStamp()));
        Assert.Throws<TrialRecipeException>(() => TrialRecipe.Make(Bytes("{\"kind\":\"something\"}"), "x.json", 1, null, TrialStamp()));
        Assert.Throws<TrialRecipeException>(() => TrialRecipe.Make(Bytes("{\"kind\":\"stonk-rule-search\",\"ranked\":[]}"), "x.json", 1, null, TrialStamp()));
        Assert.Throws<ArgumentException>(() => TrialRecipe.Make(Bytes("{}"), "x.json", 1, null, TrialStamp() with { Id = "search-20261221" }));

        // A format 1 recipe of an old rule type trades already: upload it as it is.
        var example = File.ReadAllBytes(Path.Combine(RecipeFileTests.RepositoryRoot(), "docs", "recipe-examples", "opening-range-breakout.json"));
        Assert.Throws<TrialRecipeException>(() => TrialRecipe.Make(example, "opening-range-breakout.json", 1, null, TrialStamp()));

        // A no-trade recipe the search did not write has no candidate.
        Assert.Throws<TrialRecipeException>(() => TrialRecipe.Make(TrialRecipe.NoTrade(TrialStamp() with { Id = "no-trade-x" }), "no-trade.json", 1, null, TrialStamp()));
    }

    [Fact]
    public void AnOldRuleTypeCandidate_IsWrittenAsFormat1()
    {
        var ranking = """
            {"kind":"stonk-rule-search","settings":{"seed":1},"criteriaNotMet":[{"name":"holdoutDeflatedSharpe","met":false,"actual":"0.2","required":">= 0.95"}],
             "picked":null,"chosen":"no-trade","noTradeReason":"x",
             "ranked":[{"rank":1,"ruleType":"opening-range-breakout","numbers":{"openingRangeMinutes":15,"takeProfitPercent":2,"stopLossPercent":1,"exitByMinute":330},"fold":1}]}
            """;
        var example = RecipeFile.Read(Path.Combine(RecipeFileTests.RepositoryRoot(), "docs", "recipe-examples", "opening-range-breakout.json")).Recipe!;
        ranking = ranking.Replace(
            "{\"openingRangeMinutes\":15,\"takeProfitPercent\":2,\"stopLossPercent\":1,\"exitByMinute\":330}",
            JsonSerializer.Serialize(example.Numbers),
            StringComparison.Ordinal);

        var trial = TrialRecipe.Make(Bytes(ranking), SearchReportWriter.RankingFile, 1, null, TrialStamp());

        var recipe = RecipeFile.Parse(trial.Bytes).Recipe!;
        Assert.Equal(RecipeFile.FormatVersion, recipe.FormatVersion);
        Assert.Equal(example.RuleType, recipe.RuleType);
        Assert.Equal(RuleSearch.KeyOf(example.RuleType, example.Numbers), RuleSearch.KeyOf(recipe.RuleType, recipe.Numbers));
        Assert.Equal("holdoutDeflatedSharpe 0.2 (needs >= 0.95)", Assert.Single(trial.CriteriaNotMet));

        // Asked for format 2: the old type as its own block (docs/rule-blocks.md 1.5).
        var two = RecipeFile.Parse(TrialRecipe.Make(Bytes(ranking), SearchReportWriter.RankingFile, 1, RecipeFile.BlocksFormatVersion, TrialStamp()).Bytes).Recipe!;
        Assert.Equal(RecipeFile.BlocksFormatVersion, two.FormatVersion);
        Assert.Throws<TrialRecipeException>(() => TrialRecipe.Make(Bytes(ranking), SearchReportWriter.RankingFile, 1, RecipeFile.HoldingFormatVersion, TrialStamp()));
    }

    /// <summary>The key of the candidate an evidence's <c>candidate</c> (as the search wrote it) reads back as.</summary>
    private static string ReadBack(JsonElement candidate)
    {
        var (ruleType, numbers, blocks) = TrialRecipe.ReadCandidate(candidate);
        return blocks is null ? RuleSearch.KeyOf(ruleType, numbers) : RuleSearch.KeyOf(blocks);
    }

    private static async Task<(int Code, string Output, string Error)> Research(string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var code = await ResearchCommandLine.RunAsync(args, output, error, new ResearchEnvironment
        {
            Time = FakeTimeProvider.FromKst(2026, 12, 21, 18, 0),
            UpdateCheckDisabledByEnvironment = true,
            CurrentVersion = "1.0.0"
        }, Ct);
        return (code, output.ToString(), error.ToString());
    }
}
