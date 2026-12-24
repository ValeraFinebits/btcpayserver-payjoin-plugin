using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Abstractions;
using BTCPayServer.Data;
using BTCPayServer.HostedServices;
using BTCPayServer.Plugins.Payjoin.Data;
using NBitcoin;
using NBXplorer;
using NBXplorer.DerivationStrategy;
using NBXplorer.Models;

namespace BTCPayServer.Plugins.Payjoin.Services;

internal sealed partial class PayjoinSenderSessionProcessor
{
    // Returning the original outputs less one sat per original virtual byte pays the
    // entire original fee plus a replacement increment. Never select additional inputs.
    internal static Transaction BuildCancellation(Network network, Transaction original, Script change)
    {
        var tx = network.CreateTransaction();
        foreach (var input in original.Inputs)
            tx.Inputs.Add(new TxIn(input.PrevOut) { Sequence = Sequence.OptInRBF });
        var value = original.TotalOut - Money.Satoshis(original.GetVirtualSize());
        if (value <= Money.Zero || new TxOut(value, change).IsDust())
            throw new InvalidOperationException("The payment is too small to cover the cancellation fee.");
        tx.Outputs.Add(value, change);
        return tx;
    }

    private Task<PendingTransaction?> PendingAsync(string storeId, string id)
        => _pendingTransactionService.GetPendingTransaction(new PendingTransactionService.PendingTransactionFullId(
            PayjoinConstants.BitcoinCode, storeId, id));

    public async Task<long?> CancellationFeeAsync(string storeId, string senderSessionId)
    {
        if (!_senderSessionStore.TryGetSession(senderSessionId, out var session) ||
            session is not { CanCancelOnChain: true, CoinReservationTransactionId: not null } ||
            session.StoreId != storeId)
            return null;
        var network = _networkProvider.GetNetwork<BTCPayNetwork>(PayjoinConstants.BitcoinCode)!.NBitcoinNetwork;
        var reservation = await PendingAsync(storeId, session.CoinReservationTransactionId).ConfigureAwait(false);
        if (reservation?.GetBlob()?.PSBT is not { } encoded)
            return null;
        var original = Transaction.Parse(session.OriginalTransactionHex!, network);
        var psbt = PSBT.Parse(encoded, network);
        return psbt.GetGlobalTransaction().GetHash().ToString() == session.OriginalTransactionId && psbt.TryGetFee(out var fee)
            ? checked(fee.Satoshi + original.GetVirtualSize()) : null;
    }

