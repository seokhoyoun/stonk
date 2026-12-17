using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Stonk.Broker.Kis;
using Stonk.Core.Feeds;
using Stonk.Core.Interfaces;
using Stonk.Core.MarketData;
using Stonk.Core.Models;
using Stonk.Core.Risk;
using Stonk.Tests.TestDoubles;
using Stonk.Worker;
using Stonk.Worker.MarketData;

namespace Stonk.Tests.MarketData;

/// <summary>A broker stub for minute bars: answers from a table and writes down what was asked.</summary>
internal sealed class FakeHistoryClient : IMinuteBarHistoryClient
{
    public Dictionary<(string Symbol, DateOnly Date), IReadOnlyList<MinuteBar>> Bars { get; } = [];

    public List<(string Symbol, DateOnly Date, DateOnly Today)> Requests { get; } = [];

    /// <summary>When set, the next calls throw this many times.</summary>
    public int FailuresToThrow { get; set; }

    public Func<string, DateOnly, bool>? FailWhen { get; set; }

    public Task<IReadOnlyList<MinuteBar>> GetMinuteBarsAsync(
        string symbol,
        DateOnly date,
        DateOnly today,
        CancellationToken cancellationToken = default)
    {
        Requests.Add((symbol, date, today));
        if (FailuresToThrow > 0 || FailWhen?.Invoke(symbol, date) == true)
        {
            FailuresToThrow = Math.Max(0, FailuresToThrow - 1);
            throw new InvalidOperationException("KIS inquire-time-dailychartprice failed (rt_cd=1, msg_cd=TEST): stub failure");
        }

        return Task.FromResult(Bars.TryGetValue((symbol, date), out var bars) ? bars : []);
    }
}

/// <summary>Everything a <see cref="MarketDataService"/> needs, on a temporary folder and a fake clock.</summary>
internal sealed class MarketDataHarness : IDisposable
{
    public const string A = "005930";
    public const string B = "000660";

    public MarketDataHarness(
        Action<MarketDataOptions>? configure = null,
        bool withCredentials = true,
        bool createParent = true,
        params string[] symbols)
    {
        Root = Path.Combine(Path.GetTempPath(), $"stonk-market-data-tests-{Guid.NewGuid():N}");
        var parent = Path.Combine(Root, "stonk-worker");
        if (createParent)
        {
            Directory.CreateDirectory(parent);
        }

        Options = new MarketDataOptions { DataDirectory = Path.Combine(parent, "market-data"), MinFreeMegabytes = 0 };
        configure?.Invoke(Options);
        Kis = withCredentials
            ? new KisOptions { AppKey = "test-key", AppSecret = "test-secret", MinuteBarRequestInterval = TimeSpan.Zero }
            : new KisOptions();
        Symbols = symbols.Length == 0 ? [A] : [.. symbols];
        Time = FakeTimeProvider.FromKst(2026, 12, 16, 10, 0); // a Wednesday, market open
        Service = CreateService();
    }

    public string Root { get; }

    public MarketDataOptions Options { get; }

    public KisOptions Kis { get; }

    public RiskConfig Risk { get; } = new();

    public List<string> Symbols { get; }

    public FakeTimeProvider Time { get; }

    public FakeHistoryClient Client { get; } = new();

    public CapturingLogger<MarketDataService> Log { get; private set; } = new();

    public MinuteBarRecorder Recorder { get; private set; } = null!;

    public MarketDataStorage Storage { get; private set; } = null!;

    public MarketDataService Service { get; private set; }

    public MinuteBarStore Store => Storage.Store;

    /// <summary>A new service on the same folder, as after a restart of the worker.</summary>
    public MarketDataService Restart()
    {
        Service = CreateService();
        return Service;
    }

    public static MinuteBar Bar(string symbol, DateOnly date, int hour, int minute, decimal price = 70_000m, long volume = 100) =>
        new(symbol, date, new TimeOnly(hour, minute), price, price, price, price, volume);

    public static IReadOnlyList<MinuteBar> Day(string symbol, DateOnly date, int count = 3, decimal price = 70_000m) =>
        Enumerable.Range(0, count).Select(i => Bar(symbol, date, 9, i, price + i * 100m)).ToList();

    public async Task<int> TickUntilIdleAsync(int limit = 500)
    {
        var worked = 0;
        while (worked < limit && await Service.TickAsync(TestContext.Current.CancellationToken))
        {
            worked++;
        }

        return worked;
    }

    public IEnumerable<CapturedLogEntry> Warnings => Log.Entries.Where(e => e.Level == LogLevel.Warning);

    public void Dispose()
    {
        if (Directory.Exists(Root))
        {
            Directory.Delete(Root, recursive: true);
        }
    }

    private MarketDataService CreateService()
    {
        var options = Microsoft.Extensions.Options.Options.Create(Options);
        var feedOptions = Microsoft.Extensions.Options.Options.Create(new MagicFormulaFeedOptions { Enabled = false });
        Log = new CapturingLogger<MarketDataService>();
        Storage = new MarketDataStorage(options);
        Recorder = new MinuteBarRecorder(options, new CapturingLogger<MinuteBarRecorder>());
        var watchlist = new MarketDataWatchlist(
            new JsonMagicFormulaFeedProvider(feedOptions, new CapturingLogger<JsonMagicFormulaFeedProvider>(), Time),
            feedOptions,
            Microsoft.Extensions.Options.Options.Create(new WorkerOptions { WatchSymbols = Symbols }),
            Time);
        return new MarketDataService(
            options,
            Microsoft.Extensions.Options.Options.Create(Kis),
            Microsoft.Extensions.Options.Options.Create(Risk),
            Storage,
            Recorder,
            watchlist,
            Client,
            new RiskGuard(Risk, Time),
            Time,
            Log);
    }
}
