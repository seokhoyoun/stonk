using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Stonk.Worker.Orders;

/// <summary>
/// <c>Stonk.Worker positions close-all</c> (docs/holding-period.md 6.2): asks the running worker to sell every holding
/// of the program now, the multi-day ones too. It writes the request file (<c>Worker:CloseAllRequestFile</c>) and
/// exits; the worker does the selling on its one order road (RiskGuard, order records, DryRun gate), the virtual
/// account's holdings while DryRun is on. It sends no order itself and reads no key.
///
/// <c>Stonk.Worker positions close-all --cancel</c> withdraws a request the worker has not finished.
/// </summary>
public static class PositionsCommand
{
    public const string Name = "positions";

    public const int ExitOk = 0;
    public const int ExitFailed = 1;
    public const int ExitUsage = 2;

    public static int Run(string[] args, TextWriter output, TextWriter error, IServiceProvider? services = null)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);

        var cancel = args.Length == 2 && args[1] == "--cancel";
        if (args.Length is < 1 or > 2 || args[0] != "close-all" || (args.Length == 2 && !cancel))
        {
            error.WriteLine("사용법 오류: 쓸 수 있는 명령은 'positions close-all', 'positions close-all --cancel' 입니다.");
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

            var path = services.GetRequiredService<IOptions<WorkerOptions>>().Value.CloseAllRequestFile;
            if (string.IsNullOrWhiteSpace(path))
            {
                error.WriteLine("Worker:CloseAllRequestFile이 비어 있어 요청을 남길 수 없습니다.");
                return ExitFailed;
            }

            if (cancel)
            {
                if (!File.Exists(path))
                {
                    output.WriteLine($"거둘 요청이 없습니다 ({path}).");
                    return ExitOk;
                }

                File.Delete(path);
                output.WriteLine($"positions close-all 요청을 거뒀습니다 ({path}). 이미 낸 매도는 거두지 않습니다. 워커는 다음 판단부터 규칙에 다시 묻습니다.");
                return ExitOk;
            }

            var time = services.GetRequiredService<TimeProvider>();
            CloseAllRequest.Write(path, time.GetUtcNow());
            output.WriteLine($"positions close-all 요청을 남겼습니다: {path}");
            output.WriteLine("장이 열려 있으면 워커가 다음 판단(몇 초 안)부터 프로그램이 산 보유를 모두 주문 길로 팝니다 (DryRun이면 가상 보유). 장이 닫혀 있으면 다음 장 시작에 합니다.");
            output.WriteLine("그동안 규칙에는 묻지 않고, 다 팔리면 워커가 요청을 지우고 규칙에 다시 묻습니다. 로그: journalctl -u stonk-worker | grep -i close-all");
            return ExitOk;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            error.WriteLine($"요청 파일을 쓰거나 지울 수 없습니다: {ex.Message}");
            return ExitFailed;
        }
        finally
        {
            ownHost?.Dispose();
        }
    }
}
