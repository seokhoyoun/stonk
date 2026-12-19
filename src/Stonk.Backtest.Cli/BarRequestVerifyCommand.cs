using Stonk.Core.MarketData;

namespace Stonk.Backtest.Cli;

/// <summary>
/// <c>bar-request verify &lt;file&gt;</c>: the check the server runs before it may replace the list of missing
/// minute bars in use (docs/bar-request-format.md). Everything it decides is in Stonk.Core's
/// <see cref="BarRequestFile"/> (the check, today's Korean date, the one output line), so the server's worker can run
/// the same code with the same output and exit codes (docs/magic-formula-history.md, 9, step 10).
/// </summary>
public static class BarRequestVerifyCommand
{
    public const int ExitOk = 0;
    public const int ExitNotUsable = 1;
    public const int ExitUsage = 2;

    public static int Run(string[] args, TextWriter output, TextWriter error, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);
        if (args.Length != 2 || args[0] != "verify")
        {
            error.WriteLine("사용법 오류: 쓸 수 있는 명령은 'bar-request verify <목록 파일>' 입니다.");
            return ExitUsage;
        }

        var read = BarRequestFile.Read(args[1], BarRequestFile.KoreanToday(time));
        output.WriteLine(BarRequestFile.Describe(read));
        return read.Request is null ? ExitNotUsable : ExitOk;
    }
}
