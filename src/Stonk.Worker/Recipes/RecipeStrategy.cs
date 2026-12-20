using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Stonk.Core.Interfaces;
using Stonk.Core.Models;
using Stonk.Core.Rules;
using Stonk.Core.Rules.Blocks;
using Stonk.Core.Trading;

namespace Stonk.Worker.Recipes;

/// <summary>Where the worker finds its recipe (docs/recipes.md).</summary>
public sealed class RecipeOptions
{
    public const string SectionName = "Recipes";

    /// <summary>
    /// Path of the recipe file on the server (<c>Recipes__FilePath</c>). Empty: no
    /// recipe, the worker trades nothing.
    /// </summary>
    public string FilePath { get; set; } = string.Empty;

    /// <summary>
    /// The worker's own folder where it keeps a copy of every format 3 recipe it trades by, named by the file's SHA-256
    /// (docs/holding-period.md 6.2, 7). After a restart a holding bought by a recipe that is no longer the current one
    /// finds its rule there, and that rule goes on selling it by its own exits. Its parent folder must exist (on the
    /// server: the worker's state directory). Empty: no copies are kept.
    /// </summary>
    public string KeepDirectory { get; set; } = "/var/lib/stonk-worker/recipes";
}

/// <summary>
/// The worker's trading rule: the rule a recipe file names, with its numbers.
///
/// <list type="bullet">
/// <item>Applied only while DryRun is on (virtual fills). With DryRun off the file is
/// not even read and nothing is signalled: a recipe for real orders needs an
/// approval step that does not exist yet. This holds for format 3 too.</item>
/// <item>No recipe, an unreadable one, an unknown kind, version, rule type or block, a
/// number out of its range, a block combination that is not allowed, or a day outside
/// its valid dates: nothing is signalled, and one log line says why (again only when
/// the reason changes).</item>
/// <item>Format 1 recipes run their rule type's class; format 2 recipes (a block
/// combination, docs/rule-blocks.md) and format 3 recipes (a block combination with a
/// holding style, docs/holding-period.md 4.1) run the block interpreter. All are made by
/// <see cref="Recipe.CreateRule"/>.</item>
/// <item>The file is looked at once a minute and read again when it changed. While the
/// current recipe is of format 1 or 2, a new recipe (or the loss of the current one)
/// takes over only when nothing is held that the current rule bought. Until then the
/// current rule may still sell, but it buys nothing.</item>
/// <item>While the current recipe is of format 3 (docs/holding-period.md 6.2), a new one
/// takes over at once and the current rule <b>retires</b>: it sells what it bought by its
/// own exits and buys nothing. Each buy of a format 3 rule is tagged with its recipe's
/// SHA-256, so every holding is asked of the rule that bought it, and the new rule never
/// buys a symbol the retiring one holds. At most one rule retires: while it still holds
/// something, a newer recipe waits (and the current rule buys nothing), as before.</item>
/// <item>A format 3 recipe is kept under <see cref="RecipeOptions.KeepDirectory"/>, so a
/// restart finds the rule of a holding again. A holding whose rule cannot be found is
/// sold by no rule (an error line says so); <c>positions close-all</c> sells it.</item>
/// <item>A multi-day holding no rule will sell (its rule cannot be found, or its rule retired
/// and has no exit at all) is sold by the server once it has been seen that way on
/// <c>Risk:OrphanHoldingMaxDays</c> trading days after the first (docs/holding-period.md 6.2,
/// 6 and 7; H9). The first day and the count are kept in <see cref="OrphanFileName"/> under
/// <see cref="RecipeOptions.KeepDirectory"/>, so a restart does not start the count again.</item>
/// <item>A format 3 rule that judges by daily bars (a multi-day holding or a daily block)
/// does not buy, and does not sell a multi-day holding, on a day the symbol's base price
/// is not known (<see cref="PreviousCloseBasis.LastClose"/>, docs/holding-period.md 5.4):
/// nothing is bought or sold on what is not known. The backtest has the factor table and
/// does not skip those days.</item>
/// </list>
///
/// A recipe chooses a rule and its numbers only. The size of a buy comes from
/// <c>Risk:MaxSingleOrderAmount</c> (and a format 3 recipe's <c>targetPositions</c>), and
/// every signal still takes the one road (<c>OrderExecutor</c>: RiskGuard, order records,
/// DryRun gate).
/// </summary>
public sealed class RecipeStrategy : ITradingStrategy
{
    public const string StrategyName = "recipe";

