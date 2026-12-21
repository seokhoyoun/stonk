using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Stonk.Core.Rules;
using Stonk.Core.Rules.Blocks;

namespace Stonk.Backtest.Search;

/// <summary>Why a trial recipe cannot be made from the given file (exit 1 of <c>recipe from-ranking</c>).</summary>
public sealed class TrialRecipeException(string message) : Exception(message);

/// <summary>A trial recipe's bytes, and what it was made of.</summary>
/// <param name="Rule">What the recipe carries (<see cref="SearchReportWriter.RuleToWrite(SearchCandidate, SearchSettings)"/>).</param>
/// <param name="CriteriaNotMet">The export criteria the candidate did not meet, one line each, for the screen.</param>
public sealed record TrialRecipeResult(byte[] Bytes, RecipeRule Rule, IReadOnlyList<string> CriteriaNotMet);

/// <summary>
/// A search candidate that did not pass the export criteria, written as a recipe for a virtual-fill (DryRun) trial on
/// the server (docs/recipes.md, "기준을 넘지 못한 후보를 가상 체결로 시험하기"): <c>stonk-research recipe from-ranking</c>.
/// The candidate comes from <c>search-ranking.json</c> (any rank) or from a no-trade <c>recipe.json</c> (its
/// <c>evidence.picked</c> or <c>evidence.bestRanked</c>, rank 1). It is written by the search's own writer
/// (<see cref="SearchReportWriter.RuleToWrite(SearchCandidate, SearchSettings)"/>, <see cref="SearchReportWriter.WriteRule"/>),
/// so the rule is the one the search would have written had the candidate passed, and it must pass the worker's
/// <see cref="RecipeFile"/> check. The id starts with <see cref="IdPrefix"/> and the evidence says it did not pass and
/// which criteria it missed. A recipe has no field that can turn on real orders; this adds none.
/// </summary>
public static class TrialRecipe
{
    /// <summary>Every trial recipe's id starts with this, so the server's log and each virtual day's result say it.</summary>
    public const string IdPrefix = "trial-notpassed-";

    /// <summary>The evidence's first line.</summary>
    public const string Notice =
        "TRIAL ONLY: a virtual-fill (DryRun) trial of a search candidate that did NOT pass the export criteria. " +
        "The search wrote no-trade for it (or ranked it below the top); it was written as a recipe by hand with stonk-research recipe from-ranking (docs/recipes.md).";

    /// <summary>The criterion a candidate below the top misses: only the top ranked candidate is checked against the export criteria.</summary>
    public const string RankCriterion = "rank";

    private const string RankingKind = "stonk-rule-search";

