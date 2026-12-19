using System.Text;
using Stonk.Backtest.Cli;
using Stonk.Backtest.Cli.MfHistory;
using Stonk.Tests.TestDoubles;

namespace Stonk.Tests.MarketData;

/// <summary>
/// <c>stonk-research mf-history</c>, step 1 (docs/magic-formula-history.md, 9): the folder from the config,
/// the API keys (environment variable, key file), keeping the keys out of every output and file, today's
/// call budget, atomic writes, and <c>status</c>. The keys are made up; nothing here touches a network.
/// </summary>
public sealed class MfHistoryToolTests : IDisposable
{
    // Made up, shaped like the real ones (DART: 40 characters). Not anyone's key.
    private const string FakeDartKey = "ffffffffffffffffffffffffffff0000test0001";
    private const string FakeDataGoKey = "FAKE+datago/key00000000000000000TEST02==";

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"stonk-mf-history-{Guid.NewGuid():N}");
    private readonly Dictionary<string, string> _variables = new(StringComparer.Ordinal);
    private readonly FakeTimeProvider _time = FakeTimeProvider.FromKst(2026, 12, 19, 23, 30);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public MfHistoryToolTests()
    {
        Directory.CreateDirectory(KeyDirectory);
    }

    public void Dispose()
    {
        Directory.Delete(_root, recursive: true);
    }

    /// <summary>Where config.json and the key files live in these tests (the real one is never read).</summary>
    private string KeyDirectory => Path.Combine(_root, "config");

    private string ConfigPath => Path.Combine(KeyDirectory, "config.json");

    private string Folder => Path.Combine(_root, "mf-history");

    private ResearchEnvironment Environment() => new()
    {
        DefaultConfigPath = ConfigPath,
        Time = _time,
        CurrentVersion = "1.0.0",
        UpdateCheckDisabledByEnvironment = true,
        GetEnvironmentVariable = name => _variables.GetValueOrDefault(name)
    };

    private void WriteConfig(string json) => File.WriteAllText(ConfigPath, json);

    private void WriteConfigWithFolder(string extra = "") =>
        WriteConfig($$"""{"mfHistory": {{System.Text.Json.JsonSerializer.Serialize(Folder)}}{{extra}}}""");

    private void WriteKeyFile(string name, string content, UnixFileMode mode = UnixFileMode.UserRead | UnixFileMode.UserWrite)
    {
        var path = Path.Combine(KeyDirectory, name);
        File.WriteAllText(path, content);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, mode);
        }
    }

    private async Task<(int ExitCode, string Output, string Error)> Tool(params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var code = await ResearchCommandLine.RunAsync(args, output, error, Environment(), Ct);
        return (code, output.ToString(), error.ToString());
    }

    private MfHistoryStore Store(params string?[] keys) => new(Folder, new SecretRedactor(keys));

    [Fact]
    public async Task Status_OnAnEmptyFolder_ShowsTheFolder_TheKeysSources_AndTodaysFullShare()
    {
        WriteConfigWithFolder();
        Directory.CreateDirectory(Folder);
        _variables[ApiKeys.DartVariable] = FakeDartKey;
        WriteKeyFile(ApiKeys.DataGoFileName, FakeDataGoKey + "\n");

        var (code, output, error) = await Tool("mf-history", "status");

        Assert.True(code == 0, output + error);
        Assert.Contains($"mf-history 폴더: {Path.GetFullPath(Folder)}", output, StringComparison.Ordinal);
        Assert.Contains("raw/ 0개, state/ 0개, derived/ 0개, feeds/ 0개, reports/ 0개", output, StringComparison.Ordinal);
        Assert.Contains("DART: 있음 (환경 변수 STONK_DART_API_KEY)", output, StringComparison.Ordinal);
        Assert.Contains("data.go.kr: 있음 (키 파일", output, StringComparison.Ordinal);
        Assert.Contains("오늘(2026-12-19, 한국 날짜)의 호출 몫:", output, StringComparison.Ordinal);
        Assert.Contains("DART: 0 / 18,000건 씀, 18,000건 남음", output, StringComparison.Ordinal);
        Assert.Contains("data.go.kr: 0 / 8,000건 씀, 8,000건 남음", output, StringComparison.Ordinal);
        Assert.Empty(Directory.GetFileSystemEntries(Folder)); // status only reads
    }

    [Fact]
    public async Task Status_WhenTheFolderIsNotThereYet_SaysSo_AndCreatesNothing()
    {
        WriteConfigWithFolder();

        var (code, output, error) = await Tool("mf-history", "status");

        Assert.True(code == 0, output + error);
        Assert.Contains("아직 없습니다", output, StringComparison.Ordinal);
        Assert.Contains("DART: 없음. 환경 변수 STONK_DART_API_KEY", output, StringComparison.Ordinal);
        Assert.False(Directory.Exists(Folder));
    }

    [Fact]
    public async Task Status_ShowsWhatWasUsedToday_TheConfiguredShare_AndANewKoreanDayStartsAtZero()
    {
        WriteConfigWithFolder(""", "mfHistoryDartDailyCalls": 100, "mfHistoryDataGoDailyCalls": 5""");
        var store = Store();
        var budget = DailyBudget.Load(store, _time, 100, 5);
        Assert.True(budget.Take(MfApi.Dart));
        Assert.True(budget.Take(MfApi.Dart));
        budget.MarkStoppedByProvider(MfApi.DataGo);

        var (_, output, _) = await Tool("mf-history", "status");
        Assert.Contains("DART: 2 / 100건 씀, 98건 남음", output, StringComparison.Ordinal);
        Assert.Contains("data.go.kr: 0 / 5건 씀, 0건 남음 (오늘은 한도로 거절되어 그만둠)", output, StringComparison.Ordinal);
        Assert.Contains("state/ 1개", output, StringComparison.Ordinal);

        _time.SetKst(2026, 12, 20, 0, 0); // midnight in Korea: a new day
        (_, output, _) = await Tool("mf-history", "status");
        Assert.Contains("오늘(2026-12-20, 한국 날짜)", output, StringComparison.Ordinal);
        Assert.Contains("DART: 0 / 100건 씀, 100건 남음", output, StringComparison.Ordinal);
        Assert.Contains("data.go.kr: 0 / 5건 씀, 5건 남음", output, StringComparison.Ordinal);
    }

    [Fact]
    public void Budget_StopsAtTheShare_AndCountsBeforeTheCall_AcrossRuns()
    {
        var store = Store();
        var budget = DailyBudget.Load(store, _time, 3, 0);
        Assert.True(budget.Take(MfApi.Dart));
        Assert.True(budget.Take(MfApi.Dart));

        var again = DailyBudget.Load(store, _time, 3, 0); // the next run reads what the last one wrote
        Assert.Equal(2, again.Used(MfApi.Dart));
        Assert.True(again.Take(MfApi.Dart));
        Assert.False(again.Take(MfApi.Dart));
        Assert.Equal(3, again.Used(MfApi.Dart));
        Assert.False(again.Take(MfApi.DataGo)); // a share of 0 takes nothing
    }

    [Fact]
    public async Task Budget_ThatCannotBeRead_IsAnError_NotSilentlyZero()
    {
        WriteConfigWithFolder();
        Directory.CreateDirectory(Path.Combine(Folder, "state"));
        File.WriteAllText(Path.Combine(Folder, "state", DailyBudget.FileName), "{ not json");

        var (code, _, error) = await Tool("mf-history", "status");

        Assert.Equal(1, code);
        Assert.Contains("budget.json", error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Status_NeedsTheFolder_FromTheConfigOrDir_NothingIsBuiltIn()
    {
        var (code, _, error) = await Tool("mf-history", "status");
        Assert.Equal(2, code);
        Assert.Contains("mfHistory", error, StringComparison.Ordinal);

        (code, var output, error) = await Tool("mf-history", "status", "--dir", Folder);
        Assert.True(code == 0, output + error);
        Assert.Contains(Path.GetFullPath(Folder), output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UnbuiltAndUnknownCommands_AreUsageErrors()
    {
        Assert.Equal(2, (await Tool("mf-history")).ExitCode);
        Assert.Equal(2, (await Tool("mf-history", "nope")).ExitCode);
        var (code, _, error) = await Tool("mf-history", "bars-coverage"); // exists since step 12; here there is no folder
        Assert.Equal(2, code);
        Assert.Contains("mf-history 폴더가 필요합니다", error, StringComparison.Ordinal);
    }

    [Fact]
    public void Keys_EnvironmentVariableWins_ThenTheKeyFile_TrimmedToOneLine()
    {
        WriteKeyFile(ApiKeys.DartFileName, "﻿  " + FakeDartKey + "\r\n");
        var fromFile = ApiKeys.Read(MfApi.Dart, KeyDirectory, _ => null);
        Assert.Equal(KeySource.KeyFile, fromFile.Source);
        Assert.Equal(FakeDartKey, fromFile.Value);

        var fromVariable = ApiKeys.Read(MfApi.Dart, KeyDirectory, n => n == ApiKeys.DartVariable ? "envkey123" : null);
        Assert.Equal(KeySource.EnvironmentVariable, fromVariable.Source);
        Assert.Equal("envkey123", fromVariable.Value);

        Assert.Equal(KeySource.None, ApiKeys.Read(MfApi.DataGo, KeyDirectory, _ => null).Source);
        Assert.DoesNotContain(FakeDartKey, fromFile.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Keys_ThatAreNotOneLine_AreRefused_WithoutQuotingThem()
    {
        WriteKeyFile(ApiKeys.DartFileName, FakeDartKey + "\n" + FakeDataGoKey + "\n");
        var key = ApiKeys.Read(MfApi.Dart, KeyDirectory, _ => null);
        Assert.False(key.IsUsable);
        Assert.NotNull(key.Problem);
        Assert.DoesNotContain(FakeDartKey, key.Problem, StringComparison.Ordinal);
        Assert.DoesNotContain(FakeDataGoKey, key.Problem, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Keys_OnLinux_AKeyFileOthersCanRead_IsRefused_AndStatusFails()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Unix file modes only");
        WriteConfigWithFolder();
        WriteKeyFile(ApiKeys.DartFileName, FakeDartKey, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);

        var (code, output, error) = await Tool("mf-history", "status");

        Assert.Equal(1, code);
        Assert.Contains("chmod 600", output, StringComparison.Ordinal);
        Assert.DoesNotContain(FakeDartKey, output + error, StringComparison.Ordinal);
    }

    [Fact]
    public void Redactor_MasksTheKeys_AndAnyDartKeyInAUrl()
    {
        var redactor = new SecretRedactor([FakeDartKey, FakeDataGoKey, null]);
        var text = redactor.Redact(
            $"GET https://opendart.fss.or.kr/api/list.json?crtfc_key=someotherkey&corp_code=00126380 failed; AUTH_KEY: {FakeDataGoKey}; {FakeDartKey}");
        Assert.DoesNotContain(FakeDartKey, text, StringComparison.Ordinal);
        Assert.DoesNotContain(FakeDataGoKey, text, StringComparison.Ordinal);
        Assert.DoesNotContain("someotherkey", text, StringComparison.Ordinal);
        Assert.Contains("crtfc_key=" + SecretRedactor.Mask + "&corp_code=00126380", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Redactor_MasksADataGoKey_URLEncodedOrNot_AndAnyServiceKeyInAUrl()
    {
        var redactor = new SecretRedactor([FakeDataGoKey]);
        var encoded = Uri.EscapeDataString(FakeDataGoKey);
        Assert.NotEqual(FakeDataGoKey, encoded); // the made-up key has +, / and = like a real decoded key

        var text = redactor.Redact(
            $"GET https://apis.data.go.kr/x/y?numOfRows=1&serviceKey=someotherkey&basDt=20250102 failed; {encoded}; {FakeDataGoKey}");
        Assert.DoesNotContain(FakeDataGoKey, text, StringComparison.Ordinal);
        Assert.DoesNotContain(encoded, text, StringComparison.Ordinal);
        Assert.DoesNotContain("someotherkey", text, StringComparison.Ordinal);
        Assert.Contains("serviceKey=" + SecretRedactor.Mask + "&basDt=20250102", text, StringComparison.Ordinal);
        Assert.True(redactor.Contains(System.Text.Encoding.UTF8.GetBytes("x" + encoded)));
    }

    [Fact]
    public void Redactor_CatchesAKeyWrittenInPieces()
    {
        var sink = new StringWriter();
        using (var writer = new RedactingTextWriter(sink, new SecretRedactor([FakeDartKey])))
        {
            writer.Write("key=" + FakeDartKey[..10]);
            writer.Write(FakeDartKey[10..].ToCharArray());
            writer.WriteLine(" end");
            writer.Write("tail " + FakeDartKey);
        }

        Assert.DoesNotContain(FakeDartKey, sink.ToString(), StringComparison.Ordinal);
        Assert.Equal(2, sink.ToString().Split(SecretRedactor.Mask).Length - 1);
    }

    [Fact]
    public void AtomicWrite_LeavesOnlyTheWholeFile_AndRefusesContentThatHoldsAKey()
    {
        var store = Store(FakeDartKey, FakeDataGoKey);
        store.WriteAtomic(Path.Combine("raw", "datago", "a.json"), "first"u8);
        store.WriteAtomic(Path.Combine("raw", "datago", "a.json"), "second"u8);
        Assert.Equal("second", File.ReadAllText(Path.Combine(Folder, "raw", "datago", "a.json")));
        Assert.Single(Directory.GetFiles(Path.Combine(Folder, "raw", "datago")));

        var leak = Encoding.UTF8.GetBytes($"{{\"echo\":\"{FakeDataGoKey}\"}}");
        var ex = Assert.Throws<InvalidOperationException>(() => store.WriteAtomic(Path.Combine("raw", "datago", "b.json"), leak));
        Assert.DoesNotContain(FakeDataGoKey, ex.Message, StringComparison.Ordinal);
        Assert.Single(Directory.GetFiles(Path.Combine(Folder, "raw", "datago"))); // nothing written, no temporary left

        Assert.Throws<InvalidOperationException>(() => store.WriteAtomic(Path.Combine("..", "outside.json"), "x"u8));
    }

    /// <summary>
    /// The test section 6 asks for: with made-up keys, run every command there is (and the ways a key could
    /// slip in by mistake: pasted on the command line, a broken key file, an error message), then look for
    /// the keys in standard output and error and in every file under the mf-history folder.
    /// </summary>
    [Fact]
    public async Task MadeUpKeys_NeverAppear_InAnyOutputOrFile()
    {
        WriteConfigWithFolder(""", "mfHistoryDartDailyCalls": 10""");
        _variables[ApiKeys.DartVariable] = FakeDartKey;
        WriteKeyFile(ApiKeys.DataGoFileName, FakeDataGoKey);

        // Something in the folder, written the way later steps will write.
        var store = Store(FakeDartKey, FakeDataGoKey);
        var budget = DailyBudget.Load(store, _time, 10, 10);
        budget.Take(MfApi.Dart);
        budget.Take(MfApi.DataGo);
        budget.MarkStoppedByProvider(MfApi.DataGo);
        store.WriteAtomic(Path.Combine("raw", "dart", "company", "00126380.json"), "{\"status\":\"000\"}"u8);
        Assert.Throws<InvalidOperationException>(() =>
            store.WriteAtomic(Path.Combine("raw", "dart", "x.json"), Encoding.UTF8.GetBytes(FakeDartKey)));

        var runs = new List<(int, string, string)>
        {
            await Tool("mf-history", "status"),
            await Tool("mf-history", "status", "--dir", Folder),
            await Tool("mf-history", "status", FakeDartKey), // a key pasted as an argument
            await Tool("mf-history", "status", "--dart-key", FakeDartKey),
            await Tool("mf-history", "status", "--dir", FakeDataGoKey + "/crtfc_key=" + FakeDartKey),
            await Tool("mf-history", FakeDataGoKey),
            await Tool("mf-history", "fetch"),
            await Tool("mf-history")
        };

        // A broken budget file: the error message passes through the same net.
        File.WriteAllText(Path.Combine(Folder, "state", DailyBudget.FileName), "{ \"day\": \"" + FakeDartKey);
        runs.Add(await Tool("mf-history", "status"));
        File.Delete(Path.Combine(Folder, "state", DailyBudget.FileName));

        // A key file that is not one line.
        WriteKeyFile(ApiKeys.DataGoFileName, FakeDataGoKey + " " + FakeDartKey);
        _variables.Clear();
        runs.Add(await Tool("mf-history", "status"));

        foreach (var (_, output, error) in runs)
        {
            Assert.DoesNotContain(FakeDartKey, output + error, StringComparison.Ordinal);
            Assert.DoesNotContain(FakeDataGoKey, output + error, StringComparison.Ordinal);
        }

        Assert.Contains(runs, r => r.Item2.Contains("DART: 1 / 10건 씀", StringComparison.Ordinal));
        foreach (var file in Directory.EnumerateFiles(Folder, "*", SearchOption.AllDirectories))
        {
            var text = await File.ReadAllTextAsync(file, Ct);
            Assert.DoesNotContain(FakeDartKey, text, StringComparison.Ordinal);
            Assert.DoesNotContain(FakeDataGoKey, text, StringComparison.Ordinal);
        }

        Assert.DoesNotContain(FakeDartKey, await File.ReadAllTextAsync(ConfigPath, Ct), StringComparison.Ordinal);
    }
}
