using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;
using Stonk.Core.Interfaces;
using Stonk.Core.MarketData;
using Stonk.Core.Models;
using Stonk.Core.Rules;
using Stonk.Core.Rules.Blocks;
using Stonk.Core.Trading;
using Stonk.Core.Trading.Simulation;
using Stonk.Worker.Recipes;
using Stonk.Worker.Virtual;

namespace Stonk.Worker.Status;

/// <summary>
/// Puts the status snapshot together. It only reads, and it reads nothing the trading
/// loop waits on:
/// <list type="bullet">
/// <item>DryRun and the kill switch: settings fixed at start.</item>
/// <item>The market day: the calendar's cached answer (<see cref="IMarketCalendar.GetDay"/> never calls the broker).</item>
/// <item>The recipe: the file, with the worker's own check (<see cref="RecipeFile"/>), as <c>recipe check</c> does.
/// With DryRun off it is not read, as the trading rule does not read it.</item>
/// <item>The virtual account (DryRun on): its files on disk, which the account replaces whole
/// (write to a temporary file, then rename); never the live object and its lock.</item>
/// <item>Stock names: the watchlist feed's file, re-read only when it changes (<see cref="StatusStockNames"/>).</item>
/// <item>The real orders (DryRun off): the order records' copy of the day's orders, taken
/// under their lock for as long as a list copy takes.</item>
/// </list>
/// It never calls the broker, never writes, and holds no setting value it does not show.
/// </summary>
public sealed class StatusSnapshotBuilder
{
    private const int MaxReasonLength = 200;
    private const int MaxEvidenceBytes = 16 * 1024;

    private static readonly JsonSerializerOptions ReadJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly StatusSnapshotOptions _options;
    private readonly OrderSubmissionGate _gate;
    private readonly RiskConfig _risk;
    private readonly RecipeOptions _recipeOptions;
    private readonly VirtualTradingOptions _virtualOptions;
    private readonly IMarketCalendar _calendar;
    private readonly OrderLedger? _ledger;
    private readonly ITradingStrategy? _strategy;
    private readonly TimeProvider _time;
    private readonly TimeZoneInfo _zone;
    private readonly BuildInfo _build;
    private readonly DateTimeOffset _startedAt;
    private readonly StatusStockNames? _names;

    public StatusSnapshotBuilder(
        IOptions<StatusSnapshotOptions> options,
        OrderSubmissionGate gate,
        IOptions<RiskConfig> risk,
        IOptions<RecipeOptions> recipeOptions,
        IOptions<VirtualTradingOptions> virtualOptions,
        IMarketCalendar calendar,
        TimeProvider time,
        OrderLedger? ledger = null,
        ITradingStrategy? strategy = null,
        BuildInfo? build = null,
        StatusStockNames? names = null)
    {
        _options = (options ?? throw new ArgumentNullException(nameof(options))).Value;
        _gate = gate ?? throw new ArgumentNullException(nameof(gate));
        _risk = (risk ?? throw new ArgumentNullException(nameof(risk))).Value;
        _recipeOptions = (recipeOptions ?? throw new ArgumentNullException(nameof(recipeOptions))).Value;
        _virtualOptions = (virtualOptions ?? throw new ArgumentNullException(nameof(virtualOptions))).Value;
        _calendar = calendar ?? throw new ArgumentNullException(nameof(calendar));
        _time = time ?? throw new ArgumentNullException(nameof(time));
        _ledger = ledger;
        _strategy = strategy;
        _build = build ?? BuildInfo.Current;
        _names = names;
        _zone = MarketTimeZone.Resolve(_risk.MarketSession.TimeZoneId);
        _startedAt = ToMarketOffset(_time.GetUtcNow());
    }

    public StatusSnapshot Build(string trigger)
    {
        var now = _time.GetUtcNow();
        var session = Session(now);
        var recipe = Recipe(session.Date);
        var name = _names?.Current() ?? (_ => null);
        StatusAccount account;
        IReadOnlyList<StatusOrder> orders;
        IReadOnlyList<StatusFill> fills;
        StatusDays days;
        if (_gate.IsDryRun)
        {
            (account, orders, fills) = VirtualToday(name);
            days = new StatusDays(true, null, VirtualDays());
        }
        else
        {
            (account, orders) = RealToday(name);
            fills = [];
            days = new StatusDays(false, "DryRun이 꺼져 있어 가상 결과를 읽지 않습니다. 실제 주문의 날마다 결과는 아직 따로 기록하지 않습니다.", []);
        }

        return new StatusSnapshot(
            StatusSnapshot.KindName,
            StatusSnapshot.CurrentSchemaVersion,
            ToMarketOffset(now),
            trigger,
            (int)_options.Interval.TotalSeconds,
            new StatusWorker(_build.Version, _build.Commit, _startedAt),
            new StatusMode(_gate.IsDryRun, _risk.TradingEnabled, _gate.IsDryRun),
            session,
            recipe,
            account,
            orders,
            fills,
            days);
    }

