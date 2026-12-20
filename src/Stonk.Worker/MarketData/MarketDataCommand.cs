using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Stonk.Broker.Toss;
using Stonk.Core.Interfaces;
using Stonk.Core.MarketData;
using Stonk.Core.Models;

namespace Stonk.Worker.MarketData;

/// <summary>
/// <c>Stonk.Worker market-data &lt;status|export|fetch&gt;</c>: one-off commands a person
/// runs on the server. They use the worker's own settings, never start the trading
/// loop, and have no order code path. <c>status</c> and <c>export</c> touch only
/// files; <c>fetch</c> makes read-only price queries to the broker.
/// </summary>
public static partial class MarketDataCommand
{
    public const string Name = "market-data";

    public const int ExitOk = 0;
    public const int ExitFailed = 1;
    public const int ExitUsage = 2;

    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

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

        if (args.Length >= 1 && args[0] == DailyHistoryName && (args.Length == 1 || args[1] is "help" or "--help" or "-h"))
        {
            output.Write(DailyHistoryHelpText);
            return args.Length == 1 ? ExitUsage : ExitOk;
        }

        if (args.Length == 0 || args[0] is "help" or "--help" or "-h")
        {
            output.Write(HelpText);
            return args.Length == 0 ? ExitUsage : ExitOk;
        }

