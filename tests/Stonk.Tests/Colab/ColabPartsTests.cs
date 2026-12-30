using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Stonk.Backtest.Cli;
using Stonk.Backtest.Cli.Colab;
using Stonk.Tests.TestDoubles;

namespace Stonk.Tests.Colab;

public sealed class ColabCodeRunnerTests
{
    private sealed class ScriptedTools(params Func<JsonObject, JsonElement>[] answers) : IColabTools
    {
        private int _next;

        public List<string> Ids { get; } = [];

        public Task<JsonElement> CallToolAsync(string name, JsonObject arguments, CancellationToken cancellationToken)
        {
            Ids.Add(arguments["executionId"]!.GetValue<string>());
            return Task.FromResult(answers[_next++](arguments));
        }
    }

    private static JsonElement Ok(string stdout) =>
        JsonDocument.Parse(new JsonObject { ["stdout"] = stdout }.ToJsonString()).RootElement.Clone();

    private static readonly Func<TimeSpan, CancellationToken, Task> NoDelay = (_, _) => Task.CompletedTask;

    [Fact]
    public async Task DeadlineExceeded_RepeatsTheIdenticalCall_ThenANewCallGetsANewId()
    {
        var tools = new ScriptedTools(
            _ => throw new ColabApiException(ColabStatus.DeadlineExceeded, "DEADLINE_EXCEEDED"),
            _ => throw new ColabApiException(ColabStatus.Unavailable, "UNAVAILABLE"),
            _ => Ok(ExecuteResult.Marker + "{\"a\":1}"),
            _ => Ok(ExecuteResult.Marker + "{\"a\":2}"));
        var waits = new List<TimeSpan>();
        var runner = new CodeRunner(tools, (d, _) => { waits.Add(d); return Task.CompletedTask; });

        var first = await runner.RunAsync("runtimes/r/sessions/s", "# stonk-colab:poll\n", CancellationToken.None);
        var second = await runner.RunAsync("runtimes/r/sessions/s", "# stonk-colab:poll\n", CancellationToken.None);

        Assert.Equal(1, first.Payload().GetProperty("a").GetInt32());
        Assert.Equal(2, second.Payload().GetProperty("a").GetInt32());
        Assert.Equal(4, tools.Ids.Count);
        Assert.Equal(tools.Ids[0], tools.Ids[1]);
        Assert.Equal(tools.Ids[0], tools.Ids[2]);
        Assert.NotEqual(tools.Ids[2], tools.Ids[3]);
        Assert.Empty(waits); // reattaching does not wait
    }

    [Fact]
    public async Task RateLimitAndBrokenConnection_WaitThenRepeatWithTheSameId()
    {
        var tools = new ScriptedTools(
            _ => throw new ColabApiException(ColabStatus.ResourceExhausted, "RESOURCE_EXHAUSTED"),
            _ => throw new HttpRequestException("reset"),
            _ => Ok(ExecuteResult.Marker + "{}"));
        var waits = new List<TimeSpan>();
        var runner = new CodeRunner(tools, (d, _) => { waits.Add(d); return Task.CompletedTask; });

        await runner.RunAsync("s", "x", CancellationToken.None);

        Assert.Single(tools.Ids.Distinct());
        Assert.Equal([TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4)], waits);
    }

    [Fact]
    public async Task OtherErrors_AreNotRepeated()
    {
        var tools = new ScriptedTools(_ => throw new ColabApiException(ColabStatus.PermissionDenied, "PERMISSION_DENIED"));

        await Assert.ThrowsAsync<ColabApiException>(() => new CodeRunner(tools, NoDelay).RunAsync("s", "x", CancellationToken.None));
        Assert.Single(tools.Ids);
    }

    [Fact]
    public async Task GivesUp_AfterMaxAttempts()
    {
        var tools = new ScriptedTools(Enumerable.Repeat<Func<JsonObject, JsonElement>>(
            _ => throw new ColabApiException(ColabStatus.DeadlineExceeded, "DEADLINE_EXCEEDED"), 3).ToArray());

        await Assert.ThrowsAsync<ColabApiException>(() => new CodeRunner(tools, NoDelay) { MaxAttempts = 3 }.RunAsync("s", "x", CancellationToken.None));
        Assert.Equal(3, tools.Ids.Count);
    }

    [Fact]
    public void Payload_TakesTheLastMarkerLine_AndReportsRaisedCode()
    {
        var ok = new ExecuteResult("id", "a\n" + ExecuteResult.Marker + "{\"n\":1}\r\n" + ExecuteResult.Marker + "{\"n\":2}\n", "", null, null, [], false);
        Assert.Equal(2, ok.Payload().GetProperty("n").GetInt32());

        var raised = new ExecuteResult("id", "", "", "RuntimeError", "boom", [], false);
        Assert.Contains("RuntimeError: boom", Assert.Throws<RemoteCodeException>(() => raised.Payload()).Message);

        var silent = new ExecuteResult("id", "nothing", "", null, null, [], true);
        Assert.Contains("잘림", Assert.Throws<RemoteCodeException>(() => silent.Payload()).Message);
    }
}

public sealed class ColabRuntimeFilesTests
{
    [Fact]
    public void PlanPieces_WholeFileWhenItFits_ElseNumberedWithMinusOneLast()
    {
        Assert.Equal([new UploadPiece(0, 0, null)], RuntimeFiles.PlanPieces(0, 10));
        Assert.Equal([new UploadPiece(0, 10, null)], RuntimeFiles.PlanPieces(10, 10));
        Assert.Equal(
            [new UploadPiece(0, 10, 1), new UploadPiece(10, 10, 2), new UploadPiece(20, 5, -1)],
            RuntimeFiles.PlanPieces(25, 10));
        Assert.Equal([new UploadPiece(0, 10, 1), new UploadPiece(10, 10, -1)], RuntimeFiles.PlanPieces(20, 10));
    }