    /// <summary>The phase of the market day right now (cheap: no file is read).</summary>
    public string Phase() => Session(_time.GetUtcNow()).Phase;

    /// <summary>The newest virtual result file's name (a folder listing), or <c>null</c>. A new one means a virtual day just closed.</summary>
    public string? NewestDayResult()
    {
        if (!_gate.IsDryRun || ResultFiles() is not { } files)
        {
            return null;
        }

        return files.Count == 0 ? null : files[0];
    }

    private StatusSession Session(DateTimeOffset now)
    {
        var local = TimeZoneInfo.ConvertTime(now, _zone);
        var date = DateOnly.FromDateTime(local.DateTime);
        var time = TimeOnly.FromDateTime(local.DateTime);
        var market = _risk.MarketSession;
        var day = _calendar.GetDay(date);

        TimeOnly? open = null, close = null;
        string phase;
        switch (day.Status)
        {
            case TradingDayStatus.Open:
                var (dayOpen, dayClose) = market.HoursOn(date);
                open = day.RegularOpen is { } o && o > dayOpen ? o : dayOpen;
                close = day.RegularClose is { } c && c < dayClose ? c : dayClose;
                phase = time < open ? "before-open" : time < close ? "open" : "after-close";
                break;
            case TradingDayStatus.Closed:
                phase = "closed-day";
                break;
            default:
                phase = !market.AllowWeekends && local.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday ? "closed-day" : "unknown";
                break;
        }

        return new StatusSession(
            date,
            local.ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture),
            day.Status switch { TradingDayStatus.Open => "open", TradingDayStatus.Closed => "closed", _ => "unknown" },
            phase,
            Clock(open),
            Clock(close),
            Clock(market.EffectiveFlattenTime),
            Clock(market.NewEntryCutoffTime)!);
    }

    private StatusRecipe Recipe(DateOnly today)
    {
        if (!_gate.IsDryRun)
        {
            // As the trading rule: with DryRun off the recipe is not even read.
            return NoRecipe("DryRun이 꺼져 있습니다. 레시피는 가상 체결(DryRun)에서만 쓰므로 읽지도 않고, 규칙은 매매하지 않습니다.");
        }

        var loopId = (_strategy as RecipeStrategy)?.Active?.Id;
        var path = _recipeOptions.FilePath;
        if (string.IsNullOrWhiteSpace(path))
        {
            return NoRecipe("레시피 파일이 설정되지 않았습니다 (Recipes__FilePath). 규칙은 매매하지 않습니다.", loopId);
        }

        var read = RecipeFile.Read(path);
        if (read.Recipe is not { } recipe)
        {
            return NoRecipe($"레시피를 쓸 수 없습니다: {Short((read.Problem ?? "unreadable").Replace(path, "<recipe file>", StringComparison.Ordinal))}", loopId);
        }

        var outside = recipe.CheckDate(today);
        return new StatusRecipe(
            outside is null,
            outside is null ? null : $"오늘은 이 레시피를 쓰는 날이 아닙니다: {Short(outside)}",
            recipe.Id,
            recipe.RuleType,
            new SortedDictionary<string, decimal>(recipe.Numbers.ToDictionary(), StringComparer.Ordinal),
            recipe.ValidFrom,
            recipe.ValidTo,
            recipe.CreatedAt,
            recipe.Sha256,
            Evidence(recipe.Evidence),
            loopId);
    }

    private static StatusRecipe NoRecipe(string reason, string? loopId = null) =>
        new(false, reason, null, null, null, null, null, null, null, null, loopId);

    private static JsonElement? Evidence(string? evidence)
    {
        if (string.IsNullOrWhiteSpace(evidence))
        {
            return null;
        }

        if (evidence.Length > MaxEvidenceBytes)
        {
            return JsonSerializer.SerializeToElement(new { note = $"evidence is larger than {MaxEvidenceBytes} bytes and is not shown here" });
        }

        try
        {
            using var document = JsonDocument.Parse(evidence);
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private (StatusAccount, IReadOnlyList<StatusOrder>, IReadOnlyList<StatusFill>) VirtualToday(Func<string, string?> name)
    {
        var directory = _virtualOptions.RecordsDirectory;
        if (string.IsNullOrWhiteSpace(directory))
        {
            return (EmptyAccount(true, "가상 기록 폴더가 설정되지 않았습니다."), [], []);
        }

        var path = Path.Combine(directory, VirtualAccount.StateFileName);
        VirtualStateFile? state;
        try
        {
            if (!File.Exists(path))
            {
                return (EmptyAccount(true, "가상 계좌가 아직 없습니다 (첫 거래일 전)."), [], []);
            }

            // The account replaces the file whole (rename), so this sees one version or the next.
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            state = JsonSerializer.Deserialize<VirtualStateFile>(stream, ReadJson);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            return (EmptyAccount(true, "가상 계좌 파일을 읽지 못했습니다."), [], []);
        }

        if (state is not { Virtual: true, Account: { } account })
        {
            return (EmptyAccount(true, "가상 계좌 파일이 알아볼 수 없는 형식입니다."), [], []);
        }

        var lastBar = account.LastBarTimesToday.Count == 0 ? (TimeOnly?)null : account.LastBarTimesToday.Values.Max();
        var holdings = (account.Holdings ?? []).Where(h => h is not null).GroupBy(h => h.Symbol, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Last(), StringComparer.Ordinal);
        var carried = account.Carried ?? [];
        var positions = account.Positions
            .Where(p => p.Quantity > 0)
            .OrderBy(p => p.Symbol, StringComparer.Ordinal)
            .Select(p =>
            {
                var position = new StatusPosition(p.Symbol, name(p.Symbol), p.Quantity, decimal.Round(p.AveragePrice, 2), account.LastPrices.TryGetValue(p.Symbol, out var last) ? last : null);
                if (!holdings.TryGetValue(p.Symbol, out var holding) || holding.Style == HoldingStyle.SameDay)
                {
                    return position; // a same-day holding is shown as before
                }

                carried.TryGetValue(p.Symbol, out var day);
                return position with
                {
                    BoughtOn = holding.BoughtOn,
                    DaysHeld = day?.DaysHeld ?? 0,
                    Holding = HoldingCatalog.NameOf(holding.Style),
                    RecipeSha = holding.Recipe is { Length: >= 12 } sha ? sha[..12] : null,
                    PreviousClose = day is null ? null : decimal.Round(day.PreviousClose, 2),
                    DaysWithoutBar = day is { DaysWithoutBar: > 0 } ? day.DaysWithoutBar : null
                };
            })
            .ToList();
        var status = new StatusAccount(
            true, "virtual-account", state.Day, state.DayClosed, account.InitialCash, account.Cash, account.RealizedToday, Clock(lastBar), positions, null)
        {
            Overnight = Overnight(account, positions)
        };

        var orders = state.Orders
            .Select(o => new StatusOrder(
                true, ToMarketOffset(o.DecidedAt), o.Symbol, name(o.Symbol), o.Side.ToString(), o.Type.ToString(), o.Quantity, o.Price, o.Purpose.ToString(), o.Outcome, null, null, ShortOrNull(o.Reason)))
            .ToList();
        var fills = state.Fills
            .Select(f => new StatusFill(true, Clock(f.Time)!, f.Symbol, name(f.Symbol), f.Side.ToString(), f.Quantity, f.Price, f.Amount, f.Commission, f.Tax, f.NetPnL))
            .ToList();
        return (status, orders, fills);
    }

    /// <summary>The multi-day holdings together against the evaluation amount, or <c>null</c> when there are none (H9).</summary>
    private StatusOvernight? Overnight(SimulatedAccountState account, IReadOnlyList<StatusPosition> positions)
    {
        var multiDay = positions.Where(p => p.Holding is not null).ToList();
        if (multiDay.Count == 0)
        {
            return null;
        }

        var amount = multiDay.Sum(p => (p.LastPrice ?? p.AveragePrice) * p.Quantity);
        var equity = account.Cash + account.UnsettledProceeds
                     + (account.PendingDividends ?? []).Where(d => account.DividendDay is { } day && d.RecognizedOn <= day).Sum(d => d.NetAmount)
                     + positions.Sum(p => (p.LastPrice ?? p.AveragePrice) * p.Quantity);
        return new StatusOvernight(
            multiDay.Count,
            amount,
            equity <= 0m ? null : decimal.Round(amount / equity * 100m, 2),
            _risk.MaxOvernightExposurePercent,
            positions.Count,
            _risk.MaxHeldPositions,
            _risk.MaxPositionWeightPercent);
    }

    private List<StatusDay> VirtualDays()
    {
        var list = new List<StatusDay>();
        if (ResultFiles() is not { } files)
        {
            return list;
        }

        foreach (var name in files.Take(Math.Clamp(_options.RecentDays, 0, 60)))
        {
            try
            {
                var day = VirtualAccount.ReadResult(Path.Combine(_virtualOptions.RecordsDirectory, name));
                if (!day.Virtual)
                {
                    continue;
                }

                list.Add(new StatusDay(
                    day.Date, day.RealizedPnL, day.Commission, day.Tax, day.StartEquity, day.EndEquity, day.EndCash,
                    day.Orders.Submitted, day.Orders.Filled, day.Orders.Lapsed, day.Orders.Refused,
                    day.PositionsLeft.Count,
                    (day.Recipes ?? []).Select(r => r.Id).ToList()));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
            {
                // A file that cannot be read is left out; the page shows the others.
            }
        }

        return list;
    }

    /// <summary>The virtual result files, newest first, or <c>null</c> without a readable folder.</summary>
    private List<string>? ResultFiles()
    {
        var directory = _virtualOptions.RecordsDirectory;
        if (string.IsNullOrWhiteSpace(directory))
        {
            return null;
        }

        try
        {
            if (!Directory.Exists(directory))
            {
                return [];
            }

            return Directory.EnumerateFiles(directory, VirtualAccount.ResultFilePrefix + "????-??-??.json")
                .Select(Path.GetFileName)
                .OfType<string>()
                .OrderByDescending(n => n, StringComparer.Ordinal)
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private (StatusAccount, IReadOnlyList<StatusOrder>) RealToday(Func<string, string?> name)
    {
        if (_ledger is null)
        {
            return (EmptyAccount(false, "주문 기록이 연결되지 않았습니다."), []);
        }

        var orders = _ledger.Orders
            .Where(o => !o.IsDryRun)
            .Select(o => new StatusOrder(
                false, ToMarketOffset(o.DecidedAt), o.Symbol, name(o.Symbol), o.Side.ToString(), o.Type.ToString(), o.Quantity, o.Price, o.Purpose.ToString(), o.State.ToString(),
                o.FilledQuantity, o.FilledAmount, ShortOrNull(o.Reason)))
            .ToList();
        var positions = _ledger.Positions
            .Where(p => p.Quantity > 0)
            .OrderBy(p => p.Symbol, StringComparer.Ordinal)
            .Select(p => new StatusPosition(p.Symbol, name(p.Symbol), p.Quantity, decimal.Round(p.AveragePrice, 2), null))
            .ToList();
        var account = new StatusAccount(
            false, "order-records", _ledger.Day, null, null, null, _ledger.RealizedPnLToday, null, positions,
            _ledger.IsPersistent ? null : "주문 기록을 디스크에 남기지 못하고 있습니다 (워커 로그를 보십시오).");
        return (account, orders);
    }

    private static StatusAccount EmptyAccount(bool isVirtual, string problem) =>
        new(isVirtual, "none", null, null, null, null, null, null, [], problem);

    private DateTimeOffset ToMarketOffset(DateTimeOffset value) => TimeZoneInfo.ConvertTime(value, _zone);

    private static string? Clock(TimeOnly? time) => time?.ToString("HH:mm", CultureInfo.InvariantCulture);

    private static string Short(string text)
    {
        var line = text.ReplaceLineEndings(" ");
        return line.Length <= MaxReasonLength ? line : line[..MaxReasonLength] + "…";
    }

    private static string? ShortOrNull(string? text) => string.IsNullOrWhiteSpace(text) ? null : Short(text);

    /// <summary>The parts of the virtual account's state file the snapshot shows (VirtualAccount's own format).</summary>
    private sealed class VirtualStateFile
    {
        public bool Virtual { get; set; }

        public DateOnly Day { get; set; }

        public bool DayClosed { get; set; }

        public SimulatedAccountState? Account { get; set; }

        public List<VirtualOrderRecord> Orders { get; set; } = [];

        public List<VirtualFillRecord> Fills { get; set; } = [];
    }
}