        IHost? ownHost = null;
        try
        {
            var options = Arguments.Parse(args.Skip(args[0] == DailyHistoryName ? 2 : 1));
            if (services is null)
            {
                ownHost = WorkerCommandHost.Build();
                services = ownHost.Services;
            }

            switch (args[0])
            {
                case "status":
                    options.RejectUnknown();
                    return Status(services, output);
                case "export":
                    return Export(services, options, output);
                case "fetch":
                    return await FetchAsync(services, options, output, error, cancellationToken).ConfigureAwait(false);
                case DailyHistoryName:
                    return await DailyHistoryAsync(services, args.Skip(1).FirstOrDefault(), options, output, error, cancellationToken).ConfigureAwait(false);
                default:
                    throw new UsageException($"알 수 없는 명령 '{args[0]}'.");
            }
        }
        catch (UsageException ex)
        {
            error.WriteLine("사용법 오류: " + ex.Message);
            error.WriteLine("도움말: Stonk.Worker market-data --help");
            return ExitUsage;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            error.WriteLine("중단됨.");
            return ExitFailed;
        }
        catch (Exception ex) when (ex is MinuteBarBundleException
                                       or MinuteBarFormatException
                                       or IOException
                                       or UnauthorizedAccessException
                                       or InvalidOperationException
                                       or HttpRequestException
                                       or ArgumentException)
        {
            error.WriteLine("실패: " + ex.Message);
            return ExitFailed;
        }
        finally
        {
            ownHost?.Dispose();
        }
    }

    private static int Status(IServiceProvider services, TextWriter output)
    {
        var options = services.GetRequiredService<IOptions<MarketDataOptions>>().Value;
        var broker = services.GetRequiredService<IBrokerInfo>();
        var storage = services.GetRequiredService<MarketDataStorage>();

        output.WriteLine($"시세 기록 폴더: {storage.DataDirectory}");
        output.WriteLine($"기록 설정: {(options.Enabled ? "켜짐" : "꺼짐")}, 보관 {options.RetentionDays}일, 용량 한도 {options.MaxTotalMegabytes}MB, " +
                         $"장 마감 뒤 그날 분봉 다시 받기 {(options.ExactBarsAfterClose ? "함" : "안 함")}, " +
                         $"과거 분봉 {(options.BackfillEnabled ? $"{options.BackfillDays}일 전까지 받음" : "받지 않음")}");
        output.WriteLine($"기록 종목: 피드 상위 {options.RecordTopN}종목 (매매 종목은 언제나 포함), 서버에 두는 기간 {options.KeepDays}일, 디스크 여유 하한 {options.LowDiskFreeMegabytes}MB");
        output.WriteLine($"증권사 키({broker.Name}): {(broker.HasCredentials ? "설정됨" : "없음 (키가 없으면 아무것도 기록하지 않습니다)")}");

        if (!Directory.Exists(storage.MinuteDirectory))
        {
            output.WriteLine("기록된 시세: 없음 (폴더가 아직 없습니다)");
            return ExitOk;
        }

        var store = storage.Store;
        var dates = store.ListDates();
        long bytes = 0;
        var files = 0;
        var bySource = new SortedDictionary<string, int>(StringComparer.Ordinal);
        foreach (var date in dates)
        {
            foreach (var symbol in store.ListSymbols(date))
            {
                var path = store.GetPath(date, symbol);
                files++;
                bytes += new FileInfo(path).Length;
                var source = MinuteBarFile.TryReadSource(path) ?? "(읽을 수 없음)";
                bySource[source] = bySource.GetValueOrDefault(source) + 1;
            }
        }

        if (dates.Count == 0)
        {
            output.WriteLine("기록된 시세: 없음");
        }
        else
        {
            output.WriteLine($"기록된 날: {dates.Count}일 ({Format(dates[0])} ~ {Format(dates[^1])}), 파일 {files}개, {bytes / 1024.0 / 1024.0:F1}MB");
            output.WriteLine("출처별 파일 수: " + string.Join(", ", bySource.Select(s => $"{s.Key} {s.Value}")));
            output.WriteLine($"가장 최근 날 {Format(dates[^1])}: 종목 {store.ListSymbols(dates[^1]).Count}개");
        }

        var state = BackfillState.Load(storage.StateDirectory);
        output.WriteLine($"과거 분봉을 물었는데 봉이 없던 종목-일: {state.EmptyCount}");
        output.WriteLine($"올라간 것을 확인하고 서버에서 비운 날: {ReleasedDays.Load(storage.StateDirectory).Count}일");
        if (Directory.Exists(storage.DailyDirectory))
        {
            // Issue #85: the symbol-days the trading side still reads with Toss's close (no regular-session close yet).
            var (rows, days) = new RegularDailyBars(storage).CountTossCloses();
            output.WriteLine($"일봉 가운데 정규장 종가가 없어 토스 종가로 읽는 종목-일: {rows} ({days}일). " +
                             $"공공데이터포털 일봉 파일을 {storage.DailyDataGoDirectory}에 넣으면 그 값으로 읽습니다 (docs/daily-bar-format.md)");
        }

        return ExitOk;
    }

    private static int Export(IServiceProvider services, Arguments options, TextWriter output)
    {
        var from = options.RequiredDate("from");
        var to = options.RequiredDate("to");
        var outPath = options.Value("out") ?? Path.Combine(Directory.GetCurrentDirectory(), MinuteBarBundle.DefaultFileName(from, to));
        options.RejectUnknown();
        if (from > to)
        {
            throw new UsageException("--from 이 --to 보다 뒤입니다.");
        }

        var storage = services.GetRequiredService<MarketDataStorage>();
        if (!Directory.Exists(storage.MinuteDirectory))
        {
            throw new InvalidOperationException($"시세 폴더 '{storage.MinuteDirectory}'가 없습니다. 아직 기록된 시세가 없습니다.");
        }

        // Only minute-bar files under the minute folder are read: nothing else can get in.
        var manifest = MinuteBarBundle.Export(storage.Store, from, to, outPath, services.GetRequiredService<TimeProvider>());
        if (manifest.FileCount == 0)
        {
            output.WriteLine($"주의: {Format(from)} ~ {Format(to)} 사이에 기록된 시세가 없습니다. 빈 묶음을 썼습니다.");
        }

        output.WriteLine($"묶음: {outPath}");
        output.WriteLine($"  날짜 {manifest.DateCount}일 ({FormatOrDash(manifest.FirstDate)} ~ {FormatOrDash(manifest.LastDate)}), 종목 {manifest.SymbolCount}개, 파일 {manifest.FileCount}개, 봉 {manifest.BarCount}개");
        output.WriteLine($"  출처: {(manifest.Sources.Count == 0 ? "-" : string.Join(", ", manifest.Sources))}");
        output.WriteLine("  묶음에는 시세 파일과 그 목록(manifest.json)만 들어 있습니다. 키, 계좌, 주문 기록은 들어가지 않습니다.");
        return ExitOk;
    }

    private static async Task<int> FetchAsync(
        IServiceProvider services,
        Arguments options,
        TextWriter output,
        TextWriter error,
        CancellationToken cancellationToken)
    {
        var service = services.GetRequiredService<MarketDataService>();
        var today = service.Today;
        var to = options.Date("to") ?? today;
        var from = options.Date("from") ?? to.AddDays(-7);
        var symbolsText = options.Value("symbols");
        var overwrite = options.Flag("overwrite");
        var allowMarketHours = options.Flag("allow-market-hours");
        var allowSeparateToken = options.Flag("allow-separate-token");
        options.RejectUnknown();
        if (from > to)
        {
            throw new UsageException("--from 이 --to 보다 뒤입니다.");
        }

        var broker = services.GetRequiredService<IBrokerInfo>();
        if (!broker.HasCredentials)
        {
            error.WriteLine($"실패: 증권사 키가 설정되어 있지 않습니다 ({TossOptions.ClientIdEnvironmentVariable}, {TossOptions.ClientSecretEnvironmentVariable}). 이 명령은 워커와 같은 계정, 같은 환경 파일로 돌려야 합니다.");
            return ExitFailed;
        }

        // One valid token per client: a command that cannot share the worker's token
        // would get its own and revoke the worker's.
        var tokenProblem = new TossTokenStore(services.GetRequiredService<IOptions<TossOptions>>().Value.TokenFilePath).TryPrepare();
        if (tokenProblem is not null && !allowSeparateToken)
        {
            error.WriteLine($"실패: 접근 토큰을 워커와 나눠 쓸 수 없습니다 ({tokenProblem}). 토스증권은 클라이언트당 유효한 토큰이 하나라, 이 명령이 토큰을 새로 받으면 워커의 토큰이 바로 무효가 됩니다. 서버를 재설치해 상태 폴더를 만든 뒤 워커와 같은 계정으로 돌리십시오 (docs/server-setup.md). 워커가 멈춰 있을 때 그래도 돌리려면 --allow-separate-token 을 붙이십시오.");
            return ExitFailed;
        }

        if (service.MarketMayBeOpen(services.GetRequiredService<TimeProvider>().GetUtcNow()) && !allowMarketHours)
        {
            error.WriteLine("실패: 지금은 장 시간일 수 있습니다 (평일 정규장 시간이고 휴장일로 확인되지 않음). 장중의 캔들 조회는 매매 루프의 몫이므로 장 밖에서 돌리십시오. 그래도 돌리려면 --allow-market-hours 를 붙이십시오.");
            return ExitFailed;
        }

        IReadOnlyList<string> symbols;
        if (symbolsText is null)
        {
            symbols = await services.GetRequiredService<MarketDataWatchlist>().ResolveAsync(cancellationToken).ConfigureAwait(false);
        }
        else
        {
            symbols = symbolsText.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        }

        var invalid = symbols.FirstOrDefault(s => !MinuteBarFile.IsValidSymbol(s));
        if (invalid is not null || symbols.Count == 0)
        {
            throw new UsageException($"종목 코드 '{invalid}'가 6자리 코드가 아니거나 종목이 없습니다.");
        }

        output.WriteLine($"{Format(from)} ~ {Format(to)}, 종목 {symbols.Count}개의 분봉을 받습니다 ({broker.Name}, 정규장의 봉, 수정주가 미적용).");
        var (written, empty, skipped) = await service
            .FetchRangeAsync(symbols, from, to, overwrite, line => output.WriteLine("  " + line), cancellationToken)
            .ConfigureAwait(false);
        output.WriteLine($"끝: 쓴 파일 {written}개, 봉이 없던 종목-일 {empty}개, 이미 있어 건너뛴 것 {skipped}개.");
        return ExitOk;
    }

    private static string Format(DateOnly date) => date.ToString("yyyy-MM-dd", Invariant);

    private static string FormatOrDash(DateOnly? date) => date is null ? "-" : Format(date.Value);

    private sealed class UsageException(string message) : Exception(message);

    private sealed class Arguments
    {
        private static readonly HashSet<string> FlagNames = new(StringComparer.Ordinal) { "overwrite", "allow-market-hours", "allow-separate-token", "allow-partial" };

        private readonly Dictionary<string, string> _values = new(StringComparer.Ordinal);
        private readonly HashSet<string> _flags = new(StringComparer.Ordinal);
        private readonly HashSet<string> _read = new(StringComparer.Ordinal);

        public static Arguments Parse(IEnumerable<string> args)
        {
            var parsed = new Arguments();
            using var enumerator = args.GetEnumerator();
            while (enumerator.MoveNext())
            {
                var name = enumerator.Current;
                if (!name.StartsWith("--", StringComparison.Ordinal) || name.Length == 2)
                {
                    throw new UsageException($"'{name}'은(는) 옵션이 아닙니다.");
                }

                var key = name[2..];
                if (FlagNames.Contains(key))
                {
                    parsed._flags.Add(key);
                    continue;
                }

                if (!enumerator.MoveNext())
                {
                    throw new UsageException($"{name} 에 값이 없습니다.");
                }

                if (!parsed._values.TryAdd(key, enumerator.Current))
                {
                    throw new UsageException($"{name} 가 두 번 나왔습니다.");
                }
            }

            return parsed;
        }

        public string? Value(string key)
        {
            _read.Add(key);
            return _values.GetValueOrDefault(key);
        }

        public bool Flag(string key)
        {
            _read.Add(key);
            return _flags.Contains(key);
        }

        public DateOnly? Date(string key)
        {
            var text = Value(key);
            if (text is null)
            {
                return null;
            }

            return DateOnly.TryParseExact(text, "yyyy-MM-dd", Invariant, DateTimeStyles.None, out var date)
                ? date
                : throw new UsageException($"--{key} 는 YYYY-MM-DD 여야 합니다 (받은 값 '{text}').");
        }

        public DateOnly RequiredDate(string key) =>
            Date(key) ?? throw new UsageException($"--{key} YYYY-MM-DD 가 필요합니다.");

        public void RejectUnknown()
        {
            var unknown = _values.Keys.Concat(_flags).Where(k => !_read.Contains(k)).Order(StringComparer.Ordinal).ToList();
            if (unknown.Count > 0)
            {
                throw new UsageException("모르는 옵션: " + string.Join(", ", unknown.Select(k => "--" + k)));
            }
        }
    }

    public const string HelpText = """
        Stonk.Worker market-data: 서버에 쌓인 분 단위 시세를 다루는 명령.
        매매 루프를 시작하지 않으며 주문을 내는 코드가 없습니다.

        명령:
          status   기록 폴더, 기록된 날과 종목, 용량을 보여 줍니다. 파일만 읽습니다.
          export   기록된 시세를 날짜 범위로 골라 묶음 파일 하나(.tar.gz)로 만듭니다. 파일만 읽습니다.
                     --from <YYYY-MM-DD> --to <YYYY-MM-DD> [--out <파일>]
                     --out 이 없으면 지금 폴더에 stonk-bars-<from>_<to>.tar.gz 로 씁니다.
          daily-history fetch|pack
                   토스 일봉을 2000년부터 종목마다 받아 한 폴더에 쌓고, 묶음 하나로 만듭니다.
                   사람이 한 번 돌리는 명령이고 장 밖 시간에만 묻습니다 (docs/long-history.md L3).
                   자세한 것: Stonk.Worker market-data daily-history --help
          fetch    증권사에서 분봉을 받아 기록 폴더에 씁니다 (가격 조회만 합니다).
                     [--from <YYYY-MM-DD>] [--to <YYYY-MM-DD>] [--symbols <a,b,c>]
                     [--overwrite] [--allow-market-hours] [--allow-separate-token]
                     기본은 오늘까지 7일, 감시 종목 전체. 이미 그날의 최종 분봉이 있는 날은 건너뜁니다.
                     장 시간에는 돌지 않습니다 (--allow-market-hours 로 풀 수 있음).
                     접근 토큰을 워커와 나눠 쓸 수 없으면 돌지 않습니다 (워커의 토큰을 끊기 때문).

        워커는 이 일을 스스로 합니다 (장중에 끝난 봉을 적고, 장 마감 뒤 그날을 다시 받고, 장 밖에서 과거 분봉을 받음).
        이 명령은 사람이 직접 확인하거나 다시 받을 때 씁니다.
        끝 코드: 0 성공, 1 실패, 2 사용법 오류.

        """;
}
