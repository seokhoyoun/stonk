using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Stonk.Backtest.Cli;
using Stonk.Broker.Toss;
using Stonk.Core.Interfaces;
using Stonk.Core.MarketData;
using Stonk.Core.Models;
using Stonk.Core.Trading;
using Stonk.Tests.TestDoubles;
using Stonk.Worker;
using Stonk.Worker.Journal;
using Stonk.Worker.MarketData;
using Stonk.Worker.Services;
using Stonk.Worker.Strategies;
using static Stonk.Tests.MarketData.MarketDataHarness;

namespace Stonk.Tests.MarketData;

/// <summary>
/// The server-side commands (status, export, fetch), and the whole road from a
/// server's recorded bars to a backtest on another machine through one bundle file.
/// </summary>
public sealed class MarketDataCommandTests : IDisposable
{
    private static readonly DateOnly Tuesday = new(2026, 12, 15);
    private static readonly DateOnly Wednesday = new(2026, 12, 16);

    private readonly string _root;
    private readonly string _dataDirectory;
    private readonly FakeTimeProvider _time = FakeTimeProvider.FromKst(2026, 12, 16, 20, 0);
    private readonly FakeBarClient _client;
    private readonly FakeCalendar _calendar = new();

    public MarketDataCommandTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"stonk-market-data-command-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(_root, "stonk-worker"));
        _dataDirectory = Path.Combine(_root, "stonk-worker", "market-data");
        _client = new FakeBarClient(_time);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private ServiceProvider Services(bool withCredentials = true, bool tokenFolderUsable = true)
    {
        var settings = new Dictionary<string, string?>
        {
            ["MarketData:DataDirectory"] = _dataDirectory,
            ["MarketData:MinFreeMegabytes"] = "0",
            ["Worker:WatchSymbols:0"] = A,
            ["Worker:WatchSymbols:1"] = B,
            ["MalphiteFeed:Enabled"] = "false",
            ["Toss:TokenFilePath"] = tokenFolderUsable
                ? Path.Combine(_root, "stonk-worker", "toss", "token.json")
                : Path.Combine(_root, "not-installed", "toss", "token.json")
        };
        if (withCredentials)
        {
            settings["TOSS_CLIENT_ID"] = "test-client-id";
            settings["TOSS_CLIENT_SECRET"] = "test-client-secret";
        }

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(_time);
        services.AddStonkWorkerCore(configuration);

        // The stubs win over the Toss clients: no test reaches the network.
        services.AddSingleton<IMinuteBarClient>(_client);
        services.AddSingleton<IMarketCalendar>(_calendar);
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
    }

    private async Task<(int ExitCode, string Output, string Error)> RunAsync(ServiceProvider services, params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var exitCode = await MarketDataCommand.RunAsync(args, output, error, services, TestContext.Current.CancellationToken);
        return (exitCode, output.ToString(), error.ToString());
    }

    private MinuteBarStore Store => new(Path.Combine(_dataDirectory, MarketDataStorage.MinuteFolder));

    private void Seed()
    {
        Store.Write(Tuesday, A, MinuteBarFile.SourceTossCandles, Day(A, Tuesday, 4));
        Store.Write(Tuesday, B, MinuteBarFile.SourceTossCandles, Day(B, Tuesday, 4, 150_000m));
        Store.Write(Wednesday, A, MinuteBarFile.SourceTossCandlesLive, Day(A, Wednesday, 2));
    }

    [Fact]
    public async Task Status_ShowsWhatIsRecorded_WithoutAnyBrokerCall()
    {
        Seed();
        await using var services = Services();

        var (exitCode, output, _) = await RunAsync(services, "status");

        Assert.Equal(MarketDataCommand.ExitOk, exitCode);
        Assert.Contains("기록 설정: 켜짐, 보관 1500일, 용량 한도 2048MB", output, StringComparison.Ordinal);
        Assert.Contains("증권사 키(Toss): 설정됨", output, StringComparison.Ordinal);
        Assert.Contains("기록된 날: 2일 (2026-12-15 ~ 2026-12-16), 파일 3개", output, StringComparison.Ordinal);
        Assert.Contains("출처별 파일 수: toss-candles 2, toss-candles-live 1", output, StringComparison.Ordinal);
        Assert.DoesNotContain("test-client-secret", output, StringComparison.Ordinal);
        Assert.DoesNotContain("test-client-id", output, StringComparison.Ordinal);
        Assert.Empty(_client.Requests);
    }