    public async Task<PayjoinSenderCancelResult> CancelOnChainAsync(
        string storeId, string senderSessionId, long feeSats, CancellationToken cancellationToken)
    {
        var lease = await _senderSessionStore.TryLockSessionAsync(senderSessionId, cancellationToken).ConfigureAwait(false);
        if (lease is null)
            return PayjoinSenderCancelResult.Failed("This payment is being processed. Refresh and try again.");
        await using var ownership = lease.ConfigureAwait(false);
        if (!_senderSessionStore.TryGetSession(senderSessionId, out var session) ||
            session is not { CanCancelOnChain: true } ||
            session.StoreId != storeId)
            return PayjoinSenderCancelResult.Failed("This payment is unavailable for on-chain cancellation.");

        var network = _networkProvider.GetNetwork<BTCPayNetwork>(PayjoinConstants.BitcoinCode)!;
        var client = _explorerClientProvider.GetExplorerClient(network);
        var original = Transaction.Parse(session.OriginalTransactionHex!, network.NBitcoinNetwork);
        if (await client.GetTransactionAsync(original.GetHash(), cancellationToken).ConfigureAwait(false)
            is { Confirmations: > 0, ReplacedBy: null })
        {
            await CompleteWinnerAsync(session, PayjoinSenderSessionStatus.CompletedFallback, original.GetHash()).ConfigureAwait(false);
            return PayjoinSenderCancelResult.Failed("The original payment already confirmed.");
        }

        if (feeSats <= 0 || await CancellationFeeAsync(storeId, senderSessionId).ConfigureAwait(false) != feeSats)
            return PayjoinSenderCancelResult.Failed("Review the cancellation fee again before signing.");
        var (settings, signer) = await ResolveSigningContextAsync(storeId, network, cancellationToken).ConfigureAwait(false);
        if (settings.AccountDerivation is not StandardDerivationStrategyBase wallet)
            return PayjoinSenderCancelResult.Failed("The wallet cannot derive a cancellation address.");
        var change = await client.GetUnusedAsync(wallet, DerivationFeature.Change, 0, true, cancellationToken).ConfigureAwait(false);
        // The signed original may never have been seen by the wallet's indexer.
        // Reserve past its change address before creating the conflicting spend.
        for (var i = 0; i < original.Outputs.Count && change is not null &&
             original.Outputs.Any(o => o.ScriptPubKey == change.ScriptPubKey); i++)
            change = await client.GetUnusedAsync(wallet, DerivationFeature.Change, 0, true, cancellationToken).ConfigureAwait(false);
        if (change?.KeyPath is null || change.KeyPath.IsHardenedPath || wallet.GetDerivation(change.KeyPath).ScriptPubKey != change.ScriptPubKey ||
            original.Outputs.Any(o => o.ScriptPubKey == change.ScriptPubKey))
            return PayjoinSenderCancelResult.Failed("The wallet could not verify a fresh change address.");

        Transaction tx;
        try
        {
            tx = BuildCancellation(network.NBitcoinNetwork, original, change.ScriptPubKey);
        }
        catch (InvalidOperationException ex)
        {
            return PayjoinSenderCancelResult.Failed(ex.Message);
        }
        var updated = await client.UpdatePSBTAsync(new UpdatePSBTRequest
        {
            PSBT = PSBT.FromTransaction(tx, network.NBitcoinNetwork),
            DerivationScheme = wallet
        }, cancellationToken).ConfigureAwait(false);
        if (updated?.PSBT is not { } psbt || psbt.GetGlobalTransaction().GetHash() != tx.GetHash() ||
            !psbt.TryGetFee(out var actual) || actual.Satoshi != feeSats)
            return PayjoinSenderCancelResult.Failed("The wallet could not verify the cancellation transaction or fee.");

        // The store's wallet may have been replaced since the original was signed.
        foreach (var input in psbt.Inputs)
        {
            var script = input.GetTxOut()!.ScriptPubKey;
            var key = await client.GetKeyInformationAsync(wallet, script, cancellationToken).ConfigureAwait(false);
            if (key?.KeyPath is null || key.KeyPath.IsHardenedPath || wallet.GetDerivation(key.KeyPath).ScriptPubKey != script)
                return PayjoinSenderCancelResult.Failed("The original coins do not belong to the current wallet.");
        }

        if (signer is null)
        {
            if (!RequestBaseUrl.TryFromUrl(session.RequestBaseUrl ?? string.Empty, out var baseUrl))
                return PayjoinSenderCancelResult.Failed("Cannot open the signing request without a store URL.");
            if (await _signingRequests.CreateAsync(_senderSessionStore, session, psbt, baseUrl, cancellationToken,
                    cancellation: true).ConfigureAwait(false) is null)
                return PayjoinSenderCancelResult.Failed("The payment changed before signing.");
        }
        else
        {
            psbt = psbt.SignAll(wallet, signer.AccountKey, signer.RootedKeyPath);
            if (!psbt.TryFinalize(out _) ||
                !_senderSessionStore.BeginCancellation(senderSessionId, psbt.ExtractTransaction().ToHex(), null))
                return PayjoinSenderCancelResult.Failed("Could not save a signed cancellation.");
        }

        // From here the poller owns the exact transaction, even if this request is lost.
        PayjoinSenderSessionCloser.TryClose(_senderSessionStore.CreatePersister(senderSessionId));
        return new PayjoinSenderCancelResult(true, null, null) { Cancelling = true };
    }

    private async Task CompleteWinnerAsync(PayjoinSenderSessionState session, PayjoinSenderSessionStatus status, uint256 id)
    {
        PayjoinSenderSessionCloser.TryClose(_senderSessionStore.CreatePersister(session.SenderSessionId));
        await PayjoinSenderSessionResourceReleaser.CompleteAsync(_pendingTransactionService, _senderSessionStore,
            session, status, id.ToString(), null).ConfigureAwait(false);
    }

