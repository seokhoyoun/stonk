using System.Net;
using System.Reflection;
using Stonk.Core.Feeds;
using Stonk.Screener;
using Stonk.Screener.Publishing;
using Stonk.Screener.Sources;
using Stonk.Tests.TestDoubles;

namespace Stonk.Tests.Screener;

public sealed class FeedPublisherTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"stonk-publish-tests-{Guid.NewGuid():N}");

    public FeedPublisherTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    private static MagicFormulaFeed Feed(int items, DateOnly date)
    {
        var fake = FakeSources.WithCompanies(items);
        var ranked = Stonk.Screener.Formula.Ranking.Rank(fake.Companies
            .Select(c => Stonk.Screener.Formula.CompanyScreen.Evaluate(c.Sources(date), null, 0).Screened!).ToList());
        return FeedBuilder.Build(ranked, date, new DateTimeOffset(date.ToDateTime(new TimeOnly(16, 5)), TimeSpan.FromHours(9)), 500_000_000_000);
    }

    [Fact]
    public async Task Publish_WritesLatestAndHistory_AndLeavesNoTemporaryFile()
    {
        var ct = TestContext.Current.CancellationToken;
        var latest = await FeedPublisher.PublishAsync(Feed(3, new DateOnly(2026, 12, 18)), _dir, ct);

        Assert.Equal(Path.Combine(_dir, "latest.json"), latest);
        Assert.True(File.Exists(Path.Combine(_dir, "history", "2026-12-18.json")));
        Assert.Empty(Directory.GetFiles(_dir, "*.tmp.*", SearchOption.AllDirectories));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(FeedPublisher.FeedFileMode, File.GetUnixFileMode(latest));
            Assert.Equal(FeedPublisher.HistoryFolderMode, File.GetUnixFileMode(Path.Combine(_dir, "history")));
        }
    }

    [Fact]
    public async Task AFailureBeforeTheRename_LeavesTheOldFileWholeAndNoTemporaryFile()
    {
        var ct = TestContext.Current.CancellationToken;
        var path = Path.Combine(_dir, "latest.json");
        await File.WriteAllTextAsync(path, "old", ct);

        var good = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(Feed(2, new DateOnly(2026, 12, 18)), FeedPublisher.JsonOptions);
        var ex = await Assert.ThrowsAsync<FeedPublishException>(() => FeedPublisher.WriteAtomicAsync(
            path, good, ct, beforeRename: _ => throw new IOException("disk full")));

        Assert.Contains("disk full", ex.Message);
        Assert.Equal("old", await File.ReadAllTextAsync(path, ct));
        Assert.Empty(Directory.GetFiles(_dir, "*.tmp.*"));
    }

    [Fact]
    public async Task AFileTheWorkerWouldRefuse_IsNeverPutInPlace()
    {
        var ct = TestContext.Current.CancellationToken;
        var path = Path.Combine(_dir, "latest.json");
        await File.WriteAllTextAsync(path, "old", ct);
        var bad = Feed(2, new DateOnly(2026, 12, 18)) with { SchemaVersion = "2.0" };

        await Assert.ThrowsAsync<FeedPublishException>(() => FeedPublisher.WriteAtomicAsync(
            path, System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(bad, FeedPublisher.JsonOptions), ct));

        Assert.Equal("old", await File.ReadAllTextAsync(path, ct));
        Assert.Empty(Directory.GetFiles(_dir, "*.tmp.*"));
    }

    [Fact]
    public async Task AMissingFeedFolder_IsAFailureNotAFolderOfItsOwn()
    {
        var missing = Path.Combine(_dir, "nope");
        await Assert.ThrowsAsync<FeedPublishException>(() =>
            FeedPublisher.PublishAsync(Feed(2, new DateOnly(2026, 12, 18)), missing, TestContext.Current.CancellationToken));
        Assert.False(Directory.Exists(missing));
    }

    [Fact]
    public void TheFeedUsesV1FieldNames()
    {
        var json = System.Text.Json.JsonSerializer.Serialize(Feed(1, new DateOnly(2026, 12, 18)), FeedPublisher.JsonOptions);
        foreach (var name in new[] { "schemaVersion", "producer", "methodology", "asOfDate", "generatedAt", "marketFilter",
                     "items", "rank", "symbol", "combinedScore", "rocRank", "eyRank", "rocPercent", "eyPercent", "adjustedEbitKrw",
                     "investedTangibleCapitalKrw", "enterpriseValueKrw", "marketCapKrw" })
        {
            Assert.Contains($"\"{name}\"", json);
        }

        Assert.Contains("\"asOfDate\": \"2026-12-18\"", json);
        Assert.Contains("\"generatedAt\": \"2026-12-18T16:05:00+09:00\"", json);
        Assert.Contains("가상기업000", json);
    }
}

/// <summary>The screener never reaches the broker, and is a polite client of the three sites.</summary>
public sealed class ScreenerIsolationTests
{
    [Fact]
    public void TheScreenerAssembly_DoesNotReferenceAnyBrokerAssembly()
    {
        var references = typeof(ScreenerRun).Assembly.GetReferencedAssemblies().Select(a => a.Name ?? "").ToList();
        Assert.DoesNotContain(references, n => n.StartsWith("Stonk.Broker", StringComparison.Ordinal));
        Assert.DoesNotContain(references, n => n.StartsWith("Stonk.Worker", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("https://openapi.tossinvest.com/api/v1/anything")]
    [InlineData("https://example.com/")]
    [InlineData("http://m.stock.naver.com/api/stocks/industry")]
    public async Task OnlyTheFourSourceHosts_OverHttps_CanBeCalled(string url)
    {
        var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));
        using var http = new PoliteHttp(handler, (_, _) => Task.CompletedTask);

        await Assert.ThrowsAsync<InvalidOperationException>(() => http.GetAsync(new Uri(url), null, TestContext.Current.CancellationToken));
        Assert.Equal(0, handler.CallCount);
    }

