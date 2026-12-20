using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Stonk.Core.MarketData;
using Stonk.Core.Models;
using Stonk.Core.Rules;
using Stonk.Core.Trading;

namespace Stonk.Worker.Recipes;

/// <summary>
/// <c>Stonk.Worker recipe check [&lt;file&gt;]</c>: reads a recipe with the worker's own
/// checks and says whether the worker would trade by it today, and if not, why.
/// Without a file it reads the one the worker is set to (<c>Recipes:FilePath</c>).
///
/// <c>Stonk.Worker recipe verify &lt;file&gt;</c>: the check the server's recipe fetch
/// (deploy/linux/stonk-recipe-fetch) runs on a download before it may replace the
/// recipe in use: the worker's own <see cref="RecipeFile"/> check, and not already
/// past its last valid day. It reads no settings and no environment (the fetch
/// cannot see the worker's), and prints one line a script can read.
///
/// Neither starts the trading loop, and neither has an order code path.
/// </summary>
public static class RecipeCommand
{
    public const string Name = "recipe";

    public const int ExitOk = 0;
    public const int ExitNotUsable = 1;
    public const int ExitUsage = 2;

    public static int Run(string[] args, TextWriter output, TextWriter error, IServiceProvider? services = null)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);

        if (args.Length == 2 && args[0] == "verify")
        {
            return Verify(args[1], output, services?.GetService<TimeProvider>() ?? TimeProvider.System);
        }

        if (args.Length == 0 || args[0] != "check" || args.Length > 2)
        {
            error.WriteLine("사용법 오류: 쓸 수 있는 명령은 'recipe check [<레시피 파일>]', 'recipe verify <레시피 파일>' 입니다.");
            return ExitUsage;
        }

        IHost? ownHost = null;
        try
        {
            if (services is null)
            {
                ownHost = WorkerCommandHost.Build();
                services = ownHost.Services;
            }

            var path = args.Length == 2 ? args[1] : services.GetRequiredService<IOptions<RecipeOptions>>().Value.FilePath;
            var gate = services.GetRequiredService<OrderSubmissionGate>();
            var risk = services.GetRequiredService<IOptions<RiskConfig>>().Value;
            var time = services.GetRequiredService<TimeProvider>();
            var today = DateOnly.FromDateTime(
                TimeZoneInfo.ConvertTime(time.GetUtcNow(), MarketTimeZone.Resolve(risk.MarketSession.TimeZoneId)).DateTime);

            output.WriteLine($"레시피 파일: {(string.IsNullOrWhiteSpace(path) ? "(설정 없음: Recipes__FilePath)" : path)}");
            var read = RecipeFile.Read(path, acceptHoldingFormat: true);
            if (read.Recipe is not { } recipe)
            {
                output.WriteLine($"쓸 수 없음: {read.Problem}");
                output.WriteLine("워커는 매매하지 않습니다.");
                return ExitNotUsable;
            }

            output.WriteLine($"읽음: {recipe.Describe()}");
            var buy = RuleSettings.FromRisk(risk).BudgetPerBuy.ToString("N0", CultureInfo.InvariantCulture);
            if (recipe.Blocks?.Holding is { } holding)
            {
                output.WriteLine(holding.TargetPositions is { } target
                    ? $"매수 한 번의 크기: Risk:MaxSingleOrderAmount ({buy}원), 주문 가능 현금, 평가 금액 ÷ targetPositions({target}) 가운데 가장 작은 쪽."
                    : $"매수 한 번의 크기: Risk:MaxSingleOrderAmount ({buy}원)와 주문 가능 현금 가운데 작은 쪽. 레시피가 정하지 않습니다.");
                if (holding.IsMultiDay)
                {
                    output.WriteLine("형식 3, 여러 날 보유: 15:15 정리는 이 규칙이 산 것을 팔지 않습니다. 규칙 자신의 청산으로 팔거나, 'Stonk.Worker positions close-all'로 모두 팝니다.");
                    output.WriteLine(holding.PositionWeightPercent is { } weight
                        ? $"종목 비중 한도: 레시피의 positionWeightPercent {weight.ToString("0.##", CultureInfo.InvariantCulture)}% (Risk:MaxPositionWeightPercent 대신). 보유 종목 수와 익일 이월 합계 한도는 서버 설정 그대로입니다."
                        : $"종목 비중 한도: Risk:MaxPositionWeightPercent {risk.MaxPositionWeightPercent.ToString("0.##", CultureInfo.InvariantCulture)}% (레시피에 positionWeightPercent가 없음).");
                }

                var market = services.GetService<IOptions<Stonk.Worker.MarketData.MarketDataOptions>>()?.Value;
                if (market is { DailyBarsEnabled: false })
                {
                    output.WriteLine("주의: MarketData__DailyBarsEnabled가 꺼져 있어 일봉이 없습니다. 일봉 블록은 거짓이고, 날을 넘기는 청산(손절, 목표 수익, 보유 일수 등)은 판단하지 못합니다.");
                }

                if (market is { PreviousCloseBasePriceEnabled: true, BasePriceEstimateEnabled: false })
                {
                    output.WriteLine("주의: 기준가 스위치가 켜져 있고 아침 추정이 꺼져 있어, 계수 표가 덮지 않는 날은 기준가를 모릅니다. 그날 일봉으로 판단하는 매수·청산은 건너뜁니다.");
                }
            }
            else
            {
                output.WriteLine($"매수 한 번의 크기: Risk:MaxSingleOrderAmount ({buy}원)와 주문 가능 현금 가운데 작은 쪽. 레시피가 정하지 않습니다.");
            }

            var ok = true;
            if (recipe.CheckDate(today) is { } outside)
            {
                output.WriteLine($"오늘({today:yyyy-MM-dd}) 쓸 수 없음: {outside}");
                ok = false;
            }

            if (!gate.IsDryRun)
            {
                output.WriteLine("DryRun이 꺼져 있습니다: 레시피는 가상 체결(DryRun 켜짐)에서만 씁니다. 워커는 이 레시피로 매매하지 않습니다.");
                ok = false;
            }

            output.WriteLine(ok
                ? "워커는 오늘 이 레시피의 규칙으로 가상 매매합니다 (DryRun, 주문을 보내지 않음)."
                : "워커는 매매하지 않습니다.");
            return ok ? ExitOk : ExitNotUsable;
        }
        finally
        {
            ownHost?.Dispose();
        }
    }

    /// <summary>
    /// One line: <c>ok id=… sha256=… rule=… valid=…..…</c> (exit 0), or <c>refused: …</c>
    /// (exit 1). Today is the market's date in the default market time zone; a recipe
    /// that starts later is accepted (the worker waits for its first day), one that
    /// has already ended is not.
    /// </summary>
    private static int Verify(string path, TextWriter output, TimeProvider time)
    {
        var read = RecipeFile.Read(path, acceptHoldingFormat: true);
        if (read.Recipe is not { } recipe)
        {
            output.WriteLine($"refused: {OneLine(read.Problem)}");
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
            $"ok id={recipe.Id} sha256={recipe.Sha256} rule={recipe.RuleType} valid={recipe.ValidFrom:yyyy-MM-dd}..{recipe.ValidTo:yyyy-MM-dd}{FormatTag(recipe)}"));
        return ExitOk;
    }

    /// <summary>
    /// The end of the verify line for a format 3 recipe (<c> format=3</c>); nothing for formats 1 and 2, whose line is as
    /// it always was. The research tool's <c>recipe verify</c> prints the same.
    /// </summary>
    public static string FormatTag(Recipe recipe) =>
        (recipe ?? throw new ArgumentNullException(nameof(recipe))).FormatVersion == RecipeFile.HoldingFormatVersion ? " format=3" : string.Empty;

    private static string OneLine(string? text) =>
        (text ?? "unreadable").ReplaceLineEndings(" ");
}
