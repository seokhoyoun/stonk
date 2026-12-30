using System.Reflection;
using System.Text.Json;

namespace Stonk.Backtest.Cli;

public sealed class ResearchUsageException(string message) : Exception(message);

/// <summary>
/// The research tool's command line: every backtest command exactly as <see cref="BacktestCommandLine"/>
/// has it (run, search, import-days, verify-bundle, generate-synthetic, strategies), plus
/// <c>sync</c>, <c>recipe verify</c>, <c>recipe from-ranking</c>, <c>recipe no-trade</c>, <c>bar-request verify</c>, <c>mf-history</c>, <c>colab</c> and <c>--version</c>, and the optional newer-release notice.
/// </summary>
public static class ResearchCommandLine
{
    public const string NoUpdateCheckVariable = "STONK_RESEARCH_NO_UPDATE_CHECK";
    private const string NoUpdateCheckFlag = "--no-update-check";

    public static async Task<int> RunAsync(
        string[] args,
        TextWriter output,
        TextWriter error,
        ResearchEnvironment? environment = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(args);
        environment ??= new ResearchEnvironment();
        var currentVersion = environment.CurrentVersion ?? CurrentVersionFromAssembly();

        if (args.Length == 1 && args[0] == "--version")
        {
            output.WriteLine(InformationalVersion());
            return BacktestCommandLine.ExitOk;
        }

        var noUpdateCheck = args.Contains(NoUpdateCheckFlag, StringComparer.Ordinal);
        if (noUpdateCheck)
        {
            args = args.Where(a => a != NoUpdateCheckFlag).ToArray();
        }

        var command = args.Length > 0 ? args[0] : null;
        var isHelp = command is null or "help" or "--help" or "-h";

        // Start the release check first and show its answer after the command, so a slow
        // network never delays the work. It cannot fail the command.
        Task<string?>? latest = null;
        if (!isHelp && !noUpdateCheck && !environment.UpdateCheckDisabledByEnvironment && environment.UpdateChecker is { } checker
            && UpdateCheckAllowedByConfig(environment))
        {
            latest = Task.Run(() => checker.GetLatestTagAsync(cancellationToken), CancellationToken.None);
        }

        int exit;
        try
        {
            exit = await DispatchAsync(args, command, isHelp, output, error, environment, cancellationToken).ConfigureAwait(false);
        }
        catch (ResearchUsageException ex)
        {
            error.WriteLine("사용법 오류: " + ex.Message);
            error.WriteLine("도움말: stonk-research --help");
            exit = BacktestCommandLine.ExitUsage;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            error.WriteLine("중단됨.");
            exit = BacktestCommandLine.ExitFailed;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or JsonException)
        {
            error.WriteLine("실패: " + ex.Message);
            exit = BacktestCommandLine.ExitFailed;
        }

        if (latest is not null)
        {
            try
            {
                var tag = await latest.WaitAsync(GitHubUpdateChecker.Timeout + TimeSpan.FromSeconds(1), CancellationToken.None).ConfigureAwait(false);
                if (UpdateNotice.Build(tag, currentVersion) is { } notice)
                {
                    error.WriteLine(notice);
                }
            }
            catch (Exception)
            {
                // The notice is a courtesy; nothing about it may change the result.
            }
        }

        return exit;
    }