    /// <summary>Makes the trial recipe of the candidate at <paramref name="rank"/> in <paramref name="source"/>.</summary>
    /// <param name="source">The bytes of <c>search-ranking.json</c> or of a no-trade <c>recipe.json</c>.</param>
    /// <param name="sourceName">The file's name only (no folder): it goes into the evidence.</param>
    /// <param name="recipeFormat">The format asked for (<c>--recipe-format</c>), or <c>null</c> for the search's own.</param>
    public static TrialRecipeResult Make(byte[] source, string sourceName, int rank, int? recipeFormat, RecipeStamp stamp)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(stamp);
        if (rank < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(rank), "The rank starts at 1.");
        }

        if (!stamp.Id.StartsWith(IdPrefix, StringComparison.Ordinal))
        {
            throw new ArgumentException($"A trial recipe's id starts with {IdPrefix}.", nameof(stamp));
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(source);
        }
        catch (JsonException ex)
        {
            throw new TrialRecipeException($"{sourceName} is not valid JSON: {ex.Message}");
        }

        using (document)
        {
            var found = Find(document.RootElement, sourceName, rank);
            var (ruleType, numbers, blocks) = ReadCandidate(found.Candidate);
            var candidate = new SearchCandidate(ruleType, numbers, 0, Placeholder, null, null) { Blocks = blocks };
            if (found.ChosenKey is { } chosenKey && chosenKey == candidate.Key)
            {
                throw new TrialRecipeException(
                    $"the candidate at rank {rank} passed: the search wrote it as its recipe ({SearchReportWriter.RecipeFileName}). Upload that file as it is; a trial is for a candidate that did not pass.");
            }

            if (found.PickedKey is { } pickedKey && found.IsPicked && pickedKey != candidate.Key)
            {
                throw new TrialRecipeException($"{sourceName}: the candidate read back ({candidate.Key}) is not the one the file names as picked ({pickedKey}).");
            }

            if (recipeFormat is { } format && format != RecipeFile.FormatVersion && format != RecipeFile.BlocksFormatVersion
                && !(found.HoldingSearch && format == RecipeFile.HoldingFormatVersion))
            {
                throw new TrialRecipeException(found.HoldingSearch
                    ? $"the recipe format must be {RecipeFile.FormatVersion}, {RecipeFile.BlocksFormatVersion} or {RecipeFile.HoldingFormatVersion}"
                    : $"the recipe format must be {RecipeFile.FormatVersion} or {RecipeFile.BlocksFormatVersion} (format {RecipeFile.HoldingFormatVersion} is for a search with the holding dimension)");
            }

            var settings = new SearchSettings { Blocks = blocks is not null, Holding = found.HoldingSearch, RecipeFormat = recipeFormat, Threads = 1 };
            var rule = SearchReportWriter.RuleToWrite(candidate, settings)
                ?? throw new TrialRecipeException(
                    $"recipe format {settings.WrittenRecipeFormat} cannot carry the candidate at rank {rank} ({candidate.Key}). " +
                    (blocks is not null && settings.WrittenRecipeFormat == RecipeFile.FormatVersion ? "A block combination needs format 2 or 3." : "Try the search's own format (no --recipe-format)."));

            var bytes = Write(rule, stamp, found, rank, sourceName, source);
            var check = RecipeFile.Parse(bytes, acceptHoldingFormat: true);
            if (check.Recipe is not { } written)
            {
                // Never leave a recipe behind that the worker would refuse.
                throw new TrialRecipeException($"the trial recipe would not pass the worker's check: {check.Problem}");
            }

            var writtenKey = written.Blocks is { } wb ? RuleSearch.KeyOf(wb) : RuleSearch.KeyOf(written.RuleType, written.Numbers);
            var ruleKey = rule.Blocks is { } rb ? RuleSearch.KeyOf(rb) : RuleSearch.KeyOf(rule.RuleType, rule.Numbers);
            if (writtenKey != ruleKey)
            {
                throw new TrialRecipeException($"the trial recipe reads back as {writtenKey}, not as the candidate's rule {ruleKey}");
            }

            return new TrialRecipeResult(bytes, rule, found.NotMetLines);
        }
    }

    /// <summary>
    /// A no-trade recipe (format 1) for going back from a trial (docs/recipes.md): the server takes it like any other
    /// recipe and buys nothing with it. A format 3 rule in use then retires and sells what it holds by its own exits.
    /// </summary>
    public static byte[] NoTrade(RecipeStamp stamp)
    {
        ArgumentNullException.ThrowIfNull(stamp);
        using var stream = new MemoryStream();
        using (var json = SearchReportWriter.NewRecipeWriter(stream))
        {
            json.WriteStartObject();
            SearchReportWriter.WriteHead(json, null, stamp);
            SearchReportWriter.WriteRule(json, null);
            json.WriteStartObject("evidence");
            json.WriteString("note", "no-trade written by hand with stonk-research recipe no-trade, to stop trading by recipe (docs/recipes.md). Buys nothing.");
            json.WriteEndObject();
            json.WriteEndObject();
        }

        stream.WriteByte((byte)'\n');
        var bytes = stream.ToArray();
        if (RecipeFile.Parse(bytes).Recipe is null)
        {
            throw new InvalidOperationException("The no-trade recipe does not pass the worker's check.");
        }

        return bytes;
    }

    private static readonly PartResult Placeholder = new(default, default, 0, 0m, 0m, 0m, 0m, 0, 0m);

    /// <summary>The candidate found in the file and what the file says about it.</summary>
    private sealed record Found(
        string Kind,
        JsonElement Root,
        JsonElement Candidate,
        bool HoldingSearch,
        string? ChosenKey,
        string? PickedKey,
        bool IsPicked,
        JsonElement? CriteriaNotMet,
        string? Reason,
        JsonElement? Holdout,
        IReadOnlyList<string> NotMetLines);

    private static Found Find(JsonElement root, string sourceName, int rank)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("kind", out var kind) || kind.ValueKind != JsonValueKind.String)
        {
            throw new TrialRecipeException($"{sourceName} is neither a search ranking ({SearchReportWriter.RankingFile}) nor a recipe: it has no \"kind\"");
        }

        return kind.GetString() switch
        {
            RankingKind => FromRanking(root, sourceName, rank),
            RecipeFile.Kind => FromNoTradeRecipe(root, sourceName, rank),
            var other => throw new TrialRecipeException($"{sourceName} has kind \"{other}\": neither a search ranking (\"{RankingKind}\") nor a recipe (\"{RecipeFile.Kind}\")")
        };
    }

    private static Found FromRanking(JsonElement root, string sourceName, int rank)
    {
        if (!root.TryGetProperty("ranked", out var ranked) || ranked.ValueKind != JsonValueKind.Array)
        {
            throw new TrialRecipeException($"{sourceName} has no \"ranked\" list");
        }

        if (ranked.GetArrayLength() == 0)
        {
            throw new TrialRecipeException($"{sourceName} ranked no candidate: there is nothing to try");
        }

        JsonElement? candidate = null;
        foreach (var item in ranked.EnumerateArray())
        {
            if (item.TryGetProperty("rank", out var r) && r.ValueKind == JsonValueKind.Number && r.TryGetInt32(out var n) && n == rank)
            {
                candidate = item;
                break;
            }
        }

        if (candidate is not { } found)
        {
            throw new TrialRecipeException($"{sourceName} has no candidate at rank {rank} (ranked: {ranked.GetArrayLength()})");
        }

        var holding = root.TryGetProperty("settings", out var settings) && settings.ValueKind == JsonValueKind.Object
            && settings.TryGetProperty("holding", out var h) && h.ValueKind == JsonValueKind.True;
        var chosen = Text(root, "chosen");
        var picked = Text(root, "picked");
        var criteria = Element(root, "criteriaNotMet");
        var reason = Text(root, "noTradeReason");
        // The ranking names the picked candidate (the one run on the held-back stretch) by key; it is rank 1.
        return Make(root, "search-ranking", found, holding, chosen == RuleCatalog.NoTrade ? null : chosen, picked, picked is not null && rank == 1, rank, criteria, reason, Element(root, "holdout"));
    }

    private static Found FromNoTradeRecipe(JsonElement root, string sourceName, int rank)
    {
        if (!root.TryGetProperty("rule", out var rule) || rule.ValueKind != JsonValueKind.Object || Text(rule, "type") != RuleCatalog.NoTrade)
        {
            throw new TrialRecipeException(
                $"{sourceName} is a recipe that trades already (not no-trade): the search wrote it because its candidate passed. Upload it as it is.");
        }

        if (!root.TryGetProperty("evidence", out var evidence) || evidence.ValueKind != JsonValueKind.Object)
        {
            throw new TrialRecipeException($"{sourceName} has no evidence: it was not written by the search");
        }

        if (rank != 1)
        {
            throw new TrialRecipeException(
                $"a no-trade {SearchReportWriter.RecipeFileName} keeps only the top ranked candidate; for rank {rank} give {SearchReportWriter.RankingFile} of the same search");
        }

        var isPicked = evidence.TryGetProperty("picked", out var picked) && picked.ValueKind == JsonValueKind.Object;
        if (!isPicked && !(evidence.TryGetProperty("bestRanked", out picked) && picked.ValueKind == JsonValueKind.Object))
        {
            throw new TrialRecipeException($"{sourceName}'s evidence has no candidate (no picked, no bestRanked): the search ranked none, so there is nothing to try");
        }

        var holding = evidence.TryGetProperty("holding", out var h) && h.ValueKind == JsonValueKind.Object;
        return Make(
            root,
            "no-trade-recipe",
            picked,
            holding,
            chosenKey: null,
            pickedKey: null,
            isPicked,
            rank,
            Element(evidence, "criteriaNotMet"),
            Text(evidence, "reason"),
            Element(evidence, "holdout"));
    }

    private static Found Make(
        JsonElement root,
        string kind,
        JsonElement candidate,
        bool holding,
        string? chosenKey,
        string? pickedKey,
        bool isPicked,
        int rank,
        JsonElement? criteria,
        string? reason,
        JsonElement? holdout)
    {
        var lines = new List<string>();
        if (rank > 1)
        {
            lines.Add($"{RankCriterion} {rank} (needs 1: only the top ranked candidate is checked against the export criteria)");
        }

        if (criteria is { ValueKind: JsonValueKind.Array } list)
        {
            foreach (var item in list.EnumerateArray())
            {
                lines.Add((rank > 1 ? "top ranked: " : "") + $"{Text(item, "name")} {Text(item, "actual")} (needs {Text(item, "required")})");
            }
        }

        // The held-back result is this candidate's only when it is the picked one.
        return new Found(kind, root, candidate, holding, chosenKey, pickedKey, isPicked, criteria, reason, isPicked ? holdout : null, lines);
    }

    /// <summary>The candidate as the search had it: a rule type and its numbers, or a block combination from its flat numbers.</summary>
    public static (string RuleType, IReadOnlyDictionary<string, decimal> Numbers, BlockRuleSetting? Blocks) ReadCandidate(JsonElement candidate)
    {
        var ruleType = Text(candidate, "ruleType") ?? throw new TrialRecipeException("the candidate has no ruleType");
        if (!candidate.TryGetProperty("numbers", out var numbersElement) || numbersElement.ValueKind != JsonValueKind.Object)
        {
            throw new TrialRecipeException("the candidate has no numbers");
        }

        var numbers = new SortedDictionary<string, decimal>(StringComparer.Ordinal);
        foreach (var number in numbersElement.EnumerateObject())
        {
            if (number.Value.ValueKind != JsonValueKind.Number || !number.Value.TryGetDecimal(out var value))
            {
                throw new TrialRecipeException($"the candidate's number {number.Name} is not a number");
            }

            numbers[number.Name] = value;
        }

        if (ruleType != BlockCatalog.RuleType)
        {
            if (!RuleCatalog.TryGet(ruleType, out var type) || type.Check(numbers) is not null)
            {
                throw new TrialRecipeException($"the candidate's rule {ruleType} with these numbers is not one the server knows");
            }

            return (ruleType, numbers, null);
        }

        var structure = Text(candidate, "structure") ?? throw new TrialRecipeException("the block combination has no structure");
        var at = structure.IndexOf('@', StringComparison.Ordinal);
        var entryNames = (at < 0 ? structure : structure[..at]).Split('&');
        var entries = new List<EntryBlockSetting>();
        foreach (var name in entryNames)
        {
            if (!BlockCatalog.TryGetAnyEntry(name, out _))
            {
                throw new TrialRecipeException($"the combination's entry block {name} is not one the server knows");
            }

            var prefix = name + ".";
            entries.Add(new EntryBlockSetting(
                name,
                numbers.Where(n => n.Key.StartsWith(prefix, StringComparison.Ordinal)).ToDictionary(n => n.Key[prefix.Length..], n => n.Value, StringComparer.Ordinal)));
        }

        const string holdingPrefix = "holding.";
        var exit = numbers.Where(n => !n.Key.Contains('.', StringComparison.Ordinal)).ToDictionary(n => n.Key, n => n.Value, StringComparer.Ordinal);
        var known = entries.Sum(e => e.Numbers.Count) + exit.Count + numbers.Count(n => n.Key.StartsWith(holdingPrefix, StringComparison.Ordinal));
        if (known != numbers.Count)
        {
            throw new TrialRecipeException("the combination has numbers of a block not in its structure");
        }

        var optional = new List<string>();
        if (candidate.TryGetProperty("optionalExits", out var exits) && exits.ValueKind == JsonValueKind.Array)
        {
            optional.AddRange(exits.EnumerateArray().Select(e => e.GetString() ?? string.Empty));
        }

        var setting = new BlockRuleSetting(entries, exit, optional);
        if (Text(candidate, "holding") is { } styleName)
        {
            var style = HoldingCatalog.StyleOf(styleName) ?? throw new TrialRecipeException($"the holding style {styleName} is not one the server knows");
            var rebalance = Text(candidate, "rebalance") is { } cadenceName
                ? HoldingCatalog.CadenceOf(cadenceName) ?? throw new TrialRecipeException($"the rebalance {cadenceName} is not one the server knows")
                : (RebalanceCadence?)null;
            var holdingNumbers = numbers.Where(n => n.Key.StartsWith(holdingPrefix, StringComparison.Ordinal))
                .ToDictionary(n => n.Key[holdingPrefix.Length..], n => n.Value, StringComparer.Ordinal);
            setting = setting with { Holding = new HoldingSetting(style, holdingNumbers, rebalance) };
        }
        else if (at >= 0)
        {
            throw new TrialRecipeException($"the structure {structure} names a holding style but the candidate has none");
        }

        if (BlockCatalog.Check(setting) is { } blockProblem)
        {
            throw new TrialRecipeException($"the combination read back is not one the server accepts: {blockProblem}");
        }

        var flat = RuleSearch.FlatNumbers(setting);
        if (flat.Count != numbers.Count || flat.Any(n => !numbers.TryGetValue(n.Key, out var v) || v != n.Value))
        {
            throw new TrialRecipeException("the combination read back does not have the candidate's numbers");
        }

        return (BlockCatalog.RuleType, flat, setting);
    }

    private static byte[] Write(RecipeRule rule, RecipeStamp stamp, Found found, int rank, string sourceName, byte[] source)
    {
        using var stream = new MemoryStream();
        using (var json = SearchReportWriter.NewRecipeWriter(stream))
        {
            json.WriteStartObject();
            SearchReportWriter.WriteHead(json, rule, stamp);
            SearchReportWriter.WriteRule(json, rule);
            json.WriteStartObject("evidence");
            json.WriteString("trial", Notice);
            json.WriteBoolean("passedExportCriteria", false);
            json.WriteString("note", SearchReportWriter.NoPromise);
            json.WriteStartObject("source");
            json.WriteString("kind", found.Kind);
            json.WriteString("file", sourceName);
            json.WriteString("sha256", Convert.ToHexStringLower(SHA256.HashData(source)));
            json.WriteEndObject();
            json.WriteNumber("rank", rank);
            if (found.Reason is { } reason)
            {
                json.WriteString("searchNoTradeReason", reason);
            }

            json.WriteStartArray("criteriaNotMet");
            if (rank > 1)
            {
                json.WriteStartObject();
                json.WriteString("name", RankCriterion);
                json.WriteBoolean("met", false);
                json.WriteString("actual", rank.ToString(CultureInfo.InvariantCulture));
                json.WriteString("required", "1 (only the top ranked candidate is checked against the export criteria)");
                json.WriteEndObject();
            }
            else if (found.CriteriaNotMet is { ValueKind: JsonValueKind.Array } notMet)
            {
                foreach (var item in notMet.EnumerateArray())
                {
                    item.WriteTo(json);
                }
            }

            json.WriteEndArray();
            if (rank > 1 && found.CriteriaNotMet is { } topNotMet)
            {
                json.WritePropertyName("topRankedCriteriaNotMet");
                topNotMet.WriteTo(json);
            }

            Copy(json, found.Root, "deflatedSharpe", found.Kind == "search-ranking" ? null : "evidence");
            Copy(json, found.Root, "period", found.Kind == "search-ranking" ? null : "evidence");
            Copy(json, found.Root, "holdoutPeriod", found.Kind == "search-ranking" ? null : "evidence");
            Copy(json, found.Root, "longHistoryGate", found.Kind == "search-ranking" ? null : "evidence");
            if (found.Holdout is { } holdout)
            {
                json.WritePropertyName("holdout");
                holdout.WriteTo(json);
            }

            json.WritePropertyName("candidate");
            found.Candidate.WriteTo(json);
            json.WriteEndObject();
            json.WriteEndObject();
        }

        stream.WriteByte((byte)'\n');
        return stream.ToArray();
    }

    private static void Copy(Utf8JsonWriter json, JsonElement root, string name, string? under)
    {
        var from = root;
        if (under is not null && !(root.TryGetProperty(under, out from) && from.ValueKind == JsonValueKind.Object))
        {
            return;
        }

        if (from.TryGetProperty(name, out var value))
        {
            json.WritePropertyName(name);
            value.WriteTo(json);
        }
    }

    private static string? Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static JsonElement? Element(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) ? value : null;
}
