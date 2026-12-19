using Stonk.Core.MarketData;

namespace Stonk.Backtest.Cli;

/// <summary>
/// <c>adjustments verify &lt;file&gt;</c>: runs the same check the server's factor-table fetch unit
/// (deploy/linux/stonk-adjustments-fetch) runs on <c>factors.csv</c> before placing it
/// (docs/price-adjustment-format.md, docs/holding-period.md 5.4 and H3).
/// </summary>
public static class AdjustmentsVerifyCommand
{
    public const int ExitOk = 0;
    public const int ExitNotUsable = 1;
    public const int ExitUsage = 2;

    public static int Run(string[] args, TextWriter output, TextWriter error)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);
        if (args.Length != 2 || args[0] != "verify")
        {
            error.WriteLine("사용법 오류: 쓸 수 있는 명령은 'adjustments verify <계수 표 파일>' 입니다.");
            return ExitUsage;
        }

        var result = PriceAdjustmentFile.VerifyFile(args[1]);
        output.WriteLine(PriceAdjustmentFile.DescribeVerification(result));
        return result.Rows is null ? ExitNotUsable : ExitOk;
    }
}