    [Fact]
    public void DefaultPiece_IsUnder50MbEvenAsBase64()
    {
        var base64 = (RuntimeFiles.DefaultChunkBytes + 2L) / 3 * 4;
        Assert.True(base64 < RuntimeFiles.MaxRequestBytes);
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new RuntimeFiles(new HttpClient(), _ => Task.FromResult(new ConnectionInfo("u", "t", DateTimeOffset.MaxValue)), TimeProvider.System, (_, _) => Task.CompletedTask, 40_000_000));
    }

    [Fact]
    public void ProxyPath_DropsTheLeadingSlash_AndEscapesParts()
    {
        Assert.Equal("content/stonk/a%20b.json", RuntimeFiles.ProxyPath("/content/stonk/a b.json"));
    }

    [Fact]
    public async Task Upload_SendsPiecesThatReassembleToTheFile_WithTheProxyToken_AndRefreshesTheTokenOn404()
    {
        var path = Path.GetTempFileName();
        var bytes = Enumerable.Range(0, 2500).Select(i => (byte)(i * 7)).ToArray();
        await File.WriteAllBytesAsync(path, bytes, TestContext.Current.CancellationToken);
        var fetches = 0;
        var refused = false;
        var handler = new StubHttpMessageHandler((request, _) =>
        {
            if (!refused)
            {
                refused = true; // the first token has expired
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Created));
        });
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 20, 0, 0, 0, TimeSpan.Zero));
        var files = new RuntimeFiles(
            new HttpClient(handler),
            _ => Task.FromResult(new ConnectionInfo("https://rt.example/", "token-" + ++fetches, time.GetUtcNow().AddHours(1))),
            time,
            (_, _) => Task.CompletedTask,
            chunkBytes: 1000);

        var requests = await files.UploadAsync(path, "/content/stonk/upload/input.tar.gz", CancellationToken.None);

        Assert.Equal(3, requests);
        Assert.Equal(2, fetches);
        var sent = handler.Requests.Skip(1).ToList();
        Assert.All(sent, r =>
        {
            Assert.Equal(HttpMethod.Put, r.Method);
            Assert.Equal("https://rt.example/api/contents/content/stonk/upload/input.tar.gz", r.RequestUri.ToString());
            Assert.Equal("token-2", r.Headers["X-Colab-Runtime-Proxy-Token"]);
        });
        var bodies = sent.Select(r => JsonDocument.Parse(r.Body!).RootElement).ToList();
        Assert.Equal([1, 2, -1], bodies.Select(b => b.GetProperty("chunk").GetInt32()));
        Assert.All(bodies, b => Assert.Equal("base64", b.GetProperty("format").GetString()));
        var joined = bodies.SelectMany(b => Convert.FromBase64String(b.GetProperty("content").GetString()!)).ToArray();
        Assert.Equal(bytes, joined);
        File.Delete(path);
    }

    [Fact]
    public async Task Download_GetsTheFile_AndAMissingFileIsFileNotFound()
    {
        var handler = new StubHttpMessageHandler((request, _) => Task.FromResult(
            request.RequestUri!.AbsolutePath.EndsWith("/recipe.json", StringComparison.Ordinal)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"id\":1}") }
                : new HttpResponseMessage(HttpStatusCode.NotFound)));
        var files = new RuntimeFiles(
            new HttpClient(handler),
            _ => Task.FromResult(new ConnectionInfo("https://rt.example", "t", DateTimeOffset.MaxValue)),
            TimeProvider.System,
            (_, _) => Task.CompletedTask);
        var target = Path.Combine(Path.GetTempPath(), "colab-dl-" + Guid.NewGuid().ToString("N") + ".json");

        var size = await files.DownloadAsync("/content/stonk/out/recipe.json", target, CancellationToken.None);

        Assert.Equal(8, size);
        Assert.Equal("{\"id\":1}", await File.ReadAllTextAsync(target, TestContext.Current.CancellationToken));
        Assert.Equal("https://rt.example/files/content/stonk/out/recipe.json", handler.Requests[0].RequestUri.ToString());
        await Assert.ThrowsAsync<FileNotFoundException>(() => files.DownloadAsync("/content/none", target + "2", CancellationToken.None));
        File.Delete(target);
    }
}

public sealed class ColabMcpClientTests
{
    private sealed class CountingTokens : IAccessTokenSource
    {
        public int Refreshes { get; private set; }

        public Task<string> GetAccessTokenAsync(bool forceRefresh, CancellationToken cancellationToken)
        {
            if (forceRefresh)
            {
                Refreshes++;
            }

            return Task.FromResult("access-" + Refreshes);
        }
    }

    [Fact]
    public void ServerSentEvents_JoinsDataLines()
    {
        var events = McpHttpClient.ServerSentEvents("event: message\ndata: {\"a\":\ndata: 1}\n\n: comment\ndata: {\"b\":2}\r\n");
        Assert.Equal(["{\"a\":\n1}", "{\"b\":2}"], events);
    }

