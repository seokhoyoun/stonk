using Stonk.Core.MarketData;

namespace Stonk.Worker.MarketData;

/// <summary>
/// <c>Stonk.Worker bar-request verify &lt;file&gt;</c>: the check the server's bar request fetch
/// (deploy/linux/stonk-bar-request-fetch) runs on a download before it may replace the list of missing
/// minute bars in place (docs/bar-request-format.md). Everything it decides is Stonk.Core's
/// <see cref="BarRequestFile"/> (the check, today's Korean date, the one output line), the same code as the
/// research tool's <c>bar-request verify</c>, so both print the same line and exit with the same code.
/// It reads no settings and no environment (the fetch cannot see the worker's), does not start the trading
/// loop and has no order code path.
/// </summary>
public static class BarRequestCommand
{
    public const string Name = "bar-request";

    public const int ExitOk = 0;
    public const int ExitNotUsable = 1;
    public const int ExitUsage = 2;

    public static int Run(string[] args, TextWriter output, TextWriter error, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);
        if (args.Length != 2 || args[0] != "verify")
        {
            error.WriteLine("사용법 오류: 쓸 수 있는 명령은 'bar-request verify <목록 파일>' 입니다.");
            return ExitUsage;
        }

        var read = BarRequestFile.Read(args[1], BarRequestFile.KoreanToday(time ?? TimeProvider.System));
        output.WriteLine(BarRequestFile.Describe(read));
        return read.Request is null ? ExitNotUsable : ExitOk;
    }
}
