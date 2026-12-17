using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Stonk.Core.Interfaces;

namespace Stonk.Core.Rules;

/// <summary>
/// A recipe ("레시피"): which known rule type to run, with which numbers, on which
/// days. It holds no code and cannot change any limit of the server (RiskGuard's
/// limits, DryRun, the kill switch, the order caps, the flatten time): those are
/// not in the format at all. The format is in docs/recipes.md.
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
    /// <summary>Why the recipe may not trade on <paramref name="marketDate"/>, or <c>null</c> when it may.</summary>
    public string? CheckDate(DateOnly marketDate) =>
        marketDate < ValidFrom || marketDate > ValidTo
            ? $"recipe {Id} is valid {ValidFrom:yyyy-MM-dd}..{ValidTo:yyyy-MM-dd}, not on {marketDate:yyyy-MM-dd}"
            : null;

    /// <summary>The rule this recipe describes, sized by the server's own settings.</summary>
    public ITradingStrategy CreateRule(RuleSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (!RuleCatalog.TryGet(RuleType, out var type))
        {
            throw new InvalidOperationException($"Unknown rule type {RuleType}.");
        }

        return type.Create(Numbers, settings with { RecipeId = Id });
    }

    /// <summary>One line for the log: id, rule, numbers, dates and file hash.</summary>
    public string Describe() => string.Create(
        CultureInfo.InvariantCulture,
        $"id={Id}, rule={RuleType}, numbers=[{string.Join(", ", Numbers.OrderBy(n => n.Key, StringComparer.Ordinal).Select(n => $"{n.Key}={n.Value}"))}], " +
        $"valid={ValidFrom:yyyy-MM-dd}..{ValidTo:yyyy-MM-dd}, sha256={Sha256[..12]}");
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
    public const int FormatVersion = 1;

    /// <summary>A recipe is a few hundred bytes; a much larger file is not one.</summary>
    public const int MaxBytes = 64 * 1024;

    private static readonly string[] TopLevel = ["kind", "formatVersion", "id", "createdAt", "validFrom", "validTo", "rule", "evidence"];

    /// <summary>Reads the recipe at <paramref name="path"/>. Never throws for a bad or missing file.</summary>
    public static RecipeReadResult Read(string path)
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

        return Parse(bytes);
    }

    /// <summary>Parses and checks a recipe from the file's bytes.</summary>
    public static RecipeReadResult Parse(byte[] bytes)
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
            return ParseRoot(document.RootElement, sha);
        }
        catch (JsonException ex)
        {
            return RecipeReadResult.Fail($"recipe is not valid JSON: {ex.Message}");
        }
    }

    public static RecipeReadResult Parse(string json) => Parse(Encoding.UTF8.GetBytes(json ?? throw new ArgumentNullException(nameof(json))));

    private static RecipeReadResult ParseRoot(JsonElement root, string sha)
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

        if (formatVersion != FormatVersion)
        {
            return RecipeReadResult.Fail($"recipe format version {formatVersion} is not known (this program reads version {FormatVersion})");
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
            if (numbersElement.ValueKind != JsonValueKind.Object)
            {
                return RecipeReadResult.Fail("recipe rule numbers must be an object");
            }

            if (Properties(numbersElement, out var numberProps) is { } numberDuplicate)
            {
                return RecipeReadResult.Fail(numberDuplicate);
            }

            foreach (var (name, value) in numberProps)
            {
                if (value.ValueKind != JsonValueKind.Number || !value.TryGetDecimal(out var number))
                {
                    return RecipeReadResult.Fail($"recipe number {name} is not a number");
                }

                numbers[name] = number;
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

        // Evidence is kept as text for the log and the reports only.
        var evidence = props.TryGetValue("evidence", out var evidenceElement) ? evidenceElement.GetRawText() : null;

        return new RecipeReadResult(
            new Recipe(formatVersion, id, createdAt, validFrom, validTo, typeName, numbers, evidence, sha),
            null);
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
