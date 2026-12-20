using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Stonk.Broker.Toss;
using Stonk.Core.Interfaces;
using Stonk.Core.MarketData;
using Stonk.Core.Models;

namespace Stonk.Worker.MarketData;

/// <summary>
/// <c>Stonk.Worker market-data daily-history &lt;fetch|pack&gt;</c> (docs/long-history.md L3, docs/market-data.md "긴 일봉"):
/// a person runs it once on the server (the broker answers only the server's allowed address) to fetch the Toss daily
/// candles of today's listed symbols back to 2000, and packs them into one bundle for the research PC. It changes no
/// setting, starts no service and has no order code path; it asks only while the market is closed and outside the hours
/// kept for the trading loop and the after-close work.
/// </summary>
public static partial class MarketDataCommand
{
    public const string DailyHistoryName = "daily-history";

    /// <summary>A run that stopped before the end (outside the allowed hours, low disk, failures): run it again later.</summary>
    public const int ExitUnfinished = 3;

    /// <summary>The first day asked for by default: the first trading day of 2000 (docs/long-history.md).</summary>
    public static readonly DateOnly DailyHistoryDefaultFrom = new(2000, 1, 4);

    private static async Task<int> DailyHistoryAsync(
        IServiceProvider services,
        string? command,
        Arguments options,
        TextWriter output,
        TextWriter error,
        CancellationToken cancellationToken)
    {
        try
        {
            return command switch
            {
                "fetch" => await DailyHistoryFetchAsync(services, options, output, error, cancellationToken).ConfigureAwait(false),
                "pack" => DailyHistoryPack(services, options, output),
                _ => throw new UsageException($"daily-history 다음에는 fetch 또는 pack 이 옵니다 (받은 값 '{command}').")
            };
        }
        catch (Exception ex) when (ex is FormatException or InvalidDataException)
        {
            error.WriteLine("실패: " + ex.Message);
            return ExitFailed;
        }
    }

