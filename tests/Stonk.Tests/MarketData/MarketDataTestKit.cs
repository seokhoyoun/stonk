using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Stonk.Core.Feeds;
using Stonk.Core.Interfaces;
using Stonk.Core.MarketData;
using Stonk.Core.Models;
using Stonk.Core.Risk;
using Stonk.Tests.TestDoubles;
using Stonk.Worker;
using Stonk.Worker.MarketData;

namespace Stonk.Tests.MarketData;

/// <summary>Everything a <see cref="MarketDataService"/> needs, on a temporary folder and a fake clock.</summary>
internal sealed class MarketDataHarness : IDisposable
{
    public const string A = "005930";
    public const string B = "000660";

    public MarketDataHarness(
        Action<MarketDataOptions>? configure = null,
        bool withCredentials = true,
        bool createParent = true,
        Action<DataOutboxOptions>? outbox = null,
        string? feedFile = null,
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
        OutboxOptions = new DataOutboxOptions
        {
            Directory = Path.Combine(parent, "outbox"),
            UploadReceiptsFile = Path.Combine(Root, "sync-receipts", "uploaded.tsv")
        };
        FeedOptions = feedFile is null
            ? new MagicFormulaFeedOptions { Enabled = false }
            : new MagicFormulaFeedOptions { Enabled = true, FeedFilePath = feedFile };
        outbox?.Invoke(OutboxOptions);
        Broker = new FakeBrokerInfo(withCredentials);
        Symbols = symbols.Length == 0 ? [A] : [.. symbols];
        Time = FakeTimeProvider.FromKst(2026, 12, 16, 10, 0); // a Wednesday, market open
        Client = new FakeBarClient(Time);
        DailyClient = new FakeDailyBarClient(Time);
        PriceLimitClient = new FakePriceLimitClient(Time);
        Service = CreateService();
    }

    public string Root { get; }

    public MarketDataOptions Options { get; }

    public DataOutboxOptions OutboxOptions { get; }

    public MagicFormulaFeedOptions FeedOptions { get; }

    /// <summary>Free room the disk guard sees; <c>null</c> means unknown (enough).</summary>
    public long? FreeBytes { get; set; }

    public CapturingLogger<MarketDataDiskGuard> DiskLog { get; } = new();

    public MarketDataWatchlist Watchlist { get; private set; } = null!;

    public DataOutbox Outbox { get; private set; } = null!;

    public TradingDayLog DayLog { get; private set; } = null!;

    public CapturingLogger<DataOutbox> OutboxLog { get; private set; } = new();

    public FakeBrokerInfo Broker { get; }

    public FakeCalendar Calendar { get; } = new();

    public RiskConfig Risk { get; } = new();

    public List<string> Symbols { get; }

    public FakeTimeProvider Time { get; }

    public FakeBarClient Client { get; }

    public FakeDailyBarClient DailyClient { get; }

    public FakePriceLimitClient PriceLimitClient { get; }

    /// <summary>The symbols the daily bars count as held.</summary>
    public List<string> Held { get; } = [];

    public CapturingLogger<DailyBars> DailyLog { get; private set; } = new();

    public DailyBars Daily { get; private set; } = null!;

    public CapturingLogger<MorningBasePrices> MorningBasePricesLog { get; private set; } = new();

    public MorningBasePrices MorningBasePrices { get; private set; } = null!;

    public CapturingLogger<MarketDataService> Log { get; private set; } = new();

    public CapturingLogger<ExtraBars> ExtraLog { get; private set; } = new();

    public ExtraBars Extra { get; private set; } = null!;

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
        var feedOptions = Microsoft.Extensions.Options.Options.Create(FeedOptions);
        Log = new CapturingLogger<MarketDataService>();
        Storage = new MarketDataStorage(options);
        Recorder = new MinuteBarRecorder(options, new CapturingLogger<MinuteBarRecorder>());
        var watchlist = new MarketDataWatchlist(
            new JsonMagicFormulaFeedProvider(feedOptions, new CapturingLogger<JsonMagicFormulaFeedProvider>(), Time),
            feedOptions,
            Microsoft.Extensions.Options.Options.Create(new WorkerOptions { WatchSymbols = Symbols }),
            Time,
            options);
        Watchlist = watchlist;
        DayLog = new TradingDayLog(Storage, new CapturingLogger<TradingDayLog>());
        OutboxLog = new CapturingLogger<DataOutbox>();
        var outbox = new DataOutbox(
            Microsoft.Extensions.Options.Options.Create(OutboxOptions),
            Storage,
            DayLog,
            Calendar,
            Microsoft.Extensions.Options.Options.Create(Risk),
            Time,
            OutboxLog,
            options);
        Outbox = outbox;
        ExtraLog = new CapturingLogger<ExtraBars>();
        Extra = new ExtraBars(options, Microsoft.Extensions.Options.Options.Create(OutboxOptions), Storage, Client, Time, ExtraLog);
        DailyLog = new CapturingLogger<DailyBars>();
        Daily = new DailyBars(options, Microsoft.Extensions.Options.Options.Create(Risk), Storage, DailyClient, Time, DailyLog, () => Held.ToList());
        var riskGuard = new RiskGuard(Risk, Time, Calendar);
        MorningBasePricesLog = new CapturingLogger<MorningBasePrices>();
        MorningBasePrices = new MorningBasePrices(
            options,
            Microsoft.Extensions.Options.Options.Create(Risk),
            Storage,
            PriceLimitClient,
            Calendar,
            riskGuard,
            Time,
            MorningBasePricesLog,
            () => Held.ToList());
        return new MarketDataService(
            options,
            Broker,
            Microsoft.Extensions.Options.Options.Create(Risk),
            Storage,
            Recorder,
            watchlist,
            Client,
            Calendar,
            riskGuard,
            Time,
            Log,
            DayLog,
            outbox,
            new MarketDataDiskGuard(options, Storage, DiskLog, () => FreeBytes),
            Extra,
            Daily,
            MorningBasePrices);
    }
}
