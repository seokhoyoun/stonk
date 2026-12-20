using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Stonk.Core.Interfaces;
using Stonk.Core.Models;
using Stonk.Core.Trading;
using Stonk.Tests.Backtest;
using Stonk.Tests.TestDoubles;
using Stonk.Worker;
using Stonk.Worker.Journal;
using Stonk.Worker.Recipes;
using Stonk.Worker.Status;
using Stonk.Worker.Virtual;

namespace Stonk.Tests.Status;

/// <summary>
/// The dashboard's status snapshot (docs/dashboard.md): it holds no secret, only the
/// fixed fields, it is encrypted so that the page's own code (run under node) opens it,
/// and writing it never gets in the trading loop's way.
/// </summary>
public sealed class StatusSnapshotTests : IDisposable
{
    // Made-up values. Each is unique enough that finding it in the snapshot can only mean it leaked.
    private const string ClientId = "cid-unit-test-7Q2mX9";
    private const string ClientSecret = "csec-unit-test-K4vP8n";
    private const string AccountSeq = "7314159";
    private const string Passphrase = "unit-test passphrase, never a real one 31337";
    private const string BrokerUrl = "https://broker-host-unit-test.invalid";

    private static readonly DateOnly Tuesday = new(2026, 12, 22);

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"stonk-status-tests-{Guid.NewGuid():N}");

    public StatusSnapshotTests()
    {
        Directory.CreateDirectory(_root);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string StatusFile => Path.Combine(_root, "status", "status.enc.json");

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private Dictionary<string, string?> Settings(bool dryRun) => new()
    {
        ["TOSS_CLIENT_ID"] = ClientId,
        ["TOSS_CLIENT_SECRET"] = ClientSecret,
        ["TOSS_ACCOUNT_SEQ"] = AccountSeq,
        ["Toss:BaseUrl"] = BrokerUrl,
        ["STONK_DRY_RUN"] = dryRun ? "true" : "false",
        ["Worker:OrderRecordsDirectory"] = Path.Combine(_root, "orders"),
        ["VirtualTrading:RecordsDirectory"] = Path.Combine(_root, "virtual"),
        ["Recipes:FilePath"] = RecipePath(),
        ["StatusSnapshot:Enabled"] = "true",
        ["StatusSnapshot:FilePath"] = StatusFile,
        ["StatusSnapshot:Passphrase"] = Passphrase,
        ["MalphiteFeed:FeedFilePath"] = FeedPath
    };

    private string FeedPath => Path.Combine(_root, "feed", "latest.json");

    /// <summary>A made-up watchlist feed: symbol and a made-up name (not a real company).</summary>
    private void WriteFeed(params (string Symbol, string Name)[] items)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FeedPath)!);
        var list = string.Join(",\n", items.Select((item, index) => $$"""
            {
              "rank": {{index + 1}},
              "symbol": "{{item.Symbol}}",
              "name": "{{item.Name}}",
              "market": "KOSPI",
              "combinedScore": {{(index + 1) * 10}},
              "rocRank": {{index + 1}},
              "eyRank": {{index + 1}},
              "rocPercent": 25.0,
              "eyPercent": 12.5,
              "adjustedEbitKrw": 1000000000000,
              "investedTangibleCapitalKrw": 4000000000000,
              "enterpriseValueKrw": 8000000000000,
              "marketCapKrw": 9000000000000
            }
            """));
        File.WriteAllText(FeedPath, $$"""
            {
              "schemaVersion": "1.0",
              "producer": "malphite",
              "methodology": "selffund-4196-classic-magic-formula",
              "asOfDate": "2026-12-22",
              "generatedAt": "2026-12-22T08:15:00+09:00",
              "items": [
            {{list}}
              ]
            }
            """);
    }

    /// <summary>The made-up example recipe from the docs (valid 2026-12-21..31).</summary>
    private static string RecipePath()
    {
        var path = Path.Combine(RepositoryRoot(), "docs", "recipe-examples", "opening-range-breakout.json");
        Assert.True(File.Exists(path), path);
        return path;
    }

    private ServiceProvider Build(Dictionary<string, string?> settings, FakeTimeProvider time)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(time);
        services.AddStonkWorkerCore(configuration);
        services.AddSingleton<IMarketCalendar>(new FakeCalendar());
        services.AddSingleton<ITradeJournal, LoggingTradeJournal>();
        services.AddStonkOrderPath();
        services.AddSingleton<ITradingStrategy, RecipeStrategy>();
        services.AddStatusSnapshot(configuration);
        services.AddSingleton<StatusSnapshotService>();
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
    }

    /// <summary>A virtual day with an order, a fill, a holding, and the day before closed into a result file.</summary>
    private static void TradeAVirtualDay(IServiceProvider provider, FakeTimeProvider time)
    {
        var account = provider.GetRequiredService<VirtualAccount>();
        var monday = Tuesday.AddDays(-1);
        time.SetKst(2026, 12, 21, 9, 1, 5);
        account.OpenDay(monday);
        account.OnBars([BacktestTestKit.Flat("000001", monday, "09:00", 10_000m)]);
        Assert.True(account.Submit(new OrderRequest("000001", OrderSide.Buy, OrderType.Market, 3, 0m, "ex-1", "made-up"), OrderPurpose.Signal, time.GetUtcNow()).Accepted);
        time.SetKst(2026, 12, 21, 9, 2, 5);
        account.OnBars([BacktestTestKit.Flat("000001", monday, "09:01", 10_100m)]);
        time.SetKst(2026, 12, 21, 16, 0, 0);
        Assert.NotNull(account.CloseDayIfOver());

        time.SetKst(2026, 12, 22, 9, 1, 5);
        account.OpenDay(Tuesday);
        account.OnBars([BacktestTestKit.Flat("000002", Tuesday, "09:00", 20_000m)]);
        Assert.True(account.Submit(new OrderRequest("000002", OrderSide.Buy, OrderType.Market, 2, 0m, "ex-2", "made-up"), OrderPurpose.Signal, time.GetUtcNow()).Accepted);
        time.SetKst(2026, 12, 22, 9, 2, 5);
        account.OnBars([BacktestTestKit.Flat("000002", Tuesday, "09:01", 20_100m)]);
        time.SetKst(2026, 12, 22, 10, 5, 0);
    }

    private static string SnapshotJson(IServiceProvider provider, string trigger = "interval") =>
        JsonSerializer.Serialize(provider.GetRequiredService<StatusSnapshotBuilder>().Build(trigger), StatusSnapshotService.SnapshotJson);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheSnapshot_HoldsNoKeyTokenAccountNumberPassphraseOrServerAddress(bool dryRun)
    {
        var time = FakeTimeProvider.FromKst(2026, 12, 22, 10, 5);
        var settings = Settings(dryRun);
        using var provider = Build(settings, time);
        if (dryRun)
        {
            TradeAVirtualDay(provider, time);
        }

        var json = SnapshotJson(provider);

        // Every setting value that is, or could hold, a secret or an address.
        var sensitive = settings
            .Where(s => System.Text.RegularExpressions.Regex.IsMatch(s.Key, "KEY|SECRET|TOKEN|ACCOUNT|PASS|CLIENT|URL|HOST|ADDRESS", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            .Select(s => s.Value!)
            .ToList();
        Assert.Contains(ClientSecret, sensitive);
        Assert.Contains(Passphrase, sensitive);
        foreach (var value in sensitive)
        {
            Assert.DoesNotContain(value, json, StringComparison.OrdinalIgnoreCase);
        }

        // Nor any folder of the server (they are not secret, but they are not shown either).
        Assert.DoesNotContain(_root.Replace("\\", "\\\\", StringComparison.Ordinal), json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(_root, json, StringComparison.OrdinalIgnoreCase);
    }

    // The snapshot's fields, all of them. A new field is added here on purpose, after
    // asking whether the page should show it (docs/dashboard.md, "보이지 않는 것").
    private static readonly string[] AllowedFields =
        [
            "kind", "schemaVersion", "generatedAt", "trigger", "intervalSeconds",
            "worker", "version", "commit", "startedAt",
            "mode", "dryRun", "tradingEnabled", "virtualFills",
            "session", "date", "marketTime", "calendar", "phase", "regularOpen", "regularClose", "flattenAt", "newEntryCutoff",
            "recipe", "inUse", "reason", "id", "ruleType", "numbers", "validFrom", "validTo", "createdAt", "sha256", "evidence", "loopRecipeId",
            "account", "virtual", "source", "day", "dayClosed", "initialCash", "cash", "realizedToday", "lastBarTime", "positions", "problem",
            "symbol", "name", "quantity", "averagePrice", "lastPrice",
            "orders", "decidedAt", "side", "type", "price", "purpose", "outcome", "filledQuantity", "filledAmount",
            "fills", "time", "amount", "commission", "tax", "netPnL",
            "days", "note", "list", "realizedPnL", "startEquity", "endEquity", "endCash",
            "ordersSubmitted", "ordersFilled", "ordersLapsed", "ordersRefused", "positionsLeft", "recipeIds",
            // A multi-day holding of the virtual account (docs/holding-period.md 6.5, H9).
            "boughtOn", "daysHeld", "holding", "recipeSha", "previousClose", "daysWithoutBar",
            "overnight", "percentOfEquity", "limitPercent", "heldPositions", "heldPositionsLimit", "positionWeightLimitPercent"
        ];

    [Fact]
    public void EveryFieldName_IsOnTheAllowList()
    {
        string[] allowed = AllowedFields;

        var time = FakeTimeProvider.FromKst(2026, 12, 22, 10, 5);
        WriteFeed(("000002", "예시상사"));
        using var provider = Build(Settings(dryRun: true), time);
        TradeAVirtualDay(provider, time);
        using var document = JsonDocument.Parse(SnapshotJson(provider));

        var names = new HashSet<string>(StringComparer.Ordinal);
        Collect(document.RootElement, names, insideFreeForm: false);
        Assert.Empty(names.Except(allowed));

        // The made-up day shows up where it should.
        var root = document.RootElement;
        Assert.True(root.GetProperty("mode").GetProperty("dryRun").GetBoolean());
        Assert.True(root.GetProperty("recipe").GetProperty("inUse").GetBoolean());
        Assert.Equal("example-orb-0001", root.GetProperty("recipe").GetProperty("id").GetString());
        Assert.Equal("open", root.GetProperty("session").GetProperty("phase").GetString());
        Assert.Equal("000002", root.GetProperty("account").GetProperty("positions")[0].GetProperty("symbol").GetString());
        Assert.Equal("09:01", root.GetProperty("account").GetProperty("lastBarTime").GetString());
        Assert.Equal("filled", root.GetProperty("orders")[0].GetProperty("outcome").GetString());
        Assert.Equal("2026-12-22T09:01:05+09:00", root.GetProperty("orders")[0].GetProperty("decidedAt").GetString());
        Assert.Single(root.GetProperty("fills").EnumerateArray());
        var days = root.GetProperty("days");
        Assert.True(days.GetProperty("virtual").GetBoolean());
        Assert.Equal("2026-12-21", days.GetProperty("list")[0].GetProperty("date").GetString());
    }

    [Fact]
    public void AMultiDayVirtualHolding_ShowsItsBuyDayDaysHeldYesterdaysCloseAndStyle_AndTheOvernightLine_AllOnTheAllowList()
    {
        var time = FakeTimeProvider.FromKst(2026, 12, 21, 9, 1, 5);
        using var provider = Build(Settings(dryRun: true), time);
        var account = provider.GetRequiredService<VirtualAccount>();
        var monday = Tuesday.AddDays(-1);
        var sha = new string('a', 64);
        account.OpenDay(monday);
        account.OnBars([BacktestTestKit.Flat("000001", monday, "09:00", 10_000m), BacktestTestKit.Flat("000003", monday, "09:00", 5_000m)]);
        Assert.True(account.Submit(new OrderRequest("000001", OrderSide.Buy, OrderType.Market, 30, 0m, "ex-1", "made-up") { Holding = HoldingStyle.Days, Recipe = sha }, OrderPurpose.Signal, time.GetUtcNow()).Accepted);
        Assert.True(account.Submit(new OrderRequest("000003", OrderSide.Buy, OrderType.Market, 10, 0m, "ex-3", "made-up"), OrderPurpose.Signal, time.GetUtcNow()).Accepted);
        time.SetKst(2026, 12, 21, 9, 2, 5);
        account.OnBars([BacktestTestKit.Flat("000001", monday, "09:01", 10_000m), BacktestTestKit.Flat("000003", monday, "09:01", 5_000m)]);
        account.OnBars([BacktestTestKit.Flat("000001", monday, "15:29", 10_200m)]);
        time.SetKst(2026, 12, 21, 16, 0, 0);
        Assert.NotNull(account.CloseDayIfOver()); // the same-day 000003 is sold at its last close, 000001 is carried

        time.SetKst(2026, 12, 22, 9, 1, 5);
        account.OpenDay(Tuesday);
        account.OnBars([BacktestTestKit.Flat("000001", Tuesday, "09:00", 10_100m)]);
        using var document = JsonDocument.Parse(SnapshotJson(provider));

        var names = new HashSet<string>(StringComparer.Ordinal);
        Collect(document.RootElement, names, insideFreeForm: false);
        Assert.Empty(names.Except(AllowedFields));

        var position = Assert.Single(document.RootElement.GetProperty("account").GetProperty("positions").EnumerateArray());
        Assert.Equal("2026-12-21", position.GetProperty("boughtOn").GetString());
        Assert.Equal(1, position.GetProperty("daysHeld").GetInt32());
        Assert.Equal("days", position.GetProperty("holding").GetString());
        Assert.Equal(sha[..12], position.GetProperty("recipeSha").GetString());
        Assert.Equal(10_200m, position.GetProperty("previousClose").GetDecimal());
        Assert.False(position.TryGetProperty("daysWithoutBar", out _)); // it traded yesterday

        var overnight = document.RootElement.GetProperty("account").GetProperty("overnight");
        Assert.Equal(1, overnight.GetProperty("positions").GetInt32());
        Assert.Equal(303_000m, overnight.GetProperty("amount").GetDecimal());
        Assert.Equal(100m, overnight.GetProperty("limitPercent").GetDecimal());
        Assert.Equal(30, overnight.GetProperty("heldPositionsLimit").GetInt32());
        Assert.Equal(10m, overnight.GetProperty("positionWeightLimitPercent").GetDecimal());
    }

    [Fact]
    public void TheDaysList_HoldsUpTo60Days_NewestFirst_ForThePagesCharts()
    {
        Assert.Equal(60, new StatusSnapshotOptions().RecentDays);

        var time = FakeTimeProvider.FromKst(2026, 12, 22, 10, 5);
        using var provider = Build(Settings(dryRun: true), time);
        TradeAVirtualDay(provider, time);

        // 70 made-up result files, copies of the real one with their dates changed.
        var directory = Path.Combine(_root, "virtual");
        var template = File.ReadAllText(Path.Combine(directory, VirtualAccount.ResultFilePrefix + "2026-12-21.json"));
        var first = new DateOnly(2026, 9, 1);
        for (var i = 0; i < 70; i++)
        {
            var date = first.AddDays(i).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
            File.WriteAllText(Path.Combine(directory, VirtualAccount.ResultFilePrefix + date + ".json"), template.Replace("2026-12-21", date, StringComparison.Ordinal));
        }

        using var document = JsonDocument.Parse(SnapshotJson(provider));
        var list = document.RootElement.GetProperty("days").GetProperty("list");
        Assert.Equal(60, list.GetArrayLength());
        Assert.Equal("2026-12-21", list[0].GetProperty("date").GetString());
        Assert.Equal(first.AddDays(70 - 59).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), list[59].GetProperty("date").GetString());
    }

    [Fact]
    public void StockNames_ComeFromTheWatchlistFeed_AndAreNullWhenNoneIsKnown()
    {
        var time = FakeTimeProvider.FromKst(2026, 12, 22, 10, 5);

        // No feed file: the code alone.
        using (var provider = Build(Settings(dryRun: true), time))
        {
            TradeAVirtualDay(provider, time);
            using var document = JsonDocument.Parse(SnapshotJson(provider));
            var root = document.RootElement;
            Assert.Equal(JsonValueKind.Null, root.GetProperty("account").GetProperty("positions")[0].GetProperty("name").ValueKind);
            Assert.Equal(JsonValueKind.Null, root.GetProperty("orders")[0].GetProperty("name").ValueKind);
        }

        // A made-up feed names 000002 (held, ordered and filled today); 000009 is not traded.
        // The virtual day's files from above are read again.
        WriteFeed(("000009", "예시화학"), ("000002", "예시상사"));
        using (var provider = Build(Settings(dryRun: true), time))
        {
            using var document = JsonDocument.Parse(SnapshotJson(provider));
            var root = document.RootElement;
            Assert.Equal("예시상사", root.GetProperty("account").GetProperty("positions")[0].GetProperty("name").GetString());
            Assert.Equal("예시상사", root.GetProperty("orders")[0].GetProperty("name").GetString());
            Assert.Equal("예시상사", root.GetProperty("fills")[0].GetProperty("name").GetString());
            Assert.DoesNotContain("예시화학", document.RootElement.GetRawText(), StringComparison.Ordinal);
        }

        // The feed switched off: no names, the file is not read.
        var off = Settings(dryRun: true);
        off["MalphiteFeed:Enabled"] = "false";
        using (var provider = Build(off, time))
        {
            using var document = JsonDocument.Parse(SnapshotJson(provider));
            Assert.Equal(JsonValueKind.Null, document.RootElement.GetProperty("orders")[0].GetProperty("name").ValueKind);
        }
    }

    // The recipe's numbers and evidence are free-form (the recipe file's own fields).
    private static void Collect(JsonElement element, HashSet<string> names, bool insideFreeForm)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    if (!insideFreeForm)
                    {
                        names.Add(property.Name);
                    }

                    Collect(property.Value, names, insideFreeForm || property.Name is "numbers" or "evidence");
                }

                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    Collect(item, names, insideFreeForm);
                }

                break;
        }
    }

    [Fact]
    public void WithDryRunOff_TheRecipeAndTheVirtualFilesAreNotRead_AndTheModeSaysRealOrders()
    {
        var time = FakeTimeProvider.FromKst(2026, 12, 22, 10, 5);
        using (var dry = Build(Settings(dryRun: true), time))
        {
            TradeAVirtualDay(dry, time); // virtual files exist on disk
        }

        using var provider = Build(Settings(dryRun: false), time);
        using var document = JsonDocument.Parse(SnapshotJson(provider));
        var root = document.RootElement;

        Assert.False(root.GetProperty("mode").GetProperty("dryRun").GetBoolean());
        Assert.False(root.GetProperty("recipe").GetProperty("inUse").GetBoolean());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("recipe").GetProperty("id").ValueKind);
        Assert.False(root.GetProperty("account").GetProperty("virtual").GetBoolean());
        Assert.Equal("order-records", root.GetProperty("account").GetProperty("source").GetString());
        Assert.Empty(root.GetProperty("days").GetProperty("list").EnumerateArray());
        Assert.False(root.GetProperty("days").GetProperty("virtual").GetBoolean());
    }

    [Fact]
    public void ARecipeOutsideItsDates_IsNotInUse_AndSaysWhy()
    {
        var time = FakeTimeProvider.FromKst(2026, 12, 18, 10, 5); // before 2026-12-21
        using var provider = Build(Settings(dryRun: true), time);
        using var document = JsonDocument.Parse(SnapshotJson(provider));
        var recipe = document.RootElement.GetProperty("recipe");

        Assert.False(recipe.GetProperty("inUse").GetBoolean());
        Assert.Contains("2026-12-21", recipe.GetProperty("reason").GetString(), StringComparison.Ordinal);
        Assert.Equal("example-orb-0001", recipe.GetProperty("id").GetString());
        Assert.Equal(64, recipe.GetProperty("sha256").GetString()!.Length);
    }

    [Fact]
    public void Encryption_RoundTrips_WithAFreshSaltAndNonce_AndAWrongPassphraseFails()
    {
        var plaintext = Encoding.UTF8.GetBytes("{\"kind\":\"stonk-status\",\"note\":\"made up\"}");
        var first = StatusEncryption.Encrypt(plaintext, Passphrase, iterations: 100_000);
        var second = StatusEncryption.Encrypt(plaintext, Passphrase, iterations: 100_000);

        Assert.Equal(plaintext, StatusEncryption.Decrypt(first, Passphrase));
        using (var a = JsonDocument.Parse(first))
        using (var b = JsonDocument.Parse(second))
        {
            Assert.NotEqual(a.RootElement.GetProperty("salt").GetString(), b.RootElement.GetProperty("salt").GetString());
            Assert.NotEqual(a.RootElement.GetProperty("nonce").GetString(), b.RootElement.GetProperty("nonce").GetString());
            // Only the envelope's public fields; nothing about the server outside the ciphertext.
            Assert.Equal(
                ["format", "version", "kdf", "iterations", "salt", "cipher", "nonce", "data"],
                a.RootElement.EnumerateObject().Select(p => p.Name).ToArray());
        }

        Assert.ThrowsAny<CryptographicException>(() => StatusEncryption.Decrypt(first, Passphrase + "!"));
        Assert.Throws<FormatException>(() => StatusEncryption.Decrypt("{\"format\":\"other\"}", Passphrase));
        Assert.DoesNotContain("made up", first, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AFileTheWorkerEncrypted_IsOpenedByThePagesOwnCode_UnderNode()
    {
        var node = FindNode();
        if (node is null)
        {
            // CI must run this; a developer machine without node may skip it.
            Assert.False(IsCi(), "node is not on PATH in CI; the page's decrypt code was not checked against the worker.");
            Assert.Skip("node is not installed");
            return;
        }

        var time = FakeTimeProvider.FromKst(2026, 12, 22, 10, 5);
        using var provider = Build(Settings(dryRun: true), time);
        TradeAVirtualDay(provider, time);
        var service = provider.GetRequiredService<StatusSnapshotService>();
        Assert.Equal("start", await service.TickAsync(Ct));
        Assert.True(File.Exists(StatusFile));
        var expected = SnapshotJson(provider, "start");

        var decrypt = Path.Combine(RepositoryRoot(), "site", "tests", "decrypt-cli.js");
        var (code, stdout, stderr) = await RunAsync(node, decrypt, StatusFile, Passphrase);
        Assert.True(code == 0, stderr);
        Assert.True(JsonElement.DeepEquals(JsonDocument.Parse(expected).RootElement, JsonDocument.Parse(stdout).RootElement), stdout);

        (code, _, stderr) = await RunAsync(node, decrypt, StatusFile, "a wrong made-up passphrase of some length");
        Assert.Equal(1, code);
        Assert.StartsWith("wrong-passphrase", stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheWriter_WritesAtStart_ThenOnlyWhenDue_AndLeavesNoTemporaryFile()
    {
        var time = FakeTimeProvider.FromKst(2026, 12, 22, 8, 58);
        using var provider = Build(Settings(dryRun: true), time);
        var service = provider.GetRequiredService<StatusSnapshotService>();

        Assert.Equal("start", await service.TickAsync(Ct));
        Assert.Null(await service.TickAsync(Ct));
        time.SetKst(2026, 12, 22, 9, 0, 10); // the market opens
        Assert.Equal("session", await service.TickAsync(Ct));
        time.SetKst(2026, 12, 22, 9, 4, 0);
        Assert.Null(await service.TickAsync(Ct));
        time.SetKst(2026, 12, 22, 9, 5, 10);
        Assert.Equal("interval", await service.TickAsync(Ct));

        Assert.Equal(["status.enc.json"], Directory.GetFiles(Path.GetDirectoryName(StatusFile)!).Select(Path.GetFileName).ToArray());
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead, File.GetUnixFileMode(StatusFile));
            Assert.Equal(
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute,
                File.GetUnixFileMode(Path.GetDirectoryName(StatusFile)!));
        }

        using var document = JsonDocument.Parse(StatusEncryption.Decrypt(File.ReadAllText(StatusFile), Passphrase));
        Assert.Equal("interval", document.RootElement.GetProperty("trigger").GetString());
        Assert.Equal(300, document.RootElement.GetProperty("intervalSeconds").GetInt32());
    }

    [Fact]
    public void TheStatusFolder_IsGroupReadable_EvenWhenItWasLeft0700()
    {
        // The publisher reads through the worker's group. mkdir under the worker's umask (0077) gives 0700, so the
        // mode is set after creating; a folder an older version left 0700 is put right on the next write.
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var folder = Path.GetDirectoryName(StatusFile)!;
        Directory.CreateDirectory(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        Stonk.Worker.Status.StatusFile.WriteAtomically(StatusFile, "{}");

        Assert.Equal(Stonk.Worker.Status.StatusFile.FolderMode, File.GetUnixFileMode(folder));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead, File.GetUnixFileMode(StatusFile));
    }

    [Fact]
    public async Task OffByDefault_AndATooShortPassphrase_WriteNothing()
    {
        var time = FakeTimeProvider.FromKst(2026, 12, 22, 10, 5);
        var off = Settings(dryRun: true);
        off.Remove("StatusSnapshot:Enabled");
        Assert.False(new StatusSnapshotOptions().Enabled);

        var shortPass = Settings(dryRun: true);
        shortPass["StatusSnapshot:Passphrase"] = "too-short";

        foreach (var settings in new[] { off, shortPass })
        {
            var logs = new LogCollector();
            using var provider = Build(settings, time);
            using var service = new StatusSnapshotService(
                provider.GetRequiredService<StatusSnapshotBuilder>(),
                provider.GetRequiredService<IOptions<StatusSnapshotOptions>>(),
                time,
                logs.For<StatusSnapshotService>());
            await service.StartAsync(Ct);
            await service.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(10), Ct);
            await service.StopAsync(Ct);

            Assert.False(File.Exists(StatusFile));
            Assert.DoesNotContain("too-short", logs.AllText, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task AFolderThatCannotBeWritten_IsALogLine_AndTheWriterGoesOn()
    {
        var time = FakeTimeProvider.FromKst(2026, 12, 22, 10, 5);
        var settings = Settings(dryRun: true);
        settings["StatusSnapshot:FilePath"] = Path.Combine(_root, "no-such-parent", "status", "status.enc.json");
        var logs = new LogCollector();
        using var provider = Build(settings, time);
        var service = new StatusSnapshotService(
            provider.GetRequiredService<StatusSnapshotBuilder>(),
            provider.GetRequiredService<IOptions<StatusSnapshotOptions>>(),
            time,
            logs.For<StatusSnapshotService>());

        await service.StartAsync(Ct);
        await WaitUntilAsync(() => logs.AllText.Contains("could not write", StringComparison.Ordinal));
        Assert.False(service.ExecuteTask!.IsCompleted); // still running, for the next tick
        await service.StopAsync(Ct);
        Assert.DoesNotContain(Passphrase, logs.AllText, StringComparison.Ordinal);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (var i = 0; i < 200 && !condition(); i++)
        {
            await Task.Delay(50, Ct);
        }

        Assert.True(condition());
    }

    private static bool IsCi() =>
        string.Equals(Environment.GetEnvironmentVariable("CI"), "true", StringComparison.OrdinalIgnoreCase)
        || string.Equals(Environment.GetEnvironmentVariable("GITHUB_ACTIONS"), "true", StringComparison.OrdinalIgnoreCase);

    private static string? FindNode()
    {
        var names = OperatingSystem.IsWindows() ? new[] { "node.exe" } : ["node"];
        foreach (var folder in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator))
        {
            foreach (var name in names)
            {
                var candidate = Path.Combine(folder.Trim('"'), name);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        return null;
    }

    private static async Task<(int Code, string Stdout, string Stderr)> RunAsync(string node, string script, string file, string passphrase)
    {
        var start = new ProcessStartInfo(node)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        start.ArgumentList.Add(script);
        start.ArgumentList.Add(file);
        start.Environment["STONK_STATUS_PASSPHRASE"] = passphrase;
        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync(Ct);
        var stderr = process.StandardError.ReadToEndAsync(Ct);
        await process.WaitForExitAsync(Ct).WaitAsync(TimeSpan.FromSeconds(60), Ct);
        return (process.ExitCode, await stdout, await stderr);
    }

    internal static string RepositoryRoot()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (folder is not null && !File.Exists(Path.Combine(folder.FullName, "Stonk.sln")))
        {
            folder = folder.Parent;
        }

        return folder?.FullName ?? throw new InvalidOperationException("Stonk.sln not found above the test folder.");
    }
}
