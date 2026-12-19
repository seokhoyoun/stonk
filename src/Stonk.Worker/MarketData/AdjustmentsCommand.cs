using Stonk.Core.MarketData;

namespace Stonk.Worker.MarketData;

/// <summary>
/// <c>Stonk.Worker adjustments verify &lt;file&gt;</c>: the check the server's factor-table fetch
/// (deploy/linux/stonk-adjustments-fetch) runs on a download before it may replace the price adjustment
/// table in place (docs/price-adjustment-format.md, docs/holding-period.md 5.4 and H3). Everything it
/// decides is Stonk.Core's <see cref="PriceAdjustmentFile.VerifyFile"/>, the same code as the research
/// tool's <c>adjustments verify</c>, so both print the same line and exit with the same code.
/// It reads no settings and no environment (the fetch cannot see the worker's), does not start the trading
/// loop and has no order code path.
/// </summary>
public static class AdjustmentsCommand
{
    public const string Name = "adjustments";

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
