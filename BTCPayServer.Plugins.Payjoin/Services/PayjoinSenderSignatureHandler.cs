using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Data;
using BTCPayServer.HostedServices;
using BTCPayServer.Plugins.Payjoin.Data;
using Microsoft.Extensions.Logging;
using NBitcoin;
using NBXplorer;
using Payjoin;

namespace BTCPayServer.Plugins.Payjoin.Services;

/// <summary>
/// Takes a signature collected off the server and moves the payjoin session on. Two rounds arrive
/// here: the signed original, which starts the session, and the signed proposal, which completes
/// it.
///
/// The poller is the sole driver: it recovers signatures after restarts and observes cancellation
/// and expiry without depending on in-memory events or racing a separate signature listener.
/// </summary>
internal sealed class PayjoinSenderSignatureHandler(
    PayjoinSenderSessionStore senderSessionStore,
    PendingTransactionService pendingTransactionService,
    BTCPayNetworkProvider networkProvider,
    ExplorerClientProvider explorerClientProvider,
    ILogger<PayjoinSenderSignatureHandler> logger)
{
    private static readonly Action<ILogger, string, Exception?> LogSessionStarted =
        LoggerMessage.Define<string>(LogLevel.Information, new EventId(1, nameof(LogSessionStarted)),
            "Payjoin sender session {SenderSessionId} received its signed original and is now live");
    private static readonly Action<ILogger, string, string, Exception?> LogProposalBroadcast =
        LoggerMessage.Define<string, string>(LogLevel.Information, new EventId(2, nameof(LogProposalBroadcast)),
            "Payjoin sender session {SenderSessionId} broadcast the signed proposal {TransactionId}");
    private static readonly Action<ILogger, string, Exception?> LogSignatureHandlingFailed =
        LoggerMessage.Define<string>(LogLevel.Warning, new EventId(3, nameof(LogSignatureHandlingFailed)),
            "Payjoin sender session {SenderSessionId} could not use the collected signature");
    private static readonly Action<ILogger, string, Exception?> LogBroadcastRefused =
        LoggerMessage.Define<string>(LogLevel.Warning, new EventId(5, nameof(LogBroadcastRefused)),
            "Payjoin sender session {SenderSessionId} could not broadcast; it retries next tick");
    private static readonly Action<ILogger, string, string, Exception?> LogSessionAbandoned =
        LoggerMessage.Define<string, string>(LogLevel.Warning, new EventId(4, nameof(LogSessionAbandoned)),
            "Payjoin sender session {SenderSessionId} will not complete as a payjoin: {Reason}");
    private static readonly Action<ILogger, string, string?, Exception?> LogOriginalAlreadyBroadcast =
        LoggerMessage.Define<string, string?>(LogLevel.Information, new EventId(6, nameof(LogOriginalAlreadyBroadcast)),
            "Payjoin sender session {SenderSessionId} was paid without payjoin: its original {TransactionId} is already on the network");

    private readonly PayjoinSenderSessionStore _senderSessionStore = senderSessionStore;
    private readonly PendingTransactionService _pendingTransactionService = pendingTransactionService;
    private readonly BTCPayNetworkProvider _networkProvider = networkProvider;
    private readonly ExplorerClientProvider _explorerClientProvider = explorerClientProvider;
    private readonly ILogger<PayjoinSenderSignatureHandler> _logger = logger;

    /// <summary>
    /// Brings every waiting session back in line with the pending transaction it waits on. This
    /// recovers a signature whose event was lost, and it ends a session whose transaction the
    /// operator cancelled or let expire, instead of leaving it to wait for ever.
    /// </summary>
    internal async Task ReconcileAsync(CancellationToken cancellationToken)
    {
        // The first two sweeps can touch the network (a proposal broadcast, a look for the
        // original), so each session runs its own guarded task and one slow session does not
        // delay the rest.
        await Parallel.ForEachAsync(_senderSessionStore.GetSessionsAwaitingSignature(),
            PayjoinSenderSessionLock.WorkerOptions(cancellationToken),
            async (session, token) => await ReconcileGuardedAsync(session, ReconcileSessionAsync, token).ConfigureAwait(false)).ConfigureAwait(false);

        await Parallel.ForEachAsync(_senderSessionStore.GetLiveSessionsWithCoinReservations(),
            PayjoinSenderSessionLock.WorkerOptions(cancellationToken),
            async (session, token) => await ReconcileGuardedAsync(session, ReconcileReservationAsync, token).ConfigureAwait(false)).ConfigureAwait(false);

        // A run that crashed between completing a session and releasing its rows left them
        // holding coins for a session that is over. Finish those releases here.
        foreach (var session in _senderSessionStore.GetSessionsWithDanglingResources())
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await PayjoinSenderSessionResourceReleaser
                    .ReleaseAsync(_pendingTransactionService, _senderSessionStore, session).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is InvalidOperationException
                                       or Microsoft.EntityFrameworkCore.DbUpdateException)
            {
                LogSignatureHandlingFailed(_logger, session.SenderSessionId, ex);
            }
        }
    }

    private async Task ReconcileGuardedAsync(
        PayjoinSenderSessionState session,
        Func<PayjoinSenderSessionState, CancellationToken, Task> reconcile,
        CancellationToken cancellationToken)
    {
        try
        {
            var lease = await _senderSessionStore.TryLockSessionAsync(session.SenderSessionId, cancellationToken).ConfigureAwait(false);
            if (lease is null)
                return;
            await using var ownership = lease.ConfigureAwait(false);
            if (!_senderSessionStore.TryGetSession(session.SenderSessionId, out var current) || current is null ||
                current.Cancelling || current.Status != session.Status || current.PendingTransactionId != session.PendingTransactionId ||
                current.CoinReservationTransactionId != session.CoinReservationTransactionId)
                return;
            await reconcile(current, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is InvalidOperationException or UniffiException or FormatException
                                   or PayjoinSenderBroadcastException or System.Net.Http.HttpRequestException
                                   or Microsoft.EntityFrameworkCore.DbUpdateException or System.Data.Common.DbException or TimeoutException
                                   or Microsoft.EntityFrameworkCore.Storage.RetryLimitExceededException)
        {
            // One session must not stop the sweep: the others are waiting on their own
            // transactions and have nothing to do with this failure.
            LogSignatureHandlingFailed(_logger, session.SenderSessionId, ex);
        }
    }

    /// <summary>
    /// Follows what the operator does to a session's coin reservation on BTCPay's own screen.
    /// The reservation is the signed plain payment, so a manual broadcast there is the fallback
    /// happening by hand. Cancellation never authorizes a broadcast. An exposed payment
    /// cannot be safely dropped, so it retains its session and outpoint ownership.
    /// </summary>
    private async Task ReconcileReservationAsync(PayjoinSenderSessionState session, CancellationToken cancellationToken)
    {
        if (session.CoinReservationTransactionId is null)
        {
            return;
        }

        var reservation = await _pendingTransactionService.GetPendingTransaction(
            new PendingTransactionService.PendingTransactionFullId(
                PayjoinConstants.BitcoinCode,
                session.StoreId,
                session.CoinReservationTransactionId)).ConfigureAwait(false);
        if (reservation is null)
        {
            return;
        }

        switch (reservation.State)
        {
            case PendingTransactionState.Broadcast:
                // The operator broadcast the plain payment by hand, so the payjoin is over and
                // the fallback has happened.
                PayjoinSenderSessionCloser.TryClose(_senderSessionStore.CreatePersister(session.SenderSessionId));
                await PayjoinSenderSessionResourceReleaser.CompleteAsync(
                    _pendingTransactionService, _senderSessionStore, session,
                    PayjoinSenderSessionStatus.CompletedFallback,
                    reservation.TransactionId ?? reservation.NoSignatureTransactionId,
                    failureMessage: null).ConfigureAwait(false);
                break;
            case PendingTransactionState.Cancelled:
                await PayjoinSenderSessionResourceReleaser.CancelUnsharedAsync(
                    _pendingTransactionService, _senderSessionStore, session).ConfigureAwait(false);
                break;
            case PendingTransactionState.Expired:
                await EndSessionAsync(session, "the reserved payment expired", cancellationToken).ConfigureAwait(false);
                break;
            case PendingTransactionState.Invalidated:
                // Something else spent the coins. When that something is this session's own
                // payjoin, the session has already completed and the terminal guard makes this
                // a no-op; a genuine outside spend ends the session with nothing to broadcast.
                await PayjoinSenderSessionResourceReleaser.CompleteAsync(
                    _pendingTransactionService, _senderSessionStore, session,
                    PayjoinSenderSessionStatus.Failed,
                    broadcastTransactionId: null,
                    "another transaction spent the coins this session committed").ConfigureAwait(false);
                break;
            case PendingTransactionState.Pending:
            case PendingTransactionState.Signed:
                break;
        }
    }

    private async Task ReconcileSessionAsync(PayjoinSenderSessionState session, CancellationToken cancellationToken)
    {
        {
            if (session.PendingTransactionId is null)
            {
                await EndSessionAsync(session, session.FailureMessage ?? "the session records no pending transaction", cancellationToken).ConfigureAwait(false);
                return;
            }

            var pendingTransaction = await _pendingTransactionService.GetPendingTransaction(
                new PendingTransactionService.PendingTransactionFullId(
                    PayjoinConstants.BitcoinCode,
                    session.StoreId,
                    session.PendingTransactionId)).ConfigureAwait(false);
            if (session.AwaitsOperator && pendingTransaction?.State is not PendingTransactionState.Broadcast)
            {
                // The payjoin is over. All that can still happen without the operator is that
                // the original shows up on the network.
                await EndSessionAsync(session, session.FailureMessage!, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (pendingTransaction is null)
            {
                await EndSessionAsync(session, "the pending transaction no longer exists", cancellationToken).ConfigureAwait(false);
                return;
            }

            switch (pendingTransaction.State)
            {
                case PendingTransactionState.Signed:
                    await HandleSignedAsync(session, pendingTransaction, cancellationToken).ConfigureAwait(false);
                    break;
                case PendingTransactionState.Broadcast:
                    // Someone broadcast it from BTCPay's own screen. Which transaction that was
                    // decides the outcome: the original is the fallback, and the proposal is the
                    // payjoin itself.
                    await CompleteFromExternalBroadcastAsync(session, pendingTransaction).ConfigureAwait(false);
                    break;
                case PendingTransactionState.Cancelled:
                    // Cancelling the second signature ends the payjoin, but the receiver already
                    // holds the original, so that payment still needs a decision.
                    if (!await PayjoinSenderSessionResourceReleaser.CancelUnsharedAsync(
                            _pendingTransactionService, _senderSessionStore, session).ConfigureAwait(false))
                        await EndSessionAsync(session, "the signing request was cancelled", cancellationToken).ConfigureAwait(false);
                    break;
                case PendingTransactionState.Expired:
                    await EndSessionAsync(session, "the transaction expired before it was signed", cancellationToken).ConfigureAwait(false);
                    break;
                case PendingTransactionState.Invalidated:
                    await EndSessionAsync(session, "another transaction spent the same coins", cancellationToken).ConfigureAwait(false);
                    break;
                case PendingTransactionState.Pending:
                    // Core stamps the expiry on the row but its own sweep never marks rows
                    // Expired: the sweep lives on an event loop core never starts. Enforce the
                    // window here, or a forgotten signing request holds its coins for ever.
                    if (pendingTransaction.Expiry is { } expiry && expiry <= DateTimeOffset.UtcNow)
                    {
                        await _pendingTransactionService.CancelPendingTransaction(
                            new PendingTransactionService.PendingTransactionFullId(
                                PayjoinConstants.BitcoinCode,
                                session.StoreId,
                                session.PendingTransactionId!)).ConfigureAwait(false);
                        await EndSessionAsync(session, "the transaction expired before it was signed", cancellationToken).ConfigureAwait(false);
                    }

                    break;
            }
        }
    }

    internal async Task HandleSignedAsync(
        PayjoinSenderSessionState session,
        PendingTransaction pendingTransaction,
        CancellationToken cancellationToken)
    {
        // ReconcileGuardedAsync owns the session lock throughout this operation. Match the
        // exact signing request as well as status: AwaitingSignature is reused for both rounds.
        if (!_senderSessionStore.TryGetSession(session.SenderSessionId, out var current) ||
            current is null ||
            current.Status != PayjoinSenderSessionStatus.AwaitingSignature ||
            current.PendingTransactionId != pendingTransaction.Id ||
            pendingTransaction.State != PendingTransactionState.Signed)
        {
            return;
        }

        try
        {
            var network = _networkProvider.GetNetwork<BTCPayNetwork>(PayjoinConstants.BitcoinCode)
                ?? throw new InvalidOperationException("BTC network not available");
            var signedPsbt = LoadSignedPsbt(pendingTransaction, network.NBitcoinNetwork);

            if (current.Events.Length == 0)
            {
                StartSession(current, signedPsbt);
            }
            else
            {
                await BroadcastProposalAsync(current, signedPsbt, network, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (PayjoinSenderBroadcastException ex)
        {
            // The transaction is signed and valid as far as this plugin can tell, so the node
            // refusing it now is not a reason to throw the payjoin away. The session stays where
            // it is and the next sweep tries again.
            LogBroadcastRefused(_logger, session.SenderSessionId, ex);
        }
        catch (SenderPersistedException ex) when (ex is SenderPersistedException.Storage or SenderPersistedException.Transient)
        {
            LogSignatureHandlingFailed(_logger, session.SenderSessionId, ex);
        }
        catch (Exception ex) when (ex is InvalidOperationException or UniffiException or FormatException)
        {
            LogSignatureHandlingFailed(_logger, session.SenderSessionId, ex);
            await EndSessionAsync(session, ex.Message, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The first round: the signed original exists, so the rust-payjoin sender can finally be
    /// built. Saving its state moves the session to Pending and the poller takes over.
    /// </summary>
    private void StartSession(PayjoinSenderSessionState session, PSBT signedPsbt)
    {
        // rust-payjoin needs the original complete, because the receiver gets it as the fallback.
        if (!signedPsbt.TryFinalize(out var errors))
        {
            throw new InvalidOperationException($"the signed original could not be finalized: {string.Join("; ", errors.Select(e => e.ToString()))}");
        }

        var bootstrapPersister = new CapturingSenderSessionPersister();
        using (var uri = global::Payjoin.Uri.Parse(session.Bip21))
        using (var pjUri = uri.CheckPjSupported())
        using (var senderBuilder = new SenderBuilder(signedPsbt.ToBase64(), pjUri))
        using (var transition = senderBuilder.BuildRecommended(PayjoinSenderService.ResolveMinFeeRate(session.FeeRateSatPerKwu)))
        {
            using var sender = transition.Save(bootstrapPersister);
        }

        if (!_senderSessionStore.StartSignedSession(
                session.SenderSessionId,
                bootstrapPersister.Load(),
                signedPsbt.ExtractTransaction().ToHex()))
        {
            return;
        }

        // The signed row stays open on purpose: the store just made it the session's coin
        // reservation, so core keeps its outpoints away from ordinary sends, and its broadcast
        // button doubles as the operator's manual fallback. The session's terminal transition
        // releases the row.
        LogSessionStarted(_logger, session.SenderSessionId, null);
    }

    /// <summary>
    /// The second round: the receiver's proposal came back signed, so it can go to the network.
    /// </summary>
    private async Task BroadcastProposalAsync(
        PayjoinSenderSessionState session,
        PSBT signedPsbt,
        BTCPayNetwork network,
        CancellationToken cancellationToken)
    {
        if (!signedPsbt.TryFinalize(out var errors))
        {
            throw new InvalidOperationException($"the signed proposal could not be finalized: {string.Join("; ", errors.Select(e => e.ToString()))}");
        }

        var transaction = signedPsbt.ExtractTransaction();
        if (!_senderSessionStore.TryMarkPaymentExposed(session.SenderSessionId))
            return;
        var explorerClient = _explorerClientProvider.GetExplorerClient(network);
        string transactionId;
        try
        {
            transactionId = await PayjoinSenderBroadcaster
                .BroadcastAsync(explorerClient, transaction, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (PayjoinSenderBroadcastException ex) when (ex.Permanent)
        {
            // The payjoin can never be accepted, most likely because the receiver's input was
            // spent in the meantime. The original spends only this wallet's coins, so the
            // operator can still pay with it.
            await EndSessionAsync(session, $"the payjoin transaction was refused: {ex.Message}", cancellationToken).ConfigureAwait(false);
            return;
        }

        LogProposalBroadcast(_logger, session.SenderSessionId, transactionId, null);
        await PayjoinSenderSessionResourceReleaser.CompleteAsync(
            _pendingTransactionService, _senderSessionStore, session,
            PayjoinSenderSessionStatus.CompletedPayjoin,
            transactionId,
            failureMessage: null).ConfigureAwait(false);
    }

    private async Task CompleteFromExternalBroadcastAsync(PayjoinSenderSessionState session, PendingTransaction pendingTransaction)
    {
        var isProposal = session.Events.Length > 0;
        await PayjoinSenderSessionResourceReleaser.CompleteAsync(
            _pendingTransactionService, _senderSessionStore, session,
            isProposal ? PayjoinSenderSessionStatus.CompletedPayjoin : PayjoinSenderSessionStatus.CompletedFallback,
            pendingTransaction.TransactionId ?? pendingTransaction.NoSignatureTransactionId,
            failureMessage: null).ConfigureAwait(false);
    }

    /// <summary>
    /// Ends the payjoin of a session that will never get the signature it waits for, through the
    /// shared terminator. Nothing is broadcast.
    /// </summary>
    private async Task EndSessionAsync(PayjoinSenderSessionState session, string reason, CancellationToken cancellationToken)
    {
        var network = _networkProvider.GetNetwork<BTCPayNetwork>(PayjoinConstants.BitcoinCode)
            ?? throw new InvalidOperationException("BTC network not available");
        var outcome = await PayjoinSenderSessionTerminator.EndAsync(
            _senderSessionStore,
            _pendingTransactionService,
            _explorerClientProvider.GetExplorerClient(network),
            network.NBitcoinNetwork,
            session,
            reason,
            cancellationToken).ConfigureAwait(false);
        if (outcome == PayjoinSenderTerminalOutcome.AlreadyPaid)
            LogOriginalAlreadyBroadcast(_logger, session.SenderSessionId, session.OriginalTransactionId, null);
        else if (outcome != PayjoinSenderTerminalOutcome.Unchanged)
            LogSessionAbandoned(_logger, session.SenderSessionId, reason, null);
    }

    /// <summary>
    /// Rebuilds the effective PSBT the way BTCPay's own pending-transaction screen does: start
    /// from the stored PSBT and combine every collected signature onto it.
    /// </summary>
    internal static PSBT LoadSignedPsbt(PendingTransaction pendingTransaction, Network network)
    {
        var blob = pendingTransaction.GetBlob()
            ?? throw new InvalidOperationException("the pending transaction carries no data");
        var psbt = PSBT.Parse(blob.PSBT, network);
        foreach (var collected in blob.CollectedSignatures)
        {
            psbt = psbt.Combine(PSBT.Parse(collected.ReceivedPSBT, network));
        }

        return psbt;
    }
}