    [Fact]
    public void ToolResult_PrefersStructuredContent_AndThrowsOnIsError()
    {
        var ok = JsonDocument.Parse("{\"content\":[{\"type\":\"text\",\"text\":\"x\"}],\"structuredContent\":{\"n\":1}}").RootElement;
        Assert.Equal(1, McpHttpClient.ToolResult(ok).GetProperty("n").GetInt32());

        var text = JsonDocument.Parse("{\"content\":[{\"type\":\"text\",\"text\":\"{\\\"n\\\":2}\"}]}").RootElement;
        Assert.Equal(2, McpHttpClient.ToolResult(text).GetProperty("n").GetInt32());

        var error = JsonDocument.Parse("{\"isError\":true,\"content\":[{\"type\":\"text\",\"text\":\"DEADLINE_EXCEEDED: cut off after 600s\"}]}").RootElement;
        Assert.Equal(ColabStatus.DeadlineExceeded, Assert.Throws<ColabApiException>(() => McpHttpClient.ToolResult(error)).Status);
    }

    [Fact]
    public async Task Initializes_EchoesTheSession_SendsProjectAndToken_ReadsAStreamedAnswer_RefreshesOn401()
    {
        var unauthorizedOnce = true;
        var handler = new StubHttpMessageHandler(async (request, ct) =>
        {
            var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct)).RootElement;
            var method = body.GetProperty("method").GetString();
            if (method == "initialize")
            {
                var init = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"jsonrpc\":\"2.0\",\"id\":" + body.GetProperty("id").GetInt64() + ",\"result\":{\"protocolVersion\":\"2025-06-18\"}}", Encoding.UTF8, "application/json")
                };
                init.Headers.Add("Mcp-Session-Id", "sess-1");
                return init;
            }

            if (method == "notifications/initialized")
            {
                return new HttpResponseMessage(HttpStatusCode.Accepted);
            }

            if (unauthorizedOnce)
            {
                unauthorizedOnce = false;
                return new HttpResponseMessage(HttpStatusCode.Unauthorized);
            }

            var id = body.GetProperty("id").GetInt64();
            var sse = "data: {\"jsonrpc\":\"2.0\",\"method\":\"notifications/progress\",\"params\":{}}\n\n" +
                      "data: {\"jsonrpc\":\"2.0\",\"id\":" + id + ",\"result\":{\"structuredContent\":{\"runtimes\":[]}}}\n\n";
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(sse, Encoding.UTF8, "text/event-stream") };
        });
        var tokens = new CountingTokens();
        var client = new McpHttpClient(new HttpClient(handler), new Uri(McpHttpClient.DefaultEndpoint), tokens, "my-project", "0.25.0");

        var result = await client.CallToolAsync("list_runtimes", new JsonObject(), CancellationToken.None);

        Assert.Equal(0, result.GetProperty("runtimes").GetArrayLength());
        Assert.Equal(1, tokens.Refreshes);
        var calls = handler.Requests;
        Assert.Equal(4, calls.Count);
        Assert.All(calls, r => Assert.Equal("my-project", r.Headers["x-goog-user-project"]));
        Assert.False(calls[0].Headers.ContainsKey("Mcp-Session-Id"));
        Assert.Equal("sess-1", calls[1].Headers["Mcp-Session-Id"]);
        Assert.Equal("sess-1", calls[3].Headers["Mcp-Session-Id"]);
        Assert.Equal("Bearer access-1", calls[3].Headers["Authorization"]);
        Assert.Contains("\"name\":\"list_runtimes\"", calls[3].Body);
    }

    [Fact]
    public async Task JsonRpcError_CarriesTheStatus()
    {
        var handler = new StubHttpMessageHandler(async (request, ct) =>
        {
            var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct)).RootElement;
            if (!body.TryGetProperty("id", out var id))
            {
                return new HttpResponseMessage(HttpStatusCode.Accepted);
            }

            var answer = body.GetProperty("method").GetString() == "initialize"
                ? "{\"jsonrpc\":\"2.0\",\"id\":" + id.GetInt64() + ",\"result\":{}}"
                : "{\"jsonrpc\":\"2.0\",\"id\":" + id.GetInt64() + ",\"error\":{\"code\":-32000,\"message\":\"FAILED_PRECONDITION: too many active runtimes\"}}";
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(answer, Encoding.UTF8, "application/json") };
        });
        var client = new McpHttpClient(new HttpClient(handler), new Uri(McpHttpClient.DefaultEndpoint), new StaticTokenSource("t"), "p", "1");

        var ex = await Assert.ThrowsAsync<ColabApiException>(() => client.CallToolAsync("create_runtime", new JsonObject(), CancellationToken.None));

        Assert.Equal(ColabStatus.FailedPrecondition, ex.Status);
    }

    [Fact]
    public async Task CreateRuntime_RepeatsWithTheSameRequestId_OnDeadline()
    {
        var ids = new List<string>();
        var tools = new LambdaTools((name, args) =>
        {
            ids.Add(args["requestId"]!.GetValue<string>());
            if (ids.Count == 1)
            {
                throw new ColabApiException(ColabStatus.DeadlineExceeded, "DEADLINE_EXCEEDED");
            }

            return JsonDocument.Parse("{\"name\":\"runtimes/x\"}").RootElement.Clone();
        });
        var api = new ColabApi(tools, (_, _) => Task.CompletedTask);

        var runtime = await api.CreateRuntimeAsync(new RuntimeSpec("VARIANT_CPU", "NONE", "SHAPE_HIGHMEM"), CancellationToken.None);

        Assert.Equal("runtimes/x", runtime.Name);
        Assert.Equal(2, ids.Count);
        Assert.Equal(ids[0], ids[1]);
        Assert.True(Guid.TryParse(ids[0], out _));
    }

    private sealed class LambdaTools(Func<string, JsonObject, JsonElement> answer) : IColabTools
    {
        public Task<JsonElement> CallToolAsync(string name, JsonObject arguments, CancellationToken cancellationToken) =>
            Task.FromResult(answer(name, arguments));
    }
}