    [Fact]
    public async Task Status_OnAServerWithNothingRecorded_SaysSo()
    {
        await using var services = Services(withCredentials: false);

        var (exitCode, output, _) = await RunAsync(services, "status");

        Assert.Equal(MarketDataCommand.ExitOk, exitCode);
        Assert.Contains("증권사 키(Toss): 없음", output, StringComparison.Ordinal);
        Assert.Contains("기록된 시세: 없음", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Export_ThenBacktestOnAnotherMachine_ThroughOneBundleFile()
    {
        Seed();
        var bundle = Path.Combine(_root, "carried", "bars.tar.gz");
        await using var services = Services();

        // On the server: one command, one file.
        var (exitCode, output, error) = await RunAsync(services, "export", "--from", "2026-12-15", "--to", "2026-12-16", "--out", bundle);

        Assert.Equal(string.Empty, error);
        Assert.Equal(MarketDataCommand.ExitOk, exitCode);
        Assert.Contains("날짜 2일 (2026-12-15 ~ 2026-12-16), 종목 2개, 파일 3개, 봉 10개", output, StringComparison.Ordinal);
        Assert.Contains("키, 계좌, 주문 기록은 들어가지 않습니다", output, StringComparison.Ordinal);
        Assert.True(File.Exists(bundle));
        Assert.Empty(_client.Requests);

        // On the other machine: the backtest tool checks the bundle, then runs on it.
        var cliOut = new StringWriter();
        var cliError = new StringWriter();
        var verify = await BacktestCommandLine.RunAsync(
            ["verify-bundle", "--bundle", bundle], cliOut, cliError, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(string.Empty, cliError.ToString());
        Assert.Equal(BacktestCommandLine.ExitOk, verify);
        Assert.Contains("묶음 확인: 날짜 2일 (2026-12-15 ~ 2026-12-16), 종목 2개, 파일 3개, 봉 10개", cliOut.ToString(), StringComparison.Ordinal);
        Assert.Contains("묶음이 온전합니다", cliOut.ToString(), StringComparison.Ordinal);

        cliOut = new StringWriter();
        var run = await BacktestCommandLine.RunAsync(
            ["run", "--data", bundle, "--out", Path.Combine(_root, "report"), "--strategy", "framework-check-do-nothing", "--cash", "10000000"],
            cliOut, cliError, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(string.Empty, cliError.ToString());
        Assert.Equal(BacktestCommandLine.ExitOk, run);
        Assert.Contains("기간: 2026-12-15 ~ 2026-12-16 (거래일 2일)", cliOut.ToString(), StringComparison.Ordinal);
        Assert.Contains("시세 출처: toss-candles, toss-candles-live", cliOut.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheBacktestTool_AlsoTakesAnUnpackedBundle_AndRefusesADamagedOne()
    {
        Seed();
        var bundle = Path.Combine(_root, "bars.tar.gz");
        MinuteBarBundle.Export(Store, Tuesday, Wednesday, bundle, _time);
        var unpacked = Path.Combine(_root, "unpacked");
        MinuteBarBundle.Extract(bundle, unpacked);
        string[] run(string data) =>
            ["run", "--data", data, "--out", Path.Combine(_root, "report"), "--strategy", "framework-check-do-nothing", "--cash", "10000000"];

        var output = new StringWriter();
        var error = new StringWriter();
        Assert.Equal(BacktestCommandLine.ExitOk, await BacktestCommandLine.RunAsync(run(unpacked), output, error, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Contains("묶음 확인", output.ToString(), StringComparison.Ordinal);
        Assert.Contains("거래일 2일", output.ToString(), StringComparison.Ordinal);

        // One changed byte in one file.
        var file = Path.Combine(unpacked, "bars", "2026-12-15", "005930.csv");
        File.WriteAllText(file, File.ReadAllText(file).Replace("70000", "70001"));
        output = new StringWriter();
        Assert.Equal(BacktestCommandLine.ExitFailed, await BacktestCommandLine.RunAsync(run(unpacked), output, error, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Contains("does not match its hash", error.ToString(), StringComparison.Ordinal);
        Assert.Equal(string.Empty, output.ToString());

        // A bundle file cut short in transit.
        var cut = Path.Combine(_root, "cut.tar.gz");
        File.WriteAllBytes(cut, File.ReadAllBytes(bundle)[..200]);
        error = new StringWriter();
        Assert.Equal(BacktestCommandLine.ExitFailed, await BacktestCommandLine.RunAsync(run(cut), new StringWriter(), error, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Contains("실패", error.ToString(), StringComparison.Ordinal);

        // verify-bundle on a plain data folder: not a bundle.
        error = new StringWriter();
        Assert.Equal(BacktestCommandLine.ExitFailed, await BacktestCommandLine.RunAsync(
            ["verify-bundle", "--bundle", Store.RootDirectory], new StringWriter(), error, cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Export_NeedsBothDates_InOrder()
    {
        Seed();
        await using var services = Services();

        Assert.Equal(MarketDataCommand.ExitUsage, (await RunAsync(services, "export", "--from", "2026-12-15")).ExitCode);
        Assert.Equal(MarketDataCommand.ExitUsage, (await RunAsync(services, "export", "--from", "2026-12-16", "--to", "2026-12-15")).ExitCode);
        Assert.Equal(MarketDataCommand.ExitUsage, (await RunAsync(services, "export", "--from", "x", "--to", "2026-12-15")).ExitCode);
    }

    [Fact]
    public async Task Export_WhenNothingWasEverRecorded_Fails()
    {
        await using var services = Services();

        var (exitCode, _, error) = await RunAsync(services, "export", "--from", "2026-12-15", "--to", "2026-12-16", "--out", Path.Combine(_root, "x.tar.gz"));

        Assert.Equal(MarketDataCommand.ExitFailed, exitCode);
        Assert.Contains("아직 기록된 시세가 없습니다", error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Fetch_GetsFinalBarsForTheWatchlist_OutsideMarketHours()
    {
        _client.Bars[(A, Tuesday)] = Day(A, Tuesday, 5);
        _client.Bars[(B, Tuesday)] = Day(B, Tuesday, 5, 150_000m);
        await using var services = Services();

        var (exitCode, output, error) = await RunAsync(services, "fetch", "--from", "2026-12-15", "--to", "2026-12-15");

        Assert.Equal(string.Empty, error);
        Assert.Equal(MarketDataCommand.ExitOk, exitCode);
        Assert.Contains("종목 2개의 분봉을 받습니다 (Toss, 정규장의 봉, 수정주가 미적용)", output, StringComparison.Ordinal);
        Assert.Contains("2026-12-15 005930: 5 (09:00~09:04)", output, StringComparison.Ordinal);
        Assert.Contains("끝: 쓴 파일 2개, 봉이 없던 종목-일 0개, 이미 있어 건너뛴 것 0개.", output, StringComparison.Ordinal);
        Assert.Equal(MinuteBarFile.SourceTossCandles, Store.TryRead(Tuesday, B)!.Source);
    }

    [Fact]
    public async Task Fetch_RefusesDuringMarketHours_UnlessToldOtherwise()
    {
        _time.SetKst(2026, 12, 16, 10, 0);
        _client.Bars[(A, Tuesday)] = Day(A, Tuesday);
        await using var services = Services();

        var refused = await RunAsync(services, "fetch", "--from", "2026-12-15", "--to", "2026-12-15", "--symbols", A);
        Assert.Equal(MarketDataCommand.ExitFailed, refused.ExitCode);
        Assert.Contains("지금은 장 시간일 수 있습니다", refused.Error, StringComparison.Ordinal);
        Assert.Empty(_client.Requests);

        var allowed = await RunAsync(services, "fetch", "--from", "2026-12-15", "--to", "2026-12-15", "--symbols", A, "--allow-market-hours");
        Assert.Equal(MarketDataCommand.ExitOk, allowed.ExitCode);
        Assert.Single(_client.Requests);
    }

    [Fact]
    public async Task Fetch_OnAHoliday_RunsDuringTheDay()
    {
        _time.SetKst(2026, 12, 16, 10, 0);
        _calendar.Days[Wednesday] = new TradingDay(Wednesday, TradingDayStatus.Closed);
        _client.Bars[(A, Tuesday)] = Day(A, Tuesday);
        await using var services = Services();

        var result = await RunAsync(services, "fetch", "--from", "2026-12-15", "--to", "2026-12-15", "--symbols", A);

        Assert.Equal(MarketDataCommand.ExitOk, result.ExitCode);
    }

    /// <summary>
    /// One valid token per client: a command that cannot share the worker's token
    /// file would get a token of its own and cut the worker's off.
    /// </summary>
    [Fact]
    public async Task Fetch_RefusesWhenItCannotShareTheWorkersToken_UnlessToldOtherwise()
    {
        _client.Bars[(A, Tuesday)] = Day(A, Tuesday);
        await using var services = Services(tokenFolderUsable: false);

        var refused = await RunAsync(services, "fetch", "--from", "2026-12-15", "--to", "2026-12-15", "--symbols", A);
        Assert.Equal(MarketDataCommand.ExitFailed, refused.ExitCode);
        Assert.Contains("접근 토큰을 워커와 나눠 쓸 수 없습니다", refused.Error, StringComparison.Ordinal);
        Assert.Empty(_client.Requests);
        Assert.False(Directory.Exists(Path.Combine(_root, "not-installed"))); // nothing was created

        var allowed = await RunAsync(services, "fetch", "--from", "2026-12-15", "--to", "2026-12-15", "--symbols", A, "--allow-separate-token");
        Assert.Equal(MarketDataCommand.ExitOk, allowed.ExitCode);
    }

    [Fact]
    public async Task Fetch_WithoutCredentials_Fails_WithoutAnyBrokerCall()
    {
        await using var services = Services(withCredentials: false);

        var (exitCode, _, error) = await RunAsync(services, "fetch");

        Assert.Equal(MarketDataCommand.ExitFailed, exitCode);
        Assert.Contains("증권사 키가 설정되어 있지 않습니다", error, StringComparison.Ordinal);
        Assert.Empty(_client.Requests);
    }

    [Theory]
    [InlineData("nonsense")]
    [InlineData("status", "--extra", "1")]
    [InlineData("fetch", "--symbols", "12")]
    [InlineData("fetch", "stray")]
    [InlineData("export", "--from")]
    public async Task BadUsage_ExitsWithCodeTwo(params string[] args)
    {
        await using var services = Services();

        var (exitCode, output, error) = await RunAsync(services, args);

        Assert.Equal(MarketDataCommand.ExitUsage, exitCode);
        Assert.Equal(string.Empty, output);
        Assert.Contains("사용법 오류", error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Help_SaysTheCommandsNeverTrade()
    {
        var output = new StringWriter();

        var exitCode = await MarketDataCommand.RunAsync(["--help"], output, new StringWriter(), cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(MarketDataCommand.ExitOk, exitCode);
        Assert.Contains("매매 루프를 시작하지 않으며 주문을 내는 코드가 없습니다", output.ToString(), StringComparison.Ordinal);
    }

    /// <summary>The worker's own registrations: everything resolves, and recording is on by default.</summary>
    [Fact]
    public async Task TheWorkersServices_ResolveWithRecordingOnByDefault_AndTheTradingLoopGetsTheRecorder()
    {
        var configuration = new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(FindRepositoryRoot(), "src", "Stonk.Worker", "appsettings.json"))
            .Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddStonkWorkerCore(configuration);
        services.AddSingleton<ITradeJournal, LoggingTradeJournal>();
        services.AddStonkOrderPath();
        services.AddSingleton<ITradingStrategy, NoOpIntradayStrategy>();
        services.AddHostedService<TradingHostedService>();
        services.AddHostedService<MarketDataHostedService>();

        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });

        // Korean one-minute candles go back to 2022-11-23: the defaults keep and fetch about four years.
        var options = provider.GetRequiredService<IOptions<MarketDataOptions>>().Value;
        Assert.True(options.Enabled);
        Assert.Equal("/var/lib/stonk-worker/market-data", options.DataDirectory);
        Assert.Equal(1500, options.RetentionDays);
        Assert.Equal(2048, options.MaxTotalMegabytes);
        Assert.Equal(1500, options.BackfillDays);
        Assert.Equal(40, options.AfterCloseDelayMinutes);
        Assert.True(options.ExactBarsAfterClose);

        // Safety defaults are untouched: orders off, no credentials.
        Assert.True(provider.GetRequiredService<OrderSubmissionGate>().IsDryRun);
        Assert.False(provider.GetRequiredService<IBrokerInfo>().HasCredentials);

        Assert.IsType<MinuteBarRecorder>(provider.GetRequiredService<IMinuteBarSink>());
        Assert.IsType<TossMinuteBarClient>(provider.GetRequiredService<IMinuteBarClient>());
        Assert.Equal(new DateOnly(2022, 11, 23), provider.GetRequiredService<IMinuteBarClient>().EarliestAvailableDate);
        Assert.Equal(2, provider.GetServices<IHostedService>().Count());

        // With no keys (as here, and on a development machine) a tick records nothing and creates nothing.
        var service = provider.GetRequiredService<MarketDataService>();
        Assert.False(await service.TickAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task TheHostedService_WhenRecordingIsOff_EndsAtOnce_AndWhenOn_StopsCleanly()
    {
        using var off = new MarketDataHarness(o => o.Enabled = false);
        var offService = new MarketDataHostedService(off.Service, Options.Create(off.Options), TimeProvider.System, new CapturingLogger<MarketDataHostedService>());
        await offService.StartAsync(TestContext.Current.CancellationToken);
        await offService.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        await offService.StopAsync(TestContext.Current.CancellationToken);

        using var on = new MarketDataHarness();
        on.Recorder.Offer(Bar(A, Wednesday, 9, 0));
        var onService = new MarketDataHostedService(on.Service, Options.Create(on.Options), TimeProvider.System, new CapturingLogger<MarketDataHostedService>());
        await onService.StartAsync(TestContext.Current.CancellationToken);
        for (var i = 0; i < 100 && on.Store.TryRead(Wednesday, A) is null; i++)
        {
            await Task.Delay(50, TestContext.Current.CancellationToken);
        }

        await onService.StopAsync(TestContext.Current.CancellationToken);
        Assert.NotNull(on.Store.TryRead(Wednesday, A));
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Stonk.sln")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Stonk.sln was not found above the test folder.");
    }
}
