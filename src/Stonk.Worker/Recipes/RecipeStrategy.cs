using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Stonk.Core.Interfaces;
using Stonk.Core.Models;
using Stonk.Core.Rules;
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
}

/// <summary>
/// The worker's trading rule: the rule a recipe file names, with its numbers.
///
/// <list type="bullet">
/// <item>Applied only while DryRun is on (virtual fills). With DryRun off the file is
/// not even read and nothing is signalled: a recipe for real orders needs an
/// approval step that does not exist yet.</item>
/// <item>No recipe, an unreadable one, an unknown kind, version, rule type or block, a
/// number out of its range, a block combination that is not allowed, or a day outside
/// its valid dates: nothing is signalled, and one log line says why (again only when
/// the reason changes).</item>
/// <item>Format 1 recipes run their rule type's class; format 2 recipes (a block
/// combination, docs/rule-blocks.md) run the block interpreter. Both are made by
/// <see cref="Recipe.CreateRule"/>; this class does not tell them apart.</item>
/// <item>The file is looked at once a minute and read again when it changed. A new
/// recipe (or the loss of the current one) takes over only when nothing is held
/// that the current rule bought. Until then the current rule may still sell, but
/// it buys nothing.</item>
/// </list>
///
/// A recipe chooses a rule and its numbers only. The size of a buy comes from
/// <c>Risk:MaxSingleOrderAmount</c>, and every signal still takes the one road
/// (<c>OrderExecutor</c>: RiskGuard, order records, DryRun gate).
/// </summary>
public sealed class RecipeStrategy : ITradingStrategy
{
    public const string StrategyName = "recipe";

    private readonly RecipeOptions _options;
    private readonly OrderSubmissionGate _gate;
    private readonly RiskConfig _risk;
    private readonly ILogger<RecipeStrategy> _logger;
    private readonly IRecipeUseLog? _useLog;
    private (DateOnly Date, string Sha256)? _noted;

    private Loaded? _active;
    private RecipeReadResult? _waiting;
    private (bool Exists, DateTime LastWriteUtc, long Length)? _seenStamp;
    private DateTimeOffset _checkedFor = DateTimeOffset.MinValue;
    private string? _lastStatus;
    private bool _loggedDryRunOff;

    // Symbols the current rule asked to buy today, until a later bar shows the buy
    // filled and sold, or lapsed. A buy that has not filled yet is not in the balance.
    private readonly Dictionary<string, TimeOnly> _boughtToday = new(StringComparer.Ordinal);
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
        }

        if (_boughtToday.TryGetValue(context.Symbol, out var boughtOn)
            && context.LastBar.Time > boughtOn
            && context.Position is not { Quantity: > 0 })
        {
            _boughtToday.Remove(context.Symbol); // filled and sold, or lapsed
        }

        Refresh(context);

        if (_active is null)
        {
            Status($"Recipe: none in use: {_waiting?.Problem ?? "no recipe read yet"}. The rule trades nothing.", warn: true);
            return null;
        }

        if (_active.Recipe.CheckDate(date) is { } outside)
        {
            Status($"Recipe: none in use: {outside}. The rule trades nothing.", warn: true);

            // Nothing new is bought. A holding left from a day it was valid (only when the
            // flatten is off) may still be sold by its own exits.
            if (context.Position is { Quantity: > 0 }
                && await _active.Rule.EvaluateAsync(context, cancellationToken).ConfigureAwait(false) is { Side: OrderSide.Sell } exit)
            {
                NoteUse(context);
                return exit;
            }

            return null;
        }

        Status($"Recipe in use: {_active.Recipe.Describe()}, file={_options.FilePath}.", warn: false);
        NoteUse(context);

        var signal = await _active.Rule.EvaluateAsync(context, cancellationToken).ConfigureAwait(false);
        if (signal is { Side: OrderSide.Buy })
        {
            if (_waiting is not null)
            {
                return null; // a change is waiting for the current rule's holdings to close: no new ones
            }

            _boughtToday[context.Symbol] = context.LastBar.Time;
        }

        return signal;
    }

    /// <summary>Looks at the file at most once per bar minute and takes a change over when it may.</summary>
    private void Refresh(StrategyContext context)
    {
        if (_checkedFor != context.AsOf)
        {
            _checkedFor = context.AsOf;
            var stamp = Stamp(_options.FilePath);
            if (_seenStamp != stamp)
            {
                _seenStamp = stamp;
                var read = RecipeFile.Read(_options.FilePath);
                if (read.Recipe is not null && read.Recipe.Sha256 == _active?.Recipe.Sha256)
                {
                    _waiting = null; // the same recipe again (touched, or changed back)
                }
                else
                {
                    _waiting = read;
                    if (_active is not null)
                    {
                        _logger.LogInformation(
                            "Recipe: the file changed ({Change}). It takes over once nothing the current rule ({Current}) bought is held; until then that rule buys nothing.",
                            read.Recipe?.Describe() ?? read.Problem,
                            _active.Recipe.Id);
                    }
                }
            }
        }

        if (_waiting is null || (_active is not null && !IsFlat(context)))
        {
            return;
        }

        var next = _waiting;
        if (next.Recipe is null)
        {
            _active = null; // stays as the reason until the file changes
            return;
        }

        ITradingStrategy rule;
        try
        {
            rule = next.Recipe.CreateRule(RuleSettings.FromRisk(_risk));
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            // RecipeFile checked the recipe, so this is not expected. Should it happen, the
            // recipe is refused like an unreadable one: no rule, nothing signalled, one line.
            _waiting = RecipeReadResult.Fail($"recipe {next.Recipe.Id} could not be made into a rule: {ex.Message}");
            _active = null;
            return;
        }

        _active = new Loaded(next.Recipe, rule);
        _waiting = null;
        _boughtToday.Clear();
    }

    /// <summary>Tells the use log (the day's virtual result) which recipe trades today, once per day and recipe.</summary>
    private void NoteUse(StrategyContext context)
    {
        var recipe = _active!.Recipe;
        var key = (context.LastBar.Date, recipe.Sha256);
        if (_useLog is null || _noted == key)
        {
            return;
        }

        if (_useLog.RecipeInUse(context.LastBar.Date, recipe, context.LastBar.Time))
        {
            _noted = key;
        }
    }

    private bool IsFlat(StrategyContext context) =>
        _boughtToday.Count == 0 && context.Balance.Positions.All(p => p.Quantity <= 0);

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

    private sealed record Loaded(Recipe Recipe, ITradingStrategy Rule);
}
