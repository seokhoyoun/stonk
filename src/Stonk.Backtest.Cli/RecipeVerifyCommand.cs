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
/// <para>
/// Since H8 the worker reads recipe format 3 (holding styles, docs/holding-period.md 4.1) too, and so does this check;
/// a format 3 file's line ends in <c>format=3</c>, as the worker's does. <c>recipe verify --research &lt;file&gt;</c>
/// is kept for the scripts written before H8 and does the same.
/// </para>
/// </summary>
public static class RecipeVerifyCommand
{
    public const int ExitOk = 0;
    public const int ExitNotUsable = 1;
    public const int ExitUsage = 2;

    /// <summary>Kept from before H8, when only it read format 3; now the same check as without it.</summary>
    public const string ResearchOption = "--research";

    public static int Run(string[] args, TextWriter output, TextWriter error, TimeProvider time)
    {
        var research = args.Length == 3 && args[1] == ResearchOption;
        if (args.Length is < 2 or > 3 || args[0] != "verify" || (args.Length == 3 && !research))
        {
            error.WriteLine($"사용법 오류: 쓸 수 있는 명령은 'recipe verify [{ResearchOption}] <레시피 파일>' 입니다.");
            return ExitUsage;
        }

        var read = RecipeFile.Read(args[^1], acceptHoldingFormat: true);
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

        var format = recipe.FormatVersion == RecipeFile.HoldingFormatVersion ? " format=3" : string.Empty;
        output.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"ok id={recipe.Id} sha256={recipe.Sha256} rule={recipe.RuleType} valid={recipe.ValidFrom:yyyy-MM-dd}..{recipe.ValidTo:yyyy-MM-dd}{format}"));
        return ExitOk;
    }
}
