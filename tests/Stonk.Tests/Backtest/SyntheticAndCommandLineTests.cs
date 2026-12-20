using System.Text.Json;
using Stonk.Backtest;
using Stonk.Backtest.Cli;
using Stonk.Backtest.Reporting;
using Stonk.Backtest.Synthetic;
using Stonk.Core.MarketData;
using static Stonk.Tests.Backtest.BacktestTestKit;

namespace Stonk.Tests.Backtest;

public sealed class SyntheticAndCommandLineTests : IDisposable
{
    private readonly string _root;
    private readonly string _data;
    private readonly string _out;

    public SyntheticAndCommandLineTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"stonk-backtest-cli-tests-{Guid.NewGuid():N}");
        _data = Path.Combine(_root, "data");
        _out = Path.Combine(_root, "out");
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private static SyntheticDataSettings SyntheticSettings(int seed = 7, int days = 3) => new()
    {
        Seed = seed,
        Symbols = [A, B],
        From = new DateOnly(2026, 12, 18), // a Friday, so the weekend is skipped
        Days = days
    };

    private static async Task<(int ExitCode, string Output, string Error)> Cli(params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var exitCode = await BacktestCommandLine.RunAsync(args, output, error, cancellationToken: TestContext.Current.CancellationToken);
        return (exitCode, output.ToString(), error.ToString());
    }

    private Task<(int ExitCode, string Output, string Error)> GenerateAsync() => Cli(
        "generate-synthetic", "--out", _data, "--symbols", $"{A},{B}", "--from", "2026-12-18", "--days", "3", "--seed", "7");

    [Fact]
    public void Generator_IsDeterministicForASeed_AndDiffersBetweenSeeds()
    {
        var first = SyntheticBarGenerator.Generate(SyntheticSettings());
        var second = SyntheticBarGenerator.Generate(SyntheticSettings());
        var other = SyntheticBarGenerator.Generate(SyntheticSettings(seed: 8));

        Assert.Equal(first.Count, second.Count);
        for (var i = 0; i < first.Count; i++)
        {
            Assert.Equal(first[i].Date, second[i].Date);
            Assert.Equal(first[i].Symbol, second[i].Symbol);
            Assert.Equal(first[i].Bars, second[i].Bars);
        }

        Assert.NotEqual(first[0].Bars, other[0].Bars);
    }

    [Fact]
    public void Generator_SkipsWeekends_StaysOnTheTickGrid_AndProducesValidFiles()
    {
        var files = SyntheticBarGenerator.Generate(SyntheticSettings());

        // Friday 12-18, then Monday 12-21 and Tuesday 12-22, for two symbols.
        Assert.Equal(
            [new DateOnly(2026, 12, 18), new DateOnly(2026, 12, 21), new DateOnly(2026, 12, 22)],
            files.Select(f => f.Date).Distinct());
        Assert.Equal(6, files.Count);

        foreach (var (date, symbol, bars) in files)
        {
            Assert.InRange(bars.Count, 300, 381);
            Assert.True(bars[0].Time >= new TimeOnly(9, 0));
            Assert.Equal(new TimeOnly(15, 30), bars[^1].Time);
            Assert.All(bars, b =>
            {
                Assert.True(KrxTickSize.IsAligned(b.Open) && KrxTickSize.IsAligned(b.High)
                            && KrxTickSize.IsAligned(b.Low) && KrxTickSize.IsAligned(b.Close));
                Assert.True(b.Volume > 0);
            });

            // The format accepts what the generator makes.
            var text = MinuteBarFile.Format(symbol, date, MinuteBarFile.SourceSynthetic, bars);
            Assert.Equal(bars, MinuteBarFile.Parse(text).Bars);
        }
    }

    [Fact]
    public void Generator_AddingASymbol_DoesNotChangeTheOthers()
    {
        var two = SyntheticBarGenerator.Generate(SyntheticSettings());
        var three = SyntheticBarGenerator.Generate(SyntheticSettings() with { Symbols = [A, B, C] });

        Assert.Equal(
            two.Where(f => f.Symbol == A).SelectMany(f => f.Bars),
            three.Where(f => f.Symbol == A).SelectMany(f => f.Bars));
    }

    [Fact]
    public async Task GenerateSynthetic_WritesFilesStampedSynthetic_AndWarns()
    {
        var (exitCode, output, _) = await GenerateAsync();

        Assert.Equal(BacktestCommandLine.ExitOk, exitCode);
        Assert.Contains(ReportWriter.SyntheticWarning, output, StringComparison.Ordinal);
        var store = new MinuteBarStore(_data);
        Assert.Equal(3, store.ListDates().Count);
        Assert.Equal(MinuteBarFile.SourceSynthetic, store.TryRead(new DateOnly(2026, 12, 18), A)!.Source);
    }

    [Fact]
    public async Task GenerateSynthetic_RefusesToOverwriteBarsThatAreNotSynthetic()
    {
        var store = new MinuteBarStore(_data);
        var date = new DateOnly(2026, 12, 18);
        store.Write(date, A, "kis-minute-api", [Flat(A, date, "09:00", 70_000)]);

        var (exitCode, _, error) = await GenerateAsync();

        Assert.Equal(BacktestCommandLine.ExitFailed, exitCode);
        Assert.Contains("덮어쓰지 않습니다", error, StringComparison.Ordinal);
        Assert.Equal("kis-minute-api", store.TryRead(date, A)!.Source);
        Assert.False(store.Exists(date, B)); // nothing was written at all
    }

    [Fact]
    public async Task Run_EngineCompare_RunsTheFastEngine_AndWritesTheComparisonAndTheHoldingReports()
    {
        await GenerateAsync();

        // Daily bars: 21 made-up days rising to each symbol's first synthetic open (so momentum is newly true on the
        // first synthetic day and its open is no gap), then the synthetic days' own bars.
        var dailyFolder = Path.Combine(_root, "daily");
        var store = new DailyBarStore(dailyFolder, DailyBarFile.SourceDataGoKr);
        var minutes = new MinuteBarStore(_data);
        var synthetic = new[] { new DateOnly(2026, 12, 18), new DateOnly(2026, 12, 21), new DateOnly(2026, 12, 22) };
        var firstOpen = new[] { A, B }.ToDictionary(s => s, s => minutes.TryRead(synthetic[0], s)!.Bars[0].Open);
        var day = new DateOnly(2026, 11, 20);
        for (var i = 0; i < 21; i++, day = day.AddDays(1))
        {
            var d = day;
            var factor = 0.8m + i * 0.01m;
            store.Write(d, new[] { A, B }.Select(s =>
            {
                var close = Math.Round(firstOpen[s] * factor);
                return new Stonk.Core.Models.DailyBar(s, d, close, close, close, close, 1_000);
            }));
        }

        foreach (var date in synthetic)
        {
            var bars = new[] { A, B }.Select(s => minutes.TryRead(date, s)!.Bars).ToList();
            store.Write(date, bars.Select(b => new Stonk.Core.Models.DailyBar(
                b[0].Symbol, date, b[0].Open, b.Max(x => x.High), b.Min(x => x.Low), b[^1].Close, b.Sum(x => x.Volume))));
        }

        var recipe = Path.Combine(_root, "recipe.json");
        File.WriteAllText(recipe, """
            {
              "kind": "stonk-recipe", "formatVersion": 3, "id": "cli-compare",
              "createdAt": "2026-11-01T18:00:00+09:00", "validFrom": "2026-11-01", "validTo": "2026-12-31",
              "rule": {
                "type": "blocks",
                "holding": { "kind": "days", "numbers": { "maxHoldDays": 1, "decisionMinute": 30, "targetPositions": 2 } },
                "entry": [ { "block": "momentum", "numbers": { "lookbackDays": 20, "minReturnPercent": 0 } } ]
              }
            }
            """);

        var (exitCode, output, error) = await Cli(
            "run", "--data", _data, "--out", _out, "--recipe", recipe, "--cash", "10000000", "--daily", dailyFolder, "--engine", "compare");

        Assert.True(exitCode == BacktestCommandLine.ExitOk, error + output);
        var compare = File.ReadAllText(Path.Combine(_out, BacktestCommandLine.FastCompareFile));
        Assert.True(compare.Contains("신호(날, 종목, 매수·매도, 사유): 같음", StringComparison.Ordinal), compare + File.ReadAllText(Path.Combine(_out, "signals.csv")) + File.ReadAllText(Path.Combine(_out, "fast", "signals.csv")));
        Assert.Contains("보유 기간과 목표", output, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(_out, "fast", ReportWriter.SummaryJsonFile)));
        Assert.True(File.Exists(Path.Combine(_out, ReportWriter.HoldingsFile)));

        using var fast = JsonDocument.Parse(File.ReadAllText(Path.Combine(_out, "fast", ReportWriter.SummaryJsonFile)));
        Assert.Equal("daily", fast.RootElement.GetProperty("engine").GetString());
        using var minute = JsonDocument.Parse(File.ReadAllText(Path.Combine(_out, ReportWriter.SummaryJsonFile)));
        Assert.Equal("minute", minute.RootElement.GetProperty("engine").GetString());
        Assert.True(minute.RootElement.GetProperty("summary").GetProperty("fillCount").GetInt32() > 0, compare + output);
    }

    [Fact]
    public async Task Run_DoNothingOnSyntheticData_ReportsZero_AndSaysTheDataIsFake()
    {
        await GenerateAsync();

        var (exitCode, output, error) = await Cli(
            "run", "--data", _data, "--out", _out, "--strategy", "framework-check-do-nothing", "--cash", "10000000");

        Assert.Equal(string.Empty, error);
        Assert.Equal(BacktestCommandLine.ExitOk, exitCode);
        Assert.StartsWith(ReportWriter.SyntheticWarning, output, StringComparison.Ordinal);
        Assert.Contains(ReportWriter.FrameworkCheckWarning, output, StringComparison.Ordinal);
        Assert.Contains("순손익: 0원 (누적 0.00%)", output, StringComparison.Ordinal);

        using var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(_out, ReportWriter.SummaryJsonFile)));
        Assert.True(json.RootElement.GetProperty("syntheticData").GetBoolean());
        Assert.Equal(["synthetic"], json.RootElement.GetProperty("dataSources").EnumerateArray().Select(e => e.GetString()));
        var summary = json.RootElement.GetProperty("summary");
        Assert.Equal(3, summary.GetProperty("tradingDays").GetInt32());
        Assert.Equal(0m, summary.GetProperty("netPnL").GetDecimal());
        Assert.Equal(0m, summary.GetProperty("totalCost").GetDecimal());
        Assert.Equal(0, summary.GetProperty("fillCount").GetInt32());
    }

    [Fact]
    public async Task Run_OpenToCloseOnSyntheticData_TradesEveryDay_KeepsCashAboveZero_AndIsRepeatable()
    {
        await GenerateAsync();
        string[] args =
        [
            "run", "--data", _data, "--out", _out, "--strategy", "framework-check-open-to-close",
            "--cash", "10000000", "--param", "budget=900000", "--symbols", $"{A},{B}"
        ];

        var first = await Cli(args);
        var firstJson = File.ReadAllText(Path.Combine(_out, ReportWriter.SummaryJsonFile));
        var firstFills = File.ReadAllText(Path.Combine(_out, ReportWriter.FillsFile));
        var second = await Cli(args);

        Assert.Equal(BacktestCommandLine.ExitOk, first.ExitCode);
        Assert.Equal(first.Output, second.Output);
        Assert.Equal(firstJson, File.ReadAllText(Path.Combine(_out, ReportWriter.SummaryJsonFile)));
        Assert.Equal(firstFills, File.ReadAllText(Path.Combine(_out, ReportWriter.FillsFile)));

        using var json = JsonDocument.Parse(firstJson);
        var summary = json.RootElement.GetProperty("summary");

        // Two symbols, three days, one buy and one sell each: 12 fills, and nothing left at the end.
        Assert.Equal(12, summary.GetProperty("fillCount").GetInt32());
        Assert.Equal(6, summary.GetProperty("closedTradeCount").GetInt32());
        Assert.True(summary.GetProperty("minimumCash").GetDecimal() >= 0m);
        Assert.True(summary.GetProperty("totalCost").GetDecimal() > 0m);

        // Net result = price moves - costs, to the won.
        Assert.Equal(
            summary.GetProperty("netPnL").GetDecimal() + summary.GetProperty("totalCost").GetDecimal(),
            summary.GetProperty("pnLBeforeCosts").GetDecimal());
        var daily = File.ReadAllLines(Path.Combine(_out, ReportWriter.DailyFile));
        Assert.Equal(4, daily.Length);
    }

    [Fact]
    public async Task Run_TakesTheWorkersRiskSettingsFile()
    {
        await GenerateAsync();
        var riskFile = Path.Combine(_root, "appsettings.json");
        File.WriteAllText(riskFile, """
            {
              "Risk": {
                "TradingEnabled": false,
                "MaxSingleOrderAmount": 1000000,
                "MaxDailyLoss": 100000,
                "DuplicateOrderCooldown": "00:00:10",
                "MarketSession": {
                  "TimeZoneId": "Asia/Seoul",
                  "MarketOpenTime": "09:00:00",
                  "NewEntryCutoffTime": "15:10:00",
                  "MarketCloseTime": "15:30:00",
                  "AllowWeekends": false
                }
              }
            }
            """);

        var (exitCode, output, _) = await Cli(
            "run", "--data", _data, "--out", _out, "--strategy", "framework-check-open-to-close",
            "--cash", "10000000", "--param", "budget=900000", "--risk-settings", riskFile);

        // The kill switch in the file is on: every order is refused, as it would be live.
        Assert.Equal(BacktestCommandLine.ExitOk, exitCode);
        Assert.Contains("체결 0건", output, StringComparison.Ordinal);
        Assert.Contains("킬 스위치 켜짐(모든 주문 차단)", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Run_ReadsTheRepositorysOwnAppSettings_AsRiskSettings()
    {
        await GenerateAsync();
        var appSettings = Path.Combine(FindRepositoryRoot(), "src", "Stonk.Worker", "appsettings.json");

        var (exitCode, output, error) = await Cli(
            "run", "--data", _data, "--out", _out, "--strategy", "framework-check-do-nothing",
            "--cash", "10000000", "--risk-settings", appSettings);

        Assert.Equal(string.Empty, error);
        Assert.Equal(BacktestCommandLine.ExitOk, exitCode);
        Assert.Contains("1회 주문 한도 1,000,000원, 일일 손실 한도 100,000원, 매수 마감 15:10", output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("run")]
    [InlineData("run", "--data", "x", "--out", "y", "--strategy", "framework-check-do-nothing")]
    [InlineData("run", "--data", "x", "--out", "y", "--strategy", "no-such-rule", "--cash", "1000")]
    [InlineData("run", "--data", "x", "--out", "y", "--strategy", "framework-check-do-nothing", "--cash", "abc")]
    [InlineData("run", "--data", "x", "--out", "y", "--strategy", "framework-check-do-nothing", "--cash", "1000", "--typo", "1")]
    [InlineData("run", "--data", "x", "--out", "y", "--strategy", "framework-check-do-nothing", "--cash", "1000", "--flatten-at", "25:99")]
    [InlineData("run", "--data", "x", "--out", "y", "--strategy", "framework-check-do-nothing", "--cash", "1000", "--proceeds", "whenever")]
    [InlineData("run", "--data", "x", "--out", "y", "--strategy", "framework-check-do-nothing", "--cash", "1000", "--symbols", "12")]
    [InlineData("run", "--data", "x", "--out", "y", "--strategy", "framework-check-do-nothing", "--cash", "1000", "--top-n", "0")]
    [InlineData("run", "--data", "x", "--out", "y", "--strategy", "framework-check-do-nothing", "--cash", "0")]
    [InlineData("run", "--data", "x", "--out", "y", "--strategy", "framework-check-do-nothing", "--cash", "1000", "--spread-ticks", "-1")]
    [InlineData("run", "--data", "x", "--out", "y", "--strategy", "framework-check-do-nothing", "--cash", "1000", "--engine", "hourly")]
    [InlineData("run", "--data", "x", "--out", "y", "--strategy", "framework-check-do-nothing", "--cash", "1000", "--engine", "daily")]
    [InlineData("run", "--data", "x", "--out", "y", "--strategy", "framework-check-do-nothing", "--cash", "1000", "--fast-extra-ticks", "2")]
    [InlineData("run", "--data")]
    [InlineData("run", "stray")]
    [InlineData("generate-synthetic", "--out", "x")]
    [InlineData("generate-synthetic", "--out", "x", "--symbols", "bad", "--from", "2026-12-18", "--days", "1", "--seed", "1")]
    [InlineData("no-such-command")]
    [InlineData("strategies", "--extra", "1")]
    public async Task BadUsage_ExitsWithCodeTwo_AndWritesNothingToStandardOutput(params string[] args)
    {
        var (exitCode, output, error) = await Cli(args);

        Assert.Equal(BacktestCommandLine.ExitUsage, exitCode);
        Assert.Equal(string.Empty, output);
        Assert.Contains("사용법 오류", error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Run_OpenToCloseWithoutItsBudget_IsAUsageError()
    {
        await GenerateAsync();

        var (exitCode, _, error) = await Cli(
            "run", "--data", _data, "--out", _out, "--strategy", "framework-check-open-to-close", "--cash", "10000000");

        Assert.Equal(BacktestCommandLine.ExitUsage, exitCode);
        Assert.Contains("budget", error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Run_OnABrokenDataFile_FailsWithTheFileAndLine()
    {
        await GenerateAsync();
        var path = new MinuteBarStore(_data).GetPath(new DateOnly(2026, 12, 18), A);
        File.AppendAllText(path, "this,is,not,a,bar,row\n");

        var (exitCode, _, error) = await Cli(
            "run", "--data", _data, "--out", _out, "--strategy", "framework-check-do-nothing", "--cash", "10000000");

        Assert.Equal(BacktestCommandLine.ExitFailed, exitCode);
        Assert.Contains("005930.csv", error, StringComparison.Ordinal);
        Assert.Contains("line", error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Run_OnAnEmptyDataFolder_ReportsNoDays()
    {
        Directory.CreateDirectory(_data);

        var (exitCode, output, _) = await Cli(
            "run", "--data", _data, "--out", _out, "--strategy", "framework-check-do-nothing", "--cash", "10000000");

        Assert.Equal(BacktestCommandLine.ExitOk, exitCode);
        Assert.Contains("기간 안에 시세가 있는 날이 없습니다", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HelpAndStrategies_ExplainThatBaselinesAreNotTradingRules()
    {
        var help = await Cli("--help");
        var strategies = await Cli("strategies");
        var noArguments = await Cli();

        Assert.Equal(BacktestCommandLine.ExitOk, help.ExitCode);
        Assert.Contains("증권사 API에 접속하지 않습니다", help.Output, StringComparison.Ordinal);
        Assert.Contains("가짜 시세로 나온 수익률은 아무 뜻이 없습니다", help.Output, StringComparison.Ordinal);
        Assert.Equal(BacktestCommandLine.ExitOk, strategies.ExitCode);
        Assert.Contains("framework-check-do-nothing", strategies.Output, StringComparison.Ordinal);
        Assert.Contains("framework-check-open-to-close", strategies.Output, StringComparison.Ordinal);
        Assert.Equal(2, strategies.Output.Split("매매 규칙 아님").Length - 1);
        Assert.Equal(BacktestCommandLine.ExitUsage, noArguments.ExitCode);
    }

    [Fact]
    public void DefaultRegistry_HoldsOnlyFrameworkChecks()
    {
        var registry = StrategyRegistry.CreateDefault();

        Assert.Equal(2, registry.All.Count);
        Assert.All(registry.All, r =>
        {
            Assert.True(r.IsFrameworkCheck);
            Assert.StartsWith("framework-check-", r.Name, StringComparison.Ordinal);
        });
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
