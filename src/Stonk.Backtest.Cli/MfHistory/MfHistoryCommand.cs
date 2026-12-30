using System.Globalization;
using System.Text.Json;

namespace Stonk.Backtest.Cli.MfHistory;

/// <summary>
/// <c>mf-history</c>: rebuilds past magic-formula rankings from DART and data.go.kr (docs/magic-formula-history.md).
/// Steps 1 to 5 of section 9: the folder from the config file, the two API keys, today's call budget,
/// <c>status</c>, <c>fetch --datago</c> (prices and listed items of every day) and <c>fetch --dart-companies</c>
/// (DART's company list, the share code ↔ 고유번호 links, company overviews and periodic-report lists) and
/// <c>fetch --dart-fs</c> (the full financial statements of each period those reports cover); step 5, <c>filings</c>
/// (the account table read over those statements into <c>derived/filings/</c>); step 6, <c>build</c> (a feed for
/// <c>--feed-history</c> per trading day, and <c>--probe</c>, the look-ahead check of one day); step 7, <c>compare</c>
/// (the server's scorecards against the rebuilt feeds); step 9, <c>bars-request</c> (the list of missing minute bars for the server).
/// Everything the command prints passes through a <see cref="SecretRedactor"/> holding the keys.
/// </summary>
public static class MfHistoryCommand
{
    public static async Task<int> RunAsync(
        string[] args,
        TextWriter output,
        TextWriter error,
        ResearchEnvironment environment,
        CancellationToken cancellationToken)
    {
        var keyDirectory = Path.GetDirectoryName(Path.GetFullPath(environment.DefaultConfigPath ?? ResearchConfig.DefaultPath()))!;
        var dart = ApiKeys.Read(MfApi.Dart, keyDirectory, environment.GetEnvironmentVariable);
        var dataGo = ApiKeys.Read(MfApi.DataGo, keyDirectory, environment.GetEnvironmentVariable);
        // The proxy itself is installed for the whole process by Program.cs; here it is only read again for the log
        // line, and so that a proxy password is masked like the keys.
        OutboundProxy? proxy = null;
        string proxyLine;
        try
        {
            proxy = OutboundProxy.FromEnvironment(environment.GetEnvironmentVariable);
            proxyLine = proxy.Describe();
        }
        catch (OutboundProxyException ex)
        {
            proxyLine = "프록시 설정 오류: " + ex.Message;
        }

        var redactor = new SecretRedactor([dart.Value, dataGo.Value, .. proxy?.Secrets ?? []]);

        using var safeOutput = new RedactingTextWriter(output, redactor);
        using var safeError = new RedactingTextWriter(error, redactor);
        try
        {
            if (args.Length == 0)
            {
                throw new ResearchUsageException("mf-history 다음에 명령이 필요합니다: status, fetch --datago, fetch --krx, fetch --dart-companies, fetch --dart-fs, fetch --dart-old, fetch --dart-orig, fetch --dart-dividends, filings, build, compare, bars-request, bars-coverage, dividends, adjustments, adjustments-compare, daily-bars, daily-compare, diag dart");
            }

            return args[0] switch
            {
                "status" => Status(Options.Parse(args[1..], StatusOptions), safeOutput, environment, keyDirectory, dart, dataGo, redactor, proxyLine),
                "filings" => Filings(Options.Parse(args[1..], FilingsOptions), safeOutput, environment, redactor),
                "build" => await BuildAsync(Options.Parse(args[1..], BuildOptions), safeOutput, environment, redactor, cancellationToken)
                    .ConfigureAwait(false),
                "fetch" => await FetchAsync(Options.Parse(args[1..], FetchOptions), safeOutput, environment, keyDirectory, dart, dataGo, redactor, proxyLine, cancellationToken)
                    .ConfigureAwait(false),
                "compare" => await CompareAsync(Options.Parse(args[1..], CompareOptions), safeOutput, safeError, environment, redactor, cancellationToken)
                    .ConfigureAwait(false),
                "bars-request" => await BarsRequestAsync(Options.Parse(args[1..], BarsRequestOptions), safeOutput, environment, redactor, cancellationToken)
                    .ConfigureAwait(false),
                "diag" => await DiagAsync(args[1..], safeOutput, environment, keyDirectory, dart, redactor, proxyLine, proxy?.InUse ?? false, cancellationToken)
                    .ConfigureAwait(false),
                "dividends" => Dividends(Options.Parse(args[1..], DividendsOptions), safeOutput, environment, redactor),
                "adjustments" => Adjustments(Options.Parse(args[1..], AdjustmentsOptions), safeOutput, environment, redactor),
                "adjustments-compare" => AdjustmentsCompareCommand(Options.Parse(args[1..], AdjustmentsCompareOptions), safeOutput, environment, redactor),
                "daily-bars" => DailyBars(Options.Parse(args[1..], DailyBarsOptions), safeOutput, environment, redactor),
                "daily-compare" => DailyCompare(Options.Parse(args[1..], DailyCompareOptions), safeOutput, environment, redactor),
                "bars-coverage" => await BarsCoverageAsync(Options.Parse(args[1..], BarsCoverageOptions), safeOutput, environment, redactor, cancellationToken)
                    .ConfigureAwait(false),
                _ => throw new ResearchUsageException("모르는 mf-history 명령입니다. 쓸 수 있는 것: status, fetch --datago, fetch --krx, fetch --dart-companies, fetch --dart-fs, fetch --dart-old, fetch --dart-orig, fetch --dart-dividends, filings, build, compare, bars-request, bars-coverage, dividends, adjustments, adjustments-compare, daily-bars, daily-compare, diag dart")
            };
        }
        catch (ResearchUsageException ex)
        {
            safeError.WriteLine("사용법 오류: " + ex.Message);
            safeError.WriteLine("도움말: stonk-research --help");
            return BacktestCommandLine.ExitUsage;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            safeError.WriteLine("멈췄습니다. 받은 것은 그대로 두었고, 다음 실행이 남은 것부터 합니다.");
            return BacktestCommandLine.ExitFailed;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or JsonException
                                       or Stonk.Screener.Publishing.FeedPublishException or Stonk.Core.Feeds.MagicFormulaFeedValidationException)
        {
            safeError.WriteLine("실패: " + ex.Message);
            return BacktestCommandLine.ExitFailed;
        }
    }

