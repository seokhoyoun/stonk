using System.Globalization;
using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Stonk.Broker.Toss;
using Stonk.Core.Interfaces;
using Stonk.Core.MarketData;
using Stonk.Core.Trading;
using Stonk.Worker.MarketData;

namespace Stonk.Worker.Broker;

/// <summary>
/// <c>Stonk.Worker broker check</c>: asks the broker a few read-only questions with
/// the worker's own settings and says, step by step, what works. It is what a
/// person runs on the server the first time (docs/server-setup.md).
///
/// It never sends, changes or cancels an order, and it prints no secret: no
/// token, no key, no account number or identifier, no balance.
/// </summary>
public static class BrokerCommand
{
    public const string Name = "broker";

    public const int ExitOk = 0;
    public const int ExitFailed = 1;
    public const int ExitUsage = 2;

    public static async Task<int> RunAsync(
        string[] args,
        TextWriter output,
        TextWriter error,
        IServiceProvider? services = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);

        if (args.Length == 0 || args[0] is "help" or "--help" or "-h")
        {
            output.Write(HelpText);
            return args.Length == 0 ? ExitUsage : ExitOk;
        }

        var allowSeparateToken = args.Skip(1).Contains("--allow-separate-token");
        if (args[0] != "check" || args.Skip(1).Any(a => a != "--allow-separate-token"))
        {
            error.WriteLine("사용법 오류: 쓸 수 있는 명령은 'broker check [--allow-separate-token]' 입니다.");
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

            return await CheckAsync(services, allowSeparateToken, output, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            ownHost?.Dispose();
        }
    }

    private static async Task<int> CheckAsync(
        IServiceProvider services,
        bool allowSeparateToken,
        TextWriter output,
        CancellationToken cancellationToken)
    {
        var broker = services.GetRequiredService<IBrokerInfo>();
        var gate = services.GetRequiredService<OrderSubmissionGate>();
        var options = services.GetRequiredService<IOptions<TossOptions>>().Value;
        var time = services.GetRequiredService<TimeProvider>();
        var failed = 0;

        output.WriteLine($"브로커: {broker.Name} (모드 {broker.Mode}: 실전 계좌용 API. 모의투자 서버는 없습니다)");
        output.WriteLine(gate.IsDryRun
            ? $"주문 미전송(DryRun): 켜짐 ({gate.DecidedBy}). 주문을 보내지 않습니다."
            : $"주문 미전송(DryRun): 꺼짐 ({gate.DecidedBy}). 주의: 워커가 실제 주문을 보내도록 설정되어 있습니다.");
        foreach (var warning in gate.Warnings)
        {
            output.WriteLine("  주의: " + warning);
        }

        output.WriteLine("이 명령은 조회만 합니다. 주문을 내거나 고치거나 취소하지 않습니다.");
        output.WriteLine();

        if (!broker.HasCredentials)
        {
            output.WriteLine($"[실패] 키: {TossOptions.ClientIdEnvironmentVariable}, {TossOptions.ClientSecretEnvironmentVariable} 가 설정되어 있지 않습니다. 워커와 같은 환경 파일로 돌렸는지 확인하십시오.");
            return ExitFailed;
        }

        output.WriteLine("[ 확인 ] 키: 설정되어 있음 (값은 표시하지 않습니다)");

        // The token: shared with the worker, or this command would revoke the worker's.
        var tokenProblem = new TossTokenStore(options.TokenFilePath).TryPrepare();
        if (tokenProblem is not null && !allowSeparateToken)
        {
            output.WriteLine($"[실패] 토큰 공유: 접근 토큰을 워커와 나눠 쓸 수 없습니다 ({tokenProblem})");
            output.WriteLine("        토스증권은 클라이언트당 유효한 토큰이 하나입니다. 이 명령이 토큰을 새로 받으면 워커의 토큰이 바로 무효가 됩니다.");
            output.WriteLine("        서버를 재설치해 상태 폴더를 만든 뒤(docs/server-setup.md) 워커와 같은 계정으로 돌리십시오.");
            output.WriteLine("        워커가 멈춰 있을 때 그래도 돌리려면 --allow-separate-token 을 붙이십시오.");
            return ExitFailed;
        }

        var tokens = services.GetRequiredService<ITossTokenManager>();
        if (!await StepAsync(output, "토큰", async () =>
            {
                await tokens.GetAccessTokenAsync(cancellationToken).ConfigureAwait(false);
                var info = tokens.Describe();
                var origin = info.Origin == "read from the shared file" ? "워커가 받아 둔 것을 함께 씀" : "이 명령이 새로 받음";
                var minutes = info.ExpiresAt is null ? "?" : ((int)(info.ExpiresAt.Value - time.GetUtcNow()).TotalMinutes).ToString(CultureInfo.InvariantCulture);
                return $"{origin}, 만료까지 {minutes}분, 공유 {(info.IsShared ? "됨" : "안 됨")}";
            }).ConfigureAwait(false))
        {
            // Without a token nothing else can be asked.
            return ExitFailed;
        }

        var calendar = services.GetRequiredService<IMarketCalendar>();
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(time.GetUtcNow(), MarketTimeZone.Seoul).DateTime);
        failed += await StepAsync(output, "장 운영 정보", async () =>
        {
            await calendar.RefreshAsync(today, cancellationToken).ConfigureAwait(false);
            var day = calendar.GetDay(today);
            return day.Status switch
            {
                TradingDayStatus.Open => $"오늘({today:yyyy-MM-dd})은 거래일, 정규장 {day.RegularOpen:HH\\:mm}~{day.RegularClose:HH\\:mm}",
                TradingDayStatus.Closed => $"오늘({today:yyyy-MM-dd})은 휴장일 (정규장 없음)",
                _ => throw new InvalidOperationException("장 운영 정보를 읽지 못했습니다 (워커는 이런 날 매매하지 않습니다)")
            };
        }).ConfigureAwait(false) ? 0 : 1;