public sealed class ColabSearchInputsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "stonk-colab-inputs-" + Guid.NewGuid().ToString("N"));

    public ColabSearchInputsTests()
    {
        foreach (var day in new[] { "2026-01-02", "2026-01-05", "2026-01-06", "2026-01-07", "2026-01-08" })
        {
            Directory.CreateDirectory(Path.Combine(_root, "data", day));
            File.WriteAllText(Path.Combine(_root, "data", day, "005930.csv"), day);
            File.WriteAllText(Path.Combine(_root, "data", day, "day.json"), "{}");
        }

        Directory.CreateDirectory(Path.Combine(_root, "data", "not-a-day"));
        File.WriteAllText(Path.Combine(_root, "data", "not-a-day", "x"), "x");
        File.WriteAllText(Path.Combine(_root, "data", "top.txt"), "top");
        Directory.CreateDirectory(Path.Combine(_root, "feeds"));
        File.WriteAllText(Path.Combine(_root, "feeds", "2026-01-05.json"), "{}");
        File.WriteAllText(Path.Combine(_root, "risk.json"), "{}");
        Directory.CreateDirectory(Path.Combine(_root, "daily", "sub"));
        File.WriteAllText(Path.Combine(_root, "daily", "005930.csv"), "d");
        File.WriteAllText(Path.Combine(_root, "daily", "sub", "000660.csv"), "e");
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

    [Fact]
    public void Parse_AddsEightThreads_RequiresDataOutCash_RejectsTwice()
    {
        var inputs = SearchInputs.Parse(["--data", "d", "--out", "o", "--cash", "1", "--param", "a=1", "--param", "b=2"]);
        Assert.Equal("8", inputs.Value("threads"));
        Assert.Equal("4", SearchInputs.Parse(["--data", "d", "--out", "o", "--cash", "1", "--threads", "4"]).Value("threads"));
        Assert.Throws<ResearchUsageException>(() => SearchInputs.Parse(["--data", "d", "--out", "o"]));
        Assert.Throws<ResearchUsageException>(() => SearchInputs.Parse(["--data", "d", "--data", "e", "--out", "o", "--cash", "1"]));
        Assert.Throws<ResearchUsageException>(() => SearchInputs.Parse(["--data", "d", "--out", "o", "--cash", "1", "--from", "2026/01/01"]));
        Assert.Throws<ResearchUsageException>(() => SearchInputs.Parse(["--data", "d", "--out"]));
    }

    [Fact]
    public void RemoteArgs_ReplaceLocalPaths_AndKeepTheRest()
    {
        var inputs = SearchInputs.Parse(
        [
            "--data", Path.Combine(_root, "data"), "--out", "C:\\pc\\out", "--cash", "5", "--risk-settings", Path.Combine(_root, "risk.json"),
            "--feed-history", Path.Combine(_root, "feeds"), "--blocks", "on", "--param", "x=1"
        ]);

        var args = inputs.RemoteArgs(new RemoteLayout());

        Assert.Equal(
            [
                "search", "--data", "/content/stonk/input/data", "--out", "/content/stonk/out", "--cash", "5",
                "--risk-settings", "/content/stonk/input/risk/risk.json", "--feed-history", "/content/stonk/input/feeds",
                "--blocks", "on", "--param", "x=1", "--threads", "8"
            ],
            args);
    }

    [Fact]
    public void RemoteArgs_ReplaceDailyFolder_AndWithoutItNothingChanges()
    {
        var withDaily = SearchInputs.Parse(
            ["--data", Path.Combine(_root, "data"), "--out", "o", "--cash", "5", "--daily", Path.Combine(_root, "daily")]);
        Assert.Equal(
            ["search", "--data", "/content/stonk/input/data", "--out", "/content/stonk/out", "--cash", "5", "--daily", "/content/stonk/input/daily", "--threads", "8"],
            withDaily.RemoteArgs(new RemoteLayout()));

        var without = SearchInputs.Parse(["--data", Path.Combine(_root, "data"), "--out", "o", "--cash", "5"]);
        Assert.DoesNotContain("--daily", without.RemoteArgs(new RemoteLayout()));
        Assert.DoesNotContain(without.Select().Entries, e => e.Name.StartsWith("daily/", StringComparison.Ordinal));
    }

    [Fact]
    public void Select_CarriesTheDailyFolder_UnderDaily()
    {
        var inputs = SearchInputs.Parse(
            ["--data", Path.Combine(_root, "data"), "--out", "o", "--cash", "5", "--from", "2026-01-07", "--to", "2026-01-07", "--daily", Path.Combine(_root, "daily")]);

        var names = inputs.Select().Entries.Select(e => e.Name).ToList();

        Assert.Contains("daily/005930.csv", names);
        Assert.Contains("daily/sub/000660.csv", names);
        Assert.Equal(2, names.Count(n => n.StartsWith("daily/", StringComparison.Ordinal)));
    }

    [Fact]
    public void SelectDays_TakesTheRange_AndTheTradingDayBeforeIt()
    {
        var all = new[] { "2026-01-08", "2026-01-02", "2026-01-05", "2026-01-06", "2026-01-07" }.Select(DateOnly.Parse).ToList();

        Assert.Equal(
            new[] { "2026-01-02", "2026-01-05", "2026-01-06" }.Select(DateOnly.Parse),
            SearchInputs.SelectDays(all, DateOnly.Parse("2026-01-05"), DateOnly.Parse("2026-01-06")));
        Assert.Equal(5, SearchInputs.SelectDays(all, null, null).Count);
        Assert.Equal(2, SearchInputs.SelectDays(all, DateOnly.Parse("2026-01-03"), DateOnly.Parse("2026-01-05")).Count);
    }

    [Fact]
    public void Pack_HoldsOnlyTheNeededDays_AndTheSideFiles_AndIsTheSameEachTime()
    {
        var inputs = SearchInputs.Parse(
        [
            "--data", Path.Combine(_root, "data"), "--out", Path.Combine(_root, "out"), "--cash", "5",
            "--from", "2026-01-06", "--to", "2026-01-07",
            "--risk-settings", Path.Combine(_root, "risk.json"), "--feed-history", Path.Combine(_root, "feeds")
        ]);

        var first = inputs.Pack(Path.Combine(_root, "a.tar.gz"));
        var second = inputs.Pack(Path.Combine(_root, "b.tar.gz"));

        Assert.Equal(first.Sha256, second.Sha256);
        Assert.Equal(3, first.Days);
        Assert.Equal(DateOnly.Parse("2026-01-05"), first.FirstDay);
        Assert.Equal(DateOnly.Parse("2026-01-07"), first.LastDay);
        var names = new List<string>();
        using (var gzip = new GZipStream(File.OpenRead(first.Path), CompressionMode.Decompress))
        using (var tar = new TarReader(gzip))
        {
            while (tar.GetNextEntry() is { } entry)
            {
                names.Add(entry.Name);
            }
        }

        Assert.Equal(
            [
                "data/top.txt",
                "data/2026-01-05/005930.csv", "data/2026-01-05/day.json",
                "data/2026-01-06/005930.csv", "data/2026-01-06/day.json",
                "data/2026-01-07/005930.csv", "data/2026-01-07/day.json",
                "risk/risk.json", "feeds/2026-01-05.json"
            ],
            names);
        Assert.Equal(names.Count, first.Files);
    }

    [Fact]
    public void CheckLocalPaths_ComplainsBeforeAnythingIsCreated()
    {
        Assert.Throws<ResearchUsageException>(() =>
            SearchInputs.Parse(["--data", Path.Combine(_root, "nope"), "--out", "o", "--cash", "1"]).CheckLocalPaths());
        Assert.Throws<ResearchUsageException>(() =>
            SearchInputs.Parse(["--data", Path.Combine(_root, "data"), "--out", "o", "--cash", "1", "--risk-settings", "missing.json"]).CheckLocalPaths());
        Assert.Throws<ResearchUsageException>(() =>
            SearchInputs.Parse(["--data", Path.Combine(_root, "data"), "--out", "o", "--cash", "1", "--daily", Path.Combine(_root, "no-daily")]).CheckLocalPaths());
        Assert.Throws<ResearchUsageException>(() =>
            SearchInputs.Parse(["--holding", "on", "--base", "daily", "--daily", Path.Combine(_root, "daily"), "--gate-long-daily", Path.Combine(_root, "no-gate"), "--out", "o", "--cash", "1"]).CheckLocalPaths());
        Assert.Throws<ResearchUsageException>(() =>
            SearchInputs.Parse(["--holding", "on", "--base", "daily", "--daily", Path.Combine(_root, "daily"), "--gate-long-daily", Path.Combine(_root, "daily"), "--gate-synthetic", Path.Combine(_root, "no-syn"), "--out", "o", "--cash", "1"]).CheckLocalPaths());
    }

    [Fact]
    public void DailyBase_AllowsOmittingData_RequiresDaily_AndRejectsGateSyntheticWithoutGateLongDaily()
    {
        var dailyOnly = SearchInputs.Parse(["--holding", "on", "--base", "daily", "--daily", Path.Combine(_root, "daily"), "--out", "o", "--cash", "1"]);
        Assert.True(dailyOnly.IsDailyBase);
        Assert.Null(dailyOnly.Data);
        dailyOnly.CheckLocalPaths();
        var selection = dailyOnly.Select();
        Assert.Equal(0, selection.Days);
        Assert.Null(selection.FirstDay);
        Assert.All(selection.Entries, e => Assert.StartsWith("daily/", e.Name, StringComparison.Ordinal));

        Assert.Throws<ResearchUsageException>(() =>
            SearchInputs.Parse(["--holding", "on", "--base", "daily", "--out", "o", "--cash", "1"]));
        Assert.Throws<ResearchUsageException>(() =>
            SearchInputs.Parse(["--holding", "on", "--base", "daily", "--daily", Path.Combine(_root, "daily"), "--gate-synthetic", "s", "--out", "o", "--cash", "1"]));
    }

    [Fact]
    public void GateLongDailyAndSynthetic_RemoteArgsAndSelect_FilterOutPost2009BarsAndReports()
    {
        var gateDir = Path.Combine(_root, "long-daily");
        Directory.CreateDirectory(Path.Combine(gateDir, "daily"));
        Directory.CreateDirectory(Path.Combine(gateDir, "reports"));
        File.WriteAllText(Path.Combine(gateDir, "long-daily.json"), "{}");
        File.WriteAllText(Path.Combine(gateDir, "factors.csv"), "f");
        File.WriteAllText(Path.Combine(gateDir, "delisted.csv"), "d");
        File.WriteAllText(Path.Combine(gateDir, "daily", "2000-01-04.csv"), "a");
        File.WriteAllText(Path.Combine(gateDir, "daily", "2009-12-30.csv"), "b");
        File.WriteAllText(Path.Combine(gateDir, "daily", "2010-01-04.csv"), "after-gate");
        File.WriteAllText(Path.Combine(gateDir, "reports", "factor-review.csv"), "private");

        var synDir = Path.Combine(_root, "synthetic");
        Directory.CreateDirectory(Path.Combine(synDir, "synthetic-daily"));
        Directory.CreateDirectory(Path.Combine(synDir, "reports"));
        File.WriteAllText(Path.Combine(synDir, "synthetic.json"), "{}");
        File.WriteAllText(Path.Combine(synDir, "delisted.csv"), "d");
        File.WriteAllText(Path.Combine(synDir, "synthetic-daily", "2005-05-02.csv"), "s");
        File.WriteAllText(Path.Combine(synDir, "reports", "synthetic-detail.csv"), "private");

        var inputs = SearchInputs.Parse(
        [
            "--holding", "on", "--base", "daily",
            "--daily", Path.Combine(_root, "daily"),
            "--feed-history", Path.Combine(_root, "feeds"),
            "--gate-long-daily", gateDir,
            "--gate-synthetic", synDir,
            "--out", Path.Combine(_root, "out"),
            "--cash", "10000000"
        ]);
        inputs.CheckLocalPaths();

        var remoteArgs = inputs.RemoteArgs(new RemoteLayout()).ToList();
        Assert.Equal("/content/stonk/input/daily", remoteArgs[remoteArgs.IndexOf("--daily") + 1]);
        Assert.Equal("/content/stonk/input/gate-long-daily", remoteArgs[remoteArgs.IndexOf("--gate-long-daily") + 1]);
        Assert.Equal("/content/stonk/input/gate-synthetic", remoteArgs[remoteArgs.IndexOf("--gate-synthetic") + 1]);
        Assert.DoesNotContain("--data", remoteArgs);

        var names = inputs.Select().Entries.Select(e => e.Name).ToList();
        Assert.Contains("gate-long-daily/long-daily.json", names);
        Assert.Contains("gate-long-daily/factors.csv", names);
        Assert.Contains("gate-long-daily/delisted.csv", names);
        Assert.Contains("gate-long-daily/daily/2000-01-04.csv", names);
        Assert.Contains("gate-long-daily/daily/2009-12-30.csv", names);
        Assert.DoesNotContain("gate-long-daily/daily/2010-01-04.csv", names);
        Assert.DoesNotContain("gate-long-daily/reports/factor-review.csv", names);

        Assert.Contains("gate-synthetic/synthetic.json", names);
        Assert.Contains("gate-synthetic/delisted.csv", names);
        Assert.Contains("gate-synthetic/synthetic-daily/2005-05-02.csv", names);
        Assert.DoesNotContain("gate-synthetic/reports/synthetic-detail.csv", names);
    }
}