    /// <summary>The file under <see cref="RecipeOptions.KeepDirectory"/> that keeps when each recipe's holdings were first seen with no rule to sell them (H9).</summary>
    public const string OrphanFileName = "orphan-holdings.json";

    private static readonly JsonSerializerOptions OrphanJson = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true };

    private readonly RecipeOptions _options;
    private readonly OrderSubmissionGate _gate;
    private readonly RiskConfig _risk;
    private readonly ILogger<RecipeStrategy> _logger;
    private readonly IRecipeUseLog? _useLog;
    private readonly HashSet<(DateOnly Date, string Sha256)> _noted = [];

    private Loaded? _active;
    private Loaded? _retiring;
    private RecipeReadResult? _waiting;
    private (bool Exists, DateTime LastWriteUtc, long Length)? _seenStamp;
    private DateTimeOffset _checkedFor = DateTimeOffset.MinValue;
    private string? _lastStatus;
    private bool _loggedDryRunOff;
    private bool _loggedKeepProblem;
    private bool _loggedWaitForRetiring;
    private readonly HashSet<string> _restoreTried = new(StringComparer.Ordinal);
    private readonly HashSet<string> _loggedOrphans = new(StringComparer.Ordinal);
    private readonly HashSet<string> _loggedUnknownBase = new(StringComparer.Ordinal);

    // Recipes (SHA-256) whose multi-day holdings no rule sells: the first day seen so, and trading days seen since (H9).
    private Dictionary<string, OrphanEntry>? _orphanDays;
    private readonly HashSet<string> _orphanSoldToday = new(StringComparer.Ordinal);

    // Symbols a rule asked to buy today, until a later bar shows the buy filled and
    // sold, or lapsed. A buy that has not filled yet is not in the balance. The recipe is
    // the format 3 recipe's SHA-256 (null for formats 1 and 2), as its holdings are tagged.
    private readonly Dictionary<string, (TimeOnly Time, string? Recipe)> _boughtToday = new(StringComparer.Ordinal);
    private DateOnly? _day;

    public RecipeStrategy(
        IOptions<RecipeOptions> options,
        OrderSubmissionGate gate,
        IOptions<RiskConfig> risk,
        ILogger<RecipeStrategy> logger,
        IRecipeUseLog? useLog = null)
    {
        _options = (options ?? throw new ArgumentNullException(nameof(options))).Value;
        _gate = gate ?? throw new ArgumentNullException(nameof(gate));
        _risk = (risk ?? throw new ArgumentNullException(nameof(risk))).Value;
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _useLog = useLog;
    }

    public string Name => StrategyName;

    /// <summary>The recipe whose rule is in use, or null.</summary>
    public Recipe? Active => _active?.Recipe;

    /// <summary>The format 3 recipe whose rule is retiring (sells what it bought, buys nothing), or null.</summary>
    public Recipe? Retiring => _retiring?.Recipe;

    public async Task<TradeSignal?> EvaluateAsync(StrategyContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        // The gate. A recipe drives virtual fills only; with DryRun off nothing is
        // read and nothing is signalled, whatever the file says.
        if (!_gate.IsDryRun)
        {
            if (!_loggedDryRunOff)
            {
                _loggedDryRunOff = true;
                _logger.LogWarning(
                    "Recipe: not applied because DryRun is off. A recipe is used only with virtual fills (DryRun on) until an approval step for real orders exists; the rule trades nothing.");
            }

            return null;
        }

        var date = context.LastBar.Date;
        if (_day != date)
        {
            _day = date;
            _boughtToday.Clear(); // orders do not outlive their day in the virtual account
            _loggedUnknownBase.Clear();
            _orphanSoldToday.Clear();
            PruneOrphanDays(context);
        }

        if (_boughtToday.TryGetValue(context.Symbol, out var bought)
            && context.LastBar.Time > bought.Time
            && context.Position is not { Quantity: > 0 })
        {
            _boughtToday.Remove(context.Symbol); // filled and sold, or lapsed
        }

        Refresh(context);

        // A holding a format 3 rule bought is asked of that rule only (docs/holding-period.md 6.2).
        if (context.Position is { Quantity: > 0 } && context.HoldingRecipe is { } owner && owner != _active?.Recipe.Sha256)
        {
            return await AskOwnerAsync(context, owner, cancellationToken).ConfigureAwait(false);
        }

        if (_active is null)
        {
            Status($"Recipe: none in use: {_waiting?.Problem ?? "no recipe read yet"}. The rule trades nothing.", warn: true);
            return null;
        }

        if (_active.Recipe.CheckDate(date) is { } outside)
        {
            Status($"Recipe: none in use: {outside}. The rule trades nothing.", warn: true);

            // Nothing new is bought. A holding left from a day it was valid (a multi-day holding, or
            // a same-day one when the flatten is off) may still be sold by its own exits.
            if (context.Position is { Quantity: > 0 }
                && Guard(_active, context, await _active.Rule.EvaluateAsync(context, cancellationToken).ConfigureAwait(false)) is { Side: OrderSide.Sell } exit)
            {
                NoteUse(context, _active.Recipe);
                return exit;
            }

            return null;
        }

        Status($"Recipe in use: {_active.Recipe.Describe()}, file={_options.FilePath}.", warn: false);
        NoteUse(context, _active.Recipe);

        var signal = Guard(_active, context, await _active.Rule.EvaluateAsync(context, cancellationToken).ConfigureAwait(false));
        if (signal is { Side: OrderSide.Buy })
        {
            if (_waiting is not null)
            {
                return null; // a change is waiting for the current rule's holdings to close: no new ones
            }

            var tag = _active.IsFormat3 ? _active.Recipe.Sha256 : null;
            _boughtToday[context.Symbol] = (context.LastBar.Time, tag);
            if (tag is not null)
            {
                signal = signal with { Recipe = tag };
            }
        }

        return signal;
    }

    /// <summary>A holding of a format 3 rule that is not the current one: its rule may sell it, nothing else happens.</summary>
    private async Task<TradeSignal?> AskOwnerAsync(StrategyContext context, string owner, CancellationToken cancellationToken)
    {
        var rule = _retiring is { } retiring && retiring.Recipe.Sha256 == owner ? retiring : Restore(owner);
        if (rule is null)
        {
            if (_loggedOrphans.Add(owner))
            {
                _logger.LogError(
                    "Recipe: holding(s) bought by recipe sha256={Sha} (first: {Symbol}) have no rule: that recipe is neither the current one nor the retiring one, and no copy was found in {Folder}. " +
                    "No rule sells them. {Orphan}Sell them sooner with 'Stonk.Worker positions close-all' (docs/holding-period.md 6.2).",
                    owner[..Math.Min(12, owner.Length)], context.Symbol, string.IsNullOrWhiteSpace(_options.KeepDirectory) ? "(no keep folder)" : _options.KeepDirectory,
                    _risk.OrphanHoldingMaxDays > 0 ? $"The server sells a multi-day one after {_risk.OrphanHoldingMaxDays} trading days (Risk:OrphanHoldingMaxDays). " : string.Empty);
            }

            return OrphanSale(context, owner, "its rule cannot be found");
        }

        NoteUse(context, rule.Recipe);
        var signal = Guard(rule, context, await rule.Rule.EvaluateAsync(context, cancellationToken).ConfigureAwait(false));
        if (signal is { Side: OrderSide.Sell })
        {
            return signal;
        }

        // A retiring rule with no exit at all never sells (6.2, 6): after OrphanHoldingMaxDays the server does.
        return rule.Rule is BlockRule { NeverSells: true } && rule == _retiring
            ? OrphanSale(context, owner, $"its rule (recipe {rule.Recipe.Id}) retired and has no exit")
            : null; // a retiring rule buys nothing
    }

    /// <summary>
    /// A multi-day holding no rule sells: counted on each trading day it is asked about, and sold at market once it has
    /// been so on <see cref="RiskConfig.OrphanHoldingMaxDays"/> trading days after the first (docs/holding-period.md 6.2,
    /// 6 and 7; H9). The sale takes the one order road like any rule's.
    /// </summary>
    private TradeSignal? OrphanSale(StrategyContext context, string owner, string why)
    {
        var maxDays = _risk.OrphanHoldingMaxDays;
        if (maxDays <= 0 || context.Position is not { Quantity: > 0 } held || context.Holding is not { } style || style == HoldingStyle.SameDay)
        {
            return null;
        }

        var days = CountOrphanDay(owner, context.LastBar.Date);
        if (days < maxDays || !_orphanSoldToday.Add(context.Symbol))
        {
            return null;
        }

        _logger.LogWarning(
            "Recipe: selling {Quantity} {Symbol} at market: no rule sells this multi-day holding ({Why}) and it has been so for {Days} trading days (Risk:OrphanHoldingMaxDays = {Max}, docs/holding-period.md 6.2).",
            held.Quantity, context.Symbol, why, days, maxDays);
        return new TradeSignal(
            context.Symbol, OrderSide.Sell, OrderType.Market, held.Quantity, null,
            $"orphan-holding: no rule sells it ({why}) for {days} trading days", context.AsOf);
    }

    /// <summary>Notes that <paramref name="owner"/>'s holdings had no selling rule on <paramref name="date"/>; returns trading days since the first such day.</summary>
    private int CountOrphanDay(string owner, DateOnly date)
    {
        var known = LoadOrphanDays();
        if (!known.TryGetValue(owner, out var entry))
        {
            entry = new OrphanEntry(date, date, 0);
        }
        else if (date > entry.LastSeen)
        {
            entry = entry with { LastSeen = date, Days = entry.Days + 1 };
        }
        else
        {
            return entry.Days;
        }

        known[owner] = entry;
        SaveOrphanDays(known);
        return entry.Days;
    }

    /// <summary>Forgets the count of a recipe that holds nothing any more, so a later retirement counts from its own first day.</summary>
    private void PruneOrphanDays(StrategyContext context)
    {
        var known = LoadOrphanDays();
        var gone = known.Keys.Where(sha => !context.Balance.Positions.Any(p => p.Quantity > 0 && p.Recipe == sha)).ToList();
        if (gone.Count == 0)
        {
            return;
        }

        foreach (var sha in gone)
        {
            known.Remove(sha);
        }

        SaveOrphanDays(known);
    }

    private Dictionary<string, OrphanEntry> LoadOrphanDays()
    {
        if (_orphanDays is not null)
        {
            return _orphanDays;
        }

        _orphanDays = new Dictionary<string, OrphanEntry>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(_options.KeepDirectory))
        {
            return _orphanDays;
        }

        var path = Path.Combine(_options.KeepDirectory, OrphanFileName);
        try
        {
            if (File.Exists(path)
                && JsonSerializer.Deserialize<Dictionary<string, OrphanEntry>>(File.ReadAllText(path), OrphanJson) is { } read)
            {
                foreach (var (sha, entry) in read)
                {
                    if (IsSha(sha) && entry is not null)
                    {
                        _orphanDays[sha] = entry;
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            _logger.LogWarning("Recipe: {File} could not be read ({Error}); days of holdings with no rule are counted again from today.", path, ex.Message);
        }

        return _orphanDays;
    }

    private void SaveOrphanDays(Dictionary<string, OrphanEntry> known)
    {
        if (string.IsNullOrWhiteSpace(_options.KeepDirectory))
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(_options.KeepDirectory);
            var path = Path.Combine(_options.KeepDirectory, OrphanFileName);
            var temporary = path + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(known, OrphanJson));
            File.Move(temporary, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            _logger.LogWarning(
                "Recipe: days of holdings with no rule could not be kept in {Folder} ({Error}); after a restart they are counted again.",
                _options.KeepDirectory, ex.Message);
        }
    }

    /// <summary>
    /// A format 3 rule that judges by daily bars waits out a day whose base price is not known (docs/holding-period.md
    /// 5.4): no buy, and no sale of a multi-day holding. Same-day exits and every other rule are not touched.
    /// </summary>
    private TradeSignal? Guard(Loaded loaded, StrategyContext context, TradeSignal? signal)
    {
        if (signal is null || !loaded.JudgesByDailyBars || context.Session.PreviousCloseBasis != PreviousCloseBasis.LastClose)
        {
            return signal;
        }

        var multiDayHolding = context.Holding is { } style && style != HoldingStyle.SameDay;
        if (signal.Side == OrderSide.Sell && !multiDayHolding)
        {
            return signal;
        }

        if (_loggedUnknownBase.Add(context.Symbol))
        {
            _logger.LogWarning(
                "Recipe: {Side} of {Symbol} by recipe {Id} is not made on {Date:yyyy-MM-dd}: the day's base price is not known (no factor table row and no morning estimate), so a judgment on daily bars waits a day (docs/holding-period.md 5.4).",
                signal.Side, context.Symbol, loaded.Recipe.Id, context.LastBar.Date);
        }

        return null;
    }

    /// <summary>Looks at the file at most once per bar minute and takes a change over when it may.</summary>
    private void Refresh(StrategyContext context)
    {
        // A retiring rule that holds nothing any more is done.
        if (_retiring is not null && !OwnsOrBuying(_retiring, context))
        {
            _logger.LogInformation("Recipe: the retiring rule of recipe {Id} (sha256={Sha}) holds nothing any more; it is done.", _retiring.Recipe.Id, _retiring.Recipe.Sha256[..12]);
            _retiring = null;
        }

        if (_checkedFor != context.AsOf)
        {
            _checkedFor = context.AsOf;
            var stamp = Stamp(_options.FilePath);
            if (_seenStamp != stamp)
            {
                _seenStamp = stamp;
                var read = RecipeFile.Read(_options.FilePath, acceptHoldingFormat: true);
                if (read.Recipe is not null && read.Recipe.Sha256 == _active?.Recipe.Sha256)
                {
                    _waiting = null; // the same recipe again (touched, or changed back)
                }
                else
                {
                    _waiting = read;
                    if (_active is not null)
                    {
                        if (_active.IsFormat3)
                        {
                            _logger.LogInformation(
                                "Recipe: the file changed ({Change}). It takes over now; the current rule ({Current}) retires: it sells what it bought by its own exits and buys nothing (docs/holding-period.md 6.2).",
                                read.Recipe?.Describe() ?? read.Problem,
                                _active.Recipe.Id);
                        }
                        else
                        {
                            _logger.LogInformation(
                                "Recipe: the file changed ({Change}). It takes over once nothing the current rule ({Current}) bought is held; until then that rule buys nothing.",
                                read.Recipe?.Describe() ?? read.Problem,
                                _active.Recipe.Id);
                        }
                    }
                }
            }
        }

        if (_waiting is null)
        {
            return;
        }

        if (_active is not null)
        {
            if (!_active.IsFormat3)
            {
                if (!IsFlat(context))
                {
                    return; // formats 1 and 2: as always, the change waits until the current rule holds nothing
                }
            }
            else if (_retiring is not null)
            {
                // At most one rule retires (6.2, 3): while it holds something, the change waits.
                if (!_loggedWaitForRetiring)
                {
                    _loggedWaitForRetiring = true;
                    _logger.LogInformation(
                        "Recipe: the new recipe waits until the retiring rule of recipe {Retiring} holds nothing; until then the current rule ({Current}) buys nothing.",
                        _retiring.Recipe.Id, _active.Recipe.Id);
                }

                return;
            }
        }

        var next = _waiting;
        var taking = next.Recipe is null ? null : Make(next.Recipe);

        // A format 3 rule that still holds (or is buying) something retires instead of being dropped (6.2, 1).
        if (_active is { IsFormat3: true } current && OwnsOrBuying(current, context))
        {
            _retiring = current;
            _logger.LogInformation(
                "Recipe: recipe {Id} (sha256={Sha}) retires: it sells what it bought by its own exits and buys nothing.",
                current.Recipe.Id, current.Recipe.Sha256[..12]);
        }

        if (taking is null)
        {
            if (next.Recipe is not null)
            {
                // RecipeFile checked the recipe, so this is not expected. Should it happen, the
                // recipe is refused like an unreadable one: no rule, nothing signalled, one line.
                _waiting = RecipeReadResult.Fail($"recipe {next.Recipe.Id} could not be made into a rule");
            }

            _active = null; // stays as the reason until the file changes
            return;
        }

        _active = taking;
        _waiting = null;
        _loggedWaitForRetiring = false;
        foreach (var symbol in _boughtToday.Where(b => b.Value.Recipe is null).Select(b => b.Key).ToList())
        {
            _boughtToday.Remove(symbol);
        }

        if (taking.IsFormat3)
        {
            Keep(taking.Recipe);
        }
    }

    private Loaded? Make(Recipe recipe)
    {
        try
        {
            return new Loaded(recipe, recipe.CreateRule(RuleSettings.FromRisk(_risk)));
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            _logger.LogError("Recipe {Id} could not be made into a rule: {Error}", recipe.Id, ex.Message);
            return null;
        }
    }

    /// <summary>
    /// After a restart: the rule of a holding bought by a recipe that is not the current one, from the kept copy, as
    /// the retiring rule (docs/holding-period.md 6.2, 7). Tried once per recipe.
    /// </summary>
    private Loaded? Restore(string sha)
    {
        if (_retiring is not null || !_restoreTried.Add(sha) || string.IsNullOrWhiteSpace(_options.KeepDirectory) || !IsSha(sha))
        {
            return null;
        }

        var read = RecipeFile.Read(Path.Combine(_options.KeepDirectory, sha + ".json"), acceptHoldingFormat: true);
        if (read.Recipe is not { } recipe || recipe.Sha256 != sha || Make(recipe) is not { } loaded)
        {
            return null;
        }

        _retiring = loaded;
        _logger.LogInformation(
            "Recipe: holdings bought by recipe {Id} (sha256={Sha}) are sold by its rule again, read from the kept copy; it retires: it sells by its own exits and buys nothing.",
            recipe.Id, sha[..12]);
        return loaded;
    }

    /// <summary>Keeps a copy of the format 3 recipe in use, named by its SHA-256, for a restart (6.2, 7).</summary>
    private void Keep(Recipe recipe)
    {
        if (string.IsNullOrWhiteSpace(_options.KeepDirectory))
        {
            return;
        }

        try
        {
            var target = Path.Combine(_options.KeepDirectory, recipe.Sha256 + ".json");
            if (File.Exists(target))
            {
                return;
            }

            var bytes = File.ReadAllBytes(_options.FilePath);
            if (bytes.Length > RecipeFile.MaxBytes || Convert.ToHexStringLower(SHA256.HashData(bytes)) != recipe.Sha256)
            {
                return; // the file changed again since it was read; the next take-over keeps that one
            }

            Directory.CreateDirectory(_options.KeepDirectory);
            var temporary = target + ".tmp";
            File.WriteAllBytes(temporary, bytes);
            File.Move(temporary, target, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            if (!_loggedKeepProblem)
            {
                _loggedKeepProblem = true;
                _logger.LogWarning(
                    "Recipe: a copy of recipe {Id} could not be kept in {Folder} ({Error}). After a restart its holdings would have no rule if the recipe changed meanwhile.",
                    recipe.Id, _options.KeepDirectory, ex.Message);
            }
        }
    }

    /// <summary>Tells the use log (the day's virtual result) which recipe trades today, once per day and recipe.</summary>
    private void NoteUse(StrategyContext context, Recipe recipe)
    {
        var key = (context.LastBar.Date, recipe.Sha256);
        if (_useLog is null || _noted.Contains(key))
        {
            return;
        }

        if (_useLog.RecipeInUse(context.LastBar.Date, recipe, context.LastBar.Time))
        {
            _noted.Add(key);
        }
    }

    /// <summary>
    /// Whether the current rule of format 1 or 2 holds nothing: no holding that is not a format 3 rule's, and no buy of
    /// it waiting. With formats 1 and 2 only, that is "nothing is held and nothing was asked to be bought", as always.
    /// </summary>
    private bool IsFlat(StrategyContext context) =>
        _boughtToday.Values.All(b => b.Recipe is not null)
        && context.Balance.Positions.All(p => p.Quantity <= 0 || p.Recipe is not null);

    /// <summary>Whether a format 3 rule still holds something.</summary>
    private static bool Owns(Loaded loaded, StrategyContext context) =>
        context.Balance.Positions.Any(p => p.Quantity > 0 && p.Recipe == loaded.Recipe.Sha256);

    /// <summary>Whether a format 3 rule still holds something, or asked to buy something today that may still fill.</summary>
    private bool OwnsOrBuying(Loaded loaded, StrategyContext context) =>
        Owns(loaded, context) || _boughtToday.Values.Any(b => b.Recipe == loaded.Recipe.Sha256);

    /// <summary>When a recipe's holdings were first seen with no rule to sell them, the last day seen, and trading days seen since the first.</summary>
    private sealed record OrphanEntry(DateOnly Since, DateOnly LastSeen, int Days);

    private static bool IsSha(string text) => text.Length == 64 && text.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'));

    private void Status(string line, bool warn)
    {
        if (line == _lastStatus)
        {
            return;
        }

        _lastStatus = line;
        if (warn)
        {
            _logger.LogWarning("{RecipeStatus}", line);
        }
        else
        {
            _logger.LogInformation("{RecipeStatus}", line);
        }
    }

    private static (bool, DateTime, long) Stamp(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return (false, default, 0);
        }

        try
        {
            var info = new FileInfo(path);
            return info.Exists ? (true, info.LastWriteTimeUtc, info.Length) : (false, default, 0);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return (false, default, -1);
        }
    }

    private sealed record Loaded(Recipe Recipe, ITradingStrategy Rule)
    {
        public bool IsFormat3 => Recipe.FormatVersion == RecipeFile.HoldingFormatVersion;

        /// <summary>A format 3 rule with a multi-day holding or a daily block judges by daily bars (4.2 to 4.4).</summary>
        public bool JudgesByDailyBars => IsFormat3
            && Rule is BlockRule { Holding: { } holding } block
            && (holding.IsMultiDay || block.Entries.Any(e => e is DailyEntryBlock));
    }
}