    private static async Task<int> DailyHistoryFetchAsync(
        IServiceProvider services,
        Arguments options,
        TextWriter output,
        TextWriter error,
        CancellationToken cancellationToken)
    {
        var folder = options.Value("out") ?? throw new UsageException("--out <폴더> 가 필요합니다 (받은 일봉과 진행 상태를 두는 곳).");
        var symbolsFile = options.Value("symbols-file");
        var service = services.GetRequiredService<MarketDataService>();
        var from = options.Date("from") ?? DailyHistoryDefaultFrom;
        var through = options.Date("through") ?? LastWeekdayBefore(service.Today);
        var perSecondText = options.Value("per-second");
        var allowSeparateToken = options.Flag("allow-separate-token");
        options.RejectUnknown();

        var perSecond = DailyHistoryFetch.DefaultPerSecond;
        if (perSecondText is not null
            && (!double.TryParse(perSecondText, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out perSecond)
                || perSecond <= 0 || perSecond > DailyHistoryFetch.MaxPerSecond))
        {
            throw new UsageException($"--per-second 는 0보다 크고 {DailyHistoryFetch.MaxPerSecond} 이하입니다 (받은 값 '{perSecondText}'). 워커의 장 밖 조회와 합쳐 초당 10회를 넘지 않게 하는 상한입니다.");
        }

        if (from > through)
        {
            throw new UsageException("--from 이 --through 보다 뒤입니다.");
        }

        if (through >= service.Today)
        {
            throw new UsageException("--through 는 오늘보다 앞의 날이어야 합니다 (오늘의 일봉은 아직 끝나지 않았을 수 있음).");
        }

        IReadOnlyList<string>? symbols = symbolsFile is null ? null : ReadSymbolsFile(symbolsFile);

        var broker = services.GetRequiredService<IBrokerInfo>();
        if (!broker.HasCredentials)
        {
            error.WriteLine($"실패: 증권사 키가 설정되어 있지 않습니다 ({TossOptions.ClientIdEnvironmentVariable}, {TossOptions.ClientSecretEnvironmentVariable}). 이 명령은 워커와 같은 계정, 같은 환경 파일로 돌려야 합니다.");
            return ExitFailed;
        }

        var tokenProblem = new TossTokenStore(services.GetRequiredService<IOptions<TossOptions>>().Value.TokenFilePath).TryPrepare();
        if (tokenProblem is not null && !allowSeparateToken)
        {
            error.WriteLine($"실패: 접근 토큰을 워커와 나눠 쓸 수 없습니다 ({tokenProblem}). 토스증권은 클라이언트당 유효한 토큰이 하나라, 이 명령이 토큰을 새로 받으면 워커의 토큰이 바로 무효가 됩니다. 워커와 같은 계정으로 돌리십시오 (docs/server-setup.md). 워커가 멈춰 있을 때 그래도 돌리려면 --allow-separate-token 을 붙이십시오.");
            return ExitFailed;
        }

        var marketOptions = services.GetRequiredService<IOptions<MarketDataOptions>>().Value;
        var risk = services.GetRequiredService<IOptions<RiskConfig>>().Value;
        var time = services.GetRequiredService<TimeProvider>();
        Func<DateTimeOffset, string?> whyNotNow = now => DailyHistoryWhyNotNow(now, service, marketOptions, risk);
        if (whyNotNow(time.GetUtcNow()) is { } notNow)
        {
            error.WriteLine($"실패: 지금은 돌지 않습니다: {notNow}. 평일 {QuietFrom(marketOptions, risk):HH\\:mm} ~ {marketOptions.DailyBarsFetchAfter:HH\\:mm} 밖(밤과 주말)에 돌리십시오.");
            return ExitUnfinished;
        }

        var lowDiskBytes = Math.Max(1024L, marketOptions.LowDiskFreeMegabytes) * 1024 * 1024;
        Func<string?> diskProblem = () =>
        {
            try
            {
                var free = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(folder))!).AvailableFreeSpace;
                return free < lowDiskBytes ? $"디스크 여유가 {free / 1024 / 1024}MB로 {lowDiskBytes / 1024 / 1024}MB 아래" : null;
            }
            catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
            {
                return null; // the size cannot be read here; the writes themselves still fail cleanly when the disk is full
            }
        };

        var fetch = new DailyHistoryFetch(
            folder, from, through, perSecond, services.GetRequiredService<IDailyHistoryClient>(), time, whyNotNow, diskProblem,
            line => output.WriteLine("  " + line));
        var state = fetch.Prepare(symbols);
        output.WriteLine(
            $"토스 일봉 {Format(state.From)} ~ {Format(state.Through)}, 종목 {state.Symbols.Count}개 (지금 상장 종목만: 생존 편향), " +
            $"원래 가격과 수정 가격 두 벌, 초당 {perSecond.ToString("0.##", CultureInfo.InvariantCulture)}회 이하 → {Path.GetFullPath(folder)}");
        var result = await fetch.RunAsync(state, cancellationToken).ConfigureAwait(false);
        output.WriteLine(
            $"{(result.Outcome == DailyHistoryOutcome.Done ? "끝" : "멈춤")}: 조회 {result.Calls}회, 쓴 파일 {result.FilesWritten}개, " +
            $"남은 종목 {result.Remaining}개, 증권사가 모르는 종목(404) {result.NotFound.Count}개, 이번에 실패한 종목 {result.FailedThisRun.Count}개.");
        if (result.Outcome == DailyHistoryOutcome.Stopped)
        {
            output.WriteLine($"  까닭: {result.StopReason}. 같은 명령을 장 밖 시간에 다시 돌리면 남은 종목부터 이어 받습니다.");
            return ExitUnfinished;
        }

        output.WriteLine($"  다음: Stonk.Worker market-data daily-history pack --out {folder}");
        return ExitOk;
    }

    private static int DailyHistoryPack(IServiceProvider services, Arguments options, TextWriter output)
    {
        var folder = options.Value("out") ?? throw new UsageException("--out <폴더> 가 필요합니다 (fetch 가 쓴 폴더).");
        var bundlePath = options.Value("bundle");
        var allowPartial = options.Flag("allow-partial");
        options.RejectUnknown();
        var state = DailyHistoryFetch.LoadState(folder)
                    ?? throw new InvalidOperationException($"'{folder}'에 받은 일봉이 없습니다 (state.json 없음).");
        bundlePath ??= Path.Combine(folder, DailyHistoryBundle.DefaultFileName(state.From, state.Through));
        var notFound = state.NotFound.ToHashSet(StringComparer.Ordinal);
        var unfinished = state.Symbols.Count(s => !notFound.Contains(s)
            && !(File.Exists(Path.Combine(folder, DailyHistoryFile.RawFolder, s + DailyHistoryFile.FileExtension))
                 && File.Exists(Path.Combine(folder, DailyHistoryFile.AdjustedFolder, s + DailyHistoryFile.FileExtension))));
        if (unfinished > 0 && !allowPartial)
        {
            output.WriteLine($"아직 받지 못한 종목이 {unfinished}개 있습니다. fetch 를 다시 돌려 끝내거나, 그래도 묶으려면 --allow-partial 을 붙이십시오.");
            return ExitUnfinished;
        }

        var manifest = DailyHistoryBundle.Pack(
            folder, state.Symbols, notFound, state.From, state.Through, state.Source, bundlePath, services.GetRequiredService<TimeProvider>());
        output.WriteLine($"묶음: {Path.GetFullPath(bundlePath)}");
        output.WriteLine(
            $"  {Format(manifest.From)} ~ {Format(manifest.Through)}, 종목 {manifest.Symbols.Count}개 가운데 파일이 있는 종목 {manifest.Files.Count / 2}개, " +
            $"404 {manifest.NotFound.Count}개, 남은 것 {manifest.Unfinished.Count}개, 행 {manifest.Files.Sum(f => (long)f.Rows):N0}개.");
        output.WriteLine("  묶음에는 일봉 파일과 그 목록(manifest.json)만 들어 있습니다. 키, 계좌, 주문 기록은 들어가지 않습니다.");
        return ExitOk;
    }

    private static IReadOnlyList<string> ReadSymbolsFile(string path)
    {
        if (!File.Exists(path))
        {
            throw new UsageException($"--symbols-file '{path}'가 없습니다.");
        }

        var symbols = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var number = 0;
        foreach (var raw in File.ReadLines(path))
        {
            number++;
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }

            if (!MinuteBarFile.IsValidSymbol(line))
            {
                throw new UsageException($"--symbols-file {number}째 줄 '{line}'은(는) 6자리 종목 코드가 아닙니다.");
            }

            if (seen.Add(line))
            {
                symbols.Add(line);
            }
        }

        return symbols.Count > 0 ? symbols : throw new UsageException($"--symbols-file '{path}'에 종목이 없습니다.");
    }

    /// <summary>
    /// Why no long-history query may go out at <paramref name="now"/>, or <c>null</c> when it may: never while the market
    /// may be open, and on a weekday never from <see cref="MarketDataOptions.DailyBarsQuietMinutesBeforeOpen"/> before the
    /// open until <see cref="MarketDataOptions.DailyBarsFetchAfter"/> (the trading loop, the after-close fetch, the daily
    /// archive and the worker's own daily bars come first).
    /// </summary>
    internal static string? DailyHistoryWhyNotNow(DateTimeOffset now, MarketDataService service, MarketDataOptions options, RiskConfig risk)
    {
        if (service.MarketMayBeOpen(now))
        {
            return "장 시간일 수 있음";
        }

        var local = TimeZoneInfo.ConvertTime(now, MarketTimeZone.Seoul);
        if (local.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
        {
            return null;
        }

        var time = TimeOnly.FromDateTime(local.DateTime);
        return time >= QuietFrom(options, risk) && time < options.DailyBarsFetchAfter
            ? $"평일 {QuietFrom(options, risk):HH\\:mm} ~ {options.DailyBarsFetchAfter:HH\\:mm}은 매매 루프와 장 마감 뒤 일의 몫"
            : null;
    }

    private static TimeOnly QuietFrom(MarketDataOptions options, RiskConfig risk) =>
        risk.MarketSession.MarketOpenTime.AddMinutes(-Math.Max(60, options.DailyBarsQuietMinutesBeforeOpen));

    private static DateOnly LastWeekdayBefore(DateOnly today)
    {
        var day = today.AddDays(-1);
        while (day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
        {
            day = day.AddDays(-1);
        }

        return day;
    }

    public const string DailyHistoryHelpText = """
        Stonk.Worker market-data daily-history: 토스 일봉의 긴 과거 받기 (docs/long-history.md L3).
        사람이 서버에서 한 번 돌리는 명령입니다. 워커의 설정·서비스·타이머를 바꾸지 않고, 주문을 내는 코드가 없습니다.
        지금 상장된 종목만 받을 수 있습니다 (상장폐지 종목은 토스가 404): 이 일봉으로 잰 성적에는 생존 편향이 있습니다.

        명령:
          fetch   --out <폴더> [--symbols-file <파일>] [--from <YYYY-MM-DD>] [--through <YYYY-MM-DD>]
                  [--per-second <수>] [--allow-separate-token]
                  종목마다 --from(기본 2000-01-04)부터 --through(기본 어제 또는 앞 평일)까지의 일봉을
                  원래 가격(adjusted=false)과 수정 가격(adjusted=true) 두 벌로 받아 <폴더>/raw, <폴더>/adjusted 에 씁니다.
                  --symbols-file: 한 줄에 종목 코드 하나 (# 줄과 빈 줄은 건너뜀). 처음 한 번만 주면 되고,
                    목록은 <폴더>/state.json 에 남아 다음 실행이 같은 목록으로 이어 받습니다.
                  --per-second: 이 명령의 초당 조회 수 (기본 5, 최대 6). 워커의 장 밖 조회(대개 초당 약 3회)와
                    합쳐 초당 10회를 넘지 않게 하는 값입니다.
                  평일 [장 시작 60분 전, 20:30) 과 장 시간에는 묻지 않습니다. 그 시간이 되면 멈추고 끝 코드 3을
                  돌려줍니다. 같은 명령을 다시 돌리면 남은 종목부터 이어 받습니다.
          pack    --out <폴더> [--bundle <파일>] [--allow-partial]
                  받은 파일을 검사해 묶음 하나(.tar.gz, manifest.json 포함)로 만듭니다. 파일만 읽습니다.
                  남은 종목이 있으면 --allow-partial 없이는 만들지 않습니다.

        끝 코드: 0 성공, 1 실패, 2 사용법 오류, 3 멈춤(남은 것이 있음, 다시 돌리면 이어 받음).

        """;
}