        var symbols = await services.GetRequiredService<MarketDataWatchlist>().ResolveAsync(cancellationToken).ConfigureAwait(false);
        var sample = symbols.Take(3).ToList();

        failed += await StepAsync(output, "현재가 조회", async () =>
        {
            var quotes = await services.GetRequiredService<TossBrokerClient>().GetCurrentPricesAsync(sample, cancellationToken).ConfigureAwait(false);
            return $"{sample.Count}종목을 물어 {quotes.Count}종목의 가격을 받음 ({string.Join(", ", sample)})";
        }).ConfigureAwait(false) ? 0 : 1;

        failed += await StepAsync(output, "1분봉 조회", async () =>
        {
            if (sample.Count == 0)
            {
                return "감시 종목이 없어 건너뜀";
            }

            var bars = await services.GetRequiredService<IMinuteBarClient>().GetRecentMinuteBarsAsync(sample[0], 3, cancellationToken).ConfigureAwait(false);
            return bars.Count == 0
                ? $"{sample[0]}: 끝난 정규장 봉이 없음 (장 시작 전이거나 휴장일이면 정상)"
                : $"{sample[0]}: 가장 최근에 끝난 정규장 봉 {bars.Count}개, 마지막 봉은 {bars[^1].Date:yyyy-MM-dd} {bars[^1].Time:HH\\:mm} 시작 (토스증권이 {bars[^1].Time.AddMinutes(1):HH\\:mm}로 찍은 봉), 거래량 {bars[^1].Volume}";
        }).ConfigureAwait(false) ? 0 : 1;

        var client = services.GetRequiredService<TossBrokerClient>();
        failed += await StepAsync(output, "계좌와 잔고 조회", async () =>
        {
            var balance = await client.GetAccountBalanceAsync(cancellationToken).ConfigureAwait(false);
            return $"응답 받음, 국내 보유 종목 {balance.Positions.Count}개 (계좌 번호와 금액은 표시하지 않습니다)";
        }).ConfigureAwait(false) ? 0 : 1;

        failed += await StepAsync(output, "매매 수수료율 조회", async () =>
        {
            var rate = await client.GetDomesticCommissionRateAsync(cancellationToken).ConfigureAwait(false);
            return rate is null
                ? "응답에 국내 수수료율이 없음"
                : $"국내 주식 수수료율 {rate.Value.ToString(CultureInfo.InvariantCulture)} (= {(rate.Value * 100m).ToString("0.####", CultureInfo.InvariantCulture)}%). 검증 도구의 --commission-rate 에 이 값을 넣으십시오";
        }).ConfigureAwait(false) ? 0 : 1;