    private async Task ReconcileCancellationAsync(PayjoinSenderSessionState session, CancellationToken token)
    {
        try
        {
            var network = _networkProvider.GetNetwork<BTCPayNetwork>(PayjoinConstants.BitcoinCode)!;
            var client = _explorerClientProvider.GetExplorerClient(network);
            var originalId = Transaction.Parse(session.OriginalTransactionHex!, network.NBitcoinNetwork).GetHash();
            if (await client.GetTransactionAsync(originalId, token).ConfigureAwait(false) is { Confirmations: > 0, ReplacedBy: null })
            {
                await CompleteWinnerAsync(session, PayjoinSenderSessionStatus.CompletedFallback, originalId).ConfigureAwait(false);
                return;
            }

            if (session.PendingTransactionId is { } proposalId)
            {
                var id = new PendingTransactionService.PendingTransactionFullId(PayjoinConstants.BitcoinCode, session.StoreId, proposalId);
                var proposal = await _pendingTransactionService.GetPendingTransaction(id).ConfigureAwait(false);
                if (proposal?.State is PendingTransactionState.Pending or PendingTransactionState.Signed)
                    await _pendingTransactionService.CancelPendingTransaction(id).ConfigureAwait(false);
                if (uint256.TryParse(proposal?.TransactionId ?? proposal?.NoSignatureTransactionId, out var hash) &&
                    await client.GetTransactionAsync(hash, token).ConfigureAwait(false) is { Confirmations: > 0, ReplacedBy: null })
                {
                    await CompleteWinnerAsync(session, PayjoinSenderSessionStatus.CompletedPayjoin, hash).ConfigureAwait(false);
                    return;
                }
            }

            var tx = session.Cancellation!;
            var known = await client.GetTransactionAsync(tx.GetHash(), token).ConfigureAwait(false);
            if (known is { Confirmations: > 0, ReplacedBy: null })
            {
                await CompleteWinnerAsync(session, PayjoinSenderSessionStatus.Cancelled, tx.GetHash()).ConfigureAwait(false);
                return;
            }
            if (known is { ReplacedBy: null })
            {
                if (session.FailureMessage is not null)
                    _senderSessionStore.RecordCancellationProgress(session, tx.ToHex(), null);
                return;
            }

            if (known is not null)
            {
                await FollowReplacedCancellationAsync(session, client, tx, known, token).ConfigureAwait(false);
                return;
            }

            if (session.CancellationRequestId is { } requestId && session.NeedsCancellationSignature)
            {
                var request = await PendingAsync(session.StoreId, requestId).ConfigureAwait(false);
                if (request is null || request.State is PendingTransactionState.Cancelled or PendingTransactionState.Expired ||
                    (request.State == PendingTransactionState.Pending && request.Expiry <= DateTimeOffset.UtcNow))
                {
                    await _pendingTransactionService.CancelPendingTransaction(new PendingTransactionService.PendingTransactionFullId(
                        PayjoinConstants.BitcoinCode, session.StoreId, requestId)).ConfigureAwait(false);
                    _senderSessionStore.RecordCancellationProgress(session, null, "Cancellation was not signed. The original can still be paid.");
                    return;
                }
                if (request.State is not (PendingTransactionState.Signed or PendingTransactionState.Broadcast))
                    return;
                var signed = PayjoinSenderSignatureHandler.LoadSignedPsbt(request, network.NBitcoinNetwork);
                if (signed.GetGlobalTransaction().GetHash() != tx.GetHash() || !signed.TryFinalize(out _))
                    throw new InvalidOperationException("The signature did not match the cancellation.");
                tx = signed.ExtractTransaction();
                _senderSessionStore.RecordCancellationProgress(session, tx.ToHex(), null);
                session = session with { CancellationTransactionHex = tx.ToHex() };
            }

            await PayjoinSenderBroadcaster.BroadcastAsync(client, tx, token).ConfigureAwait(false);
            _senderSessionStore.RecordCancellationProgress(session, tx.ToHex(), null);
        }
        catch (PayjoinSenderBroadcastException ex)
        {
            _senderSessionStore.RecordCancellationProgress(session, session.CancellationTransactionHex,
                "Cancellation rejected. Check the wallet for conflicts. The payment is still at risk. Retrying.");
            LogSenderSessionTransient(_logger, session.SenderSessionId, ex);
        }
        catch (Exception ex) when (ex is NBXplorerException or System.Net.Http.HttpRequestException or TimeoutException
                                   or InvalidOperationException or FormatException || ex is OperationCanceledException && !token.IsCancellationRequested)
        {
            // An uncertain response never authorizes a payment or releases its inputs.
            LogSenderSessionTransient(_logger, session.SenderSessionId, ex);
        }
    }

    /// <summary>
    /// The operator can raise the cancellation's fee from the wallet. The replacement decides the
    /// outcome then, and the transaction this session signed must not be broadcast against it.
    /// </summary>
    private async Task FollowReplacedCancellationAsync(
        PayjoinSenderSessionState session, ExplorerClient client, Transaction cancellation, TransactionResult known, CancellationToken token)
    {
        var seen = new HashSet<uint256> { cancellation.GetHash() };
        var current = known;
        while (current?.ReplacedBy is { } next && seen.Add(next))
            current = await client.GetTransactionAsync(next, token).ConfigureAwait(false);

        // Unconfirmed, unknown or circular: the coins stay held and the next tick asks again.
        if (current is not { Confirmations: > 0, ReplacedBy: null, Transaction: { } winner })
        {
            if (session.FailureMessage is not null)
                _senderSessionStore.RecordCancellationProgress(session, cancellation.ToHex(), null);
            return;
        }

        if (winner.Outputs.Any(o => o.ScriptPubKey == cancellation.Outputs[0].ScriptPubKey))
        {
            await CompleteWinnerAsync(session, PayjoinSenderSessionStatus.Cancelled, winner.GetHash()).ConfigureAwait(false);
            return;
        }

        PayjoinSenderSessionCloser.TryClose(_senderSessionStore.CreatePersister(session.SenderSessionId));
        await PayjoinSenderSessionResourceReleaser.CompleteAsync(_pendingTransactionService, _senderSessionStore,
            session, PayjoinSenderSessionStatus.Failed, null,
            $"another transaction spent these coins: {winner.GetHash()}").ConfigureAwait(false);
    }
}
