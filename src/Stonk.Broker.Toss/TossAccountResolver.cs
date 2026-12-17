using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Stonk.Broker.Toss;

/// <summary>
/// Decides which account the account, asset and order calls use (the value of
/// the <c>X-Tossinvest-Account</c> header, an account's <c>accountSeq</c>).
///
/// - A configured account (<c>TOSS_ACCOUNT_SEQ</c>) is used as it is.
/// - Otherwise the account list is asked once: exactly one account is used.
/// - No account, or several with none configured: every account call is
///   refused, orders first of all. The program does not pick one.
///
/// Neither the account number nor the accountSeq is ever logged; only how many
/// accounts there are.
/// </summary>
internal sealed class TossAccountResolver
{
    private readonly TossApiClient _api;
    private readonly TossOptions _options;
    private readonly ILogger<TossAccountResolver> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private long? _resolved;
    private string? _refusal;

    public TossAccountResolver(TossApiClient api, IOptions<TossOptions> options, ILogger<TossAccountResolver> logger)
    {
        _api = api ?? throw new ArgumentNullException(nameof(api));
        _options = (options ?? throw new ArgumentNullException(nameof(options))).Value;
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>"configured", "the only account", or the reason no account is used. Never an identifier.</summary>
    public string Describe() =>
        _options.AccountSeqProblem is not null ? _options.AccountSeqProblem
        : _options.AccountSeq is not null ? "configured (TOSS_ACCOUNT_SEQ)"
        : _resolved is not null ? "the only account of this client"
        : _refusal ?? "not looked up yet";

    public async Task<long> GetAccountSeqAsync(CancellationToken cancellationToken)
    {
        if (_options.AccountSeqProblem is not null)
        {
            throw new TossAccountSelectionException(_options.AccountSeqProblem);
        }

        if (_options.AccountSeq is { } configured)
        {
            return configured;
        }

        if (_resolved is { } known)
        {
            return known;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_resolved is { } resolved)
            {
                return resolved;
            }

            if (_refusal is not null)
            {
                throw new TossAccountSelectionException(_refusal);
            }

            var response = await _api
                .GetAsync(TossRateLimitGroup.Account, "account list", "/api/v1/accounts", accountSeq: null, cancellationToken)
                .ConfigureAwait(false);

            var sequences = new List<long>();
            if (response.Result.ValueKind == JsonValueKind.Array)
            {
                foreach (var account in response.Result.EnumerateArray())
                {
                    if (account.TryGetProperty("accountSeq", out var seq) && seq.TryGetInt64(out var value))
                    {
                        sequences.Add(value);
                    }
                }
            }

            if (sequences.Count == 1)
            {
                _resolved = sequences[0];
                _logger.LogInformation("Toss account: using the only account of this client.");
                return sequences[0];
            }

            _refusal = sequences.Count == 0
                ? "The Toss account list is empty: there is no account to trade with. Account, balance and order calls are refused."
                : $"The Toss client has {sequences.Count} accounts and none is chosen. Set {TossOptions.AccountSeqEnvironmentVariable} to the accountSeq of the account to use. Until then account, balance and order calls are refused.";
            _logger.LogError("{Refusal}", _refusal);
            throw new TossAccountSelectionException(_refusal);
        }
        finally
        {
            _gate.Release();
        }
    }
}
