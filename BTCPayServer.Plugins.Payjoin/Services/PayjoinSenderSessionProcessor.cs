using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Abstractions;
using BTCPayServer.Data;
using BTCPayServer.HostedServices;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.Payjoin.Data;
using BTCPayServer.Services.Invoices;
using BTCPayServer.Services.Stores;
using Microsoft.Extensions.Logging;
using NBitcoin;
using NBXplorer;
using Payjoin;
using SystemUri = System.Uri;

namespace BTCPayServer.Plugins.Payjoin.Services;

public interface IPayjoinSenderSessionProcessor
{
    Task ProcessTickAsync(CancellationToken stoppingToken);

    Task<PayjoinSenderCancelResult> CancelAsync(string storeId, string senderSessionId, CancellationToken cancellationToken);
    Task<PayjoinSenderCancelResult> PayNowAsync(string storeId, string senderSessionId, CancellationToken cancellationToken);
    Task<PayjoinSenderCancelResult> CloseWithoutPayingAsync(string storeId, string senderSessionId, CancellationToken cancellationToken);

    /// <summary>True once the original may have left this server, even if its response was lost.</summary>
    bool HasBeenShared(string senderSessionId);
}

/// <summary>The outcome of an operator's request to stop a session.</summary>
public sealed record PayjoinSenderCancelResult(bool Success, string? BroadcastTransactionId, string? Error)
{
    /// <summary>The payjoin was abandoned and the plain payment went out instead.</summary>
    public static PayjoinSenderCancelResult Broadcast(string transactionId) => new(true, transactionId, null);

    /// <summary>Nothing had reached the network, so the session simply ended.</summary>
    public static PayjoinSenderCancelResult Dropped() => new(true, null, null);

    /// <summary>The session ended without a broadcast, though the receiver may hold the signed original.</summary>
    public static PayjoinSenderCancelResult Closed() => new(true, null, null) { ClosedWithoutPaying = true };

    public bool ClosedWithoutPaying { get; init; }

    public static PayjoinSenderCancelResult Failed(string error) => new(false, null, error);
}