public sealed class ColabCommandAndLoginTests
{
    [Fact]
    public void Parse_SplitsDriverOptionsFromSearchOptions()
    {
        var parsed = ColabCommand.Parse(["search", "--poll", "30s", "--keep-runtime", "--tool-version", "v0.25.0", "--", "--data", "d", "--out", "o", "--cash", "1"]);

        Assert.Equal("search", parsed.Sub);
        Assert.Equal("30s", parsed.Value("poll"));
        Assert.Contains("keep-runtime", parsed.Flags);
        Assert.Equal(["--data", "d", "--out", "o", "--cash", "1"], parsed.SearchArgs);
        Assert.Throws<ResearchUsageException>(() => ColabCommand.Parse(["search", "--data", "d"]));
        Assert.Throws<ResearchUsageException>(() => ColabCommand.Parse(["search"]));
        Assert.Throws<ResearchUsageException>(() => ColabCommand.Parse(["launch"]));
        Assert.Throws<ResearchUsageException>(() => ColabCommand.Parse(["status", "--", "--x", "1"]));
    }

    [Fact]
    public void PrepareSearch_NeedsAReleaseVersion_AndBoundsThePoll()
    {
        var parsed = ColabCommand.Parse(["search", "--", "--data", ".", "--out", "o", "--cash", "1"]);
        Assert.Throws<ResearchUsageException>(() => ColabCommand.PrepareSearch(parsed, "1.0.0"));
        Assert.Equal("0.25.0", ColabCommand.PrepareSearch(parsed, "0.25.0").Options.ToolVersion);
        var slow = ColabCommand.Parse(["search", "--poll", "11m", "--", "--data", ".", "--out", "o", "--cash", "1"]);
        Assert.Throws<ResearchUsageException>(() => ColabCommand.PrepareSearch(slow, "0.25.0"));
    }

