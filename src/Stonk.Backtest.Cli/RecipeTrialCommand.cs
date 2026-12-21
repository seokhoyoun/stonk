using System.Globalization;
using System.Text.RegularExpressions;
using Stonk.Backtest.Search;
using Stonk.Core.MarketData;
using Stonk.Core.Models;
using Stonk.Core.Rules;

namespace Stonk.Backtest.Cli;

/// <summary>
/// <c>recipe from-ranking</c> and <c>recipe no-trade</c> (docs/recipes.md, "기준을 넘지 못한 후보를 가상 체결로 시험하기"):
/// a search candidate that did not pass, written as a recipe for a virtual-fill (DryRun) trial on the server
/// (<see cref="TrialRecipe"/>), and a no-trade recipe to go back. Each written file is then checked with
/// <see cref="RecipeVerifyCommand"/>, the worker's own check, and its one line printed.
/// </summary>
public static partial class RecipeTrialCommand
{
    public const string FromRanking = "from-ranking";
    public const string NoTrade = "no-trade";

    public static int Run(string[] args, TextWriter output, TextWriter error, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(args);
        Dictionary<string, string> options;
        try
        {
            options = Options(args[1..]);
        }
        catch (ArgumentException ex)
        {
            return Usage(error, ex.Message);
        }

        var allowed = args[0] == FromRanking
            ? new[] { "ranking", "rank", "out", "recipe-format", "id", "valid-from", "valid-to" }
            : ["out", "id", "valid-from", "valid-to"];
        if (options.Keys.FirstOrDefault(k => !allowed.Contains(k, StringComparer.Ordinal)) is { } unknown)
        {
            return Usage(error, $"--{unknown} 는 'recipe {args[0]}' 에 없는 옵션입니다.");
        }

        if (!options.TryGetValue("out", out var outPath))
        {
            return Usage(error, "--out <쓸 레시피 파일> 이 필요합니다.");
        }

        var zone = MarketTimeZone.Resolve(new RiskConfig().MarketSession.TimeZoneId);
        var now = TimeZoneInfo.ConvertTime(time.GetUtcNow(), zone);
        var today = DateOnly.FromDateTime(now.DateTime);
        if (!TryDate(options, "valid-from", today, out var validFrom) || !TryDate(options, "valid-to", validFrom.AddDays(RecipeStamp.DefaultValidCalendarDays - 1), out var validTo))
        {
            return Usage(error, "--valid-from, --valid-to 는 YYYY-MM-DD 입니다.");
        }

        if (validTo < validFrom)
        {
            return Usage(error, "--valid-to 가 --valid-from(기본 오늘)보다 이릅니다.");
        }

        byte[] bytes;
        if (args[0] == FromRanking)
        {
            if (!options.TryGetValue("ranking", out var sourcePath))
            {
                return Usage(error, "--ranking <search-ranking.json 또는 no-trade recipe.json> 이 필요합니다.");
            }

            var rank = 1;
            if (options.TryGetValue("rank", out var rankText) && (!int.TryParse(rankText, NumberStyles.None, CultureInfo.InvariantCulture, out rank) || rank < 1))
            {
                return Usage(error, "--rank 는 1 이상의 정수입니다.");
            }

            int? format = null;
            if (options.TryGetValue("recipe-format", out var formatText))
            {
                if (!int.TryParse(formatText, NumberStyles.None, CultureInfo.InvariantCulture, out var f))
                {
                    return Usage(error, "--recipe-format 은 1, 2, 3 가운데 하나입니다.");
                }

                format = f;
            }

            var id = TrialRecipe.IdPrefix + (options.TryGetValue("id", out var given)
                ? (given.StartsWith(TrialRecipe.IdPrefix, StringComparison.Ordinal) ? given[TrialRecipe.IdPrefix.Length..] : given)
                : string.Create(CultureInfo.InvariantCulture, $"r{rank}-{now:yyyyMMdd-HHmmss}"));
            if (!IdPattern().IsMatch(id))
            {
                return Usage(error, $"id {id} 는 영문자, 숫자, '.', '_', '-' 1~64자여야 합니다 ({TrialRecipe.IdPrefix} 포함).");
            }

            byte[] source;
            try
            {
                var info = new FileInfo(sourcePath);
                if (!info.Exists)
                {
                    error.WriteLine($"실패: {sourcePath} 가 없습니다.");
                    return RecipeVerifyCommand.ExitNotUsable;
                }

                source = File.ReadAllBytes(sourcePath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                error.WriteLine($"실패: {sourcePath} 를 읽지 못했습니다: {ex.Message}");
                return RecipeVerifyCommand.ExitNotUsable;
            }

            TrialRecipeResult result;
            try
            {
                result = TrialRecipe.Make(source, Path.GetFileName(sourcePath), rank, format, new RecipeStamp(id, now, validFrom, validTo));
            }
            catch (TrialRecipeException ex)
            {
                error.WriteLine("실패: " + ex.Message);
                return RecipeVerifyCommand.ExitNotUsable;
            }

            bytes = result.Bytes;
            output.WriteLine($"기준을 넘지 못한 후보의 가상 체결(DryRun) 시험 레시피입니다. 통과한 레시피가 아닙니다. 순위 {rank}, 형식 {result.Rule.FormatVersion}.");
            output.WriteLine(result.CriteriaNotMet.Count == 0
                ? "못 미친 기준: (파일에 적힌 것 없음)"
                : "못 미친 기준: " + string.Join("; ", result.CriteriaNotMet));
            if (result.Rule.FormatVersion == RecipeFile.HoldingFormatVersion)
            {
                output.WriteLine("형식 3: H8을 담은 서버만 받습니다. 서버의 계수 표와 일봉 설정에 따라 다르게 도는 곳은 docs/recipes.md 를 보십시오.");
            }
        }
        else
        {
            var id = options.TryGetValue("id", out var given) ? given : string.Create(CultureInfo.InvariantCulture, $"no-trade-{now:yyyyMMdd-HHmmss}");
            if (!IdPattern().IsMatch(id))
            {
                return Usage(error, $"id {id} 는 영문자, 숫자, '.', '_', '-' 1~64자여야 합니다.");
            }

            bytes = TrialRecipe.NoTrade(new RecipeStamp(id, now, validFrom, validTo));
            output.WriteLine("no-trade 레시피입니다: 서버는 이 레시피로 아무것도 사지 않습니다.");
        }

        try
        {
            var full = Path.GetFullPath(outPath);
            if (Path.GetDirectoryName(full) is { Length: > 0 } directory)
            {
                Directory.CreateDirectory(directory);
            }

            var temporary = full + ".tmp";
            File.WriteAllBytes(temporary, bytes);
            File.Move(temporary, full, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            error.WriteLine($"실패: {outPath} 에 쓰지 못했습니다: {ex.Message}");
            return RecipeVerifyCommand.ExitNotUsable;
        }

        output.WriteLine($"썼습니다: {outPath}");

        // The worker's check on the written file, and its one line ("ok id=... sha256=...").
        return RecipeVerifyCommand.Run(["verify", outPath], output, error, time);
    }

    private static int Usage(TextWriter error, string message)
    {
        error.WriteLine("사용법 오류: " + message);
        error.WriteLine(
            "  recipe from-ranking --ranking <search-ranking.json 또는 no-trade recipe.json> [--rank N] --out <파일> " +
            "[--recipe-format 1|2|3] [--id <뒷부분>] [--valid-from YYYY-MM-DD] [--valid-to YYYY-MM-DD]");
        error.WriteLine("  recipe no-trade --out <파일> [--id <id>] [--valid-from YYYY-MM-DD] [--valid-to YYYY-MM-DD]");
        return RecipeVerifyCommand.ExitUsage;
    }

    private static Dictionary<string, string> Options(string[] args)
    {
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < args.Length; i++)
        {
            if (!args[i].StartsWith("--", StringComparison.Ordinal) || args[i].Length == 2)
            {
                throw new ArgumentException($"알 수 없는 인자 {args[i]}");
            }

            if (i + 1 >= args.Length)
            {
                throw new ArgumentException($"{args[i]} 에 값이 없습니다.");
            }

            if (!options.TryAdd(args[i][2..], args[i + 1]))
            {
                throw new ArgumentException($"{args[i]} 가 두 번 있습니다.");
            }

            i++;
        }

        return options;
    }

    private static bool TryDate(Dictionary<string, string> options, string key, DateOnly fallback, out DateOnly value)
    {
        if (!options.TryGetValue(key, out var text))
        {
            value = fallback;
            return true;
        }

        return DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out value);
    }

    [GeneratedRegex("^[A-Za-z0-9._-]{1,64}$")]
    private static partial Regex IdPattern();
}
