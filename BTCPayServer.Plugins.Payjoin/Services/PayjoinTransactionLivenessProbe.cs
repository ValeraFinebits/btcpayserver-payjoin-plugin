using System;
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using NBitcoin;
using NBitcoin.RPC;
using NBXplorer.Models;

namespace BTCPayServer.Plugins.Payjoin.Services;

internal enum PayjoinTransactionLiveness
{
    /// <summary>The node holds the transaction or accepted it again: it can still confirm.</summary>
    Live,

    /// <summary>The node refuses the transaction: its inputs are spent elsewhere or it lost a replacement.</summary>
    Dead,

    /// <summary>The node gave no verdict (unreachable, warming up, unexpected answer).</summary>
    Unknown
}

/// <summary>
/// Tells whether an unconfirmed transaction can still confirm. The wallet index alone cannot
/// answer that: it reports a replacement only when the conflict spends a coin of a tracked
/// wallet, so a replacement that only spends the sender's coins leaves the payjoin transaction looking
/// unconfirmed forever. Handing the transaction back to the node is what the platform does for
/// its own payments (NBXplorerListener.UpdatePaymentStates), and the node's answer is the same
/// here: accepted or already held means alive, refused means replaced.
/// </summary>
internal interface IPayjoinTransactionLivenessProbe
{
    /// <param name="network">The network the transaction belongs to.</param>
    /// <param name="transaction">The unconfirmed transaction to check.</param>
    /// <param name="requireFreshLiveVerdict">
    /// When true, a remembered <see cref="PayjoinTransactionLiveness.Live"/> answer is not used and
    /// the node is asked again. Callers set it before crediting a payment that is currently not
    /// counted, so that a payment is never revived on an answer older than its retirement.
    /// </param>
    /// <param name="cancellationToken">Cancels the node request.</param>
    Task<PayjoinTransactionLiveness> ProbeAsync(BTCPayNetwork network, Transaction transaction, bool requireFreshLiveVerdict, CancellationToken cancellationToken);
}

internal sealed class PayjoinTransactionLivenessProbe : IPayjoinTransactionLivenessProbe
{
    // Same lifetime as the platform's own rebroadcast cache. Reconciliation runs every poll tick,
    // and the node should not be handed the same transaction every few seconds.
    internal static readonly TimeSpan VerdictLifetime = TimeSpan.FromMinutes(1);

    private static readonly Action<ILogger, string, Exception?> LogProbeFailed =
        LoggerMessage.Define<string>(LogLevel.Debug, new EventId(1, nameof(LogProbeFailed)),
            "Could not check whether payjoin transaction {TransactionId} is still valid");

    private readonly Func<BTCPayNetwork, Transaction, CancellationToken, Task<BroadcastResult>> _broadcastAsync;
    private readonly TimeProvider _clock;
    private readonly ILogger<PayjoinTransactionLivenessProbe> _logger;
    private readonly ConcurrentDictionary<(string CryptoCode, uint256 TransactionId), Verdict> _verdicts = new();

    public PayjoinTransactionLivenessProbe(ExplorerClientProvider explorerClientProvider, ILogger<PayjoinTransactionLivenessProbe> logger)
        : this(
            (network, transaction, cancellationToken) => explorerClientProvider.GetExplorerClient(network).BroadcastAsync(transaction, cancellationToken),
            TimeProvider.System,
            logger)
    {
        ArgumentNullException.ThrowIfNull(explorerClientProvider);
    }

    internal PayjoinTransactionLivenessProbe(
        Func<BTCPayNetwork, Transaction, CancellationToken, Task<BroadcastResult>> broadcastAsync,
        TimeProvider clock,
        ILogger<PayjoinTransactionLivenessProbe> logger)
    {
        _broadcastAsync = broadcastAsync ?? throw new ArgumentNullException(nameof(broadcastAsync));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "A node that cannot be asked gives no verdict; the caller leaves the payment as it is and asks again on the next tick.")]
    public async Task<PayjoinTransactionLiveness> ProbeAsync(BTCPayNetwork network, Transaction transaction, bool requireFreshLiveVerdict, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(network);
        ArgumentNullException.ThrowIfNull(transaction);

        var now = _clock.GetUtcNow();
        var key = (network.CryptoCode, transaction.GetHash());
        if (_verdicts.TryGetValue(key, out var remembered) &&
            now - remembered.At < VerdictLifetime &&
            (remembered.Liveness == PayjoinTransactionLiveness.Dead || !requireFreshLiveVerdict))
        {
            return remembered.Liveness;
        }

        PayjoinTransactionLiveness liveness;
        try
        {
            var result = await _broadcastAsync(network, transaction, cancellationToken).ConfigureAwait(false);
            liveness = Classify(result);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            LogProbeFailed(_logger, key.Item2.ToString(), ex);
            liveness = PayjoinTransactionLiveness.Unknown;
        }

        if (liveness == PayjoinTransactionLiveness.Unknown)
        {
            _verdicts.TryRemove(key, out _);
            return liveness;
        }

        Forget(now);
        _verdicts[key] = new Verdict(liveness, now);
        return liveness;
    }

    internal static PayjoinTransactionLiveness Classify(BroadcastResult? result)
    {
        if (result is null)
        {
            return PayjoinTransactionLiveness.Unknown;
        }

        if (result.Success || PayjoinSenderBroadcaster.IsAlreadyBroadcast(result))
        {
            return PayjoinTransactionLiveness.Live;
        }

        // The two codes the platform reads as "this payment is gone": the first when the inputs
        // are spent by a confirmed transaction or by a mempool transaction that cannot be
        // replaced, the second when the transaction loses a replacement on fee.
        return result.RPCCode is RPCErrorCode.RPC_TRANSACTION_ERROR or RPCErrorCode.RPC_TRANSACTION_REJECTED
            ? PayjoinTransactionLiveness.Dead
            : PayjoinTransactionLiveness.Unknown;
    }

    private void Forget(DateTimeOffset now)
    {
        foreach (var expired in _verdicts.Where(entry => now - entry.Value.At >= VerdictLifetime).Select(entry => entry.Key).ToArray())
        {
            _verdicts.TryRemove(expired, out _);
        }
    }

    private readonly record struct Verdict(PayjoinTransactionLiveness Liveness, DateTimeOffset At);
}