    private static async Task<int> DispatchAsync(
        string[] args,
        string? command,
        bool isHelp,
        TextWriter output,
        TextWriter error,
        ResearchEnvironment environment,
        CancellationToken cancellationToken)
    {
        if (isHelp)
        {
            output.Write(BacktestCommandLine.HelpText);
            output.Write(ExtraHelp);
            return args.Length == 0 ? BacktestCommandLine.ExitUsage : BacktestCommandLine.ExitOk;
        }

        return command switch
        {
            "sync" => await SyncCommand.RunAsync(args[1..], output, error, environment, cancellationToken).ConfigureAwait(false),
            "recipe" when args.Length > 1 && args[1] is RecipeTrialCommand.FromRanking or RecipeTrialCommand.NoTrade
                => RecipeTrialCommand.Run(args[1..], output, error, environment.Time),
            "recipe" => RecipeVerifyCommand.Run(args[1..], output, error, environment.Time),
            "bar-request" => BarRequestVerifyCommand.Run(args[1..], output, error, environment.Time),
            "adjustments" => AdjustmentsVerifyCommand.Run(args[1..], output, error),
            "mf-history" => await MfHistory.MfHistoryCommand.RunAsync(args[1..], output, error, environment, cancellationToken).ConfigureAwait(false),
            "colab" => await Colab.ColabCommand.RunAsync(args[1..], output, error, environment, environment.CurrentVersion ?? CurrentVersionFromAssembly(), cancellationToken).ConfigureAwait(false),
            _ => await BacktestCommandLine.RunAsync(args, output, error, cancellationToken: cancellationToken).ConfigureAwait(false)
        };
    }

    private static bool UpdateCheckAllowedByConfig(ResearchEnvironment environment)
    {
        try
        {
            var path = environment.DefaultConfigPath ?? ResearchConfig.DefaultPath();
            return ResearchConfig.Load(path, mustExist: false).CheckForUpdates != false;
        }
        catch (Exception)
        {
            return true; // a broken config file is reported by the command that needs it, not here
        }
    }

    private static string InformationalVersion() =>
        typeof(ResearchCommandLine).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? "0.0.0";

    private static string CurrentVersionFromAssembly()
    {
        var text = InformationalVersion();
        var plus = text.IndexOf('+');
        return plus < 0 ? text : text[..plus];
    }

