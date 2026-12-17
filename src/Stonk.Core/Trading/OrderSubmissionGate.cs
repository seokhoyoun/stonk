namespace Stonk.Core.Trading;

/// <summary>
/// The one switch that decides whether an order may leave this program, whatever
/// broker is behind it. Orders are sent only when the operator has set
/// <c>STONK_DRY_RUN</c> (or <c>Trading:DryRun</c>) to exactly <c>false</c>. A
/// missing value, an empty value and anything that is not a boolean all mean
/// DryRun: the gate fails closed.
/// </summary>
public sealed class OrderSubmissionGate
{
    public const string EnvironmentVariable = "STONK_DRY_RUN";
    public const string SettingsKey = "Trading:DryRun";

    /// <summary>Setting of the removed KIS adapter. It is never read to decide anything.</summary>
    public const string LegacyKisEnvironmentVariable = "KIS_DRY_RUN";

    private OrderSubmissionGate(bool isDryRun, string decidedBy, IReadOnlyList<string> warnings)
    {
        IsDryRun = isDryRun;
        DecidedBy = decidedBy;
        Warnings = warnings;
    }

    /// <summary>True when no order may be sent to the broker.</summary>
    public bool IsDryRun { get; }

    /// <summary>Which setting decided it, for the start log. Never holds a secret.</summary>
    public string DecidedBy { get; }

    /// <summary>Things the operator should know (an unreadable value, a leftover legacy setting).</summary>
    public IReadOnlyList<string> Warnings { get; }

    /// <summary>A gate that blocks every order. For tests and for code that must never trade.</summary>
    public static OrderSubmissionGate DryRun { get; } = new(true, "default", []);

    /// <param name="environmentValue">Raw value of <c>STONK_DRY_RUN</c>, or null when it is not set.</param>
    /// <param name="settingsValue">Raw value of <c>Trading:DryRun</c>, or null when it is not set.</param>
    /// <param name="legacyKisValue">Raw value of <c>KIS_DRY_RUN</c>, or null when it is not set.</param>
    public static OrderSubmissionGate Parse(string? environmentValue, string? settingsValue, string? legacyKisValue)
    {
        var warnings = new List<string>();

        // The old name is ignored on purpose: a server whose environment file still
        // says KIS_DRY_RUN=false must not start sending orders through a new broker.
        if (!string.IsNullOrWhiteSpace(legacyKisValue))
        {
            warnings.Add(
                $"{LegacyKisEnvironmentVariable} is set but no longer read. Orders are controlled by {EnvironmentVariable} only; remove {LegacyKisEnvironmentVariable} from the environment file.");
        }

        var (name, raw) = !string.IsNullOrWhiteSpace(environmentValue)
            ? (EnvironmentVariable, environmentValue)
            : (SettingsKey, settingsValue);

        if (string.IsNullOrWhiteSpace(raw))
        {
            return new OrderSubmissionGate(true, "default (no value set)", warnings);
        }

        var text = raw.Trim();
        if (string.Equals(text, "false", StringComparison.OrdinalIgnoreCase))
        {
            return new OrderSubmissionGate(false, $"{name}=false", warnings);
        }

        if (string.Equals(text, "true", StringComparison.OrdinalIgnoreCase))
        {
            return new OrderSubmissionGate(true, $"{name}=true", warnings);
        }

        warnings.Add($"{name} has a value that is neither true nor false. It is treated as true: no orders are sent.");
        return new OrderSubmissionGate(true, $"{name} (unreadable value, treated as true)", warnings);
    }

    /// <summary>A gate with orders on. Only for tests of the order path.</summary>
    public static OrderSubmissionGate LiveForTests() => new(false, "test", []);
}