    [Fact]
    public async Task Requests_CarryAPlainGenericUserAgent()
    {
        var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") }));
        using var http = new PoliteHttp(handler, (_, _) => Task.CompletedTask);

        await http.GetAsync(new Uri("https://m.stock.naver.com/api/stocks/industry"), null, TestContext.Current.CancellationToken);

        // The stub joins the header's parts with commas; compare without separators.
        static string Bare(string text) => text.Replace(",", "", StringComparison.Ordinal).Replace(" ", "", StringComparison.Ordinal);
        var ua = handler.Requests.Single().Headers["User-Agent"];
        Assert.Equal(Bare(PoliteHttp.UserAgent), Bare(ua));
        Assert.DoesNotContain("@", ua);
        Assert.DoesNotContain("stonk", ua, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ServerErrorsAndRateLimits_AreRetriedWithGrowingBackOff()
    {
        var answers = new Queue<HttpStatusCode>([HttpStatusCode.ServiceUnavailable, HttpStatusCode.TooManyRequests, HttpStatusCode.OK]);
        var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(new HttpResponseMessage(answers.Dequeue()) { Content = new StringContent("ok") }));
        var waits = new List<TimeSpan>();
        using var http = new PoliteHttp(handler, (t, _) => { waits.Add(t); return Task.CompletedTask; });

        var text = await http.GetAsync(new Uri("https://finance.daum.net/api/quotes/A900010"), null, TestContext.Current.CancellationToken);

        Assert.Equal("ok", text!.Body);
        Assert.Equal(3, handler.CallCount);
        var backOffs = waits.Where(w => w >= TimeSpan.FromSeconds(1)).ToList();
        Assert.Equal(2, backOffs.Count);
        Assert.True(backOffs[1] > backOffs[0]);
    }

    [Fact]
    public async Task OtherAnswers_AreNotRetried_AndGiveNull()
    {
        var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden)));
        using var http = new PoliteHttp(handler, (_, _) => Task.CompletedTask);

        Assert.Null(await http.GetAsync(new Uri("https://query1.finance.yahoo.com/v8/finance/chart/900010.KS"), null, TestContext.Current.CancellationToken));
        Assert.Equal(1, handler.CallCount);
        Assert.Equal((1, 1), http.Counts["query1.finance.yahoo.com"]);
    }

    [Fact]
    public async Task AHostThatKeepsFailing_IsLeftAloneForTheRestOfTheRun()
    {
        var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden)));
        using var http = new PoliteHttp(handler, (_, _) => Task.CompletedTask);
        var ct = TestContext.Current.CancellationToken;

        for (var i = 0; i < PoliteHttp.HostGiveUpAfter + 10; i++)
        {
            await http.GetAsync(new Uri($"https://finance.daum.net/api/quotes/A9{i:D5}"), null, ct);
        }

        Assert.Equal(PoliteHttp.HostGiveUpAfter, handler.CallCount);
    }

    [Fact]
    public async Task RequestsToOneHost_AreSpacedOut()
    {
        var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") }));
        var time = FakeTimeProvider.FromKst(2026, 12, 18, 16, 5);
        var waits = new List<TimeSpan>();
        using var http = new PoliteHttp(handler, (t, _) => { waits.Add(t); return Task.CompletedTask; }, time);
        var ct = TestContext.Current.CancellationToken;

        for (var i = 0; i < 3; i++)
        {
            await http.GetAsync(new Uri("https://m.stock.naver.com/api/stocks/industry"), null, ct);
        }

        // The clock does not move here, so the 2nd and 3rd requests wait one and two gaps.
        Assert.Equal([PoliteHttp.PerHostSpacing, PoliteHttp.PerHostSpacing * 2], waits);
    }

    [Fact]
    public async Task TheCommand_RejectsUnknownArguments_WithoutTouchingTheNetwork()
    {
        var error = new StringWriter();
        Assert.Equal(MagicFormulaCommand.ExitUsage, await MagicFormulaCommand.RunAsync([], TextWriter.Null, error, TestContext.Current.CancellationToken));
        Assert.Equal(MagicFormulaCommand.ExitUsage, await MagicFormulaCommand.RunAsync(["run", "--toss"], TextWriter.Null, error, TestContext.Current.CancellationToken));
        Assert.Contains("usage: magic-formula run", error.ToString());
    }

    [Fact]
    public void TheWorkerBinary_HandsTheCommandToTheScreenerBeforeBuildingAnyService()
    {
        // Program.cs dispatches "magic-formula" before Host.CreateApplicationBuilder: the
        // command never reads the worker's settings and never builds the broker client.
        var program = File.ReadAllText(FindRepoFile("src/Stonk.Worker/Program.cs"));
        var dispatch = program.IndexOf("MagicFormulaCommand.RunAsync", StringComparison.Ordinal);
        var host = program.IndexOf("Host.CreateApplicationBuilder(args)", StringComparison.Ordinal);
        Assert.True(dispatch > 0 && dispatch < host);
    }

    private static string FindRepoFile(string relative)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Stonk.sln")))
        {
            dir = dir.Parent;
        }

        return Path.Combine(dir?.FullName ?? throw new InvalidOperationException("repository root not found"), relative);
    }
}
