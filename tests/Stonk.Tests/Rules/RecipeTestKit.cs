using System.Globalization;
using System.Text.Json;
using Stonk.Core.MarketData;
using Stonk.Core.Models;
using Stonk.Core.Strategies;

namespace Stonk.Tests.Rules;

/// <summary>Recipes and bars for the rule and recipe tests. Every number here is made up.</summary>
internal static class RecipeTestKit
{
    public static readonly Dictionary<string, object> OrbNumbers = new()
    {
        ["rangeMinutes"] = 15,
        ["takeProfitPercent"] = 1.0,
        ["stopLossPercent"] = 0.8,
        ["exitByMinute"] = 300
    };

    public static readonly Dictionary<string, object> ReboundNumbers = new()
    {
        ["dropPercent"] = 2.0,
        ["reboundPercent"] = 0.5,
        ["takeProfitPercent"] = 1.5,
        ["stopLossPercent"] = 1.0,
        ["exitByMinute"] = 360
    };

    /// <summary>A recipe file's text. Change any field through the optional arguments.</summary>
    public static string Json(
        string type = "opening-range-breakout",
        IDictionary<string, object>? numbers = null,
        string validFrom = "2026-12-01",
        string validTo = "2026-12-31",
        string id = "test-recipe-1",
        object? formatVersion = null,
        string kind = "stonk-recipe",
        Action<Dictionary<string, object?>>? edit = null)
    {
        var root = new Dictionary<string, object?>
        {
            ["kind"] = kind,
            ["formatVersion"] = formatVersion ?? 1,
            ["id"] = id,
            ["createdAt"] = "2026-12-15T18:00:00+09:00",
            ["validFrom"] = validFrom,
            ["validTo"] = validTo,
            ["rule"] = new Dictionary<string, object?>
            {
                ["type"] = type,
                ["numbers"] = numbers ?? (type == "oversold-rebound" ? ReboundNumbers : type == "no-trade" ? new Dictionary<string, object>() : OrbNumbers)
            },
            ["evidence"] = new Dictionary<string, object?>
            {
                ["note"] = "test recipe, made-up numbers, never tested on any data",
                ["searchPeriod"] = new[] { "2026-01-01", "2026-06-30" }
            }
        };
        edit?.Invoke(root);
        return JsonSerializer.Serialize(root, new JsonSerializerOptions { WriteIndented = true });
    }

    public static Dictionary<string, object> With(this IDictionary<string, object> numbers, string name, object? value)
    {
        var copy = new Dictionary<string, object>(numbers);
        if (value is null)
        {
            copy.Remove(name);
        }
        else
        {
            copy[name] = value;
        }

        return copy;
    }

    /// <summary>
    /// Every minute 09:00..15:29 of a symbol on its tick grid: a slow wave, up
    /// first (a break of the opening range), then a fall of a few percent and a
    /// rise again (an oversold rebound), with a small drift.
    /// </summary>
    public static List<MinuteBar> WaveDay(string symbol, DateOnly date, decimal basePrice, decimal tick, double phase = 0)
    {
        decimal P(int i) => basePrice + tick * (decimal)Math.Round(25 * Math.Sin((i / 25.0) + phase) + i / 12.0);
        var list = new List<MinuteBar>();
        for (var i = 0; i < 390; i++)
        {
            var open = P(i);
            var close = P(i + 1);
            list.Add(new MinuteBar(
                symbol, date, new TimeOnly(9, 0).AddMinutes(i), open, Math.Max(open, close) + tick, Math.Min(open, close) - tick, close, 5_000));
        }

        return list;
    }

    /// <summary>The context a rule gets after the last of <paramref name="bars"/> closed.</summary>
    public static StrategyContext Context(IReadOnlyList<MinuteBar> bars, decimal cash = 5_000_000m, Position? position = null)
    {
        var balance = new AccountBalance(
            cash, cash, cash, 0m, 0m, position is null ? [] : [position], DateTimeOffset.UnixEpoch);
        return StrategyContextFactory.Create(
            bars.ToList(), StrategyContextFactory.SummarizeBars(bars, null), balance, MarketTimeZone.Resolve("Asia/Seoul"));
    }

    public static Position Held(string symbol, int quantity, decimal average) =>
        new(symbol, string.Empty, quantity, average, average, average * quantity, 0m, 0m);

    public static string Hhmm(TimeOnly time) => time.ToString("HH\\:mm", CultureInfo.InvariantCulture);
}
