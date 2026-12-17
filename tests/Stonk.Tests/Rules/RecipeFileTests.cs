using System.Text;
using Stonk.Core.Rules;
using static Stonk.Tests.Rules.RecipeTestKit;

namespace Stonk.Tests.Rules;

/// <summary>The recipe format: what is read, and that anything not fully understood is refused.</summary>
public sealed class RecipeFileTests
{
    [Fact]
    public void AGoodRecipe_IsRead_WithItsNumbersDatesAndHash()
    {
        var text = Json();
        var read = RecipeFile.Parse(text);

        Assert.Null(read.Problem);
        var recipe = Assert.IsType<Recipe>(read.Recipe);
        Assert.Equal("test-recipe-1", recipe.Id);
        Assert.Equal(RuleCatalog.OpeningRangeBreakout, recipe.RuleType);
        Assert.Equal(15m, recipe.Numbers["rangeMinutes"]);
        Assert.Equal(0.8m, recipe.Numbers["stopLossPercent"]);
        Assert.Equal(new DateOnly(2026, 12, 1), recipe.ValidFrom);
        Assert.Equal(new DateOnly(2026, 12, 31), recipe.ValidTo);
        Assert.Equal(64, recipe.Sha256.Length);
        Assert.Contains("made-up numbers", recipe.Evidence, StringComparison.Ordinal);
        Assert.IsType<OpeningRangeBreakoutRule>(recipe.CreateRule(new RuleSettings(1_000_000m, new TimeOnly(9, 0))));

        Assert.Null(recipe.CheckDate(new DateOnly(2026, 12, 1)));
        Assert.Null(recipe.CheckDate(new DateOnly(2026, 12, 31)));
        Assert.NotNull(recipe.CheckDate(new DateOnly(2026, 11, 30)));
        Assert.NotNull(recipe.CheckDate(new DateOnly(2027, 1, 1)));
    }

    [Fact]
    public void EveryKnownType_HasAWorkingExample()
    {
        Assert.IsType<OversoldReboundRule>(RecipeFile.Parse(Json("oversold-rebound")).Recipe!.CreateRule(new RuleSettings(1m, new TimeOnly(9, 0))));
        Assert.IsType<NoTradeRule>(RecipeFile.Parse(Json("no-trade")).Recipe!.CreateRule(new RuleSettings(1m, new TimeOnly(9, 0))));
        Assert.Equal(
            [RuleCatalog.OpeningRangeBreakout, RuleCatalog.OversoldRebound, RuleCatalog.NoTrade],
            RuleCatalog.All.Select(t => t.Name));
    }

    public static TheoryData<string, string, string> Refused => new()
    {
        { "not json", "{ \"kind\": ", "not valid JSON" },
        { "an array", "[]", "not a JSON object" },
        { "another kind", Json(kind: "something-else"), "kind" },
        { "an unknown version", Json(formatVersion: 2), "format version 2 is not known" },
        { "a version that is not a whole number", Json(formatVersion: 1.5), "formatVersion" },
        { "an unknown rule type", Json(type: "follow-the-volume"), "rule type follow-the-volume is not known" },
        { "a number above its range", Json(numbers: OrbNumbers.With("takeProfitPercent", 25)), "takeProfitPercent must be between" },
        { "a number below its range", Json(numbers: OrbNumbers.With("rangeMinutes", 1)), "rangeMinutes must be between" },
        { "a fraction where a whole number is due", Json(numbers: OrbNumbers.With("rangeMinutes", 15.5)), "whole number" },
        { "a missing number", Json(numbers: OrbNumbers.With("stopLossPercent", null)), "needs the number(s) stopLossPercent" },
        { "an unknown number", Json(numbers: OrbNumbers.With("maxDailyLoss", 5)), "has no number(s) maxDailyLoss" },
        { "a number written as text", Json(numbers: OrbNumbers.With("rangeMinutes", "15")), "not a number" },
        { "numbers that can never trade", Json(numbers: OrbNumbers.With("exitByMinute", 15)), "exitByMinute must be later" },
        { "a limit the recipe may not set", Json(edit: r => r["maxSingleOrderAmount"] = 1), "unknown field(s) maxSingleOrderAmount" },
        { "DryRun in a recipe", Json(edit: r => r["dryRun"] = false), "unknown field(s) dryRun" },
        { "code in a rule", Json(edit: r => ((Dictionary<string, object?>)r["rule"]!)["expression"] = "close > open"), "unknown field(s) expression" },
        { "a bad id", Json(id: "has space"), "id must be" },
        { "no id", Json(edit: r => r.Remove("id")), "id must be" },
        { "no dates", Json(edit: r => r.Remove("validTo")), "validFrom and validTo" },
        { "dates the wrong way round", Json(validFrom: "2026-12-31", validTo: "2026-12-01"), "validTo is before validFrom" },
        { "a date only for createdAt", Json(edit: r => r["createdAt"] = "2026-12-15"), "createdAt" },
        { "no rule", Json(edit: r => r.Remove("rule")), "no rule object" },
        { "a field twice", Json().Replace("\"id\": \"test-recipe-1\",", "\"id\": \"test-recipe-1\", \"id\": \"other\",", StringComparison.Ordinal), "twice" }
    };

