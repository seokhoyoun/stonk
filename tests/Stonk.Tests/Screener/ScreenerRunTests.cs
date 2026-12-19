using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Stonk.Core.Feeds;
using Stonk.Screener;
using Stonk.Screener.Publishing;
using Stonk.Tests.TestDoubles;

namespace Stonk.Tests.Screener;

public sealed class ScreenerRunTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"stonk-screener-tests-{Guid.NewGuid():N}");
    private readonly ScreenerSettings _settings;

    public ScreenerRunTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "feed"));
        _settings = new ScreenerSettings
        {
            FeedDirectory = Path.Combine(_root, "feed"),
            ReportDirectory = Path.Combine(_root, "reports")
        };
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private string Latest => Path.Combine(_settings.FeedDirectory, "latest.json");

    // Friday 2026-12-18, 16:05 Korean time.
    private static FakeTimeProvider TradingDayAfterClose() => FakeTimeProvider.FromKst(2026, 12, 18, 16, 5);

    private Task<ScreenerResult> RunAsync(FakeSources sources, TimeProvider? time = null, ScreenerSettings? settings = null)
        => new ScreenerRun(settings ?? _settings, sources, time ?? TradingDayAfterClose(), TextWriter.Null)
            .RunAsync(TestContext.Current.CancellationToken);

    private void PutOldFeed(int items)
    {
        var old = FeedBuilder.Build(
            Ranked(FakeSources.WithCompanies(items)),
            new DateOnly(2026, 12, 17), new DateTimeOffset(2026, 12, 17, 16, 5, 0, TimeSpan.FromHours(9)), 500_000_000_000);
        File.WriteAllBytes(Latest, JsonSerializer.SerializeToUtf8Bytes(old, FeedPublisher.JsonOptions));
    }

    private static IReadOnlyList<Stonk.Screener.Formula.RankedCompany> Ranked(FakeSources fake)
        => Stonk.Screener.Formula.Ranking.Rank(fake.Companies
            .Select(c => Stonk.Screener.Formula.CompanyScreen.Evaluate(c.Sources(new DateOnly(2026, 12, 17)), null, 0).Screened!)
            .ToList());

    private static async Task<MagicFormulaFeed?> ReadWithWorkerReaderAsync(string path, TimeProvider time)
        => await new JsonMagicFormulaFeedProvider(
                Options.Create(new MagicFormulaFeedOptions { FeedFilePath = path }),
                NullLogger<JsonMagicFormulaFeedProvider>.Instance,
                time)
            .LoadLatestAsync(TestContext.Current.CancellationToken);

    [Fact]
    public async Task AGoodDay_PublishesAFeedTheWorkersReaderAccepts()
    {
        var fake = FakeSources.WithCompanies(120);
        fake.Industries["910000"] = "반도체와반도체장비";
        // A preferred share of the first company: not ranked, counted in its EV.
        fake.ExtraListed.Add(new ListedStock("910005", "가상기업000우", "KOSDAQ", 1_000_000_000, 10_000, 0m, fake.TradeDate));

        var result = await RunAsync(fake);

        Assert.Equal(ScreenerOutcome.Published, result.Outcome);
        Assert.Equal(120, result.Ranked.Count);
        var time = TradingDayAfterClose();
        var feed = await ReadWithWorkerReaderAsync(Latest, time);
        Assert.NotNull(feed);
        Assert.Equal("1.0", feed.SchemaVersion);
        Assert.Equal("selffund-4196-classic-magic-formula", feed.Methodology);
        Assert.Equal(new DateOnly(2026, 12, 18), feed.AsOfDate);
        Assert.Equal(TimeSpan.FromHours(9), feed.GeneratedAt.Offset);
        Assert.Equal(120, feed.Items.Count);
        Assert.Equal(Enumerable.Range(1, 120), feed.Items.Select(i => i.Rank));
        Assert.DoesNotContain(feed.Items, i => i.Symbol == "910005");
        Assert.All(feed.Items, i => Assert.Equal(i.RocRank + i.EyRank, i.CombinedScore));
        var first = feed.Items.Single(i => i.Symbol == "910000");
        Assert.Equal("반도체와반도체장비", first.Sector);
        Assert.Equal("KOSDAQ", first.Market);
        Assert.Equal(first.MarketCapKrw + 1_000_000_000 + (100L + 400 - 300) * 100_000_000, first.EnterpriseValueKrw);

        // The same file is archived by date, and no temporary file is left.
        var history = Path.Combine(_settings.FeedDirectory, "history", "2026-12-18.json");
        Assert.Equal(File.ReadAllBytes(Latest), File.ReadAllBytes(history));
        Assert.Empty(Directory.GetFiles(_settings.FeedDirectory, "*.tmp.*", SearchOption.AllDirectories));

        // The worker's top-N reads the same order.
        var top = await new JsonMagicFormulaFeedProvider(
                Options.Create(new MagicFormulaFeedOptions { FeedFilePath = Latest, TopN = 5 }),
                NullLogger<JsonMagicFormulaFeedProvider>.Instance, time)
            .GetTopSymbolsAsync(5, TestContext.Current.CancellationToken);
        Assert.Equal(feed.Items.Take(5).Select(i => i.Symbol), top);
    }

    [Fact]
    public async Task FinancialAndSpecialCompanies_AreLeftOutBeforeAnyStatementIsRead()
    {
        var fake = FakeSources.WithCompanies(110);
        fake.Industries["910000"] = "은행";
        fake.Companies[1] = fake.Companies[1] with { Name = "가상리츠" };

        var result = await RunAsync(fake);

        Assert.Equal(ScreenerOutcome.Published, result.Outcome);
        Assert.Equal(108, result.Candidates);
        Assert.DoesNotContain(result.Ranked, r => r.Company.Stock.Code is "910000" or "910010");
    }

    [Fact]
    public async Task Weekend_DoesNothing()
    {
        PutOldFeed(80);
        var before = File.ReadAllBytes(Latest);
        var fake = FakeSources.WithCompanies(120);

        var result = await RunAsync(fake, FakeTimeProvider.FromKst(2026, 12, 19, 16, 5));

        Assert.Equal(ScreenerOutcome.KeptNotTradingDay, result.Outcome);
        Assert.Equal(0, fake.Calls);
        Assert.Equal(before, File.ReadAllBytes(Latest));
    }

    [Fact]
    public async Task ForcedOnAWeekend_RanksTheLastTradingDay_NotTheWeekendDate()
    {
        var fake = FakeSources.WithCompanies(120);
        var settings = _settings with { Force = true };

        var result = await RunAsync(fake, FakeTimeProvider.FromKst(2026, 12, 19, 16, 5), settings);

        Assert.Equal(ScreenerOutcome.Published, result.Outcome);
        Assert.True(result.Forced);
        Assert.Equal(new DateOnly(2026, 12, 18), result.Date);
        var feed = await ReadWithWorkerReaderAsync(Latest, FakeTimeProvider.FromKst(2026, 12, 19, 16, 6));
        Assert.NotNull(feed);
        Assert.Equal(new DateOnly(2026, 12, 18), feed.AsOfDate);
        Assert.True(File.Exists(Path.Combine(_settings.FeedDirectory, "history", "2026-12-18.json")));
        Assert.False(File.Exists(Path.Combine(_settings.FeedDirectory, "history", "2026-12-19.json")));

        var report = ReportWriter.Render(result);
        Assert.Contains("기준일: 2026-12-18", report);
        Assert.Contains("--force", report);
        Assert.EndsWith("magic-formula-2026-12-18.md", ReportWriter.FileName(result.Date));
    }

    [Fact]
    public async Task ForcedOnAWeekend_StillKeepsTheFeed_WhenTheTwoSourcesDisagree()
    {
        PutOldFeed(80);
        var before = File.ReadAllBytes(Latest);
        var fake = FakeSources.WithCompanies(120);
        fake.DaumTradeDate = "20261217";

        var result = await RunAsync(fake, FakeTimeProvider.FromKst(2026, 12, 19, 16, 5), _settings with { Force = true });

        Assert.Equal(ScreenerOutcome.KeptNotTradingDay, result.Outcome);
        Assert.Equal(before, File.ReadAllBytes(Latest));
    }

    [Fact]
    public async Task ForcedOnAWeekdayBeforeTheClose_StillWaitsForTheClose()
    {
        var fake = FakeSources.WithCompanies(120);
        var result = await RunAsync(fake, FakeTimeProvider.FromKst(2026, 12, 18, 14, 0), _settings with { Force = true });
        Assert.Equal(ScreenerOutcome.KeptTooEarly, result.Outcome);
        Assert.False(File.Exists(Latest));
    }

    [Fact]
    public async Task TheWeekendMessage_PointsToForce()
    {
        var result = await RunAsync(FakeSources.WithCompanies(120), FakeTimeProvider.FromKst(2026, 12, 19, 16, 5));
        Assert.Contains("--force", result.Reason);
        Assert.False(result.Forced);
    }

    [Fact]
    public async Task BeforeTheClose_DoesNothing()
    {
        var fake = FakeSources.WithCompanies(120);
        var result = await RunAsync(fake, FakeTimeProvider.FromKst(2026, 12, 18, 14, 0));
        Assert.Equal(ScreenerOutcome.KeptTooEarly, result.Outcome);
        Assert.Equal(0, fake.Calls);
        Assert.False(File.Exists(Latest));
    }

    [Fact]
    public async Task AWeekdayHoliday_KeepsTheFeed_WhenNaversLastTradeIsAnEarlierDay()
    {
        PutOldFeed(80);
        var before = File.ReadAllBytes(Latest);
        var fake = FakeSources.WithCompanies(120);
        fake.TradeDate = new DateOnly(2026, 12, 17);
        fake.DaumTradeDate = "20261217";

        var result = await RunAsync(fake);

        Assert.Equal(ScreenerOutcome.KeptNotTradingDay, result.Outcome);
        Assert.Contains("2026-12-17", result.Reason);
        Assert.Equal(before, File.ReadAllBytes(Latest));
        Assert.False(Directory.Exists(Path.Combine(_settings.FeedDirectory, "history")));
    }

    [Fact]
    public async Task WhenTheSourcesDisagreeOnTheTradingDay_TheFeedStays()
    {
        PutOldFeed(80);
        var before = File.ReadAllBytes(Latest);
        var fake = FakeSources.WithCompanies(120);
        fake.DaumTradeDate = "20261217";

        var result = await RunAsync(fake);

        Assert.Equal(ScreenerOutcome.KeptNotTradingDay, result.Outcome);
        Assert.Contains("Daum", result.Reason);
        Assert.Equal(before, File.ReadAllBytes(Latest));
    }

    [Fact]
    public async Task BadDay_TheListFails()
    {
        PutOldFeed(80);
        var before = File.ReadAllBytes(Latest);
        var fake = FakeSources.WithCompanies(120);
        fake.ListFails = true;

        var result = await RunAsync(fake);

        Assert.Equal(ScreenerOutcome.KeptBadDay, result.Outcome);
        Assert.Equal(before, File.ReadAllBytes(Latest));
    }

    [Fact]
    public async Task BadDay_TheIndustriesFail()
    {
        var fake = FakeSources.WithCompanies(120);
        fake.IndustriesFail = true;
        var result = await RunAsync(fake);
        Assert.Equal(ScreenerOutcome.KeptBadDay, result.Outcome);
        Assert.False(File.Exists(Latest));
    }

    [Fact]
    public async Task BadDay_TooFewCompaniesToScreen()
    {
        var result = await RunAsync(FakeSources.WithCompanies(60));
        Assert.Equal(ScreenerOutcome.KeptBadDay, result.Outcome);
        Assert.Contains("only 60 companies to screen", result.Reason);
        Assert.False(File.Exists(Latest));
    }

    [Theory]
    [InlineData("WiseReport")]
    [InlineData("Daum")]
    [InlineData("Yahoo")]
    public async Task BadDay_ASourceAnswersForTooFewCompanies(string source)
    {
        PutOldFeed(80);
        var before = File.ReadAllBytes(Latest);
        var fake = FakeSources.WithCompanies(120);
        // Half the companies get no answer (the largest one still answers, for the trading-day check).
        Func<string, bool> half = code => code == "911190" || int.Parse(code) % 20 == 0;
        switch (source)
        {
            case "WiseReport": fake.WiseReportAnswers = half; break;
            case "Daum": fake.DaumAnswers = half; break;
            default: fake.YahooAnswers = half; break;
        }

        var result = await RunAsync(fake);

        Assert.Equal(ScreenerOutcome.KeptBadDay, result.Outcome);
        Assert.Contains($"{source} answered for", result.Reason);
        Assert.Equal(before, File.ReadAllBytes(Latest));
    }

    [Fact]
    public async Task BadDay_FarFewerRankedThanTheFeedInPlace()
    {
        PutOldFeed(200);
        var before = File.ReadAllBytes(Latest);

        var result = await RunAsync(FakeSources.WithCompanies(120));

        Assert.Equal(ScreenerOutcome.KeptBadDay, result.Outcome);
        Assert.Contains("far fewer than the 200", result.Reason);
        Assert.Equal(before, File.ReadAllBytes(Latest));
    }

    [Fact]
    public async Task BadDay_TooFewRanked()
    {
        var fake = FakeSources.WithCompanies(120);
        for (var i = 0; i < 80; i++)
        {
            fake.Companies[i] = fake.Companies[i] with { QuarterlyOperatingIncome = -1m };
        }

        var result = await RunAsync(fake);

        Assert.Equal(ScreenerOutcome.KeptBadDay, result.Outcome);
        Assert.Contains("only 40 companies ranked", result.Reason);
    }

    [Fact]
    public async Task ABadDay_StillWritesTheReport_WithTheReason()
    {
        var fake = FakeSources.WithCompanies(120);
        fake.YahooAnswers = code => code == "911190";
        var result = await RunAsync(fake);
        var path = await ReportWriter.WriteAsync(result, _settings.ReportDirectory, TestContext.Current.CancellationToken);

        var text = await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken);
        Assert.EndsWith("magic-formula-2026-12-18.md", path);
        Assert.Contains("나쁜 날", text);
        Assert.Contains("Yahoo answered for 1 of 120", text);
        Assert.Contains("## 전체 순위", text);
    }

    [Fact]
    public async Task TheReport_HasTheTop30AndTheCrossChecks()
    {
        var result = await RunAsync(FakeSources.WithCompanies(120));
        var text = ReportWriter.Render(result);

        Assert.Contains("## 상위 30", text);
        Assert.Contains("## 소스별 응답", text);
        Assert.Contains("WiseReport·야후 평균 120", text);
        Assert.Contains("3개 120", text);
    }
}
