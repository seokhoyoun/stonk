using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Stonk.Backtest.Cli;
using Stonk.Backtest.Cli.MfHistory;
using Stonk.Screener;
using Stonk.Screener.Formula;
using Stonk.Screener.Publishing;
using Stonk.Tests.TestDoubles;

namespace Stonk.Tests.MarketData;

/// <summary>
/// Step 7 of docs/magic-formula-history.md, 9: <c>stonk-research mf-history compare</c>. The server's scorecards are
/// made with the server's own <see cref="ReportWriter"/> from a ranking changed on purpose (companies dropped, a bank,
/// a foreign company, a market cap off), and set against feeds rebuilt from <see cref="MfHistoryBuildTests"/>'s
/// made-up folder or written directly. All companies, codes and numbers are made up.
/// </summary>
public sealed class MfHistoryCompareTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"stonk-mf-compare-{Guid.NewGuid():N}");
    private readonly FakeTimeProvider _time = FakeTimeProvider.FromKst(2025, 12, 10, 9, 0);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private static DateOnly D(int y, int m, int d) => new(y, m, d);

    private string Folder => Path.Combine(_root, "mf-history");

    private string ConfigPath => Path.Combine(_root, "config", "config.json");

    private string Scorecards => Path.Combine(Folder, "raw", "scorecards");

    private MfHistoryStore Store() => new(Folder, new SecretRedactor([]));

    private ResearchEnvironment Environment(string? rclone = null) => new()
    {
        DefaultConfigPath = ConfigPath,
        Time = _time,
        CurrentVersion = "1.0.0",
        UpdateCheckDisabledByEnvironment = true,
        GetEnvironmentVariable = _ => null,
        Delay = (_, _) => Task.CompletedTask,
        DefaultRcloneProgram = rclone
    };

    private async Task<(int ExitCode, string Output, string Error)> RunWith(string? rclone, string config, params string[] args)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(ConfigPath)!);
        File.WriteAllText(ConfigPath, config);
        var output = new StringWriter();
        var error = new StringWriter();
        var code = await ResearchCommandLine.RunAsync(["mf-history", .. args], output, error, Environment(rclone), Ct);
        return (code, output.ToString(), error.ToString());
    }

    private Task<(int ExitCode, string Output, string Error)> Run(params string[] args) =>
        RunWith(null, $$"""{"mfHistory": {{JsonSerializer.Serialize(Folder)}}}""", args);

    private string Report => File.ReadAllText(Path.Combine(Folder, HistoryCompare.ReportPath));

    private string DayReport(DateOnly day) => File.ReadAllText(Path.Combine(Folder, HistoryCompare.DayReportPath(day)));

    // ---- the server's side ----

    private static RankedCompany Renamed(RankedCompany r, string code, string name) =>
        r with { Company = r.Company with { Stock = r.Company.Stock with { Code = code, Name = name } } };

    /// <summary>A scorecard as the server writes it, from <paramref name="ranked"/> numbered again from 1.</summary>
    private void WriteScorecard(DateOnly day, IEnumerable<RankedCompany> ranked, ScreenerOutcome outcome = ScreenerOutcome.Published)
    {
        var list = ranked.Select((r, i) => r with { Rank = i + 1 }).ToList();
        var result = new ScreenerResult(outcome, "만든 시험", day, new DateTimeOffset(day.ToDateTime(new TimeOnly(16, 5)), TimeSpan.FromHours(9)),
            500, 400, 380, null, [], outcome == ScreenerOutcome.Published ? list : [], null);
        Directory.CreateDirectory(Scorecards);
        File.WriteAllText(Path.Combine(Scorecards, ReportWriter.FileName(day)), ReportWriter.Render(result), new UTF8Encoding(false));
    }

    private IReadOnlyList<RankedCompany> Rebuilt(DateOnly day, int lag = 1) =>
        new HistoryBuild(Store(), lag, TextWriter.Null).BuildDay(day, null).Ranking;

    /// <summary>Marks <paramref name="code"/> as a foreign company at or above the line on <paramref name="day"/> in the day summaries.</summary>
    private void MarkForeign(DateOnly day, string code)
    {
        var path = Path.Combine(Folder, MarketFetch.SummaryPath);
        var json = JsonNode.Parse(File.ReadAllText(path))!;
        json[day.ToString("yyyy-MM-dd")]!["bigForeign"] = new JsonArray(code);
        File.WriteAllText(path, json.ToJsonString());
    }

    // ---- the tests ----

    [Fact]
    public async Task Compare_RebuiltFeedsAgainstTheServersScorecards_TheShortDayGoesOnTop_AndTheCheckFails()
    {
        MfHistoryBuildTests.PlaceFolder(Store());
        var build = await Run("build", "--from", "2025-11-10", "--to", "2025-11-21");
        Assert.True(build.ExitCode == 0, build.Output + build.Error);

        // 11-20 (outside the season): a foreign company at 3, the bank our side leaves out at 5, one market cap 20% low.
        var thursday = D(2025, 11, 20);
        var ours = Rebuilt(thursday).ToList();
        var bank = Renamed(ours[40], MfHistoryBuildTests.Code(1), "가상은행");
        var foreign = Renamed(ours[41], "900110", "가상외국회사");
        var server = ours.ToList();
        server.Insert(2, foreign);
        server.Insert(4, bank);
        var capped = server[0];
        server[0] = capped with { Company = capped.Company with { MarketCapKrw = capped.Company.MarketCapKrw / 10 * 8 } };
        WriteScorecard(thursday, server);
        MarkForeign(thursday, "900110");

        // 11-21 (outside the season): the server leaves out six of our top 30, so 24 of 30.
        var friday = D(2025, 11, 21);
        var oursFriday = Rebuilt(friday).ToList();
        var dropped = oursFriday.Take(30).Where((_, i) => i % 5 == 0).Select(r => r.Company.Stock.Code).ToHashSet();
        WriteScorecard(friday, oursFriday.Where(r => !dropped.Contains(r.Company.Stock.Code)));

        // 11-12 (in the season): ten dropped; only a number.
        var wednesday = D(2025, 11, 12);
        WriteScorecard(wednesday, Rebuilt(wednesday).Skip(10));

        // 11-19: the server kept its feed (a closed day).
        WriteScorecard(D(2025, 11, 19), [], ScreenerOutcome.KeptNotTradingDay);

        var (code, output, error) = await Run("compare", "--no-download");
        Assert.True(code == 1, output + error);
        Assert.Contains("2025-11-20: 상위 30 겹침 28/30", output);
        Assert.Contains("2025-11-21: 상위 30 겹침 24/30", output);
        Assert.Contains("[못 미침]", output);
        Assert.Contains("2025-11-12: 상위 30 겹침 20/30", output);
        Assert.Contains("[실적 시즌, 기준 밖] --filing-lag-days 0 이면", output);
        Assert.Contains("2025-11-19: 견주지 않음 (서버가 그날 피드를 쓰지 않음", output);
        Assert.Contains("못 미침: 실적 시즌 밖의 1일", output);
        Assert.Contains("성적표의 외국 회사: 견준 날 가운데 1일에 있음, 많은 날 1개 (상위 30 안 1개)", output);

        // The short day is at the very top of the report, before the verdict.
        var report = Report;
        var top = report.IndexOf("## 못 미친 날", StringComparison.Ordinal);
        Assert.True(top > 0 && top < report.IndexOf("## 판정", StringComparison.Ordinal));
        Assert.True(report.IndexOf("| 2025-11-21 | 24/30", StringComparison.Ordinal) < report.IndexOf("## 판정", StringComparison.Ordinal));
        Assert.DoesNotContain("| 2025-11-20 | 28/30", report[..report.IndexOf("## 판정", StringComparison.Ordinal)]);
        Assert.Contains("- **못 미침.**", report);
        Assert.Contains("종목코드: 900110", report);
        Assert.Contains("다시 만든 목록에 외국 회사를 넣을지 정해야 합니다", report);

        // Why each side has what the other lacks, and the value differences.
        var day = DayReport(thursday);
        Assert.Contains("| 3 | 900110 | 가상외국회사 | 외국 회사 (다시 만든 목록에 넣지 않음) |", day);
        Assert.Contains($"| 5 | {MfHistoryBuildTests.Code(1)} | 가상은행 | 다시 만든 쪽에서 뺌: 금융 (네이버 업종, 네이버에 없으면 DART 업종코드; 이름의 금융지주) (업종코드 64121 (네이버에 없음)) |", day);
        Assert.Contains("서버 순위 31위", day); // our 29th and 30th fell to 31st and 32nd on the server
        Assert.Contains("| +25.00 |", day);  // market cap: ours / (ours × 0.8) − 1
        Assert.Contains("스피어만 순위 상관", day);

        var short_ = DayReport(friday);
        Assert.Contains("**24/30**", short_);
        Assert.Contains("다시 만든 순위 31위", short_);
        Assert.Contains("서버 순위에 없음", short_);
    }

    [Fact]
    public async Task Compare_FiveDaysOutsideTheSeason_AllAtLeast25_Passes_WithoutRawData()
    {
        // Feeds written directly (no raw/, no derived/): the reasons are unknown, the check still runs.
        MfHistoryBuildTests.PlaceFolder(Store());
        var ranked = Rebuilt(D(2025, 11, 20)).ToList();
        Directory.Delete(Folder, recursive: true);
        var store = Store();
        var days = new[] { D(2025, 12, 1), D(2025, 12, 2), D(2025, 12, 3), D(2025, 12, 4), D(2025, 12, 5) };
        foreach (var day in days)
        {
            var feed = HistoryBuild.MakeFeed(ranked, day, "dart-accounts-1");
            store.WriteAtomic(HistoryBuild.FeedPath(day), JsonSerializer.SerializeToUtf8Bytes(feed, FeedPublisher.JsonOptions));
            WriteScorecard(day, [Renamed(ranked[50], "123450", "서버만의회사"), .. ranked.Skip(4)]); // 26 of 30
        }

        var (code, output, error) = await Run("compare", "--no-download");
        Assert.True(code == 0, output + error);
        Assert.Contains("통과: 실적 시즌 밖의 5일 모두 상위 30 가운데 25개 이상.", output);
        Assert.Contains("2025-12-03: 상위 30 겹침 26/30, 스피어만 1.000", output);
        Assert.Contains("성적표의 외국 회사: 모름", output);
        Assert.Contains("## 못 미친 날 (실적 시즌 밖, 상위 30 겹침 25개 미만)\n\n없음.", Report.ReplaceLineEndings("\n"));
        Assert.Contains("까닭 모름 (raw/·derived/가 없어", DayReport(D(2025, 12, 1)));

        // Four days are not enough for a first check: no verdict, exit 0.
        var four = await Run("compare", "--no-download", "--to", "2025-12-04");
        Assert.Equal(0, four.ExitCode);
        Assert.Contains("아직 판단 못함: 실적 시즌 밖의 견준 날이 4일", four.Output);
    }

    [Fact]
    public async Task Compare_FetchesTheScorecardsWithRclone_LikeSync()
    {
        // The fake remote holds one scorecard; the fake rclone copies it and records its arguments.
        var remote = Path.Combine(_root, "remote");
        Directory.CreateDirectory(remote);
        File.WriteAllText(Path.Combine(remote, "magic-formula-2025-12-01.md"), "# 마법공식 성적표 2025-12-01\n\n- 결과: 아직 장 마감 전이라 피드를 그대로 둠\n");
        var log = Path.Combine(_root, "rclone-args.txt");
        string rclone;
        if (OperatingSystem.IsWindows())
        {
            rclone = Path.Combine(_root, "fake-rclone.cmd");
            File.WriteAllText(rclone, $"""
                @echo off
                echo %* > "{log}"
                copy "{remote}\magic-formula-*.md" %3 > nul
                exit /b 0
                """);
        }
        else
        {
            rclone = Path.Combine(_root, "fake-rclone");
            File.WriteAllText(rclone, $"""
                #!/usr/bin/env bash
                printf '%s\n' "$@" > '{log}'
                cp '{remote}'/magic-formula-*.md "$3"/
                """);
            File.SetUnixFileMode(rclone, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        var (code, output, error) = await RunWith(rclone, $$"""{"mfHistory": {{JsonSerializer.Serialize(Folder)}}, "remote": "gdrive", "folder": "my-folder"}""", "compare");
        var call = File.ReadAllText(log);
        Assert.Contains("copy", call);
        Assert.Contains("gdrive:my-folder/magic-formula", call);
        Assert.Contains("magic-formula-*.md", call);
        Assert.True(File.Exists(Path.Combine(Scorecards, "magic-formula-2025-12-01.md")), output + error);

        // The one scorecard is of a day the server kept its feed: nothing to compare, exit 1.
        Assert.Equal(1, code);
        Assert.Contains("2025-12-01: 견주지 않음 (서버가 그날 피드를 쓰지 않음: 아직 장 마감 전이라", output);

        // Without a remote the command says what is missing.
        var missing = await RunWith(null, $$"""{"mfHistory": {{JsonSerializer.Serialize(Folder)}}}""", "compare");
        Assert.Equal(2, missing.ExitCode);
        Assert.Contains("--no-download", missing.Error);
    }

    [Theory]
    [InlineData(2025, 10, 29, false)] // 29 days after September's end
    [InlineData(2025, 10, 30, true)]
    [InlineData(2025, 11, 19, true)]  // 50 days
    [InlineData(2025, 11, 20, false)]
    [InlineData(2026, 1, 29, false)]
    [InlineData(2026, 1, 30, true)]   // 30 days after December's end
    [InlineData(2026, 3, 31, true)]   // 90 days: the annual reports' deadline
    [InlineData(2026, 4, 1, false)]
    [InlineData(2026, 5, 20, true)]   // 50 days after March's end
    [InlineData(2026, 7, 29, false)]
    public void EarningsSeason_IsThirtyToFiftyDaysAfterAQuarter_AndToNinetyAfterDecember(int y, int m, int d, bool expected) =>
        Assert.Equal(expected, HistoryCompare.InEarningsSeason(D(y, m, d)));

    [Fact]
    public void Spearman_OneForTheSameOrder_MinusOneForTheReverse_NullForTooFew()
    {
        Assert.Equal(1.0, HistoryCompare.Spearman([(1, 10), (2, 20), (3, 30), (4, 40)])!.Value, 9);
        Assert.Equal(-1.0, HistoryCompare.Spearman([(1, 4), (2, 3), (3, 2), (4, 1)])!.Value, 9);
        Assert.Equal(0.8, HistoryCompare.Spearman([(1, 1), (2, 3), (3, 2), (4, 4)])!.Value, 9);
        Assert.Null(HistoryCompare.Spearman([(1, 1), (2, 2)]));
    }

    [Fact]
    public void Scorecard_ReadsTheServersOwnFormat_ByColumnNames()
    {
        MfHistoryBuildTests.PlaceFolder(Store());
        var ranked = Rebuilt(D(2025, 11, 20));
        var result = new ScreenerResult(ScreenerOutcome.Published, "좋은 날", D(2025, 11, 20), DateTimeOffset.Now, 500, 400, 380, null, [], ranked, 300);
        var card = HistoryCompare.ParseScorecard(D(2025, 11, 20), ReportWriter.Render(result));

        Assert.True(card.Published);
        Assert.Equal(ranked.Count, card.Ranking.Count); // the full ranking, not only the top 30
        var first = card.Ranking[0];
        Assert.Equal(ranked[0].Company.Stock.Code, first.Code);
        Assert.Equal<decimal?>(Math.Round(ranked[0].Company.EyPercent, 2, MidpointRounding.AwayFromZero), first.EyPercent);
        Assert.Equal<decimal?>(ranked[0].Company.MarketCapKrw / 100_000_000, first.MarketCapEok);

        var bad = HistoryCompare.ParseScorecard(D(2025, 11, 20), ReportWriter.Render(result with { Outcome = ScreenerOutcome.KeptBadDay }));
        Assert.False(bad.Published);
        Assert.Equal(D(2025, 11, 20), HistoryCompare.ScorecardDay("magic-formula-2025-11-20.md"));
        Assert.Null(HistoryCompare.ScorecardDay("magic-formula-2025-11-20.md.tmp.12"));
    }
}
