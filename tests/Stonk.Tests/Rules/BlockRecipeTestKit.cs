using System.Text.Json;

namespace Stonk.Tests.Rules;

/// <summary>Format 2 recipes (block combinations) for the tests. Every number here is made up.</summary>
internal static class BlockRecipeTestKit
{
    /// <summary>One entry block as a recipe writes it.</summary>
    public static Dictionary<string, object?> Block(string name, params (string Name, object Value)[] numbers) => new()
    {
        ["block"] = name,
        ["numbers"] = numbers.ToDictionary(n => n.Name, n => (object?)n.Value)
    };

    /// <summary>The exit numbers most tests use.</summary>
    public static Dictionary<string, object?> ExitNumbers(decimal takeProfit = 1.5m, decimal stopLoss = 1.0m, int exitBy = 330) => new()
    {
        ["takeProfitPercent"] = takeProfit,
        ["stopLossPercent"] = stopLoss,
        ["exitByMinute"] = exitBy
    };

    /// <summary>
    /// A format 2 recipe file's text: by default a VWAP dip after an oversold fall
    /// with the VWAP target on. Change any part through the optional arguments.
    /// </summary>
    public static string BlocksJson(
        IReadOnlyList<Dictionary<string, object?>>? entry = null,
        Dictionary<string, object?>? exitNumbers = null,
        bool? previousCloseTarget = false,
        bool? vwapTarget = true,
        string id = "test-blocks-1",
        string validFrom = "2026-12-01",
        string validTo = "2026-12-31",
        object? formatVersion = null,
        string type = "blocks",
        Action<Dictionary<string, object?>>? editRule = null,
        Action<Dictionary<string, object?>>? editExit = null,
        Action<Dictionary<string, object?>>? edit = null)
    {
        var exit = new Dictionary<string, object?> { ["numbers"] = exitNumbers ?? ExitNumbers() };
        if (previousCloseTarget is { } previous)
        {
            exit["previousCloseTarget"] = previous;
        }

        if (vwapTarget is { } vwap)
        {
            exit["vwapTarget"] = vwap;
        }

        editExit?.Invoke(exit);
        var rule = new Dictionary<string, object?>
        {
            ["type"] = type,
            ["entry"] = entry ?? new[]
            {
                Block("oversold-rebound", ("dropPercent", 2.0m), ("reboundPercent", 0.5m)),
                Block("vwap-below", ("distancePercent", 0.3m))
            },
            ["exit"] = exit
        };
        editRule?.Invoke(rule);
        var root = new Dictionary<string, object?>
        {
            ["kind"] = "stonk-recipe",
            ["formatVersion"] = formatVersion ?? 2,
            ["id"] = id,
            ["createdAt"] = "2026-12-15T18:00:00+09:00",
            ["validFrom"] = validFrom,
            ["validTo"] = validTo,
            ["rule"] = rule,
            ["evidence"] = new Dictionary<string, object?> { ["note"] = "test recipe, made-up numbers, never tested on any data" }
        };
        edit?.Invoke(root);
        return JsonSerializer.Serialize(root, new JsonSerializerOptions { WriteIndented = true });
    }
}