    [Theory]
    [MemberData(nameof(Refused))]
    public void ARecipeThatIsNotFullyUnderstood_IsRefused_WithAReason(string what, string text, string reason)
    {
        var read = RecipeFile.Parse(text);

        Assert.Null(read.Recipe);
        Assert.NotNull(read.Problem);
        Assert.Contains(reason, read.Problem, StringComparison.Ordinal);
        Assert.False(string.IsNullOrWhiteSpace(what));
    }

    [Fact]
    public void AMissingEmptyOrHugeFile_IsRefused()
    {
        var folder = Path.Combine(Path.GetTempPath(), $"stonk-recipe-{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        try
        {
            Assert.Contains("no recipe path", RecipeFile.Read("").Problem, StringComparison.Ordinal);
            Assert.Contains("no recipe file", RecipeFile.Read(Path.Combine(folder, "none.json")).Problem, StringComparison.Ordinal);

            var empty = Path.Combine(folder, "empty.json");
            File.WriteAllText(empty, string.Empty);
            Assert.Contains("not valid JSON", RecipeFile.Read(empty).Problem, StringComparison.Ordinal);

            var huge = Path.Combine(folder, "huge.json");
            File.WriteAllText(huge, Json(edit: r => r["evidence"] = new string('x', RecipeFile.MaxBytes)), Encoding.UTF8);
            Assert.Contains("larger than", RecipeFile.Read(huge).Problem, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void TheExampleRecipesInTheDocs_AreReadAsTheyAre_AndSayTheirNumbersAreMadeUp()
    {
        var folder = Path.Combine(RepositoryRoot(), "docs", "recipe-examples");
        var files = Directory.GetFiles(folder, "*.json");
        Assert.Equal(3, files.Length);
        foreach (var file in files)
        {
            var read = RecipeFile.Read(file);
            Assert.True(read.Recipe is not null, $"{file}: {read.Problem}");
            Assert.StartsWith("example-", read.Recipe.Id, StringComparison.Ordinal);
            Assert.Contains("made-up", read.Recipe.Evidence, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void TheDocs_ListEveryRuleTypeAndEveryNumberWithItsRange()
    {
        var docs = File.ReadAllText(Path.Combine(RepositoryRoot(), "docs", "recipes.md"));
        foreach (var type in RuleCatalog.All)
        {
            Assert.Contains($"### `{type.Name}`", docs, StringComparison.Ordinal);
            foreach (var number in type.Numbers)
            {
                var range = $"| `{number.Name}` | {number.Min.ToString(System.Globalization.CultureInfo.InvariantCulture)} ~ {number.Max.ToString(System.Globalization.CultureInfo.InvariantCulture)}";
                Assert.Contains(number.IsInteger ? range + ", 정수 |" : range + " |", docs, StringComparison.Ordinal);
            }
        }
    }

    internal static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Stonk.sln")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Stonk.sln was not found above the test folder.");
    }
}
