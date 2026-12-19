using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Stonk.Backtest.Cli;
using Stonk.Backtest.Data;
using Stonk.Core.MarketData;
using Stonk.Tests.TestDoubles;
using Stonk.Worker.Recipes;
using static Stonk.Tests.MarketData.MarketDataHarness;
using static Stonk.Tests.Rules.RecipeTestKit;

namespace Stonk.Tests.MarketData;

/// <summary>
/// The research tool (<c>stonk-research</c>): <c>sync</c> with a fake rclone (it copies day archives from a
/// local folder, like tests/deploy's fake rclone), the config file, the newer-release notice, and
/// <c>recipe verify</c>. Synthetic bars and made-up names only; nothing here touches a network.
/// </summary>
public sealed class ResearchToolTests : IDisposable
{
    private const string Remote = "testremote"; // made up: the real remote name is the user's and is never built in

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"stonk-research-tool-{Guid.NewGuid():N}");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public ResearchToolTests()
    {
        Directory.CreateDirectory(_root);
    }

    private string Archives => Path.Combine(_root, "archives");

    private string Data => Path.Combine(_root, "data");

    private string RemoteDaily => Path.Combine(_root, "remote", "daily");

    private string CallLog => Path.Combine(_root, "rclone-calls.txt");

    public void Dispose()
    {
        Directory.Delete(_root, recursive: true);
    }

    /// <summary>One day's archive, made by the real server code, placed where the fake remote serves it.</summary>
    private void StageRemoteDay()
    {
        using var h = new MarketDataHarness(
            o =>
            {
                o.BackfillEnabled = false;
                o.ExactBarsAfterClose = false;
            },
            outbox: x => x.Enabled = true,
            symbols: [A, B]);
        Stonk.Backtest.Synthetic.SyntheticBarGenerator.WriteTo(
            h.Store,
            new Stonk.Backtest.Synthetic.SyntheticDataSettings { Seed = 3, Symbols = [A, B], From = new DateOnly(2026, 12, 14), Days = 1 });
        h.Time.SetKst(2026, 12, 15, 16, 15);
        h.TickUntilIdleAsync().GetAwaiter().GetResult();
        Directory.CreateDirectory(RemoteDaily);
        foreach (var file in Directory.GetFiles(h.OutboxOptions.Directory, DailyArchive.FilePattern))
        {
            File.Copy(file, Path.Combine(RemoteDaily, Path.GetFileName(file)));
        }

        Assert.NotEmpty(Directory.GetFiles(RemoteDaily));
    }

    /// <summary>
    /// A stand-in for rclone: records its arguments (every call, appended), and for "copy" copies the day archives of
    /// the fake remote into the destination (its third argument; for the extra/ call too, where import-days ignores them). <paramref name="exitCode"/> other than 0 fails instead.
    /// </summary>
    private string FakeRclone(int exitCode = 0)
    {
        if (OperatingSystem.IsWindows())
        {
            var cmd = Path.Combine(_root, "fake-rclone.cmd");
            File.WriteAllText(
                cmd,
                $"""
                @echo off
                echo %* >> "{CallLog}"
                if not "{exitCode}"=="0" (
                  echo fake rclone: failing on purpose 1>&2
                  exit /b {exitCode}
                )
                copy "{RemoteDaily}\stonk-day-*.tar.gz" %3 > nul
                exit /b 0
                """);
            return cmd;
        }

        var sh = Path.Combine(_root, "fake-rclone");
        File.WriteAllText(
            sh,
            $"""
            #!/usr/bin/env bash
            printf '%s\n' "$@" >> '{CallLog}'
            if [ "{exitCode}" != 0 ]; then
              echo "fake rclone: failing on purpose" >&2
              exit {exitCode}
            fi
            [ "$1" = copy ] || exit 2
            cp '{RemoteDaily}'/stonk-day-*.tar.gz "$3"/
            """);
        File.SetUnixFileMode(sh, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return sh;
    }

    private static async Task<(int ExitCode, string Output, string Error)> Tool(
        ResearchEnvironment? environment,
        params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var exitCode = await ResearchCommandLine.RunAsync(args, output, error, environment, Ct);
        return (exitCode, output.ToString(), error.ToString());
    }

    private ResearchEnvironment Environment(IUpdateChecker? checker = null, string? config = null, string? version = null) => new()
    {
        UpdateChecker = checker,
        // Never the real config file of whoever runs the tests.
        DefaultConfigPath = config ?? Path.Combine(_root, "no-such-config.json"),
        UpdateCheckDisabledByEnvironment = false,
        CurrentVersion = version ?? "1.0.0"
    };

    [Fact]
    public async Task Sync_CopiesTheDailyFolder_ThenImportsTheDays_InOneStep()
    {
        StageRemoteDay();
        var rclone = FakeRclone();

        var (code, output, error) = await Tool(
            Environment(), "sync", "--remote", Remote, "--archives", Archives, "--data", Data, "--rclone", rclone);

        Assert.True(code == 0, output + error);
        var call = await File.ReadAllTextAsync(CallLog, Ct);
        Assert.Contains("copy", call, StringComparison.Ordinal);
        Assert.Contains($"{Remote}:stonk-data/daily", call, StringComparison.Ordinal); // the default folder
        Assert.Contains(Archives, call, StringComparison.Ordinal);
        Assert.Contains("--include", call, StringComparison.Ordinal);
        Assert.Contains("stonk-day-*.tar.gz", call, StringComparison.Ordinal);
        Assert.Contains("더함 1", output, StringComparison.Ordinal);
        Assert.Equal([new DateOnly(2026, 12, 14)], new MinuteBarStore(Data).ListDates());

        // Again: nothing new, same result, exit 0.
        var again = await Tool(Environment(), "sync", "--remote", Remote, "--archives", Archives, "--data", Data, "--rclone", rclone);
        Assert.Equal(0, again.ExitCode);
        Assert.Contains("이미 있음 1", again.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Sync_TakesRemoteFolderAndPathsFromTheConfigFile_AndOptionsWin()
    {
        StageRemoteDay();
        var rclone = FakeRclone();
        var configPath = Path.Combine(_root, "config.json");
        File.WriteAllText(
            configPath,
            $$"""
            // comments are fine
            { "remote": "{{Remote}}", "folder": "my-folder/", "archives": {{System.Text.Json.JsonSerializer.Serialize(Archives)}},
              "data": {{System.Text.Json.JsonSerializer.Serialize(Data)}}, "rclone": {{System.Text.Json.JsonSerializer.Serialize(rclone)}} }
            """);

        var fromConfig = await Tool(Environment(), "sync", "--config", configPath);
        Assert.True(fromConfig.ExitCode == 0, fromConfig.Output + fromConfig.Error);
        Assert.Contains($"{Remote}:my-folder/daily", await File.ReadAllTextAsync(CallLog, Ct), StringComparison.Ordinal);

        // The same file is found as the default one, and an option overrides it.
        var other = Path.Combine(_root, "other-archives");
        var overridden = await Tool(Environment(config: configPath), "sync", "--folder", "x", "--archives", other);
        Assert.True(overridden.ExitCode == 0, overridden.Output + overridden.Error);
        var call = await File.ReadAllTextAsync(CallLog, Ct);
        Assert.Contains($"{Remote}:x/daily", call, StringComparison.Ordinal);
        Assert.Contains(other, call, StringComparison.Ordinal);
        Assert.NotEmpty(Directory.GetFiles(other));
    }

    [Fact]
    public async Task Sync_WithoutRclone_SaysSo_ExitsThree_AndImportsNothing()
    {
        var missing = Path.Combine(_root, "no-such-rclone-program");

        var (code, output, error) = await Tool(
            Environment(), "sync", "--remote", Remote, "--archives", Archives, "--data", Data, "--rclone", missing);

        Assert.Equal(SyncCommand.ExitRcloneMissing, code);
        Assert.Contains("rclone을 실행할 수 없습니다", error, StringComparison.Ordinal);
        Assert.DoesNotContain("가져오기", output, StringComparison.Ordinal);
        Assert.False(Directory.Exists(Data));
    }

    [Fact]
    public async Task Sync_WhenRcloneFails_StopsBeforeImporting_WithItsExitCodeInTheMessage()
    {
        StageRemoteDay();
        var rclone = FakeRclone(exitCode: 7);

        var (code, output, error) = await Tool(
            Environment(), "sync", "--remote", Remote, "--archives", Archives, "--data", Data, "--rclone", rclone);

        Assert.Equal(1, code);
        Assert.Contains("fake rclone: failing on purpose", error, StringComparison.Ordinal); // rclone's own message passes through
        Assert.Contains("끝 코드 7", error, StringComparison.Ordinal);
        Assert.DoesNotContain("가져오기", output, StringComparison.Ordinal);
        Assert.False(Directory.Exists(Data));
    }

    [Fact]
    public async Task Sync_NeedsTheRemoteAndFolders_FromOptionsOrTheConfig_NothingIsBuiltIn()
    {
        var result = await Tool(Environment(), "sync", "--archives", Archives, "--data", Data);
        Assert.Equal(BacktestCommandLine.ExitUsage, result.ExitCode);
        Assert.Contains("--remote", result.Error, StringComparison.Ordinal);
        Assert.Contains("no-such-config.json", result.Error, StringComparison.Ordinal);

        Assert.Equal(2, (await Tool(Environment(), "sync", "--remote", "a:b", "--archives", Archives, "--data", Data)).ExitCode);
        Assert.Equal(2, (await Tool(Environment(), "sync", "--bogus", "x")).ExitCode);
        Assert.Equal(1, (await Tool(Environment(), "sync", "--config", Path.Combine(_root, "missing.json"))).ExitCode);
    }

    [Fact]
    public async Task Sync_NoDownload_OnlyImportsWhatIsAlreadyThere()
    {
        StageRemoteDay();
        Directory.CreateDirectory(Archives);
        foreach (var file in Directory.GetFiles(RemoteDaily))
        {
            File.Copy(file, Path.Combine(Archives, Path.GetFileName(file)));
        }

        var (code, output, error) = await Tool(Environment(), "sync", "--no-download", "--archives", Archives, "--data", Data);

        Assert.True(code == 0, output + error);
        Assert.Equal([new DateOnly(2026, 12, 14)], new MinuteBarStore(Data).ListDates());
    }

    [Fact]
    public async Task TheBacktestCommands_AreUnchanged_ThroughTheResearchTool()
    {
        var (code, output, _) = await Tool(Environment(), "strategies");
        Assert.Equal(0, code);
        Assert.Contains("framework-check-do-nothing", output, StringComparison.Ordinal);

        var help = await Tool(Environment(), "--help");
        Assert.Equal(0, help.ExitCode);
        Assert.StartsWith(BacktestCommandLine.HelpText, help.Output, StringComparison.Ordinal);
        Assert.Contains("sync", help.Output, StringComparison.Ordinal);

        Assert.Equal(2, (await Tool(Environment(), "no-such-command")).ExitCode);
        Assert.Equal(2, (await Tool(Environment())).ExitCode);
    }

    private sealed class FakeChecker(string? tag, bool throws = false) : IUpdateChecker
    {
        public int Calls { get; private set; }

        public Task<string?> GetLatestTagAsync(CancellationToken cancellationToken)
        {
            Calls++;
            return throws ? throw new InvalidOperationException("boom") : Task.FromResult(tag);
        }
    }

    [Fact]
    public async Task UpdateNotice_ShowsANewerRelease_AfterTheCommand_AndNeverChangesTheResult()
    {
        var newer = new FakeChecker("v1.2.0");
        var (code, output, error) = await Tool(Environment(newer), "strategies");
        Assert.Equal(0, code);
        Assert.Equal(1, newer.Calls);
        Assert.Contains("framework-check-do-nothing", output, StringComparison.Ordinal);
        Assert.Contains("새 릴리스가 있습니다: 1.2.0 (지금 1.0.0)", error, StringComparison.Ordinal);

        foreach (var tag in new[] { "v1.0.0", "v0.9.0", "v1.0.0-rc.1", "garbage", null })
        {
            Assert.Equal(string.Empty, (await Tool(Environment(new FakeChecker(tag)), "strategies")).Error);
        }

        // A check that blows up, and one that never answers: the command still ends as it would.
        var broken = await Tool(Environment(new FakeChecker(null, throws: true)), "strategies");
        Assert.Equal(0, broken.ExitCode);
        Assert.Equal(string.Empty, broken.Error);

        // An unstamped build (from source) says nothing about releases.
        Assert.Equal(string.Empty, (await Tool(Environment(new FakeChecker("v9.9.9"), version: "0.0.0"), "strategies")).Error);
        Assert.Equal(2, (await Tool(Environment(new FakeChecker("v9.9.9")), "no-such-command")).ExitCode); // a failing command keeps its code
    }

    [Fact]
    public async Task UpdateNotice_CanBeTurnedOff_ByFlag_Environment_OrConfig_AndNotForHelp()
    {
        var byFlag = new FakeChecker("v9.0.0");
        Assert.Equal(string.Empty, (await Tool(Environment(byFlag), "strategies", "--no-update-check")).Error);
        Assert.Equal(0, byFlag.Calls);

        var byEnvironment = new FakeChecker("v9.0.0");
        var environment = new ResearchEnvironment
        {
            UpdateChecker = byEnvironment,
            DefaultConfigPath = Path.Combine(_root, "none.json"),
            CurrentVersion = "1.0.0",
            UpdateCheckDisabledByEnvironment = true
        };
        Assert.Equal(string.Empty, (await Tool(environment, "strategies")).Error);
        Assert.Equal(0, byEnvironment.Calls);

        var configPath = Path.Combine(_root, "off.json");
        File.WriteAllText(configPath, """{ "checkForUpdates": false }""");
        var byConfig = new FakeChecker("v9.0.0");
        Assert.Equal(string.Empty, (await Tool(Environment(byConfig, configPath), "strategies")).Error);
        Assert.Equal(0, byConfig.Calls);

        var onHelp = new FakeChecker("v9.0.0");
        await Tool(Environment(onHelp), "--help");
        await Tool(Environment(onHelp), "--version");
        Assert.Equal(0, onHelp.Calls);

        // A broken config file does not stop the check or the command.
        File.WriteAllText(configPath, "{ not json");
        Assert.Equal(0, (await Tool(Environment(new FakeChecker("v1.0.0"), configPath), "strategies")).ExitCode);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        public HttpRequestMessage? Request { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Request = request;
            return respond(request, cancellationToken);
        }
    }

    [Fact]
    public async Task GitHubUpdateChecker_ReadsTheTag_SendsNothingPersonal_AndAnswersNullOnAnyFailure()
    {
        var ok = new StubHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{ "tag_name": "v2.3.4", "name": "x" }""")
        }));
        Assert.Equal("v2.3.4", await new GitHubUpdateChecker(ok).GetLatestTagAsync(Ct));
        Assert.Equal(HttpMethod.Get, ok.Request!.Method);
        Assert.Equal(GitHubUpdateChecker.LatestReleaseUrl, ok.Request.RequestUri!.ToString());
        Assert.Null(ok.Request.Headers.Authorization);
        Assert.StartsWith("stonk-research/", ok.Request.Headers.UserAgent.ToString(), StringComparison.Ordinal);

        foreach (var handler in new[]
                 {
                     new StubHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden))),
                     new StubHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("not json") })),
                     new StubHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") })),
                     new StubHandler((_, _) => throw new HttpRequestException("offline"))
                 })
        {
            Assert.Null(await new GitHubUpdateChecker(handler).GetLatestTagAsync(Ct));
        }

        // Never answers: given up after the short timeout, not after the caller's patience.
        var slow = new StubHandler(async (_, token) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(30), token);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        var watch = System.Diagnostics.Stopwatch.StartNew();
        Assert.Null(await new GitHubUpdateChecker(slow).GetLatestTagAsync(Ct));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(15), $"took {watch.Elapsed}");
    }

    [Fact]
    public void RecipeVerify_GivesTheWorkersAnswer_ForTheSameFiles()
    {
        var time = FakeTimeProvider.FromKst(2026, 12, 16, 20, 0);
        var files = new[]
        {
            Json(),
            Json(validFrom: "2027-01-04", validTo: "2027-01-15"),
            Json(validFrom: "2026-12-01", validTo: "2026-12-15"),
            Json(numbers: OrbNumbers.With("rangeMinutes", 500)),
            Json(edit: r => r["dryRun"] = false),
            "{ not json"
        }.Select((text, i) =>
        {
            var path = Path.Combine(_root, $"recipe-{i}.json");
            File.WriteAllText(path, text);
            return path;
        }).Append(Path.Combine(_root, "missing.json")).ToArray();

        var services = new ServiceCollection()
            .AddSingleton<TimeProvider>(time)
            .BuildServiceProvider();
        foreach (var path in files)
        {
            var workerOut = new StringWriter();
            var workerCode = RecipeCommand.Run(["verify", path], workerOut, new StringWriter(), services);
            var ourOut = new StringWriter();
            var ourCode = RecipeVerifyCommand.Run(["verify", path], ourOut, new StringWriter(), time);
            Assert.Equal(workerCode, ourCode);
            Assert.Equal(workerOut.ToString(), ourOut.ToString());
        }

        Assert.StartsWith("ok id=test-recipe-1", RunVerify(files[0], time), StringComparison.Ordinal);
        Assert.Equal(2, RecipeVerifyCommand.Run(["verify"], new StringWriter(), new StringWriter(), time));
    }

    private static string RunVerify(string path, TimeProvider time)
    {
        var output = new StringWriter();
        RecipeVerifyCommand.Run(["verify", path], output, new StringWriter(), time);
        return output.ToString();
    }

    [Fact]
    public async Task RecipeVerify_WorksThroughTheCommandLine()
    {
        var path = Path.Combine(_root, "r.json");
        File.WriteAllText(path, Json(validFrom: "2099-01-01", validTo: "2099-12-31"));
        var (code, output, _) = await Tool(Environment(), "recipe", "verify", path);
        Assert.Equal(0, code);
        Assert.StartsWith("ok id=test-recipe-1 ", output, StringComparison.Ordinal);
        Assert.Equal(2, (await Tool(Environment(), "recipe")).ExitCode);
    }
}