        output.WriteLine();
        output.WriteLine("확인하지 않은 것: 주문. 계좌의 투자자지시 거래소가 통합(SOR)이 아니면 주문은 422 investor-exchange-not-integrated 로 거절되는데, 이것은 주문을 내 봐야만 알 수 있습니다. 토스증권 앱의 거래소 설정에서 직접 확인하십시오.");
        output.WriteLine(failed == 0 ? "결과: 조회는 모두 됩니다." : $"결과: {failed}개가 되지 않았습니다. 위의 [실패] 줄을 보십시오.");
        return failed == 0 ? ExitOk : ExitFailed;
    }

    /// <summary>Runs one step, prints one line for it, and explains the usual errors. Returns whether it worked.</summary>
    private static async Task<bool> StepAsync(TextWriter output, string name, Func<Task<string>> step)
    {
        try
        {
            output.WriteLine($"[ 확인 ] {name}: {await step().ConfigureAwait(false)}");
            return true;
        }
        catch (TossApiException ex)
        {
            output.WriteLine($"[실패] {name}: HTTP {(int)ex.StatusCode} {ex.Code}{(ex.RequestId is null ? string.Empty : $" (requestId {ex.RequestId})")}");
            output.WriteLine("        " + Explain(ex));
            return false;
        }
        catch (TossAccountSelectionException ex)
        {
            output.WriteLine($"[실패] {name}: {ex.Message}");
            return false;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or InvalidOperationException)
        {
            output.WriteLine($"[실패] {name}: {ex.Message}");
            return false;
        }
    }

    /// <summary>What the usual errors mean and what to do about them.</summary>
    internal static string Explain(TossApiException ex) => ex.Code switch
    {
        "invalid_client" => "키가 틀렸습니다. 토스증권 WTS 설정 > Open API 화면의 복사 버튼으로 client_id 와 client_secret 을 다시 복사해 환경 파일에 넣으십시오. 앞뒤 공백이나 줄바꿈이 섞이지 않게 합니다.",
        "invalid_request" => "토큰 요청의 형식이 틀렸습니다 (값이 비어 있는 경우 포함). 환경 파일의 TOSS_CLIENT_ID, TOSS_CLIENT_SECRET 이 비어 있지 않은지 확인하십시오.",
        "access_denied" or "ip-not-allowed" => "이 서버의 IP가 허용 IP 목록에 없습니다. 토스증권 WTS 설정 > Open API > 허용 IP 관리에서 이 서버의 고정 공인 IP를 등록하십시오. 서버의 공인 IP가 바뀌었는지도 확인하십시오.",
        "token-revoked" => "다른 프로그램이 같은 키로 토큰을 새로 받아 이 토큰이 무효가 됐습니다. 같은 키로 토큰을 받는 다른 프로그램(손으로 돌린 curl 포함)이 없는지 확인하십시오.",
        "token-contention" => "토큰이 받자마자 무효가 됐습니다. 같은 키로 토큰을 받는 다른 프로그램이 돌고 있습니다. 그것을 멈춘 뒤 1분쯤 뒤에 다시 하십시오.",
        "expired-token" or "invalid-token" => "토큰이 만료됐거나 유효하지 않습니다. 다시 실행하면 새로 받습니다.",
        "edge-blocked" => "토스증권 서버 앞단에서 요청이 막혔습니다. 요청에 든 값(키 자리에 다른 문자열이 들어갔는지)을 확인하십시오.",
        "account-not-found" => "TOSS_ACCOUNT_SEQ 가 가리키는 계좌가 없습니다. 값을 지우거나(계좌가 하나면 자동으로 씀) 바로잡으십시오.",
        "rate-limit-exceeded" or "edge-rate-limit-exceeded" => "호출 한도를 넘었습니다. 잠시 뒤 다시 하십시오. 되풀이되면 같은 키를 쓰는 다른 프로그램이 있는지 확인하십시오.",
        "maintenance" => "토스증권이 점검 중입니다. 나중에 다시 하십시오.",
        _ when ex.StatusCode == HttpStatusCode.Forbidden => "권한이 없거나 허용되지 않은 요청입니다. 허용 IP와 키의 권한을 확인하십시오.",
        _ when (int)ex.StatusCode >= 500 => "토스증권 쪽의 일시적인 오류입니다. 잠시 뒤 다시 하십시오.",
        _ => "토스증권 공식 문서의 오류 코드 표에서 이 코드를 찾아보십시오: https://openapi.tossinvest.com/openapi-docs/overview.md"
    };

    public const string HelpText = """
        Stonk.Worker broker: 증권사 연결을 확인하는 명령.
        매매 루프를 시작하지 않으며 주문을 내지 않습니다.

        명령:
          check   워커와 같은 설정으로 증권사에 조회 몇 가지를 해 보고, 무엇이 되고 안 되는지
                  한 줄씩 보여 줍니다: 키, 토큰, 장 운영 정보, 현재가, 1분봉, 계좌와 잔고, 수수료율.
                  토큰, 키, 계좌 번호, 금액은 화면에 나오지 않습니다.
                  [--allow-separate-token]  접근 토큰을 워커와 나눠 쓸 수 없어도 돌립니다
                                            (워커의 토큰이 무효가 됩니다. 워커가 멈춰 있을 때만).

        끝 코드: 0 모두 됨, 1 안 되는 것이 있음, 2 사용법 오류.

        """;
}
