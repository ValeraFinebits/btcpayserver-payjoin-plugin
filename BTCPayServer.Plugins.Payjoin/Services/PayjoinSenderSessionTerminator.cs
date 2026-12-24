using System;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.HostedServices;
using BTCPayServer.Plugins.Payjoin.Data;
using NBitcoin;
using NBXplorer;

namespace BTCPayServer.Plugins.Payjoin.Services;

/// <summary>What ending a session's payjoin came to.</summary>
internal enum PayjoinSenderTerminalOutcome
{
    /// <summary>Nobody received the original, so the session ended and its coins are free.</summary>
    Failed,

    /// <summary>The original is already on the network, so the payment happened without payjoin.</summary>
    AlreadyPaid,

    /// <summary>
    /// The receiver may hold the signed original. The session stays live, with its coins held,
    /// until the operator pays it without payjoin or cancels it on-chain.
    /// </summary>
    AwaitingOperator,

    /// <summary>Nothing changed since the last time: the session was already waiting, or another transition won.</summary>
    Unchanged
}

/// <summary>
/// The one way a session stops when its payjoin cannot happen. It never broadcasts. The plugin
/// cannot tell whether the operator has paid the invoice another way in the meantime, over
/// Lightning or from another wallet, and paying late is easier to put right than paying twice.
/// So sending the original is the operator's decision. An original that nobody received ends
/// here and frees its coins. One the receiver may hold keeps them and waits on the Send page.
/// The receiver can broadcast that original too, so a waiting session is checked against the
/// network and completes by itself once the original shows up there.
/// </summary>
internal static class PayjoinSenderSessionTerminator
{
    internal const string NothingSentMessage = "nothing was sent and the coins are free again";

    internal static async Task<PayjoinSenderTerminalOutcome> EndAsync(
        PayjoinSenderSessionStore senderSessionStore,
        PendingTransactionService pendingTransactionService,
        ExplorerClient? explorerClient,
        Network network,
        PayjoinSenderSessionState session,
        string reason,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(senderSessionStore);
        ArgumentNullException.ThrowIfNull(session);

        if (!session.PaymentExposed)
        {
            // The conditional update loses to a dispatch that shared the original in the meantime.
            if (!senderSessionStore.CompleteSession(session.SenderSessionId,
                    PayjoinSenderSessionStatus.Failed, broadcastTransactionId: null,
                    $"{reason}; {NothingSentMessage}", requireUnshared: true))
                return PayjoinSenderTerminalOutcome.Unchanged;
            await PayjoinSenderSessionResourceReleaser
                .ReleaseAsync(pendingTransactionService, senderSessionStore, session).ConfigureAwait(false);
            return PayjoinSenderTerminalOutcome.Failed;
        }

        if (await TryCompleteAlreadyPaidAsync(senderSessionStore, pendingTransactionService, explorerClient,
                network, session, reason, cancellationToken).ConfigureAwait(false))
            return PayjoinSenderTerminalOutcome.AlreadyPaid;

        return senderSessionStore.TryAwaitOperator(session.SenderSessionId, reason)
            ? PayjoinSenderTerminalOutcome.AwaitingOperator
            : PayjoinSenderTerminalOutcome.Unchanged;
    }

    /// <summary>
    /// Completes a session whose original is already on the network. Only the receiver or
    /// somebody outside this session can have put it there.
    /// </summary>
    internal static async Task<bool> TryCompleteAlreadyPaidAsync(
        PayjoinSenderSessionStore senderSessionStore,
        PendingTransactionService pendingTransactionService,
        ExplorerClient? explorerClient,
        Network network,
        PayjoinSenderSessionState session,
        string? reason,
        CancellationToken cancellationToken)
    {
        var originalId = await FindBroadcastOriginalAsync(explorerClient, network, session, cancellationToken).ConfigureAwait(false);
        if (originalId is null)
            return false;

        PayjoinSenderSessionCloser.TryClose(senderSessionStore.CreatePersister(session.SenderSessionId));
        await PayjoinSenderSessionResourceReleaser.CompleteAsync(
            pendingTransactionService, senderSessionStore, session,
            PayjoinSenderSessionStatus.CompletedFallback, originalId.ToString(), reason).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// The session's original when the network already has it, or null when it does not or when
    /// NBXplorer cannot say. The wallet's own coins fund it, so NBXplorer tracks it whoever
    /// broadcast it. A replaced copy no longer pays anybody.
    /// </summary>
    private static async Task<uint256?> FindBroadcastOriginalAsync(
        ExplorerClient? explorerClient,
        Network network,
        PayjoinSenderSessionState session,
        CancellationToken cancellationToken)
    {
        if (explorerClient is null || session.OriginalTransactionHex is null)
            return null;

        try
        {
            var originalId = Transaction.Parse(session.OriginalTransactionHex, network).GetHash();
            var known = await explorerClient.GetTransactionAsync(originalId, cancellationToken).ConfigureAwait(false);
            return known is { ReplacedBy: null } ? originalId : null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is FormatException or NBXplorer.Models.NBXplorerException or OperationCanceledException
                                   or System.Net.Http.HttpRequestException or TimeoutException)
        {
            // No answer is not a payment: the session waits, and the next sweep asks again.
            return null;
        }
    }
}
