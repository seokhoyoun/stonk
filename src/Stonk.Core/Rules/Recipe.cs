using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Stonk.Core.Interfaces;
using Stonk.Core.Rules.Blocks;

namespace Stonk.Core.Rules;

/// <summary>
/// A recipe ("레시피"): which known rule type to run, with which numbers, on which
/// days. It holds no code and cannot change any limit of the server (RiskGuard's
/// limits, DryRun, the kill switch, the order caps, the flatten time): those are
/// not in the format at all. The format is in docs/recipes.md.
///
/// Format version 1 names a rule type of <see cref="RuleCatalog"/> and its numbers.
/// Format version 2 names a block combination (docs/rule-blocks.md 4.1): then
/// <see cref="RuleType"/> is <see cref="BlockCatalog.RuleType"/>, <see cref="Blocks"/>
/// holds the combination, and <see cref="Numbers"/> lists its numbers flat for the
/// log and the day's records (an entry block's as <c>&lt;block&gt;.&lt;number&gt;</c>,
/// the exit's under their own names).
/// </summary>
/// <param name="Evidence">
/// What the search says about the recipe (periods tested, results). Information
/// only: nothing in this program reads it to decide anything.
/// </param>
/// <param name="Sha256">SHA-256 of the file's bytes, in lower-case hex, to tell which file was used.</param>
public sealed record Recipe(
    int FormatVersion,
    string Id,
    DateTimeOffset CreatedAt,
    DateOnly ValidFrom,
    DateOnly ValidTo,
    string RuleType,
    IReadOnlyDictionary<string, decimal> Numbers,
    string? Evidence,
    string Sha256)
{
    /// <summary>The block combination of a format 2 recipe; <c>null</c> for format 1.</summary>
    public BlockRuleSetting? Blocks { get; init; }

    /// <summary>Why the recipe may not trade on <paramref name="marketDate"/>, or <c>null</c> when it may.</summary>
    public string? CheckDate(DateOnly marketDate) =>
        marketDate < ValidFrom || marketDate > ValidTo
            ? $"recipe {Id} is valid {ValidFrom:yyyy-MM-dd}..{ValidTo:yyyy-MM-dd}, not on {marketDate:yyyy-MM-dd}"
            : null;

    /// <summary>The rule this recipe describes, sized by the server's own settings.</summary>
    public ITradingStrategy CreateRule(RuleSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (Blocks is not null)
        {
            return BlockCatalog.Create(Blocks, settings with { RecipeId = Id });
        }

        if (!RuleCatalog.TryGet(RuleType, out var type))
        {
            throw new InvalidOperationException($"Unknown rule type {RuleType}.");
        }

        return type.Create(Numbers, settings with { RecipeId = Id });
    }

    /// <summary>One line for the log: id, rule, numbers, dates and file hash.</summary>
    public string Describe() => Blocks is not null ? DescribeBlocks(Blocks) : string.Create(
        CultureInfo.InvariantCulture,
        $"id={Id}, rule={RuleType}, numbers=[{string.Join(", ", Numbers.OrderBy(n => n.Key, StringComparer.Ordinal).Select(n => $"{n.Key}={n.Value}"))}], " +
        $"valid={ValidFrom:yyyy-MM-dd}..{ValidTo:yyyy-MM-dd}, sha256={Sha256[..12]}");

    private string DescribeBlocks(BlockRuleSetting blocks)
    {
        static string Numbers(IEnumerable<KeyValuePair<string, decimal>> numbers) => string.Join(
            ", ", numbers.OrderBy(n => n.Key, StringComparer.Ordinal).Select(n => string.Create(CultureInfo.InvariantCulture, $"{n.Key}={n.Value}")));

        var entry = string.Join(" & ", blocks.Entry.Select(e => $"{e.Block}{{{Numbers(e.Numbers)}}}"));
        var optional = blocks.OptionalExits.Count == 0 ? "none" : string.Join(", ", blocks.OptionalExits);
        var holding = blocks.Holding is not { } h
            ? string.Empty
            : $"holding={HoldingCatalog.NameOf(h.Kind)}{(h.Rebalance is { } c ? "/" + HoldingCatalog.NameOf(c) : string.Empty)}{{{Numbers(h.Numbers)}}}, ";
        return string.Create(
            CultureInfo.InvariantCulture,
            $"id={Id}, rule={RuleType}, {holding}entry=[{entry}], exit=[{Numbers(blocks.ExitNumbers)}], optionalExits=[{optional}], " +
            $"valid={ValidFrom:yyyy-MM-dd}..{ValidTo:yyyy-MM-dd}, sha256={Sha256[..12]}");
    }
}