    [Theory]
    [InlineData("90s", 90)]
    [InlineData("5m", 300)]
    [InlineData("1h", 3600)]
    [InlineData("45", 45)]
    public void ParseDuration_ReadsUnits(string text, int seconds) =>
        Assert.Equal(TimeSpan.FromSeconds(seconds), ColabCommand.ParseDuration(text, "poll"));

    [Fact]
    public void ParseDuration_RejectsJunk()
    {
        Assert.Throws<ResearchUsageException>(() => ColabCommand.ParseDuration("5x", "poll"));
        Assert.Throws<ResearchUsageException>(() => ColabCommand.ParseDuration("-1m", "poll"));
    }

    [Fact]
    public void Credentials_RoundTrip_AndResolveOrder()
    {
        var dir = Path.Combine(Path.GetTempPath(), "stonk-colab-cred-" + Guid.NewGuid().ToString("N"));
        var config = Path.Combine(dir, "config.json");
        var file = ColabCredentialStore.DefaultPath(config);
        ColabCredentialStore.Save(file, new ColabCredentials("id", "secret", "refresh", "proj"));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file));
        }

        var loaded = ColabCredentialStore.Load(file);
        Assert.Equal(new ColabCredentials("id", "secret", "refresh", "proj"), loaded);
        Assert.DoesNotContain("secret", loaded.ToString());

        using var http = new HttpClient();
        var env = new Dictionary<string, string?>();
        var (_, where, project) = ColabCredentialStore.Resolve(null, config, k => env.GetValueOrDefault(k), http, TimeProvider.System);
        Assert.Contains(file, where);
        Assert.Equal("proj", project);

        env[ColabCredentialStore.AccessTokenVariable] = "ya29.token";
        var (source, whereToken, _) = ColabCredentialStore.Resolve(null, config, k => env.GetValueOrDefault(k), http, TimeProvider.System);
        Assert.IsType<StaticTokenSource>(source);
        Assert.DoesNotContain("ya29", whereToken);

        env.Clear();
        env["HOME"] = dir;
        env["APPDATA"] = dir;
        File.Delete(file);
        Assert.Throws<InvalidOperationException>(() => ColabCredentialStore.Resolve(null, config, k => env.GetValueOrDefault(k), http, TimeProvider.System));
        Directory.Delete(dir, recursive: true);
    }

    [Fact]
    public void Login_UrlUsesPkceAndOffline_AndTheRedirectStateIsChecked()
    {
        var client = new ColabLogin.OAuthClient("cid", "csecret", "https://accounts.google.com/o/oauth2/auth", ColabCredentialStore.TokenEndpoint);
        var url = ColabLogin.AuthorizationUrl(client, "http://127.0.0.1:5555/", "st", "verifier", [ColabCredentialStore.Scope]);

        Assert.Contains("code_challenge_method=S256", url);
        Assert.Contains("access_type=offline", url);
        Assert.Contains(Uri.EscapeDataString(ColabCredentialStore.Scope), url);
        Assert.DoesNotContain("csecret", url);
        Assert.Equal("4/abc", ColabLogin.ParseRedirect("http://127.0.0.1:5555/?state=st&code=4%2Fabc&scope=x", "st"));
        Assert.Equal("4/abc", ColabLogin.ParseRedirect("/?code=4%2Fabc&state=st", "st"));
        Assert.Throws<InvalidOperationException>(() => ColabLogin.ParseRedirect("/?code=x&state=other", "st"));
        Assert.Throws<InvalidOperationException>(() => ColabLogin.ParseRedirect("/?error=access_denied&state=st", "st"));
    }

    [Fact]
    public void ErrorStatus_IsReadFromTheText()
    {
        Assert.Equal(ColabStatus.DeadlineExceeded, ColabApiException.StatusFromText("DEADLINE_EXCEEDED: 600s"));
        Assert.Equal(ColabStatus.NotFound, ColabApiException.StatusFromText("NOT_FOUND: runtime gone"));
        Assert.Equal(ColabStatus.Other, ColabApiException.StatusFromText("weird"));
    }
}

