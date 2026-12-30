using System.Text;
using Stonk.Backtest.Cli.Colab;
using Stonk.Tests.TestDoubles;

namespace Stonk.Tests.Colab;

public sealed class ColabSearchJobTests : IDisposable
{
    private static readonly RuntimeSpec HighMem = new("VARIANT_CPU", "NONE", "SHAPE_HIGHMEM");
    private readonly string _root = Path.Combine(Path.GetTempPath(), "stonk-colab-job-" + Guid.NewGuid().ToString("N"));
    private readonly FakeColab _colab = new();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 20, 0, 0, 0, TimeSpan.Zero));
    private readonly StringWriter _output = new();

    public ColabSearchJobTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "data", "2026-01-05"));
        File.WriteAllText(Path.Combine(_root, "data", "2026-01-05", "005930.csv"), "bars");
        File.WriteAllText(Path.Combine(_root, "risk.json"), "{}");
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private string Out => Path.Combine(_root, "out");

    private SearchInputs Inputs() => SearchInputs.Parse(
    [
        "--data", Path.Combine(_root, "data"), "--out", Out, "--cash", "10000000",
        "--risk-settings", Path.Combine(_root, "risk.json"), "--blocks", "on"
    ]);

    private ColabSearchJob Job(Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        delay ??= (d, ct) =>
        {
            ct.ThrowIfCancellationRequested();
            _time.Advance(d);
            return Task.CompletedTask;
        };
        var log = new ColabLog(_output, _time, null);
        return new ColabSearchJob(
            new ColabApi(_colab, delay, log.Note),
            new CodeRunner(_colab, delay, log.Note),
            runtime => _colab.Disk(runtime.Name),
            log,
            _time,
            delay);
    }

    private static ColabSearchOptions Options => new()
    {
        ToolVersion = "0.25.0",
        PollInterval = TimeSpan.FromSeconds(60),
        CheckpointEvery = TimeSpan.FromMinutes(5)
    };

    [Fact]
    public async Task NoRuntime_CreatesOneCpuHighMem_RunsSearch_FetchesFiles_DeletesRuntime()
    {
        _colab.PollsBeforeExit = 7;

        var exit = await Job().RunAsync(Inputs(), Options, CancellationToken.None);

        Assert.Equal(0, exit);
        var created = Assert.Single(_colab.Created);
        Assert.Equal(created, Assert.Single(_colab.Deleted));
        Assert.Empty(_colab.Runtimes);
        Assert.Equal(1, _colab.Calls.Count(c => c == "create_runtime"));

        // The search runs on the runtime with its paths and 8 threads; the inputs went as one pack.
        var args = _colab.StartedArgs!.Select(a => a!.GetValue<string>()).ToList();
        Assert.Equal("search", args[0]);
        Assert.Equal("/content/stonk/input/data", args[args.IndexOf("--data") + 1]);
        Assert.Equal("/content/stonk/out", args[args.IndexOf("--out") + 1]);
        Assert.Equal("/content/stonk/input/risk/risk.json", args[args.IndexOf("--risk-settings") + 1]);
        Assert.Equal("8", args[args.IndexOf("--threads") + 1]);
        Assert.Contains("/content/stonk/upload/input.tar.gz", _colab.Disks[created].Uploads);

        // The results came home as files.
        Assert.Equal("{\"id\":\"r\"}", File.ReadAllText(Path.Combine(Out, "recipe.json")));
        Assert.Equal("report", File.ReadAllText(Path.Combine(Out, "search-report.txt")));
        Assert.True(File.Exists(Path.Combine(Out, "colab-search.log")));
        Assert.Equal("{\"gen\":8}", File.ReadAllText(Path.Combine(Out, "search-checkpoint.json")));

        // The checkpoint was copied while running, not on every poll (5 min apart, polls 1 min apart).
        var copies = _colab.Disks[created].Downloads.Count(d => d.EndsWith("search-checkpoint.json", StringComparison.Ordinal));
        Assert.InRange(copies, 2, 4);

        // Every execute_code had its own executionId.
        Assert.Equal(_colab.ExecutionIds.Count, _colab.ExecutionIds.Distinct().Count());
        Assert.Contains("runtime-created", _output.ToString());
        Assert.Contains("upload mb=", _output.ToString());
        Assert.Contains("runtime-deleted", _output.ToString());
        Assert.DoesNotContain("proxy-token", _output.ToString());
    }

    [Fact]
    public async Task LocalCheckpoint_IsSentToTheNewRuntime_BeforeTheSearchStarts()
    {
        Directory.CreateDirectory(Out);
        File.WriteAllText(Path.Combine(Out, "search-checkpoint.json"), "{\"gen\":\"from-pc\"}");
        File.WriteAllText(Path.Combine(Out, "search-ledger.json"), "{\"runs\":[]}");
        var sawCheckpointAtStart = false;
        _colab.BeforeExecute = step =>
        {
            if (step == "start")
            {
                var disk = _colab.Disks[_colab.Created.Single()];
                sawCheckpointAtStart = Encoding.UTF8.GetString(disk.Files["/content/stonk/out/search-checkpoint.json"]) == "{\"gen\":\"from-pc\"}"
                    && disk.Files.ContainsKey("/content/stonk/out/search-ledger.json");
            }
        };

        await Job().RunAsync(Inputs(), Options, CancellationToken.None);

        Assert.True(sawCheckpointAtStart);
    }

    [Fact]
    public async Task TwoRuntimes_StopsWithoutCreatingOrDeleting()
    {
        _colab.AddRuntime(HighMem);
        _colab.AddRuntime(HighMem);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => Job().RunAsync(Inputs(), Options, CancellationToken.None));

        Assert.Contains("2개", ex.Message);
        Assert.Empty(_colab.Created);
        Assert.Empty(_colab.Deleted);
    }

    [Fact]
    public async Task OtherSpecRuntime_IsNotJoinedByASecond()
    {
        _colab.AddRuntime(new RuntimeSpec("VARIANT_GPU", "T4", "SHAPE_STANDARD"));

        await Assert.ThrowsAsync<InvalidOperationException>(() => Job().RunAsync(Inputs(), Options, CancellationToken.None));

        Assert.Empty(_colab.Created);
        Assert.Empty(_colab.Deleted);
    }

    [Fact]
    public async Task NotEligible_SaysSo_AndCreatesNothing()
    {
        _colab.CpuHighMemEligible = false;

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => Job().RunAsync(Inputs(), Options, CancellationToken.None));

        Assert.Contains("CPU 고용량 RAM", ex.Message);
        Assert.Empty(_colab.Created);
    }

    [Fact]
    public async Task ExistingRuntime_RunningThisJob_IsAttachedTo_NotStartedAgain()
    {
        var name = _colab.AddRuntime(HighMem);
        var inputs = Inputs();
        // Find the job id the driver will compute, by a first dry run on a separate fake.
        var probe = new FakeColab();
        var log = new ColabLog(TextWriter.Null, _time, null);
        Func<TimeSpan, CancellationToken, Task> noDelay = (_, _) => Task.CompletedTask;
        await new ColabSearchJob(new ColabApi(probe, noDelay), new CodeRunner(probe, noDelay), r => probe.Disk(r.Name), log, _time, noDelay)
            .RunAsync(inputs, Options, CancellationToken.None);
        _colab.RunningJob = probe.RunningJob;
        _colab.RunState = "running";

        var exit = await Job().RunAsync(inputs, Options, CancellationToken.None);

        Assert.Equal(0, exit);
        Assert.Empty(_colab.Created);
        Assert.DoesNotContain("execute_code:start", _colab.Calls);
        Assert.Empty(_colab.Disks[name].Uploads);
        Assert.Contains("attach", _output.ToString());
        Assert.Equal(name, Assert.Single(_colab.Deleted));
    }

    [Fact]
    public async Task ExistingRuntime_RunningAnotherJob_IsLeftAlone()
    {
        _colab.AddRuntime(HighMem);
        _colab.RunningJob = "someone-else";
        _colab.RunState = "running";

        var exit = await Job().RunAsync(Inputs(), Options, CancellationToken.None);

        Assert.Equal(1, exit);
        Assert.Empty(_colab.Deleted);
        Assert.DoesNotContain("execute_code:start", _colab.Calls);
    }

    [Fact]
    public async Task ReusedRuntime_WithTheSameInputs_IsNotSentThemAgain()
    {
        var name = _colab.AddRuntime(HighMem);
        var inputs = Inputs();
        var pack = inputs.Pack(Path.Combine(_root, "probe.tar.gz"));
        _colab.InputSha = pack.Sha256;
        _colab.RunState = "exited";
        _colab.RunningJob = "an-older-search";

        await Job().RunAsync(inputs, Options, CancellationToken.None);

        Assert.DoesNotContain("/content/stonk/upload/input.tar.gz", _colab.Disks[name].Uploads);
        Assert.Contains("upload-skipped", _output.ToString());
    }

    [Fact]
    public async Task CtrlC_StopsTheSearch_CopiesTheCheckpoint_DeletesTheRuntime()
    {
        using var cancel = new CancellationTokenSource();
        var polls = 0;
        Func<TimeSpan, CancellationToken, Task> delay = (d, ct) =>
        {
            if (++polls == 2)
            {
                cancel.Cancel();
            }

            ct.ThrowIfCancellationRequested();
            _time.Advance(d);
            return Task.CompletedTask;
        };
        _colab.PollsBeforeExit = 100;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Job(delay).RunAsync(Inputs(), Options, cancel.Token));

        Assert.Contains("execute_code:stop", _colab.Calls);
        Assert.Equal("{\"gen\":\"stopped\"}", File.ReadAllText(Path.Combine(Out, "search-checkpoint.json")));
        Assert.Single(_colab.Deleted);
        Assert.Empty(_colab.Runtimes);
    }

    [Fact]
    public async Task Failure_DeletesTheRuntime_AndKeepsTheCheckpoint()
    {
        _colab.BeforeExecute = step =>
        {
            if (step == "files")
            {
                throw new ColabApiException(ColabStatus.PermissionDenied, "PERMISSION_DENIED: nope");
            }
        };

        await Assert.ThrowsAsync<ColabApiException>(() => Job().RunAsync(Inputs(), Options, CancellationToken.None));

        Assert.Single(_colab.Deleted);
        Assert.True(File.Exists(Path.Combine(Out, "search-checkpoint.json")));
    }

    [Fact]
    public async Task LostRuntime_IsReplaced_AndTheNewOneResumesFromTheCopiedCheckpoint()
    {
        _colab.PollsBeforeExit = 7;
        var lost = false;
        string? firstRuntime = null;
        _colab.BeforeExecute = step =>
        {
            if (step == "poll" && !lost && _colab.Downloads().Any())
            {
                // The runtime goes away after its checkpoint was copied home once.
                lost = true;
                firstRuntime = _colab.Runtimes.Single().Name;
                _colab.Runtimes.Clear();
            }
        };

        var exit = await Job().RunAsync(Inputs(), Options, CancellationToken.None);

        Assert.Equal(0, exit);
        Assert.Equal(2, _colab.Created.Count);
        var second = _colab.Created[1];
        Assert.Contains("/content/stonk/out/search-checkpoint.json", _colab.Disks[second].Uploads);
        Assert.Contains("runtime-lost", _output.ToString());
        Assert.Contains(firstRuntime, _colab.Deleted);
        Assert.Contains(second, _colab.Deleted);
    }

    [Fact]
    public void JobId_DependsOnInputsArgsAndVersion()
    {
        var a = ColabSearchJob.JobId("abc", ["search", "--cash", "1"], "0.25.0");

        Assert.Equal(a, ColabSearchJob.JobId("abc", ["search", "--cash", "1"], "0.25.0"));
        Assert.NotEqual(a, ColabSearchJob.JobId("abd", ["search", "--cash", "1"], "0.25.0"));
        Assert.NotEqual(a, ColabSearchJob.JobId("abc", ["search", "--cash", "2"], "0.25.0"));
        Assert.NotEqual(a, ColabSearchJob.JobId("abc", ["search", "--cash", "1"], "0.25.1"));
    }

    [Fact]
    public async Task DailyBaseWithGate_RunsWithoutMinuteData_AndFetchesNestedGateReportsIntoLocalOutGate()
    {
        var dailyDir = Path.Combine(_root, "daily");
        var gateDir = Path.Combine(_root, "long-daily");
        Directory.CreateDirectory(dailyDir);
        Directory.CreateDirectory(Path.Combine(gateDir, "daily"));
        File.WriteAllText(Path.Combine(dailyDir, "search-daily.json"), "{}");
        File.WriteAllText(Path.Combine(gateDir, "long-daily.json"), "{}");
        File.WriteAllText(Path.Combine(gateDir, "daily", "2008-01-02.csv"), "bar");

        var inputs = SearchInputs.Parse(
        [
            "--holding", "on", "--base", "daily",
            "--daily", dailyDir,
            "--gate-long-daily", gateDir,
            "--out", Out, "--cash", "10000000"
        ]);

        _colab.PollsBeforeExit = 1;
        _colab.BeforeExecute = step =>
        {
            if (step == "files")
            {
                var disk = _colab.Disks[_colab.Created.Single()];
                disk.Files["/content/stonk/out/gate/gate-report.md"] = Encoding.UTF8.GetBytes("# gate report");
                disk.Files["/content/stonk/out/gate/gate.json"] = Encoding.UTF8.GetBytes("{\"verdict\":\"해당 없음\"}");
            }
        };

        var exit = await Job().RunAsync(inputs, Options, CancellationToken.None);

        Assert.Equal(0, exit);
        var args = _colab.StartedArgs!.Select(a => a!.GetValue<string>()).ToList();
        Assert.DoesNotContain("--data", args);
        Assert.Equal("/content/stonk/input/daily", args[args.IndexOf("--daily") + 1]);
        Assert.Equal("/content/stonk/input/gate-long-daily", args[args.IndexOf("--gate-long-daily") + 1]);

        Assert.Equal("# gate report", File.ReadAllText(Path.Combine(Out, "gate", "gate-report.md")));
        Assert.Equal("{\"verdict\":\"해당 없음\"}", File.ReadAllText(Path.Combine(Out, "gate", "gate.json")));
    }
}

internal static class FakeColabExtensions
{
    public static IEnumerable<string> Downloads(this FakeColab colab) => colab.Disks.Values.SelectMany(d => d.Downloads);
}