/// <summary>The outcome of reading a recipe: the recipe, or why there is none.</summary>
public sealed record RecipeReadResult(Recipe? Recipe, string? Problem)
{
    public static RecipeReadResult Fail(string problem) => new(null, problem);
}

/// <summary>Reads and checks recipe files (docs/recipes.md). Anything it does not fully understand is refused.</summary>
public static partial class RecipeFile
{
    public const string Kind = "stonk-recipe";

    /// <summary>The format of a rule type and its numbers; what the search writes.</summary>
    public const int FormatVersion = 1;

    /// <summary>The format of a block combination (docs/rule-blocks.md 4.1).</summary>
    public const int BlocksFormatVersion = 2;

    /// <summary>
    /// The format of a block combination with a holding (docs/holding-period.md 4.1). Only the research tools read it
    /// (<c>acceptHoldingFormat</c>); the worker learns it in H8 and refuses it until then.
    /// </summary>
    public const int HoldingFormatVersion = 3;

    /// <summary>A recipe is a few hundred bytes; a much larger file is not one.</summary>
    public const int MaxBytes = 64 * 1024;

    private static readonly string[] TopLevel = ["kind", "formatVersion", "id", "createdAt", "validFrom", "validTo", "rule", "evidence"];

    /// <summary>Reads the recipe at <paramref name="path"/>. Never throws for a bad or missing file.</summary>
    /// <param name="acceptHoldingFormat">Also read format 3 (the research tools; the worker does not, H8).</param>
    public static RecipeReadResult Read(string path, bool acceptHoldingFormat = false)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return RecipeReadResult.Fail("no recipe path is set");
        }

        byte[] bytes;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
            {
                return RecipeReadResult.Fail($"no recipe file at {path}");
            }

            if (info.Length > MaxBytes)
            {
                return RecipeReadResult.Fail($"recipe file {path} is larger than {MaxBytes} bytes");
            }

            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var memory = new MemoryStream();
            stream.CopyTo(memory);
            bytes = memory.ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return RecipeReadResult.Fail($"recipe file {path} could not be read: {ex.Message}");
        }

        return Parse(bytes, acceptHoldingFormat);
    }

    /// <summary>Parses and checks a recipe from the file's bytes.</summary>
    /// <param name="acceptHoldingFormat">Also read format 3 (the research tools; the worker does not, H8).</param>
    public static RecipeReadResult Parse(byte[] bytes, bool acceptHoldingFormat = false)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        if (bytes.Length > MaxBytes)
        {
            return RecipeReadResult.Fail($"recipe is larger than {MaxBytes} bytes");
        }

        var sha = Convert.ToHexStringLower(SHA256.HashData(bytes));
        try
        {
            using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
                MaxDepth = 16
            });
            return ParseRoot(document.RootElement, sha, acceptHoldingFormat);
        }
        catch (JsonException ex)
        {
            return RecipeReadResult.Fail($"recipe is not valid JSON: {ex.Message}");
        }
    }

    public static RecipeReadResult Parse(string json, bool acceptHoldingFormat = false) =>
        Parse(Encoding.UTF8.GetBytes(json ?? throw new ArgumentNullException(nameof(json))), acceptHoldingFormat);

    private static RecipeReadResult ParseRoot(JsonElement root, string sha, bool acceptHoldingFormat)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            return RecipeReadResult.Fail("recipe is not a JSON object");
        }

        if (Properties(root, out var props) is { } duplicate)
        {
            return RecipeReadResult.Fail(duplicate);
        }

        var unknown = props.Keys.Where(k => !TopLevel.Contains(k)).Order(StringComparer.Ordinal).ToList();
        if (unknown.Count > 0)
        {
            return RecipeReadResult.Fail($"recipe has unknown field(s) {string.Join(", ", unknown)}");
        }

        if (!props.TryGetValue("kind", out var kind) || kind.ValueKind != JsonValueKind.String || kind.GetString() != Kind)
        {
            return RecipeReadResult.Fail($"recipe kind must be \"{Kind}\"");
        }

        if (!props.TryGetValue("formatVersion", out var version) || version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out var formatVersion))
        {
            return RecipeReadResult.Fail("recipe has no whole-number formatVersion");
        }

        if (formatVersion != FormatVersion && formatVersion != BlocksFormatVersion
            && !(acceptHoldingFormat && formatVersion == HoldingFormatVersion))
        {
            return RecipeReadResult.Fail(acceptHoldingFormat
                ? $"recipe format version {formatVersion} is not known (this program reads versions {FormatVersion}, {BlocksFormatVersion} and {HoldingFormatVersion})"
                : $"recipe format version {formatVersion} is not known (this program reads versions {FormatVersion} and {BlocksFormatVersion})");
        }

        if (!props.TryGetValue("id", out var idElement) || idElement.ValueKind != JsonValueKind.String || !IdPattern().IsMatch(idElement.GetString()!))
        {
            return RecipeReadResult.Fail("recipe id must be 1-64 characters of letters, digits, '.', '_' or '-'");
        }

        var id = idElement.GetString()!;

        if (!props.TryGetValue("createdAt", out var createdElement) || createdElement.ValueKind != JsonValueKind.String
            || !DateTimeOffset.TryParse(createdElement.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var createdAt)
            || !createdElement.GetString()!.Contains('T', StringComparison.Ordinal))
        {
            return RecipeReadResult.Fail("recipe createdAt must be a date and time with its offset, like 2026-12-18T16:00:00+09:00");
        }

        if (ReadDate(props, "validFrom") is not { } validFrom || ReadDate(props, "validTo") is not { } validTo)
        {
            return RecipeReadResult.Fail("recipe validFrom and validTo must be dates (YYYY-MM-DD)");
        }

        if (validTo < validFrom)
        {
            return RecipeReadResult.Fail("recipe validTo is before validFrom");
        }

        if (!props.TryGetValue("rule", out var rule) || rule.ValueKind != JsonValueKind.Object)
        {
            return RecipeReadResult.Fail("recipe has no rule object");
        }

        if (Properties(rule, out var ruleProps) is { } ruleDuplicate)
        {
            return RecipeReadResult.Fail(ruleDuplicate);
        }

        // Evidence is kept as text for the log and the reports only.
        var evidence = props.TryGetValue("evidence", out var evidenceElement) ? evidenceElement.GetRawText() : null;

        if (formatVersion is BlocksFormatVersion or HoldingFormatVersion)
        {
            return ParseBlocks(ruleProps, formatVersion, id, createdAt, validFrom, validTo, evidence, sha);
        }

        var unknownRule = ruleProps.Keys.Where(k => k is not ("type" or "numbers")).Order(StringComparer.Ordinal).ToList();
        if (unknownRule.Count > 0)
        {
            return RecipeReadResult.Fail($"recipe rule has unknown field(s) {string.Join(", ", unknownRule)}");
        }

        if (!ruleProps.TryGetValue("type", out var typeElement) || typeElement.ValueKind != JsonValueKind.String)
        {
            return RecipeReadResult.Fail("recipe rule has no type");
        }

        var typeName = typeElement.GetString()!;
        if (!RuleCatalog.TryGet(typeName, out var type))
        {
            return RecipeReadResult.Fail(
                $"rule type {typeName} is not known (this program knows {string.Join(", ", RuleCatalog.All.Select(t => t.Name))})");
        }

        var numbers = new Dictionary<string, decimal>(StringComparer.Ordinal);
        if (ruleProps.TryGetValue("numbers", out var numbersElement))
        {
            if (ReadNumbers(numbersElement, "recipe rule numbers", out numbers) is { } numbersProblem)
            {
                return RecipeReadResult.Fail(numbersProblem);
            }
        }
        else if (type.Numbers.Count > 0)
        {
            return RecipeReadResult.Fail("recipe rule has no numbers");
        }

        if (type.Check(numbers) is { } problem)
        {
            return RecipeReadResult.Fail(problem);
        }

        return new RecipeReadResult(
            new Recipe(formatVersion, id, createdAt, validFrom, validTo, typeName, numbers, evidence, sha),
            null);
    }

    /// <summary>
    /// The <c>rule</c> of a format 2 recipe: <c>type</c> <c>"blocks"</c>, <c>entry</c>
    /// (1 to <see cref="BlockCatalog.MaxEntryBlocks"/> objects of <c>block</c> and
    /// <c>numbers</c>) and <c>exit</c> (<c>numbers</c>, and the optional exits
    /// <c>previousCloseTarget</c> and <c>vwapTarget</c> as true or false, false when
    /// left out). Anything else is refused, and the combination must pass
    /// <see cref="BlockCatalog.Check"/>.
    /// </summary>
    private static RecipeReadResult ParseBlocks(
        Dictionary<string, JsonElement> ruleProps,
        int formatVersion,
        string id,
        DateTimeOffset createdAt,
        DateOnly validFrom,
        DateOnly validTo,
        string? evidence,
        string sha)
    {
        if (!ruleProps.TryGetValue("type", out var typeElement) || typeElement.ValueKind != JsonValueKind.String)
        {
            return RecipeReadResult.Fail("recipe rule has no type");
        }

        var typeName = typeElement.GetString()!;
        if (typeName != BlockCatalog.RuleType)
        {
            return RecipeReadResult.Fail(
                $"recipe format version {formatVersion} is not known with rule type {typeName}: " +
                $"version {formatVersion} carries only rule type \"{BlockCatalog.RuleType}\" (a rule type and its numbers are version {FormatVersion})");
        }

        var withHolding = formatVersion == HoldingFormatVersion;
        var unknownRule = ruleProps.Keys
            .Where(k => k is not ("type" or "entry" or "exit") && !(withHolding && k == "holding"))
            .Order(StringComparer.Ordinal)
            .ToList();
        if (unknownRule.Count > 0)
        {
            return RecipeReadResult.Fail($"recipe rule has unknown field(s) {string.Join(", ", unknownRule)}");
        }

        if (!ruleProps.TryGetValue("entry", out var entryElement) || entryElement.ValueKind != JsonValueKind.Array)
        {
            return RecipeReadResult.Fail("recipe rule entry must be a list of entry blocks");
        }

        var entryCount = entryElement.GetArrayLength();
        if (entryCount == 0 || entryCount > BlockCatalog.MaxEntryBlocks)
        {
            return RecipeReadResult.Fail($"recipe rule entry needs 1 to {BlockCatalog.MaxEntryBlocks} entry blocks (got {entryCount})");
        }

        var entries = new List<EntryBlockSetting>(entryCount);
        foreach (var item in entryElement.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                return RecipeReadResult.Fail("recipe rule entry must hold objects of block and numbers");
            }

            if (Properties(item, out var itemProps) is { } itemDuplicate)
            {
                return RecipeReadResult.Fail(itemDuplicate);
            }

            var unknownItem = itemProps.Keys.Where(k => k is not ("block" or "numbers")).Order(StringComparer.Ordinal).ToList();
            if (unknownItem.Count > 0)
            {
                return RecipeReadResult.Fail($"recipe entry block has unknown field(s) {string.Join(", ", unknownItem)}");
            }

            if (!itemProps.TryGetValue("block", out var blockElement) || blockElement.ValueKind != JsonValueKind.String)
            {
                return RecipeReadResult.Fail("recipe entry block has no block name");
            }

            var blockName = blockElement.GetString()!;
            var knownBlock = withHolding ? BlockCatalog.TryGetAnyEntry(blockName, out _) : BlockCatalog.TryGetEntry(blockName, out _);
            if (!knownBlock)
            {
                var names = withHolding ? BlockCatalog.Entries.Concat(BlockCatalog.DailyEntries) : BlockCatalog.Entries;
                return RecipeReadResult.Fail(
                    $"entry block {blockName} is not known (this program knows {string.Join(", ", names.Select(t => t.Name))})");
            }

            if (!itemProps.TryGetValue("numbers", out var blockNumbers))
            {
                return RecipeReadResult.Fail($"recipe entry block {blockName} has no numbers");
            }

            if (ReadNumbers(blockNumbers, $"recipe entry block {blockName} numbers", out var numbers) is { } problem)
            {
                return RecipeReadResult.Fail(problem);
            }

            entries.Add(new EntryBlockSetting(blockName, numbers));
        }

        HoldingSetting? holding = null;
        if (withHolding)
        {
            if (!ruleProps.TryGetValue("holding", out var holdingElement))
            {
                return RecipeReadResult.Fail($"recipe format version {HoldingFormatVersion} needs rule holding");
            }

            if (ParseHolding(holdingElement, out holding) is { } holdingProblem)
            {
                return RecipeReadResult.Fail(holdingProblem);
            }
        }

        // Format 3's exit is optional: without one, nothing but time sells (and an open holding is never sold).
        Dictionary<string, JsonElement> exitProps;
        if (!ruleProps.TryGetValue("exit", out var exitElement))
        {
            if (!withHolding)
            {
                return RecipeReadResult.Fail("recipe rule has no exit object");
            }

            exitProps = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        }
        else if (exitElement.ValueKind != JsonValueKind.Object)
        {
            return RecipeReadResult.Fail("recipe rule has no exit object");
        }
        else if (Properties(exitElement, out exitProps) is { } exitDuplicate)
        {
            return RecipeReadResult.Fail(exitDuplicate);
        }

        var switches = new (string Field, string Block)[]
        {
            ("previousCloseTarget", BlockCatalog.PreviousCloseTarget),
            ("vwapTarget", BlockCatalog.VwapTarget)
        };
        var unknownExit = exitProps.Keys.Where(k => k != "numbers" && switches.All(s => s.Field != k)).Order(StringComparer.Ordinal).ToList();
        if (unknownExit.Count > 0)
        {
            return RecipeReadResult.Fail($"recipe rule exit has unknown field(s) {string.Join(", ", unknownExit)}");
        }

        Dictionary<string, decimal> exitNumbers;
        if (!exitProps.TryGetValue("numbers", out var exitNumbersElement))
        {
            if (!withHolding)
            {
                return RecipeReadResult.Fail("recipe rule exit has no numbers");
            }

            exitNumbers = new Dictionary<string, decimal>(StringComparer.Ordinal);
        }
        else if (ReadNumbers(exitNumbersElement, "recipe rule exit numbers", out exitNumbers) is { } exitProblem)
        {
            return RecipeReadResult.Fail(exitProblem);
        }

        var optional = new List<string>();
        foreach (var (field, block) in switches)
        {
            if (!exitProps.TryGetValue(field, out var on))
            {
                continue;
            }

            if (on.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                return RecipeReadResult.Fail($"recipe rule exit {field} must be true or false");
            }

            if (on.ValueKind == JsonValueKind.True)
            {
                optional.Add(block);
            }
        }

        var setting = new BlockRuleSetting(entries, exitNumbers, optional) { Holding = holding };
        if (BlockCatalog.Check(setting) is { } combinationProblem)
        {
            return RecipeReadResult.Fail(combinationProblem);
        }

        // Flat for the log, the status page and the day's virtual result.
        var flat = new Dictionary<string, decimal>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            foreach (var (name, value) in entry.Numbers)
            {
                flat[$"{entry.Block}.{name}"] = value;
            }
        }

        foreach (var (name, value) in exitNumbers)
        {
            flat[name] = value;
        }

        if (holding is not null)
        {
            foreach (var (name, value) in holding.Numbers)
            {
                flat[$"holding.{name}"] = value;
            }
        }

        return new RecipeReadResult(
            new Recipe(formatVersion, id, createdAt, validFrom, validTo, BlockCatalog.RuleType, flat, evidence, sha) { Blocks = setting },
            null);
    }

    /// <summary>
    /// Format 3's <c>rule.holding</c> (docs/holding-period.md 4.1): <c>kind</c>, optional <c>numbers</c> and, for
    /// <c>rebalance</c>, <c>rebalance</c>. Which numbers each kind takes is checked by <see cref="BlockCatalog.Check"/>.
    /// </summary>
    private static string? ParseHolding(JsonElement element, out HoldingSetting? holding)
    {
        holding = null;
        if (element.ValueKind != JsonValueKind.Object)
        {
            return "recipe rule holding must be an object";
        }

        if (Properties(element, out var props) is { } duplicate)
        {
            return duplicate;
        }

        var unknown = props.Keys.Where(k => k is not ("kind" or "numbers" or "rebalance")).Order(StringComparer.Ordinal).ToList();
        if (unknown.Count > 0)
        {
            return $"recipe rule holding has unknown field(s) {string.Join(", ", unknown)}";
        }

        if (!props.TryGetValue("kind", out var kindElement) || kindElement.ValueKind != JsonValueKind.String
            || HoldingCatalog.StyleOf(kindElement.GetString()) is not { } kind)
        {
            return "recipe rule holding kind must be one of \"same-day\", \"days\", \"rebalance\", \"open\"";
        }

        var numbers = new Dictionary<string, decimal>(StringComparer.Ordinal);
        if (props.TryGetValue("numbers", out var numbersElement)
            && ReadNumbers(numbersElement, "recipe rule holding numbers", out numbers) is { } numbersProblem)
        {
            return numbersProblem;
        }

        RebalanceCadence? cadence = null;
        if (props.TryGetValue("rebalance", out var cadenceElement))
        {
            if (cadenceElement.ValueKind != JsonValueKind.String || HoldingCatalog.CadenceOf(cadenceElement.GetString()) is not { } known)
            {
                return "recipe rule holding rebalance must be \"monthly\" or \"weekly\"";
            }

            cadence = known;
        }

        holding = new HoldingSetting(kind, numbers, cadence);
        return null;
    }

    /// <summary>A JSON object of numbers by name; a message when it is not one.</summary>
    private static string? ReadNumbers(JsonElement element, string what, out Dictionary<string, decimal> numbers)
    {
        numbers = new Dictionary<string, decimal>(StringComparer.Ordinal);
        if (element.ValueKind != JsonValueKind.Object)
        {
            return $"{what} must be an object";
        }

        if (Properties(element, out var numberProps) is { } numberDuplicate)
        {
            return numberDuplicate;
        }

        foreach (var (name, value) in numberProps)
        {
            if (value.ValueKind != JsonValueKind.Number || !value.TryGetDecimal(out var number))
            {
                return $"recipe number {name} is not a number";
            }

            numbers[name] = number;
        }

        return null;
    }

    private static DateOnly? ReadDate(Dictionary<string, JsonElement> props, string name) =>
        props.TryGetValue(name, out var element)
        && element.ValueKind == JsonValueKind.String
        && DateOnly.TryParseExact(element.GetString(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? date
            : null;

    /// <summary>The object's properties by name; a message when a name appears twice.</summary>
    private static string? Properties(JsonElement element, out Dictionary<string, JsonElement> properties)
    {
        properties = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
        {
            if (!properties.TryAdd(property.Name, property.Value))
            {
                return $"recipe has the field {property.Name} twice";
            }
        }

        return null;
    }

    [GeneratedRegex("^[A-Za-z0-9._-]{1,64}$")]
    private static partial Regex IdPattern();
}
