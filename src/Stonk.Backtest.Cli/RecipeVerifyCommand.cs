using System.Globalization;
using Stonk.Core.MarketData;
using Stonk.Core.Models;
using Stonk.Core.Rules;

namespace Stonk.Backtest.Cli;

/// <summary>
/// <c>recipe verify &lt;file&gt;</c>: the check the server's recipe fetch runs before it may
/// replace the recipe in use (the worker's <c>recipe verify</c>, docs/recipes.md): the shared
/// <see cref="RecipeFile"/> check, and not already past its last valid day. It uses only
/// Stonk.Core, so the research tool needs no broker code for it. Same one-line output and exit
/// codes as the worker's command; a test holds the two together.
/// </summary>
public static class RecipeVerifyCommand
{
    public const int ExitOk = 0;
    public const int ExitNotUsable = 1;
    public const int ExitUsage = 2;

    public static int Run(string[] args, TextWriter output, TextWriter error, TimeProvider time)
    {
        if (args.Length != 2 || args[0] != "verify")
        {
            error.WriteLine("사용법 오류: 쓸 수 있는 명령은 'recipe verify <레시피 파일>' 입니다.");
            return ExitUsage;
        }

        var read = RecipeFile.Read(args[1]);
        if (read.Recipe is not { } recipe)
        {
            output.WriteLine($"refused: {(read.Problem ?? "unreadable").ReplaceLineEndings(" ")}");
            return ExitNotUsable;
        }

        var today = DateOnly.FromDateTime(
            TimeZoneInfo.ConvertTime(time.GetUtcNow(), MarketTimeZone.Resolve(new RiskConfig().MarketSession.TimeZoneId)).DateTime);
        if (recipe.ValidTo < today)
        {
            output.WriteLine($"refused: recipe {recipe.Id} ended on {recipe.ValidTo:yyyy-MM-dd}, before today ({today:yyyy-MM-dd})");
            return ExitNotUsable;
        }

        output.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"ok id={recipe.Id} sha256={recipe.Sha256} rule={recipe.RuleType} valid={recipe.ValidFrom:yyyy-MM-dd}..{recipe.ValidTo:yyyy-MM-dd}"));
        return ExitOk;
    }
}