/// <summary>
/// Drives every pending sender session one step per tick through the rust-payjoin sender state
/// machine: post the original PSBT, poll for the receiver's proposal, and sign and broadcast the
/// proposal when it arrives. It never broadcasts the original on its own: when the payjoin does
/// not complete, a payment the receiver may hold waits for the operator. Every transition
/// persists to the session's event log first, so a restart replays the log and resumes exactly
/// where the previous run stopped.
/// </summary>
internal sealed class PayjoinSenderSessionProcessor(
    PayjoinSenderSessionStore senderSessionStore,
    IPayjoinReceiverRelayRequestSender relayRequestSender,
    BTCPayNetworkProvider networkProvider,
    StoreRepository storeRepository,
    PaymentMethodHandlerDictionary handlers,
    ExplorerClientProvider explorerClientProvider,
    PendingTransactionService pendingTransactionService,
    PayjoinSenderSignatureHandler signatureHandler,
    ILogger<PayjoinSenderSessionProcessor> logger,
    PayjoinSenderSigningRequestService signingRequests) : IPayjoinSenderSessionProcessor
{
    private static readonly Action<ILogger, string, Exception?> LogSenderSessionFailed =
        LoggerMessage.Define<string>(LogLevel.Warning, new EventId(1, nameof(LogSenderSessionFailed)),
            "Payjoin sender session {SenderSessionId} failed");
    private static readonly Action<ILogger, string, Exception?> LogSenderSessionTransient =
        LoggerMessage.Define<string>(LogLevel.Debug, new EventId(2, nameof(LogSenderSessionTransient)),
            "Payjoin sender session {SenderSessionId} hit a transient error; it retries next tick");
    private static readonly Action<ILogger, string, string, Exception?> LogSenderSessionBroadcast =
        LoggerMessage.Define<string, string>(LogLevel.Information, new EventId(3, nameof(LogSenderSessionBroadcast)),
            "Payjoin sender session {SenderSessionId} broadcast {TransactionId}");
    private static readonly Action<ILogger, string, string, Exception?> LogProposalAwaitingSignature =
        LoggerMessage.Define<string, string>(LogLevel.Information, new EventId(5, nameof(LogProposalAwaitingSignature)),
            "Payjoin sender session {SenderSessionId} needs a second signature on pending transaction {PendingTransactionId}");
    private static readonly Action<ILogger, string, string, Exception?> LogAwaitingOperator =
        LoggerMessage.Define<string, string>(LogLevel.Warning, new EventId(6, nameof(LogAwaitingOperator)),
            "Payjoin sender session {SenderSessionId} did not complete as a payjoin and waits for the operator to pay it without payjoin or close it: {Reason}");
    private static readonly Action<ILogger, string, string?, Exception?> LogOriginalAlreadyBroadcast =
        LoggerMessage.Define<string, string?>(LogLevel.Information, new EventId(7, nameof(LogOriginalAlreadyBroadcast)),
            "Payjoin sender session {SenderSessionId} was paid without payjoin: its original {TransactionId} is already on the network");

    internal const string ClosedWithoutPayingMessage =
        "the operator closed the payment without sending it; the receiver may still hold the signed payment and can still broadcast it";

    private readonly PayjoinSenderSessionStore _senderSessionStore = senderSessionStore;
    private readonly IPayjoinReceiverRelayRequestSender _relayRequestSender = relayRequestSender;
    private readonly BTCPayNetworkProvider _networkProvider = networkProvider;
    private readonly StoreRepository _storeRepository = storeRepository;
    private readonly PaymentMethodHandlerDictionary _handlers = handlers;
    private readonly ExplorerClientProvider _explorerClientProvider = explorerClientProvider;
    private readonly PendingTransactionService _pendingTransactionService = pendingTransactionService;
    private readonly PayjoinSenderSignatureHandler _signatureHandler = signatureHandler;
    private readonly PayjoinSenderSigningRequestService _signingRequests = signingRequests;
    private readonly ILogger<PayjoinSenderSessionProcessor> _logger = logger;

    public async Task ProcessTickAsync(CancellationToken stoppingToken)
    {
        // Sessions waiting for an off-server signature come first. Their signature arrives as an
        // in-memory event that a restart can lose, and a cancelled or expired transaction sends
        // no event at all, so this sweep is what makes the off-server path reliable.
        await _signatureHandler.ReconcileAsync(stoppingToken).ConfigureAwait(false);

        // Each session runs its own guarded task: sessions advance independently, and one
        // session's long relay poll must not delay every session behind it.
        await Parallel.ForEachAsync(_senderSessionStore.GetPendingSessions(),
            PayjoinSenderSessionLock.WorkerOptions(stoppingToken),
            async (session, token) => await ProcessSessionGuardedAsync(session, token).ConfigureAwait(false)).ConfigureAwait(false);
    }

    internal async Task ProcessSessionGuardedAsync(PayjoinSenderSessionState session, CancellationToken stoppingToken)
    {
        try
        {
            var lease = await _senderSessionStore.TryLockSessionAsync(session.SenderSessionId, stoppingToken).ConfigureAwait(false);
            if (lease is null)
                return;
            await using var ownership = lease.ConfigureAwait(false);
            if (!_senderSessionStore.TryGetSession(session.SenderSessionId, out var current) ||
                current is null || current.Status != PayjoinSenderSessionStatus.Pending)
                return;
            await ProcessSessionCoreGuardedAsync(current, stoppingToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is System.Data.Common.DbException or TimeoutException
                                   or Microsoft.EntityFrameworkCore.DbUpdateException
                                   or Microsoft.EntityFrameworkCore.Storage.RetryLimitExceededException
                                   or System.Transactions.TransactionException)
        {
            // Acquisition and reload failures must not end a session or stop sibling work.
            LogSenderSessionTransient(_logger, session.SenderSessionId, ex);
        }
    }

    private async Task ProcessSessionCoreGuardedAsync(PayjoinSenderSessionState session, CancellationToken stoppingToken)
    {
        try
        {
            await ProcessSessionAsync(session, stoppingToken).ConfigureAwait(false);
        }
        catch (PayjoinReceiverRelayTimeoutException ex)
        {
            // A stalled relay is this session's problem, not the tick's. It derives from
            // TaskCanceledException, so without this it would leave as a cancellation.
            LogSenderSessionTransient(_logger, session.SenderSessionId, ex);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            throw;
        }
        catch (SenderPersistedException ex) when (ex is SenderPersistedException.Transient or SenderPersistedException.Storage)
        {
            LogSenderSessionTransient(_logger, session.SenderSessionId, ex);
        }
        catch (SenderReplayException ex)
        {
            await FailSessionAsync(session, $"sender session replay failed: {ex.Message}", ex, stoppingToken).ConfigureAwait(false);
        }
        catch (UniffiException ex)
        {
            await FailSessionAsync(session, $"sender session failed: {ex.Message}", ex, stoppingToken).ConfigureAwait(false);
        }
        catch (System.Net.Http.HttpRequestException ex)
        {
            LogSenderSessionTransient(_logger, session.SenderSessionId, ex);
        }
        catch (PayjoinSenderBroadcastException ex)
        {
            // The transaction is signed and valid as far as this plugin can tell, so a node
            // that refuses it now gets another chance on the next tick.
            LogSenderSessionTransient(_logger, session.SenderSessionId, ex);
        }
        catch (InvalidOperationException ex)
        {
            await FailSessionAsync(session, ex.Message, ex, stoppingToken).ConfigureAwait(false);
        }
        catch (Microsoft.EntityFrameworkCore.DbUpdateException ex)
        {
            // A concurrent writer won a store transition; whatever it did stands and this
            // session is picked up again next tick.
            LogSenderSessionTransient(_logger, session.SenderSessionId, ex);
        }
    }

    /// <summary>
    /// Cancels without broadcasting. A stale cancel form must never become an instruction to pay.
    /// </summary>
    public Task<PayjoinSenderCancelResult> CancelAsync(string storeId, string senderSessionId, CancellationToken cancellationToken)
        => StopAsync(storeId, senderSessionId, payNow: false, cancellationToken);

    public Task<PayjoinSenderCancelResult> PayNowAsync(string storeId, string senderSessionId, CancellationToken cancellationToken)
        => StopAsync(storeId, senderSessionId, payNow: true, cancellationToken);

    private async Task<PayjoinSenderCancelResult> StopAsync(
        string storeId,
        string senderSessionId,
        bool payNow,
        CancellationToken cancellationToken)
    {
        var lease = await _senderSessionStore.TryLockSessionAsync(senderSessionId, cancellationToken).ConfigureAwait(false);
        if (lease is null)
            return PayjoinSenderCancelResult.Failed("This payment is being processed. Please refresh and try again.");
        await using var ownership = lease.ConfigureAwait(false);

        if (!_senderSessionStore.TryGetSession(senderSessionId, out var session) ||
            session is null ||
            !string.Equals(session.StoreId, storeId, StringComparison.Ordinal))
        {
            return PayjoinSenderCancelResult.Failed("The payjoin session was not found.");
        }

        if (session.Status is not (PayjoinSenderSessionStatus.Pending or PayjoinSenderSessionStatus.AwaitingSignature))
        {
            return PayjoinSenderCancelResult.Failed("The payjoin session already ended.");
        }

        if (!payNow)
        {
            if (session.PaymentExposed)
                return PayjoinSenderCancelResult.Failed("The payment may already be shared. Refresh the page to pay it without payjoin or close it.");

            // Terminal status is the cancellation record. Do not write a protocol fallback
            // transition for an original that nobody received. The marker participates in this
            // conditional update, so a dispatch claim and an unshared cancellation cannot both win.
            if (!await PayjoinSenderSessionResourceReleaser.CancelUnsharedAsync(
                    _pendingTransactionService, _senderSessionStore, session).ConfigureAwait(false))
                return PayjoinSenderCancelResult.Failed("The payment changed while cancelling. Please refresh the page.");
            return PayjoinSenderCancelResult.Dropped();
        }

        if (session.OriginalTransactionHex is null)
            return PayjoinSenderCancelResult.Failed("The original payment has not been signed yet.");

        var network = _networkProvider.GetNetwork<BTCPayNetwork>(PayjoinConstants.BitcoinCode)
            ?? throw new InvalidOperationException("BTC network not available");
        var fallbackTransaction = Transaction.Parse(session.OriginalTransactionHex, network.NBitcoinNetwork);
        try
        {
            await BroadcastAsync(session, network, fallbackTransaction, cancellationToken).ConfigureAwait(false);
        }
        catch (PayjoinSenderBroadcastException ex)
        {
            // The session stays live with its coins held, so the operator can try again. A
            // permanent refusal means its coins are already spent, so trying again cannot help.
            return PayjoinSenderCancelResult.Failed(ex.Permanent
                ? $"The plain payment could not be broadcast: {ex.Message} If its coins are already spent, close the payment."
                : $"The plain payment could not be broadcast: {ex.Message}");
        }
        if (!PayjoinSenderSessionCloser.TryClose(_senderSessionStore.CreatePersister(session.SenderSessionId)))
        {
            LogSenderSessionTransient(_logger, session.SenderSessionId, null!);
        }

        var fallbackTxId = fallbackTransaction.GetHash().ToString();
        LogSenderSessionBroadcast(_logger, session.SenderSessionId, fallbackTxId, null);
        await PayjoinSenderSessionResourceReleaser.CompleteAsync(
            _pendingTransactionService, _senderSessionStore, session,
            PayjoinSenderSessionStatus.CompletedFallback,
            fallbackTxId,
            failureMessage: null).ConfigureAwait(false);
        return PayjoinSenderCancelResult.Broadcast(fallbackTxId);
    }

    /// <summary>
    /// Ends a session whose original the receiver may hold, without broadcasting it. This is for
    /// an operator who already paid another way, or who no longer wants to pay.
    /// </summary>
    public async Task<PayjoinSenderCancelResult> CloseWithoutPayingAsync(
        string storeId,
        string senderSessionId,
        CancellationToken cancellationToken)
    {
        var lease = await _senderSessionStore.TryLockSessionAsync(senderSessionId, cancellationToken).ConfigureAwait(false);
        if (lease is null)
            return PayjoinSenderCancelResult.Failed("This payment is being processed. Please refresh and try again.");
        await using var ownership = lease.ConfigureAwait(false);

        if (!_senderSessionStore.TryGetSession(senderSessionId, out var session) ||
            session is null ||
            !string.Equals(session.StoreId, storeId, StringComparison.Ordinal))
        {
            return PayjoinSenderCancelResult.Failed("The payjoin session was not found.");
        }

        if (session.Status is not (PayjoinSenderSessionStatus.Pending or PayjoinSenderSessionStatus.AwaitingSignature))
            return PayjoinSenderCancelResult.Failed("The payjoin session already ended.");

        if (!session.PaymentExposed)
            return PayjoinSenderCancelResult.Failed("This payment was not shared yet. Refresh the page to cancel it instead.");

        // The receiver can broadcast the original at any time. An operator who is told that
        // nothing was sent may pay again, so ask the network first.
        var network = _networkProvider.GetNetwork<BTCPayNetwork>(PayjoinConstants.BitcoinCode)
            ?? throw new InvalidOperationException("BTC network not available");
        if (await PayjoinSenderSessionTerminator.TryCompleteAlreadyPaidAsync(
                _senderSessionStore, _pendingTransactionService, _explorerClientProvider.GetExplorerClient(network),
                network.NBitcoinNetwork, session, session.FailureMessage, cancellationToken).ConfigureAwait(false))
            return PayjoinSenderCancelResult.Failed("The plain payment is already on the network, so this payment is complete and cannot be closed.");

        PayjoinSenderSessionCloser.TryClose(_senderSessionStore.CreatePersister(session.SenderSessionId));
        await PayjoinSenderSessionResourceReleaser.CompleteAsync(
            _pendingTransactionService, _senderSessionStore, session,
            PayjoinSenderSessionStatus.Failed,
            broadcastTransactionId: null,
            ClosedWithoutPayingMessage).ConfigureAwait(false);
        return PayjoinSenderCancelResult.Closed();
    }

    public bool HasBeenShared(string senderSessionId)
        => !_senderSessionStore.TryGetSession(senderSessionId, out var session) || session is null || session.PaymentExposed;

    private async Task ProcessSessionAsync(PayjoinSenderSessionState session, CancellationToken cancellationToken)
    {
        if (session.AwaitsOperator)
        {
            // The payjoin is over. All that can still happen without the operator is that the
            // receiver broadcasts the original.
            await FailSessionAsync(session, session.FailureMessage!, exception: null, cancellationToken).ConfigureAwait(false);
            return;
        }

        var network = _networkProvider.GetNetwork<BTCPayNetwork>(PayjoinConstants.BitcoinCode)
            ?? throw new InvalidOperationException("BTC network not available");

        var persister = _senderSessionStore.CreatePersister(session.SenderSessionId);
        using var replay = PayjoinMethods.ReplaySenderEventLog(persister);
        using var state = replay.State();

        switch (state)
        {
            case SendSession.WithReplyKey withReplyKey:
                await PostOriginalAsync(session, withReplyKey.Inner, persister, cancellationToken).ConfigureAwait(false);
                break;
            case SendSession.PollingForProposal polling:
                await PollForProposalAsync(session, polling.Inner, persister, network, cancellationToken).ConfigureAwait(false);
                break;
            case SendSession.SenderPendingFallback:
                // The library would have the caller broadcast the original here. See
                // PayjoinSenderSessionTerminator for why this plugin leaves that to the operator.
                await FailSessionAsync(session, "the payjoin ended without a proposal from the receiver", exception: null, cancellationToken).ConfigureAwait(false);
                break;
            case SendSession.Closed closed:
                await ProcessClosedSessionAsync(session, closed.Inner, network, cancellationToken).ConfigureAwait(false);
                break;
        }
    }

    private async Task PostOriginalAsync(
        PayjoinSenderSessionState session,
        WithReplyKey sender,
        JsonSenderSessionPersister persister,
        CancellationToken cancellationToken)
    {
        if (!_senderSessionStore.TryMarkPaymentExposed(session.SenderSessionId))
            return;

        var relayResponse = await _relayRequestSender.SendAsync(
            session.StoreId,
            session.SenderSessionId,
            relay => sender.CreateV2PostRequest(relay),
            DescribeRelayRequest,
            cancellationToken).ConfigureAwait(false);

        // The context is a native handle; the relay call hands it over on success, so this
        // caller owns its disposal.
        using var requestContext = relayResponse.RequestContext;
        using var transition = sender.ProcessResponse(relayResponse.ResponseBody, requestContext.OhttpCtx);
        using var polling = transition.Save(persister);
    }

    private async Task PollForProposalAsync(
        PayjoinSenderSessionState session,
        PollingForProposal polling,
        JsonSenderSessionPersister persister,
        BTCPayNetwork network,
        CancellationToken cancellationToken)
    {
        var relayResponse = await _relayRequestSender.SendAsync(
            session.StoreId,
            session.SenderSessionId,
            relay => polling.CreatePollRequest(relay),
            DescribeRelayRequest,
            cancellationToken).ConfigureAwait(false);

        using var requestContext = relayResponse.RequestContext;
        using var transition = polling.ProcessResponse(relayResponse.ResponseBody, requestContext.OhttpCtx);
        using var outcome = transition.Save(persister);
        if (outcome is not PollingForProposalTransitionOutcome.Progress progress)
        {
            return;
        }

        await FinishProposalAsync(session, progress.PsbtBase64, network, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Takes the proposal the library validated and gets it to the network. A wallet the server
    /// can sign for finishes here; any other wallet needs a second signature, so the proposal
    /// goes to BTCPay's pending transactions and the session waits again.
    ///
    /// The library closes the sender session as soon as it hands over a valid proposal, so this
    /// step is the caller's alone. A run that ends between the two replays into a closed session
    /// and comes straight back here with the same proposal.
    /// </summary>
    private async Task FinishProposalAsync(
        PayjoinSenderSessionState session,
        string proposalPsbtBase64,
        BTCPayNetwork network,
        CancellationToken cancellationToken)
    {
        // The library already validated the proposal against the original during
        // ProcessResponse. The proposal arrives without HD keypaths (the receiver's
        // prepare_psbt strips them, and the original this sender handed over was finalized, so
        // the library had none of ours left to restore), so NBXplorer first restores the wallet
        // metadata for our inputs; SignAll then signs only inputs that match the store's
        // derivation scheme. The receiver's own input is finalized before the library accepts
        // the proposal, so it is never signed here.
        var proposalPsbt = PSBT.Parse(proposalPsbtBase64, network.NBitcoinNetwork);
        var (derivationScheme, signer) = await ResolveSigningContextAsync(session.StoreId, network, cancellationToken).ConfigureAwait(false);
        var explorerClient = _explorerClientProvider.GetExplorerClient(network);
        var updateResponse = await explorerClient.UpdatePSBTAsync(
            new NBXplorer.Models.UpdatePSBTRequest
            {
                PSBT = proposalPsbt,
                DerivationScheme = derivationScheme.AccountDerivation
            },
            cancellationToken).ConfigureAwait(false);
        if (updateResponse?.PSBT is not null)
        {
            proposalPsbt = updateResponse.PSBT;
        }

        if (signer is null)
        {
            // The proposal is a different transaction from the original, so a wallet that
            // cannot sign on the server has to sign a second time. Park the session on a new
            // pending transaction and stop; the signature sweep finishes the broadcast, or
            // expires the signing request and leaves the payment to the operator.
            if (!RequestBaseUrl.TryFromUrl(session.RequestBaseUrl ?? string.Empty, out var requestBaseUrl))
            {
                throw new InvalidOperationException(
                    "the session recorded no base URL, so the second signing round cannot start");
            }

            var pendingId = await _signingRequests.CreateAsync(
                _senderSessionStore, session, proposalPsbt, requestBaseUrl, cancellationToken).ConfigureAwait(false);

            if (pendingId is not null)
                LogProposalAwaitingSignature(_logger, session.SenderSessionId, pendingId, null);

            return;
        }

        proposalPsbt = proposalPsbt.SignAll(derivationScheme.AccountDerivation, signer.AccountKey, signer.RootedKeyPath);
        if (!proposalPsbt.TryFinalize(out var errors))
        {
            throw new InvalidOperationException($"the payjoin proposal could not be finalized: {string.Join("; ", errors.Select(e => e.ToString()))}");
        }

        var payjoinTransaction = proposalPsbt.ExtractTransaction();
        try
        {
            await BroadcastAsync(session, network, payjoinTransaction, cancellationToken).ConfigureAwait(false);
        }
        catch (PayjoinSenderBroadcastException ex) when (ex.Permanent)
        {
            // The payjoin can never be accepted, most likely because the receiver's input was
            // spent in the meantime. The original spends only this wallet's coins, so the
            // operator can still pay with it.
            await FailSessionAsync(session, $"the payjoin transaction was refused: {ex.Message}", ex, cancellationToken).ConfigureAwait(false);
            return;
        }

        var payjoinTxId = payjoinTransaction.GetHash().ToString();
        LogSenderSessionBroadcast(_logger, session.SenderSessionId, payjoinTxId, null);
        await PayjoinSenderSessionResourceReleaser.CompleteAsync(
            _pendingTransactionService, _senderSessionStore, session,
            PayjoinSenderSessionStatus.CompletedPayjoin,
            payjoinTxId,
            failureMessage: null).ConfigureAwait(false);
    }

    private static (SystemUri Url, string ContentType, byte[] Body) DescribeRelayRequest(
        RequestOhttpContext requestContext) =>
        (
            new SystemUri(requestContext.Request.Url, UriKind.Absolute),
            requestContext.Request.ContentType,
            requestContext.Request.Body
        );

    /// <summary>
    /// Returns the derivation scheme, and the account key only when the server holds one. A null
    /// signer is the normal answer for a cold wallet, a hardware device or a multisig group, and
    /// it sends the proposal to BTCPay's pending transactions to be signed there.
    /// </summary>
    private async Task<(DerivationSchemeSettings DerivationScheme, PayjoinSenderWallet.Signer? Signer)> ResolveSigningContextAsync(
        string storeId,
        BTCPayNetwork network,
        CancellationToken cancellationToken)
    {
        var store = await _storeRepository.FindStore(storeId).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"store {storeId} not found");
        var paymentMethodId = PaymentTypes.CHAIN.GetPaymentMethodId(PayjoinConstants.BitcoinCode);
        var derivationScheme = store.GetPaymentMethodConfig<DerivationSchemeSettings>(paymentMethodId, _handlers, true)
            ?? throw new InvalidOperationException("derivation scheme not configured for BTC");
        return (derivationScheme, await PayjoinSenderWallet.ResolveSignerAsync(
            _explorerClientProvider.GetExplorerClient(network), derivationScheme, network, cancellationToken).ConfigureAwait(false));
    }

    private async Task BroadcastAsync(PayjoinSenderSessionState session, BTCPayNetwork network, Transaction transaction, CancellationToken cancellationToken)
    {
        if (!_senderSessionStore.TryMarkPaymentExposed(session.SenderSessionId))
            throw new Microsoft.EntityFrameworkCore.DbUpdateConcurrencyException("The sender session ended before broadcast.");
        var explorerClient = _explorerClientProvider.GetExplorerClient(network);
        await PayjoinSenderBroadcaster.BroadcastAsync(explorerClient, transaction, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Deals with a session the library has closed while this store still holds it open. A
    /// success means the library handed over a valid proposal and stopped there, so the payjoin
    /// still has to be signed and broadcast; this is the path a run that ended mid-proposal takes
    /// when it replays. Any other outcome ends the session.
    /// </summary>
    private async Task ProcessClosedSessionAsync(
        PayjoinSenderSessionState session,
        SenderSessionOutcome outcome,
        BTCPayNetwork network,
        CancellationToken cancellationToken)
    {
        var proposalPsbtBase64 = outcome.IsSuccess() ? outcome.SuccessPsbtBase64() : null;
        if (proposalPsbtBase64 is not null)
        {
            await FinishProposalAsync(session, proposalPsbtBase64, network, cancellationToken).ConfigureAwait(false);
            return;
        }

        // The payjoin round is over without a proposal. This also covers a run that crashed
        // between an operator's broadcast of the original and its bookkeeping, because the
        // terminator finds the original on the network.
        await FailSessionAsync(
            session,
            "the sender session closed without a payjoin",
            exception: null,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Ends the payjoin of a session the plugin can no longer drive, through the shared
    /// terminator. Nothing is broadcast.
    /// </summary>
    private async Task FailSessionAsync(
        PayjoinSenderSessionState session,
        string message,
        Exception? exception,
        CancellationToken cancellationToken)
    {
        var network = _networkProvider.GetNetwork<BTCPayNetwork>(PayjoinConstants.BitcoinCode);
        if (network is null)
        {
            // Losing the network configuration is not evidence that exposed coins are free.
            LogSenderSessionTransient(_logger, session.SenderSessionId, exception);
            return;
        }

        var outcome = await PayjoinSenderSessionTerminator.EndAsync(
            _senderSessionStore,
            _pendingTransactionService,
            _explorerClientProvider.GetExplorerClient(network),
            network.NBitcoinNetwork,
            session,
            message,
            cancellationToken).ConfigureAwait(false);
        switch (outcome)
        {
            case PayjoinSenderTerminalOutcome.Failed:
                LogSenderSessionFailed(_logger, session.SenderSessionId, exception);
                break;
            case PayjoinSenderTerminalOutcome.AlreadyPaid:
                LogOriginalAlreadyBroadcast(_logger, session.SenderSessionId, session.OriginalTransactionId, exception);
                break;
            case PayjoinSenderTerminalOutcome.AwaitingOperator:
                LogAwaitingOperator(_logger, session.SenderSessionId, message, exception);
                break;
            case PayjoinSenderTerminalOutcome.Unchanged:
                // A waiting session comes through here on every tick, so this stays silent.
                break;
        }
    }
}