/// <summary>
/// The runtime snippets, run for real under python3 on Linux (CI): start a fake search in the background, poll it,
/// see it exit, list its files, and stop a long one with SIGINT. Skipped where there is no Linux python3.
/// </summary>
public sealed class ColabRemoteScriptsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "stonk-colab-py-" + Guid.NewGuid().ToString("N"));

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

    private static string? Python()
    {
        if (OperatingSystem.IsWindows())
        {
            return null;
        }

        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(':'))
        {
            var candidate = Path.Combine(dir, "python3");
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    private static JsonElement Run(string python, string code)
    {
        var info = new ProcessStartInfo(python) { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        info.ArgumentList.Add("-");
        using var process = Process.Start(info)!;
        process.StandardInput.Write(code);
        process.StandardInput.Close();
        var stdout = process.StandardOutput.ReadToEnd();
        var stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, stderr);
        return new ExecuteResult("x", stdout, stderr, null, null, [], false).Payload();
    }

    private JsonElement WaitFor(string python, RemoteLayout layout, string state)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (true)
        {
            var poll = Run(python, RemoteScripts.Poll(0, 40, layout));
            if (poll.GetProperty("state").GetString() == state || DateTime.UtcNow > deadline)
            {
                return poll;
            }

            Thread.Sleep(200);
        }
    }

    [Fact]
    public void StartPollFilesStop_OnARealShell()
    {
        Assert.SkipWhen(Python() is null, "needs Linux python3");
        var python = Python()!;
        var layout = new RemoteLayout(_root);
        var exe = Path.Combine(_root, "fake-search.sh");
        Directory.CreateDirectory(_root);
        File.WriteAllText(exe, """
            #!/bin/bash
            echo "args: $*"
            out=""; prev=""
            for a in "$@"; do if [ "$prev" = "--out" ]; then out="$a"; fi; prev="$a"; done
            echo '{"gen":1}' > "$out/search-checkpoint.json"
            echo '{"id":"r"}' > "$out/recipe.json"
            mkdir -p "$out/gate"
            echo '# gate' > "$out/gate/gate-report.md"
            echo '{}' > "$out/gate/gate.json"
            if [ "$FAKE_SLEEP" != "" ]; then trap 'echo stopped; exit 1' INT; sleep 30 & wait; fi
            echo "done"
            exit 3
            """.Replace("\r", ""));
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(exe, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        var state = Run(python, RemoteScripts.State(layout));
        Assert.Equal("none", state.GetProperty("state").GetString());
        Assert.False(state.GetProperty("hasCheckpoint").GetBoolean());

        var start = Run(python, RemoteScripts.Start("job1", exe, ["search", "--out", layout.OutDir, "--note", "it's \"quoted\" $HOME"], layout));
        Assert.True(start.GetProperty("started").GetBoolean());

        var done = WaitFor(python, layout, "exited");
        Assert.Equal("exited", done.GetProperty("state").GetString());
        Assert.Equal(3, done.GetProperty("exit").GetInt32());
        Assert.Equal("job1", done.GetProperty("job").GetString());
        var lines = done.GetProperty("lines").EnumerateArray().Select(l => l.GetString()).ToList();
        Assert.Contains("args: search --out " + layout.OutDir + " --note it's \"quoted\" $HOME", lines);
        Assert.Contains("done", lines);
        Assert.Equal(JsonValueKind.Object, done.GetProperty("checkpoint").ValueKind);

        var files = Run(python, RemoteScripts.Files(["recipe.json", "search-report.txt", ColabSearchJob.GateReportFile, ColabSearchJob.GateJsonFile], layout));
        var names = files.GetProperty("files").EnumerateArray().Select(f => f.GetProperty("name").GetString()).ToList();
        Assert.Equal(["recipe.json", ColabSearchJob.GateReportFile, ColabSearchJob.GateJsonFile, "colab-search.log"], names);

        // A second start of a running job does nothing; stop sends SIGINT and waits.
        Environment.SetEnvironmentVariable("FAKE_SLEEP", "1");
        try
        {
            Run(python, RemoteScripts.Start("job2", exe, ["search", "--out", layout.OutDir], layout));
            WaitFor(python, layout, "running");
            var again = Run(python, RemoteScripts.Start("job2", exe, ["search", "--out", layout.OutDir], layout));
            Assert.False(again.GetProperty("started").GetBoolean());
            var stopped = Run(python, RemoteScripts.Stop(20, layout));
            Assert.Equal("exited", stopped.GetProperty("state").GetString());
            Assert.Equal(1, stopped.GetProperty("exit").GetInt32());
        }
        finally
        {
            Environment.SetEnvironmentVariable("FAKE_SLEEP", null);
        }

        var cleared = Run(python, RemoteScripts.ClearOut(["search-checkpoint.json", ColabSearchJob.GateReportFile, ColabSearchJob.GateJsonFile], layout));
        Assert.Equal(3, cleared.GetProperty("removed").GetArrayLength());
    }

    [Fact]
    public void EverySnippet_IsValidPython()
    {
        Assert.SkipWhen(Python() is null, "needs Linux python3");
        var layout = new RemoteLayout(_root);
        var snippets = new[]
        {
            RemoteScripts.Install("0.25.0", layout), RemoteScripts.State(layout), RemoteScripts.Extract("ab", layout),
            RemoteScripts.Hash("/x"), RemoteScripts.Start("j", "/x", ["search"], layout), RemoteScripts.Poll(0, 10, layout),
            RemoteScripts.Stop(5, layout), RemoteScripts.Files(["a"], layout), RemoteScripts.ClearOut(["a"], layout),
            RemoteScripts.DriveFetch([new DriveDownload("i", "c", 1, null, "l")], 300, layout), RemoteScripts.DriveAssemble("ab", "m", "cd", layout)
        };
        foreach (var code in snippets)
        {
            var info = new ProcessStartInfo(Python()!) { RedirectStandardInput = true, RedirectStandardError = true };
            info.ArgumentList.Add("-c");
            info.ArgumentList.Add("import ast, sys; ast.parse(sys.stdin.read())");
            using var process = Process.Start(info)!;
            process.StandardInput.Write(code);
            process.StandardInput.Close();
            var error = process.StandardError.ReadToEnd();
            process.WaitForExit();
            Assert.True(process.ExitCode == 0, CodeRunner.StepName(code) + ": " + error);
        }
    }

    [Fact]
    public void Extract_ChecksTheHash_AndUnpacks()
    {
        Assert.SkipWhen(Python() is null, "needs Linux python3");
        var python = Python()!;
        var layout = new RemoteLayout(_root);
        Directory.CreateDirectory(Path.Combine(_root, "src", "data", "2026-01-05"));
        File.WriteAllText(Path.Combine(_root, "src", "data", "2026-01-05", "a.csv"), "x");
        var inputs = SearchInputs.Parse(["--data", Path.Combine(_root, "src", "data"), "--out", Path.Combine(_root, "o"), "--cash", "1"]);
        Run(python, RemoteScripts.State(layout));
        var pack = inputs.Pack(layout.UploadFile);

        var bad = Run(python, RemoteScripts.Extract(new string('0', 64), layout));
        Assert.False(bad.GetProperty("ok").GetBoolean());

        var ok = Run(python, RemoteScripts.Extract(pack.Sha256, layout));
        Assert.True(ok.GetProperty("ok").GetBoolean());
        Assert.Equal("x", File.ReadAllText(Path.Combine(layout.InputDir, "data", "2026-01-05", "a.csv")));
        Assert.Equal(pack.Sha256, Run(python, RemoteScripts.State(layout)).GetProperty("inputSha256").GetString());
    }
}