    public const string ExtraHelp = """

        stonk-research 만의 명령 (위의 명령은 그대로 쓸 수 있습니다):
          sync                rclone으로 서버가 올린 하루 묶음(daily/)과 빠진 분봉의 더하는 묶음·상태 파일(extra/)을
                              받고, 이어서 import-days 를 한 번에 합니다. 더하는 묶음은 그날 그 종목의 파일이 없을
                              때만, data.go.kr 종가(설정 파일의 "mfHistory" 또는 --mf-history 의 받아 둔 시세)와 1% 안일
                              때만 종목 파일 단위로 더합니다 (docs/magic-formula-history.md 7).
                              --archives <받은 묶음 폴더> --data <시세 폴더> --remote <rclone 원격 이름>
                              [--folder <원격 안의 폴더, 기본 stonk-data>] [--config <설정 파일>]
                              [--rclone <rclone 경로>] [--mf-history <폴더>] [--no-download (받기는 건너뛰고 가져오기만)]
                              옵션을 주지 않으면 설정 파일(JSON: remote, folder, archives, data, rclone,
                              checkForUpdates)에서 읽습니다. 기본 위치는 윈도우 %APPDATA%\stonk-research\config.json,
                              리눅스 ~/.config/stonk-research/config.json (STONK_RESEARCH_CONFIG 로 바꿈).
                              rclone이 없으면 끝 코드 3 (docs/data-sync.md).
          recipe verify [--research] <파일>
                              서버가 레시피를 받을 때 하는 검사를 먼저 해 봅니다 (워커의 recipe verify 와 같음).
                              "ok id=... sha256=..." 한 줄이면 서버가 받습니다. 형식 3(보유 방식, docs/holding-period.md)은
                              줄 끝에 " format=3"이 붙습니다 (H8을 담은 서버만 받음). --research 는 예전 이름으로 남겨 둔 같은 검사입니다.
          recipe from-ranking --ranking <search-ranking.json 또는 no-trade recipe.json> [--rank N] --out <파일>
                              [--recipe-format 1|2|3] [--id <뒷부분>] [--valid-from YYYY-MM-DD] [--valid-to YYYY-MM-DD]
                              기준을 넘지 못한 후보(no-trade 로 끝난 탐색의 1등, 또는 순위 N)를 가상 체결(DryRun) 시험용
                              레시피로 씁니다. search 와 같은 쓰기(형식 1·2·3)이고, id 는 trial-notpassed- 로 시작하며
                              evidence 에 통과하지 못했다는 것과 못 미친 기준을 적습니다. 쓴 뒤 recipe verify 와 같은
                              검사를 하고 그 한 줄을 찍습니다. 기본 쓸 수 있는 날: 오늘부터 14일 (docs/recipes.md).
          recipe no-trade --out <파일> [--id <id>] [--valid-from YYYY-MM-DD] [--valid-to YYYY-MM-DD]
                              시험을 끝내고 매매하지 않음으로 돌아갈 no-trade 레시피를 씁니다 (같은 검사).
          bar-request verify <파일>
                              서버가 빠진 분봉 목록을 받을 때 하는 검사를 먼저 해 봅니다 (docs/bar-request-format.md).
                              "ok id=... symbols=... pairs=..." 한 줄이면 서버가 받습니다.
          adjustments verify <파일>
                              서버가 가격 조정 계수 표를 받을 때 하는 검사를 먼저 해 봅니다 (docs/price-adjustment-format.md).
                              "ok rows=... symbols=... range=... sha256=..." 한 줄이면 서버가 받습니다.
          mf-history status [--dir <폴더>] [--config <설정 파일>]
                              지난날의 마법공식 순위를 다시 만드는 일의 폴더, 키, 오늘의 호출 몫을 보여 줍니다
                              (docs/magic-formula-history.md). 폴더는 설정 파일의 "mfHistory" 에서 읽습니다.
                              키는 환경 변수 STONK_DART_API_KEY, STONK_DATAGO_API_KEY 나 설정 파일 옆의 키 파일
                              dart-api-key, datago-api-key (한 줄, 리눅스는 chmod 600). 명령줄로는 받지 않습니다.
                              하루 몫: "mfHistoryDartDailyCalls" (기본 18000), "mfHistoryDataGoDailyCalls" (기본 8000).
          mf-history fetch --datago [--from YYYY-MM-DD] [--to YYYY-MM-DD] [--dir <폴더>] [--config <설정 파일>]
                              data.go.kr(금융위원회 주식시세정보, KRX상장종목정보)에서 날마다의 시세와 상장 종목을
                              raw/datago/ 로 받습니다. 기본 2022-11-23부터 받을 수 있는 마지막 날까지. 오늘 몫을
                              다 쓰면 멈추고, 다음 실행이 남은 날부터 이어 받습니다. 끝에 U(기간 안 5,000억 원 이상
                              회사 수)와 원본 크기를 reports/datago-fetch.md 에 씁니다.
          mf-history fetch --krx [--krx-dir <폴더>] [--from YYYY-MM-DD] [--to YYYY-MM-DD] [--dir <폴더>] [--config <설정 파일>]
                              연구용 PC에 받아 둔 KRX Open API 일별매매정보(<폴더>/stk_bydd_trd, ksq_bydd_trd 의
                              YYYYMMDD.json)를 읽어 날마다 전 종목(상장폐지 회사 포함)의 종가·시가총액·상장주식수를
                              --datago 와 같은 꼴로 derived/krx/ 에 넣습니다. 부르는 것은 없습니다. 폴더는 --krx-dir 나
                              설정 파일의 "mfHistoryKrxDaily". 기본 2010-01-01 ~ 2019-12-31. 2020-01-02부터와 data.go.kr에
                              행이 있는 날은 data.go.kr를 쓰고, 겹친 날의 차이와 날짜·종목·빈칸 수, 상장폐지 회사 수,
                              DART에 잇지 못한 수는 reports/krx-import.md 에. 다음은 fetch --dart-companies.
          mf-history fetch --dart-companies [--no-naver] [--dir <폴더>] [--config <설정 파일>]
                              --datago (와 --krx) 로 받은 U의 회사마다 OpenDART의 고유번호, 기업개황, 정기보고서 목록(2015년부터,
                              정정 포함)을 raw/dart/ 로 받고, 종목코드와 고유번호를 잇습니다(상장폐지된 회사는 상장종목
                              정보의 법인등록번호로). 잇기는 state/symbol-map.json, 정정 수, 결산월이 12월이 아닌 회사,
                              잇지 못한 회사, 업종코드와 네이버 업종이 어긋나는 회사는 reports/dart-companies.md 에
                              씁니다. --no-naver: 네이버 업종을 받지 않고 견주지 않음.
          mf-history fetch --dart-fs [--dir <폴더>] [--config <설정 파일>]
                              --dart-companies 로 이은 회사마다 2015 회계연도부터 정기보고서가 있는 기간의 전체
                              재무제표(fnlttSinglAcntAll)를 raw/dart/fs/ 로 받습니다. 연결을 먼저, 연결이 없으면(013)
                              별도를. 자료 없음(013)은 state/none.json 에 적어 다시 묻지 않습니다. 오늘 몫(기본
                              18000건)을 다 쓰면 멈추고 다음 실행이 이어 받습니다. 받지 못한 (회사, 기간) 수와 남은
                              날 수를 reports/dart-fs.md 에 씁니다.
          mf-history filings [--accounts <계정 표 파일>] [--filing-lag-days N] [--dir <폴더>] [--config <설정 파일>]
                              --dart-fs 로 받은 재무제표를 계정 표(도구 안의 dart-accounts.json, 또는 --accounts 의
                              고친 파일)로 읽어 회사마다 derived/filings/<고유번호>.json 에 씁니다: 기간마다 회계기간 끝,
                              보고서와 접수일(정정 포함), 값이 쓰이기 시작하는 접수일(정정본의 값이면 정정 접수일),
                              식에 드는 계정, 분기 3개월 영업이익(4분기 = 사업보고서 − 3분기 누적). 부르는 것은 없습니다.
                              회사마다 찾지 못한 줄의 수, 계정 표 빈칸 비율, 맞추지 못한 줄은 reports/filings.md 에.
                              --filing-lag-days: 접수일 ≤ 그날 − N일인 보고서만 그날 피드에 (기본 1).
          mf-history build [--from YYYY-MM-DD] [--to YYYY-MM-DD] [--filing-lag-days N] [--dir <폴더>] [--config <설정 파일>]
                              거래일 D마다 D의 종가·시가총액과 접수일 ≤ D − N일인 공시(정정은 P3)만으로 지금 스크리너의
                              식·뺌·순위(MagicFormula, Exclusions, Ranking)를 돌려 feeds/D.json 을 씁니다(generatedAt =
                              D 23:59, --feed-history 가 D 다음 거래일에 씀). 금융은 DART 업종코드로 뺍니다. 나쁜 날(대상
                              100개 미만, 4분기를 다 찾은 회사 90% 미만, 순위 50개 미만, 앞 피드의 70% 미만, 시세 종목 수가
                              5% 넘게 바뀜)은 피드를 쓰지 않습니다. 날마다 reports/mf-history-D.md, 끝에 feeds/ 를
                              --feed-history 와 같은 로더로 읽어 봅니다. 기본: 2022-11-23부터 받아 둔 마지막 거래일까지.
          mf-history build --probe YYYY-MM-DD [--filing-lag-days N] [--dir <폴더>] [--config <설정 파일>]
                              미리 보기 검사: 그날의 피드를 모든 자료로 한 번, 그날 − N일 뒤에 접수된 공시와 그날 뒤의
                              시세를 지우거나 엉뚱하게 바꾼 사본으로 한 번 만들어 바이트까지 같은지 봅니다. 아무것도
                              쓰지 않습니다. 다르면 끝 코드 1.
          mf-history compare [--from YYYY-MM-DD] [--to YYYY-MM-DD] [--filing-lag-days N] [--no-download]
                             [--remote <원격>] [--folder <폴더>] [--rclone <경로>] [--dir <폴더>] [--config <설정 파일>]
                              서버 스크리너의 성적표(magic-formula-YYYY-MM-DD.md)를 sync 와 같은 rclone 로그인으로
                              <원격>:<폴더>/magic-formula 에서 raw/scorecards/ 로 받고, 같은 날 다시 만든 feeds/D.json 과
                              견줍니다: 상위 30 겹침, 스피어만 순위 상관, 회사마다 ROC·EY·시가총액 차이(%), 한쪽에만 있는
                              회사와 까닭, 실적 시즌, 성적표의 외국 회사 수. 기준: 실적 시즌 밖의 날마다 25/30 이상.
                              못 미친 날은 reports/mf-history-compare.md 맨 위에. 못 미치면 끝 코드 1.
                              --no-download: 받지 않고 받아 둔 성적표만 견줌.
          mf-history bars-request [--top-n N] [--data <시세 폴더>] [--archives <묶음 폴더>] [--from YYYY-MM-DD] [--to YYYY-MM-DD]
                             [--dir <폴더>] [--config <설정 파일>]
                              --feed-history feeds/ 가 거래일마다 고를 상위 N(기본 30) 종목 가운데 시세 폴더에 분봉이 없는
                              (종목, 날)을 모아 request.json 에 씁니다 (같은 것을 state/bar-requests/ 에도). 시세가 그날
                              거래량 0이라 한 것과 서버의 상태 파일(<묶음 폴더>/extra/stonk-extra-status.json)이 토스에
                              없다고 한 것은 뺍니다. 종목코드와 날짜만 들고, 서버와 같은 검사를 통과해야 씁니다.
                              종목 수와 쌍 수를 찍고, 올리는 rclone 명령을 보여 줍니다 (docs/bar-request-format.md).
                              시세 폴더는 --data 나 설정 파일의 "data", 묶음 폴더는 --archives 나 "archives" (sync 가 쓰는 곳).
          mf-history bars-coverage [--top-n N] [--data <시세 폴더>] [--archives <묶음 폴더>] [--from YYYY-MM-DD] [--to YYYY-MM-DD]
                             [--dir <폴더>] [--config <설정 파일>]
                              bars-request 와 같은 (종목, 날)을 하루 묶음에 있음, 받아서 더함, 거래정지, 토스에 없음(봉 없음,
                              없는 종목), 남음(받았지만 아직 더하지 않음, 서버의 하루 묶음에 있음, 받지 못함, 아직)으로 나눠
                              수와 비율을 reports/bars-coverage.md 에 씁니다. 서버의 상태 파일은 sync 가 받아 둔 것을 읽습니다.
          mf-history fetch --dart-old [--dir <폴더>] [--config <설정 파일>]
                              이은 회사마다 회계연도 2009~2014 사업보고서(정정·첨부추가 포함, list.json A001)를 찾아 판마다
                              XBRL(fnlttXbrl.xml)과 원문 ZIP(document.xml)을 raw/dart/old/ 로 받고, XBRL(없으면 원문 표)로 읽은
                              재무와 보통주 발행주식 수를 2015년 뒤 API 답과 같은 꼴로 derived/dart-old/ 에 씁니다.
                              파일 없음(013/014)은 state/old-missing.json 에. 하루 몫을 다 쓰면 멈추고 다음 날 이어 받습니다.
                              보고서는 reports/dart-old.md. 다음은 mf-history filings.
          mf-history fetch --dart-orig [--dir <폴더>] [--config <설정 파일>]
                              2015 회계연도 이후 정정본 값이 들어온 기간마다 정정 접수일보다 앞선 원래 제출본의 XBRL(fnlttXbrl.xml)을
                              raw/dart/orig/ 로 받아 derived/dart-orig/ 에 씁니다(P2). 파일 없음(013/014)은 state/orig-missing.json 에.
                              하루 몫을 다 쓰면 멈추고 다음 날 이어 받습니다. 보고서는 reports/dart-orig.md. 다음은 mf-history filings.
          mf-history fetch --dart-dividends [--from YYYY-MM-DD] [--to YYYY-MM-DD] [--dir <폴더>] [--config <설정 파일>]
                              OpenDART 거래소 수시공시(pblntf_ty=I, I001, corp_cls=Y/K, last_reprt_at=N)에서
                              '현금ㆍ현물배당결정' 목록(자회사·주주명부폐쇄 제외)과 원문 ZIP(document.xml)을
                              raw/dart/dividends/ 로 받습니다 (기본 2020-01-01부터 오늘까지, 분기별). 원문 없음(014)은
                              state/dividend-doc-missing.json 에 기록해 다시 묻지 않습니다. 보고서는 reports/dart-dividends-fetch.md.
          mf-history dividends [--top-n N] [--from YYYY-MM-DD] [--to YYYY-MM-DD] [--dir <폴더>] [--config <설정 파일>]
                              raw/dart/dividends/ 의 공시 원문을 파싱하고, 받아 둔 KRX 거래일 달력으로 배당락일(기준일 전 거래일)을
                              계산하며 [기재정정]을 병합해(최초 공시일 유지) derived/adjustments/dividends.csv 에 씁니다.
                              달력이 모르는 날을 거친 배당락일은 평일·고정 공휴일로 추정하고 ex-date-estimated 를 붙입니다.
                              reports/dividends.md 에 오류 문구별 건수, 공시 연도별 파싱 수, ex_date/disclosed_date 연도 분포,
                              원문 인코딩별 수를 적고, feeds/ 가 있으면 마법공식 상위 N(기본 30)의 연도별 배당락 종목·일 수와
                              깜깜이 배당 수도 적습니다. 부르는 것은 없습니다.
          mf-history adjustments [--data <시세 폴더>] [--top-n N] [--from YYYY-MM-DD] [--to YYYY-MM-DD] [--dir <폴더>] [--config <설정 파일>]
                              --datago 로 받아 둔 시세에서 가격 조정 계수 r = (clpr − vs) / 앞 거래일 clpr 가 1이 아닌 날만
                              derived/adjustments/factors.csv 에 씁니다 (docs/price-adjustment-format.md). derived/adjustments/dividends.csv
                              가 있으면 보통주 현금 배당(dividend_factor, 기준일·지급일·공시일)을 함께 합쳐 v2 형식으로 씁니다.
                              검산(등락률, 상장주식수 비, ±30% 갭, 에코프로 2024-04-25 r = 0.2)과 표시(분할·병합, 권리락, 재상장,
                              인적분할 의심, ISIN 바뀜)는 reports/adjustments.md 에. 시세 폴더가 있으면 분봉의 갭도 봅니다.
                              원본은 고치지 않고 부르는 것도 없습니다.
          mf-history adjustments-compare [--data <시세 폴더>] [--from YYYY-MM-DD] [--to YYYY-MM-DD] [--dir <폴더>] [--config <설정 파일>]
                              하루 묶음(형식 3)이 가져온 서버의 아침 기준가 추정(<시세 폴더>/YYYY-MM-DD/base-prices.csv)을
                              계수 표(derived/adjustments/factors.csv) 및 공공데이터포털 기준가(clpr − vs)와 견주고
                              어긋난 수를 reports/adjustments-compare.md 에 씁니다. 부르는 것은 없습니다.
          mf-history daily-bars [--from YYYY-MM-DD] [--to YYYY-MM-DD] [--force] [--dir <폴더>] [--config <설정 파일>]
                              --datago 로 받아 둔 시세를 날마다 일봉 파일 하나로 derived/daily/YYYY-MM-DD.csv 에 씁니다
                              (docs/daily-bar-format.md, source=data-go-kr, 상장폐지 종목 포함, 그날 실제 가격). 서버가
                              토스 일봉을 받기 전의 날을 채웁니다. 원본보다 새 파일은 --force 없이는 다시 쓰지 않습니다.
          mf-history daily-compare [--data <시세 폴더>] [--from YYYY-MM-DD] [--to YYYY-MM-DD] [--dir <폴더>] [--config <설정 파일>]
                              하루 묶음(형식 3)이 가져온 서버의 토스 일봉(<시세 폴더>/YYYY-MM-DD/daily.csv)이 있는 날마다
                              토스 일봉 종가, 공공데이터포털 종가, 분봉 마지막 봉 종가를 견주고 어긋난 수와 종목·날을
                              reports/daily-compare.md 에 씁니다. 부르는 것은 없습니다.
          mf-history diag dart [--dir <폴더>] [--config <설정 파일>]
                              DART company.json 을 연결 방식마다(HTTP/1.1, 연결 재사용 끔, TLS 1.2/1.3, IPv4, curl, 프록시 안 씀
                              등) 한 번씩 불러 한 줄씩 결과(HTTP·DART 상태 또는 예외, 걸린 시간)를 찍습니다. HTTP 프록시면 그
                              프록시의 CONNECT 답(첫 줄)도 찍습니다. 키는 가리고, 호출은 오늘 몫에서 뺍니다(약 13건). 기본이
                              안 되고 다른 방식이 되면 설정 "mfHistoryDartConnection" 에 적을 값(예: {"client": "curl"})을
                              알려 줍니다. 기본 방식이 닿으면 끝 코드 0, 아니면 1. 리눅스에서는 fetch 의 .NET 호출이 2번
                              잇달아 끊기면 curl 이 있을 때 curl 로 바꿔 계속합니다.
          colab login --client <OAuth 클라이언트 JSON> [--project <프로젝트 ID>] [--scope colaboratory,drive.readonly] [--credentials <파일>]
                              Google 로그인을 한 번 하고 refresh token을 설정 파일 옆 colab-credentials.json 에 둡니다
                              (리눅스 0600). 주소를 찍기만 하므로 브라우저가 없는 PC에서도 됩니다 (docs/colab-api.md).
                              기본 권한은 colaboratory 와 drive.readonly (런타임이 드라이브에서 입력을 받을 때).
          colab status [--project <ID>]
                              Colab 등급, 켜진 런타임, CPU 고용량 RAM 런타임을 쓸 수 있는지 봅니다.
          colab search [--tool-version <태그>] [--poll 60s] [--checkpoint-every 5m] [--max-replacements 2] [--keep-runtime]
                       [--inputs drive|upload] [--remote <원격>] [--folder <폴더>] [--archives <폴더>] [--rclone <경로>]
                       [--project <ID>] -- <search 옵션: --data --out --cash ...>
                              Colab CPU 고용량 RAM 런타임 하나(없으면 만듦, 둘은 만들지 않음)에서 search 를 돌립니다.
                              릴리스를 런타임이 받고, 입력은 기본(--inputs drive)으로 드라이브를 거칩니다: 서버가 올린
                              하루 묶음은 드라이브의 것을 쓰고, 드라이브에 없는 것만 sync 와 같은 rclone 원격의
                              <폴더>/colab-inputs/ 에 올립니다(바뀐 것만). 런타임은 drive.readonly 짧은 토큰으로 받아 파일마다
                              SHA-256을 이 PC의 것과 견주고, 다르면 멈춥니다. --inputs upload 는 예전처럼 필요한 거래일을
                              묶어 런타임 주소로 직접 올립니다. 탐색은 백그라운드로 띄운 뒤 짧은 호출로 지켜봅니다. search-checkpoint.json 은 --out(이 PC)에 주기적으로 받아 두고,
                              끝나면 결과 파일을 --out 으로 받은 뒤 런타임을 지웁니다(실패, Ctrl+C 때도). --threads 가 없으면 8.
                              로그인: STONK_COLAB_ACCESS_TOKEN, STONK_COLAB_CREDENTIALS(authorized_user 파일), 설정 파일 옆
                              colab-credentials.json, gcloud 의 application_default_credentials.json 순서. 프로젝트: --project,
                              STONK_COLAB_PROJECT, 설정 파일의 "colabProject", 로그인 파일의 quota_project_id 순서.
          colab delete --runtime <이름> | --all
                              런타임을 지웁니다 (남은 것이 있으면 유닛이 듭니다).
          --version           버전을 보여 주고 끝냅니다.

        새 릴리스 안내: 시작할 때 GitHub에 새 릴리스가 있는지 한 번(3초 안에) 묻고, 있으면 끝에 알려 줍니다.
        자동으로 바꾸지 않고, 실패해도 명령은 그대로 끝납니다. 끄기: --no-update-check,
        환경변수 STONK_RESEARCH_NO_UPDATE_CHECK=1, 또는 설정 파일의 "checkForUpdates": false.

        """;
}
