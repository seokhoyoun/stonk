using Stonk.Core.Trading.Simulation;

namespace Stonk.Worker.Virtual;

/// <summary>
/// Settings of the virtual fills ("가상 체결"): while DryRun is on, an order that
/// was not sent is filled against the broker's real minute bars with the
/// backtest's fill and cost rules, in a virtual account kept apart from the
/// real one. See docs/architecture.md.
/// </summary>
public sealed class VirtualTradingOptions
{
    public const string SectionName = "VirtualTrading";

    /// <summary>
    /// Cash the virtual account starts with. A neutral default: set it on the server
    /// (<c>VirtualTrading__InitialCash</c>). It is read only when there is no virtual
    /// account yet; to start over with another amount, move the records folder away.
    /// </summary>
    public decimal InitialCash { get; set; } = 10_000_000m;

    /// <summary>
    /// Where the virtual account and its daily results are kept. Not the folder of
    /// the real order records. Its parent folder must exist (on the server: the
    /// worker's state directory).
    /// </summary>
    public string RecordsDirectory { get; set; } = "/var/lib/stonk-worker/virtual";

    /// <summary>Commission, tax and rounding. The backtest's defaults.</summary>
    public CostSettings Costs { get; set; } = new();

    /// <summary>Ticks a market order gives up against the next bar's open. The backtest's defaults.</summary>
    public FillSettings Fills { get; set; } = new();

    /// <summary>When money from a virtual sale can pay for a virtual buy. The backtest's default.</summary>
    public SaleProceedsUse ProceedsUse { get; set; } = SaleProceedsUse.SameDay;
}
