using Microsoft.Extensions.Logging;
using Stonk.Core.Models;
using Stonk.Core.Trading;

namespace Stonk.Worker.Orders;

/// <summary>
/// With real orders on (DryRun off), a position the order records adjusted for a factor day this morning (split,
/// consolidation, rights day; <see cref="OrderLedger.AdjustedToday"/>) is compared with the broker's balance before a
/// buy (docs/holding-period.md 6.5). When the quantities differ the records are wrong about what the program holds, and
/// the flatten would sell the records' quantity: no new buy of that symbol for the rest of the day, and one error line.
/// Sells are never blocked. With DryRun on nothing here is asked: the virtual account is the only account then.
/// </summary>
public sealed class FactorDayQuantityCheck
{
    private readonly ILogger _logger;
    private readonly HashSet<string> _blocked = new(StringComparer.Ordinal);
    private DateOnly? _day;

    public FactorDayQuantityCheck(ILogger logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>The symbols blocked today.</summary>
    public IReadOnlyCollection<string> Blocked => _blocked;

    /// <summary>Compares the adjusted positions of the records with <paramref name="balance"/> (a broker's balance).</summary>
    public void Observe(DateOnly marketDate, OrderLedger ledger, AccountBalance balance)
    {
        ArgumentNullException.ThrowIfNull(ledger);
        ArgumentNullException.ThrowIfNull(balance);
        if (_day != marketDate)
        {
            _day = marketDate;
            _blocked.Clear();
        }

        foreach (var symbol in ledger.AdjustedToday)
        {
            if (_blocked.Contains(symbol))
            {
                continue;
            }

            var recorded = ledger.Positions.FirstOrDefault(p => string.Equals(p.Symbol, symbol, StringComparison.Ordinal))?.Quantity ?? 0;
            var broker = balance.Positions.FirstOrDefault(p => string.Equals(p.Symbol, symbol, StringComparison.Ordinal))?.Quantity ?? 0;
            if (recorded == broker)
            {
                continue;
            }

            _blocked.Add(symbol);
            _logger.LogError(
                "BUYS OF {Symbol} BLOCKED on {Date:yyyy-MM-dd}: the order records adjusted the position for a factor day to {Recorded} share(s), but the broker's balance shows {Broker}. " +
                "The flatten sells only the recorded quantity. Check the account; sells are not blocked (docs/holding-period.md 6.5).",
                symbol, marketDate, recorded, broker);
        }
    }

    /// <summary>Whether a buy of <paramref name="symbol"/> is blocked today.</summary>
    public bool BlocksBuy(string symbol, DateOnly marketDate) => _day == marketDate && _blocked.Contains(symbol);
}