    private static (ResearchConfig Config, MfHistoryStore Store) Open(Options options, ResearchEnvironment environment, SecretRedactor redactor)
    {
        var configPath = options.Config ?? environment.DefaultConfigPath ?? ResearchConfig.DefaultPath();
        var config = ResearchConfig.Load(configPath, mustExist: options.Config is not null);
        var folder = !string.IsNullOrWhiteSpace(options.Dir) ? options.Dir : config.MfHistory;
        if (string.IsNullOrWhiteSpace(folder))
        {
            throw new ResearchUsageException(
                $"mf-history 폴더가 필요합니다. --dir <폴더>로 주거나 설정 파일 '{configPath}'에 적으십시오. " +
                "설정 파일 예: {\"mfHistory\": \"<저장소 밖의 폴더>\"}");
        }

        return (config, new MfHistoryStore(ResearchConfig.ExpandHome(folder), redactor));
    }

    private static DailyBudget LoadBudget(MfHistoryStore store, ResearchConfig config, TimeProvider time) =>
        DailyBudget.Load(
            store,
            time,
            config.MfHistoryDartDailyCalls ?? DailyBudget.DefaultDartCalls,
            config.MfHistoryDataGoDailyCalls ?? DailyBudget.DefaultDataGoCalls);

    private static async Task<int> FetchAsync(
        Options options,
        TextWriter output,
        ResearchEnvironment environment,
        string keyDirectory,
        ApiKey dart,
        ApiKey dataGo,
        SecretRedactor redactor,
        string proxyLine,
        CancellationToken cancellationToken)
    {
        output.WriteLine(proxyLine);
        var datago = options.Flags.Contains("datago");
        var dartCompanies = options.Flags.Contains("dart-companies");
        var dartFs = options.Flags.Contains("dart-fs");
        var dartDividends = options.Flags.Contains("dart-dividends");
        var dartOld = options.Flags.Contains("dart-old");
        var dartOrig = options.Flags.Contains("dart-orig");
        var krx = options.Flags.Contains("krx");
        if ((datago ? 1 : 0) + (dartCompanies ? 1 : 0) + (dartFs ? 1 : 0) + (dartDividends ? 1 : 0) + (dartOld ? 1 : 0) + (dartOrig ? 1 : 0) + (krx ? 1 : 0) != 1)
        {
            throw new ResearchUsageException(
                "mf-history fetch 에는 받을 것 하나가 필요합니다: --datago (시세), --krx (받아 둔 KRX 일별매매정보 2010~2019 넣기), --dart-companies (DART 회사 쪽, 시세를 받은 뒤), " +
                "--dart-fs (DART 재무제표, 회사 쪽을 받은 뒤), --dart-old (2009~2014 사업보고서의 XBRL과 원문, 회사 쪽을 받은 뒤), --dart-orig (2015~ 정정 기간의 원래 제출본 XBRL, --dart-fs 뒤) 또는 --dart-dividends (DART 현금배당 결정 공시).");
        }

        if (options.Flags.Contains("no-naver") && !dartCompanies)
        {
            throw new ResearchUsageException("--no-naver 는 --dart-companies 와 함께만 씁니다.");
        }

        if (options.Value("krx-dir") is not null && !krx)
        {
            throw new ResearchUsageException("--krx-dir 는 --krx 와 함께만 씁니다.");
        }

        if (krx)
        {
            return FetchKrx(options, output, environment, redactor);
        }

        if (dartDividends)
        {
            return await FetchDartDividendsAsync(options, output, environment, keyDirectory, dart, redactor, cancellationToken)
                .ConfigureAwait(false);
        }

        if (dartOld)
        {
            if (options.Date("from") is not null || options.Date("to") is not null)
            {
                throw new ResearchUsageException("--dart-old 는 --from/--to 를 받지 않습니다 (이은 회사의 2009~2014 사업연도 전부).");
            }

            return await FetchDartOldAsync(options, output, environment, keyDirectory, dart, redactor, cancellationToken)
                .ConfigureAwait(false);
        }

        if (dartOrig)
        {
            if (options.Date("from") is not null || options.Date("to") is not null)
            {
                throw new ResearchUsageException("--dart-orig 는 --from/--to 를 받지 않습니다 (2015 회계연도 이후 정정 기간의 이전 제출본 전부).");
            }

            return await FetchDartOrigAsync(options, output, environment, keyDirectory, dart, redactor, cancellationToken)
                .ConfigureAwait(false);
        }

        if (dartFs)
        {
            if (options.Date("from") is not null || options.Date("to") is not null)
            {
                throw new ResearchUsageException("--dart-fs 는 --from/--to 를 받지 않습니다 (이은 회사의 2015 회계연도부터 전부).");
            }

            return await FetchDartFsAsync(options, output, environment, keyDirectory, dart, redactor, cancellationToken)
                .ConfigureAwait(false);
        }

        if (dartCompanies)
        {
            if (options.Date("from") is not null || options.Date("to") is not null)
            {
                throw new ResearchUsageException("--dart-companies 는 --from/--to 를 받지 않습니다 (받아 둔 시세의 U 전부).");
            }

            return await FetchDartCompaniesAsync(options, output, environment, keyDirectory, dart, redactor, cancellationToken)
                .ConfigureAwait(false);
        }

        var latest = MarketFetch.LatestAvailable(environment.Time);
        var from = options.Date("from") ?? MarketFetch.DefaultFrom;
        var to = options.Date("to") ?? latest;
        if (to > latest)
        {
            throw new ResearchUsageException(
                $"--to 는 {latest:yyyy-MM-dd} 까지입니다 (data.go.kr는 영업일 하루 뒤 13시 이후에 그날 것을 줍니다).");
        }

        if (from > to)
        {
            throw new ResearchUsageException("--from 이 --to 보다 늦습니다.");
        }

        var (config, store) = Open(options, environment, redactor);
        if (!dataGo.IsUsable)
        {
            output.WriteLine("data.go.kr 키: " + Describe(dataGo, keyDirectory));
            return BacktestCommandLine.ExitFailed;
        }

        var baseUrl = config.MfHistoryDataGoUrl ?? DataGoApi.DefaultBaseUrl;
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var baseUri))
        {
            throw new InvalidOperationException($"설정의 \"mfHistoryDataGoUrl\" 이 주소가 아닙니다: {baseUrl}");
        }

        var budget = LoadBudget(store, config, environment.Time);
        using var client = new DataGoClient(baseUri, dataGo.Value!, budget, environment.Time, environment.Delay, environment.MfHistoryHttpHandler);
        var fetch = new MarketFetch(store, client, budget, output);
        return await fetch.RunAsync(from, to, MarketFetch.KoreanToday(environment.Time), cancellationToken).ConfigureAwait(false);
    }

    private static (DartClient Client, DailyBudget Budget) OpenDart(
        ResearchConfig config,
        MfHistoryStore store,
        ApiKey dart,
        ResearchEnvironment environment,
        TextWriter output)
    {
        var baseUrl = config.MfHistoryDartUrl ?? DartClient.DefaultBaseUrl;
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var baseUri))
        {
            throw new InvalidOperationException($"설정의 \"mfHistoryDartUrl\" 이 주소가 아닙니다: {baseUrl}");
        }

        var connection = DartConnection.From(config.MfHistoryDartConnection);
        var curl = CurlFactory(environment);
        HttpMessageHandler? handler = environment.MfHistoryHttpHandler;
        if (connection.UsesCurl)
        {
            if (environment.MfHistoryCurlHandler is { } fake)
            {
                handler = fake(connection);
            }
            else if (handler is null)
            {
                if (curl is null)
                {
                    throw new CurlNotFoundException(CurlHandler.DefaultProgram);
                }

                handler = curl(connection);
            }

            output.WriteLine("DART: curl 로 부릅니다 (설정 \"mfHistoryDartConnection\": {\"client\": \"curl\"}).");
        }

        // On Linux, .NET's own connection moves to curl when it keeps breaking (issue #56); elsewhere only when asked.
        Func<HttpMessageHandler>? fallback = curl is not null && (OperatingSystem.IsLinux() || environment.MfHistoryCurlHandler is not null)
            ? () => curl(connection with { Client = DartConnection.Curl })
            : null;
        var budget = LoadBudget(store, config, environment.Time);
        // A CurlHandler holds nothing to let go of, so the client need not own it.
        return (new DartClient(baseUri, dart.Value!, budget, environment.Time, environment.Delay, handler, connection, fallback, output.WriteLine), budget);
    }

    /// <summary>
    /// Makes curl handlers: the tests' stand-in, else a real curl when it is on the PATH and no fake HTTP handler is
    /// given (a test must never reach a real curl), else null.
    /// </summary>
    private static Func<DartConnection, HttpMessageHandler>? CurlFactory(ResearchEnvironment environment)
    {
        if (environment.MfHistoryCurlHandler is { } fake)
        {
            return fake;
        }

        if (environment.MfHistoryHttpHandler is not null || CurlHandler.Find() is not { } path)
        {
            return null;
        }

        var proxy = CurlHandler.ProxyFromEnvironment(environment.GetEnvironmentVariable);
        return c => new CurlHandler(c, proxy, path);
    }

    /// <summary><c>diag dart</c>: one company.json call per way of connecting (issue #56), see <see cref="DartDiagnosis"/>.</summary>
    private static async Task<int> DiagAsync(
        string[] args,
        TextWriter output,
        ResearchEnvironment environment,
        string keyDirectory,
        ApiKey dart,
        SecretRedactor redactor,
        string proxyLine,
        bool proxyInUse,
        CancellationToken cancellationToken)
    {
        if (args.Length == 0 || args[0] != "dart")
        {
            throw new ResearchUsageException("mf-history diag 다음에는 dart 가 옵니다: mf-history diag dart");
        }

        var options = Options.Parse(args[1..], DiagOptions);
        var (config, store) = Open(options, environment, redactor);
        output.WriteLine(proxyLine);
        if (!dart.IsUsable)
        {
            output.WriteLine("DART 키: " + Describe(dart, keyDirectory));
            return BacktestCommandLine.ExitFailed;
        }

        var baseUrl = config.MfHistoryDartUrl ?? DartClient.DefaultBaseUrl;
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var baseUri) || baseUri.Scheme != Uri.UriSchemeHttps)
        {
            throw new InvalidOperationException($"설정의 \"mfHistoryDartUrl\" 이 https 주소가 아닙니다: {baseUrl}");
        }

        if (!baseUri.AbsoluteUri.EndsWith('/'))
        {
            baseUri = new Uri(baseUri.AbsoluteUri + "/");
        }

        var budget = LoadBudget(store, config, environment.Time);
        var curl = CurlFactory(environment);
        var diagnosis = new DartDiagnosis(baseUri, dart.Value!, budget, redactor, output, environment.MfHistoryHttpHandler, curl,
            CurlHandler.ProxyFromEnvironment(environment.GetEnvironmentVariable));
        return await diagnosis.RunAsync(DartConnection.From(config.MfHistoryDartConnection), proxyInUse, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<int> FetchDartDividendsAsync(
        Options options,
        TextWriter output,
        ResearchEnvironment environment,
        string keyDirectory,
        ApiKey dart,
        SecretRedactor redactor,
        CancellationToken cancellationToken)
    {
        var today = MarketFetch.KoreanToday(environment.Time);
        var from = options.Date("from") ?? DartDividends.DefaultFrom;
        var to = options.Date("to") ?? today;
        if (from > to)
        {
            throw new ResearchUsageException("--from 이 --to 보다 늦습니다.");
        }

        var (config, store) = Open(options, environment, redactor);
        if (!dart.IsUsable)
        {
            output.WriteLine("DART 키: " + Describe(dart, keyDirectory));
            return BacktestCommandLine.ExitFailed;
        }

        var (client, budget) = OpenDart(config, store, dart, environment, output);
        using (client)
        {
            var fetch = new DartDividends(store, client, budget, output);
            return await fetch.RunAsync(from, to, today, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task<int> FetchDartFsAsync(
        Options options,
        TextWriter output,
        ResearchEnvironment environment,
        string keyDirectory,
        ApiKey dart,
        SecretRedactor redactor,
        CancellationToken cancellationToken)
    {
        var (config, store) = Open(options, environment, redactor);
        if (!dart.IsUsable)
        {
            output.WriteLine("DART 키: " + Describe(dart, keyDirectory));
            return BacktestCommandLine.ExitFailed;
        }

        var (client, budget) = OpenDart(config, store, dart, environment, output);
        using (client)
        {
            var fetch = new DartFinancialStatements(store, client, budget, output);
            return await fetch.RunAsync(MarketFetch.KoreanToday(environment.Time), cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task<int> FetchDartOldAsync(
        Options options,
        TextWriter output,
        ResearchEnvironment environment,
        string keyDirectory,
        ApiKey dart,
        SecretRedactor redactor,
        CancellationToken cancellationToken)
    {
        var (config, store) = Open(options, environment, redactor);
        if (!dart.IsUsable)
        {
            output.WriteLine("DART 키: " + Describe(dart, keyDirectory));
            return BacktestCommandLine.ExitFailed;
        }

        var (client, budget) = OpenDart(config, store, dart, environment, output);
        using (client)
        {
            var fetch = new DartOldReports(store, client, budget, output);
            return await fetch.RunAsync(MarketFetch.KoreanToday(environment.Time), cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task<int> FetchDartOrigAsync(
        Options options,
        TextWriter output,
        ResearchEnvironment environment,
        string keyDirectory,
        ApiKey dart,
        SecretRedactor redactor,
        CancellationToken cancellationToken)
    {
        var (config, store) = Open(options, environment, redactor);
        if (!dart.IsUsable)
        {
            output.WriteLine("DART 키: " + Describe(dart, keyDirectory));
            return BacktestCommandLine.ExitFailed;
        }

        var (client, budget) = OpenDart(config, store, dart, environment, output);
        using (client)
        {
            var fetch = new DartOriginalReports(store, client, budget, output);
            return await fetch.RunAsync(MarketFetch.KoreanToday(environment.Time), cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task<int> FetchDartCompaniesAsync(
        Options options,
        TextWriter output,
        ResearchEnvironment environment,
        string keyDirectory,
        ApiKey dart,
        SecretRedactor redactor,
        CancellationToken cancellationToken)
    {
        var (config, store) = Open(options, environment, redactor);
        if (!dart.IsUsable)
        {
            output.WriteLine("DART 키: " + Describe(dart, keyDirectory));
            return BacktestCommandLine.ExitFailed;
        }

        var (dartClient, budget) = OpenDart(config, store, dart, environment, output);
        using var client = dartClient;

        // Naver's industries (today's), only to compare the industry codes with. The screener's own polite client.
        // A handler given by the tests is theirs to dispose.
        var naverHttp = options.Flags.Contains("no-naver")
            ? null
            : new Stonk.Screener.Sources.PoliteHttp(environment.MfHistoryHttpHandler, environment.Delay, environment.Time);
        try
        {
            Func<CancellationToken, Task<IReadOnlyDictionary<string, string>>>? naver = naverHttp is null
                ? null
                : ct => new Stonk.Screener.Sources.HttpScreenerSources(naverHttp, environment.Time).GetIndustriesAsync(ct);
            var fetch = new DartCompanies(store, client, budget, output, naver);
            return await fetch.RunAsync(MarketFetch.KoreanToday(environment.Time), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (environment.MfHistoryHttpHandler is null)
            {
                naverHttp?.Dispose();
            }
        }
    }

    private static int FilingLag(Options options)
    {
        var lag = PointInTime.DefaultFilingLagDays;
        if (options.Value("filing-lag-days") is { } text
            && (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out lag) || lag > 30))
        {
            throw new ResearchUsageException("--filing-lag-days 는 0부터 30까지의 정수입니다 (기본 1: 접수일 ≤ 그날 − 1일).");
        }

        return lag;
    }

    private static async Task<int> BuildAsync(
        Options options,
        TextWriter output,
        ResearchEnvironment environment,
        SecretRedactor redactor,
        CancellationToken cancellationToken)
    {
        var lag = FilingLag(options);
        var (_, store) = Open(options, environment, redactor);
        if (options.Date("probe") is { } day)
        {
            if (options.Date("from") is not null || options.Date("to") is not null)
            {
                throw new ResearchUsageException("--probe 는 --from/--to 와 함께 쓰지 않습니다 (그날 하나를 두 번 만들어 견줌).");
            }

            return Probe(store, day, lag, redactor, output);
        }

        var summaries = PriceDays.ReadSummaries(store) ?? [];
        var lastDay = summaries.Where(kv => !kv.Value.Closed).Select(kv => kv.Key).Order(StringComparer.Ordinal).LastOrDefault();
        if (lastDay is null)
        {
            throw new ResearchUsageException("받아 둔 시세가 없습니다. 먼저 'stonk-research mf-history fetch --datago'(또는 2020년 앞은 'fetch --krx')를 돌리십시오.");
        }

        var from = options.Date("from") ?? MarketFetch.DefaultFrom;
        var to = options.Date("to") ?? DateOnly.ParseExact(lastDay, "yyyy-MM-dd", CultureInfo.InvariantCulture);
        if (from > to)
        {
            throw new ResearchUsageException("--from 이 --to 보다 늦습니다.");
        }

        return await new HistoryBuild(store, lag, output).RunAsync(from, to, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// <c>compare</c>: the server's scorecards come the way <c>sync</c> brings the day archives (rclone copy of
    /// <c>&lt;remote&gt;:&lt;folder&gt;/magic-formula</c> into <c>raw/scorecards/</c>, remote and folder from the options or
    /// the config file), then <see cref="HistoryCompare"/> sets them against the rebuilt feeds.
    /// </summary>
    private static async Task<int> CompareAsync(
        Options options,
        TextWriter output,
        TextWriter error,
        ResearchEnvironment environment,
        SecretRedactor redactor,
        CancellationToken cancellationToken)
    {
        var lag = FilingLag(options);
        var from = options.Date("from");
        var to = options.Date("to");
        if (from is not null && to is not null && from > to)
        {
            throw new ResearchUsageException("--from 이 --to 보다 늦습니다.");
        }

        var (config, store) = Open(options, environment, redactor);
        if (!options.Flags.Contains("no-download"))
        {
            static string? Pick(string? option, string? fromConfig) =>
                !string.IsNullOrWhiteSpace(option) ? option : string.IsNullOrWhiteSpace(fromConfig) ? null : fromConfig;

            var remote = Pick(options.Value("remote"), config.Remote);
            var folder = (Pick(options.Value("folder"), config.Folder) ?? ResearchConfig.DefaultFolder).Trim('/', '\\');
            var rclone = Pick(options.Value("rclone"), config.Rclone) is { } r ? ResearchConfig.ExpandHome(r) : environment.DefaultRcloneProgram ?? "rclone";
            if (remote is null)
            {
                throw new ResearchUsageException(
                    "--remote (rclone 원격 이름)이 필요합니다. 옵션으로 주거나 설정 파일의 \"remote\"에 적으십시오 (sync 와 같은 것). " +
                    "받아 둔 성적표만 견주려면: --no-download");
            }

            if (remote.Contains(':') || remote.StartsWith('-') || folder.StartsWith('-'))
            {
                throw new ResearchUsageException("--remote 는 rclone 원격 이름만 (':' 없이), --folder 는 그 안의 폴더입니다.");
            }

            var destination = store.PathOf(HistoryCompare.ScorecardFolder);
            Directory.CreateDirectory(destination);
            var source = $"{remote}:{folder}/magic-formula";
            output.WriteLine($"받기: rclone copy {source} {destination} ({HistoryCompare.ScorecardPattern})");
            var download = await SyncCommand.RunRcloneAsync(
                rclone,
                ["copy", source, destination, "--include", HistoryCompare.ScorecardPattern, "--max-depth", "1"],
                output,
                error,
                cancellationToken).ConfigureAwait(false);
            if (download == SyncCommand.RcloneMissing)
            {
                error.WriteLine($"실패: rclone을 실행할 수 없습니다 ('{rclone}'). rclone을 설치하고 PATH에 두거나 --rclone <경로> 로 알려 주십시오 (docs/data-sync.md).");
                error.WriteLine("이미 받아 둔 성적표만 견주려면: --no-download");
                return SyncCommand.ExitRcloneMissing;
            }

            if (download != 0)
            {
                error.WriteLine($"실패: rclone이 끝 코드 {download}로 끝났습니다. 위 메시지를 보십시오. 받기가 끝나지 않아 견주지 않았습니다.");
                return BacktestCommandLine.ExitFailed;
            }
        }

        return new HistoryCompare(store, lag, output).Run(from, to);
    }

    /// <summary>
    /// <c>bars-request</c>: the price folder from <c>--data</c> or the config file's <c>"data"</c> (the one <c>sync</c>
    /// imports into), the feeds from <c>feeds/</c>, the server's status file from <c>&lt;archives&gt;/extra/</c> (<c>--archives</c>
    /// or the config file's <c>"archives"</c>, where <c>sync</c> puts it); <see cref="BarsRequest"/> writes <c>request.json</c>.
    /// </summary>
    private static async Task<int> BarsRequestAsync(
        Options options,
        TextWriter output,
        ResearchEnvironment environment,
        SecretRedactor redactor,
        CancellationToken cancellationToken)
    {
        var (topN, from, to, store, data, status, _) = BarsInputs(options, environment, redactor, output);
        return await new BarsRequest(store, data, output, status)
            .RunAsync(topN, from, to, environment.Time, cancellationToken).ConfigureAwait(false);
    }

    /// <summary><c>bars-coverage</c>: the same inputs as <c>bars-request</c>; <see cref="BarsCoverage"/> writes <c>reports/bars-coverage.md</c>.</summary>
    private static async Task<int> BarsCoverageAsync(
        Options options,
        TextWriter output,
        ResearchEnvironment environment,
        SecretRedactor redactor,
        CancellationToken cancellationToken)
    {
        var (topN, from, to, store, data, status, statusPath) = BarsInputs(options, environment, redactor, output);
        return await new BarsCoverage(store, data, status, statusPath ?? "(--archives 없음)", output)
            .RunAsync(topN, from, to, environment.Time, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// <c>dividends</c>: builds the cash-dividend ledger (<c>derived/adjustments/dividends.csv</c>) and report
    /// (<c>reports/dividends.md</c>) from fetched OpenDART <c>현금ㆍ현물배당결정</c> disclosures (docs/holding-period.md 5.6, H6).
    /// </summary>
    private static int Dividends(Options options, TextWriter output, ResearchEnvironment environment, SecretRedactor redactor)
    {
        var (from, to) = Range(options);
        var topN = DividendBuild.DefaultTopN;
        if (options.Value("top-n") is { } text
            && (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out topN) || topN < 1 || topN > BarsRequest.MaxTopN))
        {
            throw new ResearchUsageException($"--top-n 은 1부터 {BarsRequest.MaxTopN}까지의 정수입니다 (기본 {DividendBuild.DefaultTopN}).");
        }

        var (_, store) = Open(options, environment, redactor);
        return new DividendBuild(store, output).Run(from, to, topN);
    }

    /// <summary>
    /// <c>adjustments</c>: the price adjustment table from the data.go.kr prices already fetched (docs/holding-period.md H1),
    /// merged with <c>derived/adjustments/dividends.csv</c> when present (H6), see <see cref="AdjustmentBuild"/>.
    /// With a price folder (<c>--data</c> or the config's <c>"data"</c>) the minute bars are checked against it too.
    /// </summary>
    private static int Adjustments(Options options, TextWriter output, ResearchEnvironment environment, SecretRedactor redactor)
    {
        var from = options.Date("from");
        var to = options.Date("to");
        if (from is not null && to is not null && from > to)
        {
            throw new ResearchUsageException("--from 이 --to 보다 늦습니다.");
        }

        var topN = DividendBuild.DefaultTopN;
        if (options.Value("top-n") is { } text
            && (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out topN) || topN < 1 || topN > BarsRequest.MaxTopN))
        {
            throw new ResearchUsageException($"--top-n 은 1부터 {BarsRequest.MaxTopN}까지의 정수입니다 (기본 {DividendBuild.DefaultTopN}).");
        }

        var (config, store) = Open(options, environment, redactor);
        Stonk.Core.MarketData.MinuteBarStore? bars = null;
        var data = !string.IsNullOrWhiteSpace(options.Value("data")) ? options.Value("data") : config.Data;
        if (!string.IsNullOrWhiteSpace(data))
        {
            data = ResearchConfig.ExpandHome(data);
            if (Directory.Exists(data))
            {
                bars = new Stonk.Core.MarketData.MinuteBarStore(data);
            }
            else if (options.Value("data") is not null)
            {
                throw new ResearchUsageException($"시세 폴더 '{data}'가 없습니다.");
            }
        }

        return new AdjustmentBuild(store, bars, output).Run(from, to, topN);
    }

    /// <summary>
    /// <c>daily-bars</c>: the data.go.kr prices already fetched as daily-bar files in <c>derived/daily/</c>
    /// (docs/holding-period.md H2, docs/daily-bar-format.md), see <see cref="DailyBarsBuild.Build"/>.
    /// </summary>
    private static int AdjustmentsCompareCommand(Options options, TextWriter output, ResearchEnvironment environment, SecretRedactor redactor)
    {
        var (from, to) = Range(options);
        var (config, store) = Open(options, environment, redactor);
        var data = !string.IsNullOrWhiteSpace(options.Value("data")) ? options.Value("data") : config.Data;
        if (string.IsNullOrWhiteSpace(data))
        {
            throw new ResearchUsageException("시세 폴더가 필요합니다: --data <시세 폴더> 또는 설정 파일의 \"data\".");
        }

        data = ResearchConfig.ExpandHome(data);
        if (!Directory.Exists(data))
        {
            throw new ResearchUsageException($"시세 폴더 '{data}'가 없습니다.");
        }

        return new AdjustmentsCompare(store, output).Run(data, from, to);
    }

    private static int DailyBars(Options options, TextWriter output, ResearchEnvironment environment, SecretRedactor redactor)
    {
        var (from, to) = Range(options);
        var (_, store) = Open(options, environment, redactor);
        return new DailyBarsBuild(store, output).Build(from, to, options.Flags.Contains("force"));
    }

    /// <summary>
    /// <c>daily-compare</c>: the server's Toss daily bars against data.go.kr's and the last minute close, on every day of the
    /// price folder (<c>--data</c> or the config's <c>"data"</c>) that has them, see <see cref="DailyBarsBuild.Compare"/>.
    /// </summary>
    private static int DailyCompare(Options options, TextWriter output, ResearchEnvironment environment, SecretRedactor redactor)
    {
        var (from, to) = Range(options);
        var (config, store) = Open(options, environment, redactor);
        var data = !string.IsNullOrWhiteSpace(options.Value("data")) ? options.Value("data") : config.Data;
        if (string.IsNullOrWhiteSpace(data))
        {
            throw new ResearchUsageException("시세 폴더가 필요합니다: --data <시세 폴더> 또는 설정 파일의 \"data\".");
        }

        data = ResearchConfig.ExpandHome(data);
        if (!Directory.Exists(data))
        {
            throw new ResearchUsageException($"시세 폴더 '{data}'가 없습니다.");
        }

        return new DailyBarsBuild(store, output).Compare(data, from, to);
    }

    private static (DateOnly? From, DateOnly? To) Range(Options options)
    {
        var from = options.Date("from");
        var to = options.Date("to");
        if (from is not null && to is not null && from > to)
        {
            throw new ResearchUsageException("--from 이 --to 보다 늦습니다.");
        }

        return (from, to);
    }

    private static (int TopN, DateOnly? From, DateOnly? To, MfHistoryStore Store, Stonk.Core.MarketData.MinuteBarStore Data, ExtraStatus? Status, string? StatusPath)
        BarsInputs(Options options, ResearchEnvironment environment, SecretRedactor redactor, TextWriter output)
    {
        var topN = BarsRequest.DefaultTopN;
        if (options.Value("top-n") is { } text
            && (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out topN) || topN < 1 || topN > BarsRequest.MaxTopN))
        {
            throw new ResearchUsageException($"--top-n 은 1부터 {BarsRequest.MaxTopN}까지의 정수입니다 (기본 {BarsRequest.DefaultTopN}, 검증의 --top-n 과 같게).");
        }

        var from = options.Date("from");
        var to = options.Date("to");
        if (from is not null && to is not null && from > to)
        {
            throw new ResearchUsageException("--from 이 --to 보다 늦습니다.");
        }

        var (config, store) = Open(options, environment, redactor);
        var data = !string.IsNullOrWhiteSpace(options.Value("data")) ? options.Value("data") : config.Data;
        if (string.IsNullOrWhiteSpace(data))
        {
            throw new ResearchUsageException(
                "시세 폴더가 필요합니다 (sync 가 하루 묶음을 넣는 곳). --data <폴더>로 주거나 설정 파일의 \"data\"에 적으십시오.");
        }

        data = ResearchConfig.ExpandHome(data);
        if (!Directory.Exists(data))
        {
            throw new ResearchUsageException($"시세 폴더 '{data}'가 없습니다. 먼저 'stonk-research sync'로 하루 묶음을 받으십시오.");
        }

        // The server's answers, brought by sync next to the extra archives. Optional: without them nothing is left out.
        var archives = !string.IsNullOrWhiteSpace(options.Value("archives")) ? options.Value("archives") : config.Archives;
        string? statusPath = null;
        ExtraStatus? status = null;
        if (!string.IsNullOrWhiteSpace(archives))
        {
            statusPath = ExtraStatus.PathIn(ResearchConfig.ExpandHome(archives));
            if (File.Exists(statusPath))
            {
                status = ExtraStatus.TryRead(statusPath, out var problem);
                if (status is null)
                {
                    output.WriteLine($"서버의 상태 파일 '{statusPath}'을(를) 쓰지 않습니다: {problem}.");
                }
            }
        }

        return (topN, from, to, store, new Stonk.Core.MarketData.MinuteBarStore(data), status, statusPath);
    }

    private static int Probe(MfHistoryStore store, DateOnly day, int lag, SecretRedactor redactor, TextWriter output)
    {
        var scratchRoot = Path.Combine(Path.GetTempPath(), $"stonk-mf-probe-{Guid.NewGuid():N}");
        try
        {
            var result = FeedLookAheadProbe.Run(store, new MfHistoryStore(scratchRoot, redactor), day, lag);
            output.WriteLine($"미리 보기 검사 {day:yyyy-MM-dd} (--filing-lag-days {lag}): 모든 자료로 {result.Full.Status}, 접수일이 그날 − {lag}일 뒤인 공시와 그날 뒤의 시세를 지우거나 바꾼 자료로 {result.Cut.Status}");
            if (result.Full.Status is not HistoryBuild.DayStatus.Written and not HistoryBuild.DayStatus.BadDay)
            {
                output.WriteLine("  그날은 피드를 만들 날이 아닙니다 (휴장이나 시세 없음). 거래일을 주십시오.");
                return BacktestCommandLine.ExitFailed;
            }

            if (result.Same)
            {
                output.WriteLine("  같음: 피드와 보고서가 바이트까지 같습니다.");
                return BacktestCommandLine.ExitOk;
            }

            output.WriteLine("  다름: " + result.Difference);
            output.WriteLine("  그날 알 수 없던 것을 읽었습니다. 이 피드는 쓰면 안 됩니다.");
            return BacktestCommandLine.ExitFailed;
        }
        finally
        {
            if (Directory.Exists(scratchRoot))
            {
                Directory.Delete(scratchRoot, recursive: true);
            }
        }
    }

    /// <summary><c>fetch --krx</c>: the KRX daily trading files of the configured folder into <c>derived/krx/</c>. Nothing is called.</summary>
    private static int FetchKrx(Options options, TextWriter output, ResearchEnvironment environment, SecretRedactor redactor)
    {
        var from = options.Date("from") ?? KrxImport.DefaultFrom;
        var to = options.Date("to") ?? KrxImport.DefaultTo;
        if (from > to)
        {
            throw new ResearchUsageException("--from 이 --to 보다 늦습니다.");
        }

        var (config, store) = Open(options, environment, redactor);
        var folder = !string.IsNullOrWhiteSpace(options.Value("krx-dir")) ? options.Value("krx-dir") : config.MfHistoryKrxDaily;
        if (string.IsNullOrWhiteSpace(folder))
        {
            throw new ResearchUsageException(
                "KRX 일별매매정보 폴더가 필요합니다. --krx-dir <폴더>로 주거나 설정 파일에 적으십시오. " +
                "설정 파일 예: {\"mfHistoryKrxDaily\": \"<stk_bydd_trd, ksq_bydd_trd 가 든 폴더>\"}");
        }

        return new KrxImport(store, ResearchConfig.ExpandHome(folder), output).Run(from, to);
    }

    private static int Filings(Options options, TextWriter output, ResearchEnvironment environment, SecretRedactor redactor)
    {
        var lag = FilingLag(options);

        var (_, store) = Open(options, environment, redactor);
        var table = options.Value("accounts") is { } path ? AccountTable.Load(path) : AccountTable.BuiltIn();
        return new DartFilings(store, table, lag, output).Run(MarketFetch.KoreanToday(environment.Time));
    }

    private static int Status(
        Options options,
        TextWriter output,
        ResearchEnvironment environment,
        string keyDirectory,
        ApiKey dart,
        ApiKey dataGo,
        SecretRedactor redactor,
        string proxyLine)
    {
        var (config, store) = Open(options, environment, redactor);
        output.WriteLine($"mf-history 폴더: {store.Root}");
        if (!Directory.Exists(store.Root))
        {
            output.WriteLine("  아직 없습니다. 처음 받을 때 만듭니다.");
        }
        else
        {
            output.WriteLine("  " + string.Join(", ", MfHistoryStore.Folders.Select(f => $"{f}/ {store.CountFiles(f)}개")));
        }

        output.WriteLine("키 (값은 보여 주지 않습니다):");
        var keyProblem = false;
        foreach (var key in new[] { dart, dataGo })
        {
            output.WriteLine($"  {Label(key.Api)}: {Describe(key, keyDirectory)}");
            keyProblem |= key.Problem is not null;
        }

        output.WriteLine(proxyLine);
        var budget = LoadBudget(store, config, environment.Time);
        output.WriteLine($"오늘({budget.Day:yyyy-MM-dd}, 한국 날짜)의 호출 몫:");
        foreach (var api in new[] { MfApi.Dart, MfApi.DataGo })
        {
            var line = string.Create(
                CultureInfo.InvariantCulture,
                $"  {Label(api)}: {budget.Used(api):N0} / {budget.Limit(api):N0}건 씀, {budget.Remaining(api):N0}건 남음");
            if (budget.StoppedByProvider(api))
            {
                line += " (오늘은 한도로 거절되어 그만둠)";
            }

            output.WriteLine(line);
        }

        return keyProblem ? BacktestCommandLine.ExitFailed : BacktestCommandLine.ExitOk;
    }

    private static string Label(MfApi api) => api == MfApi.Dart ? "DART" : "data.go.kr";

    private static string Describe(ApiKey key, string keyDirectory) => key switch
    {
        { Problem: { } problem } => "쓸 수 없음. " + problem,
        { Source: KeySource.EnvironmentVariable } => $"있음 (환경 변수 {ApiKeys.VariableName(key.Api)})",
        { Source: KeySource.KeyFile } => $"있음 (키 파일 '{Path.Combine(keyDirectory, ApiKeys.FileName(key.Api))}')",
        _ => $"없음. 환경 변수 {ApiKeys.VariableName(key.Api)}나 키 파일 '{Path.Combine(keyDirectory, ApiKeys.FileName(key.Api))}'에 두십시오."
    };

    private static readonly string[] StatusOptions = ["dir", "config"];
    private static readonly string[] DiagOptions = ["dir", "config"];
    private static readonly string[] FilingsOptions = ["dir", "config", "accounts", "filing-lag-days"];
    private static readonly string[] BuildOptions = ["dir", "config", "from", "to", "filing-lag-days", "probe"];
    private static readonly string[] FetchOptions = ["dir", "config", "from", "to", "datago", "dart-companies", "dart-fs", "dart-old", "dart-orig", "dart-dividends", "no-naver", "krx", "krx-dir"];
    private static readonly string[] CompareOptions = ["dir", "config", "from", "to", "filing-lag-days", "no-download", "remote", "folder", "rclone"];
    private static readonly string[] BarsRequestOptions = ["dir", "config", "data", "archives", "top-n", "from", "to"];
    private static readonly string[] BarsCoverageOptions = BarsRequestOptions;
    private static readonly string[] DividendsOptions = ["dir", "config", "top-n", "from", "to"];
    private static readonly string[] AdjustmentsOptions = ["dir", "config", "data", "top-n", "from", "to"];
    private static readonly string[] AdjustmentsCompareOptions = ["dir", "config", "data", "from", "to"];
    private static readonly string[] DailyBarsOptions = ["dir", "config", "from", "to", "force"];
    private static readonly string[] DailyCompareOptions = ["dir", "config", "data", "from", "to"];
    private static readonly HashSet<string> FlagNames = new(StringComparer.Ordinal) { "datago", "krx", "dart-companies", "dart-fs", "dart-old", "dart-orig", "dart-dividends", "no-naver", "no-download", "force" };

    private sealed class Options
    {
        private Dictionary<string, string> Values { get; init; } = [];

        public HashSet<string> Flags { get; private init; } = [];

        public string? Dir => Values.GetValueOrDefault("dir");

        public string? Config => Values.GetValueOrDefault("config");

        public string? Value(string name) => Values.GetValueOrDefault(name);

        public DateOnly? Date(string name)
        {
            if (Values.GetValueOrDefault(name) is not { } text)
            {
                return null;
            }

            return DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
                ? day
                : throw new ResearchUsageException($"--{name} 는 YYYY-MM-DD 꼴입니다.");
        }

        public static Options Parse(string[] args, string[] allowed)
        {
            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            var flags = new HashSet<string>(StringComparer.Ordinal);
            for (var i = 0; i < args.Length; i++)
            {
                var name = args[i];
                if (!name.StartsWith("--", StringComparison.Ordinal) || name.Length == 2)
                {
                    // Not echoed: a key pasted here by mistake must not reach the screen (it is also masked).
                    throw new ResearchUsageException("옵션은 --이름 값 꼴입니다. 키는 명령줄로 받지 않습니다 (환경 변수나 키 파일).");
                }

                var key = name[2..];
                if (!allowed.Contains(key))
                {
                    throw new ResearchUsageException($"모르는 옵션: {name}. 키는 명령줄로 받지 않습니다 (환경 변수나 키 파일).");
                }

                if (FlagNames.Contains(key))
                {
                    flags.Add(key);
                    continue;
                }

                if (i + 1 >= args.Length)
                {
                    throw new ResearchUsageException($"{name} 에 값이 없습니다.");
                }

                if (!values.TryAdd(key, args[++i]))
                {
                    throw new ResearchUsageException($"{name} 가 두 번 나왔습니다.");
                }
            }

            return new Options { Values = values, Flags = flags };
        }
    }
}
