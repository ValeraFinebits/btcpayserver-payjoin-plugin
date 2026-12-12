using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Data;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.Payjoin.Data;
using BTCPayServer.Services.Invoices;
using BTCPayServer.Services.Stores;
using BTCPayServer.Services.Wallets;
using NBitcoin;
using NBXplorer.Models;

namespace BTCPayServer.Plugins.Payjoin.Services;

/// <summary>
/// What the store's wallet shows about a payment to a session's destination that is not the
/// session's own. <see cref="Known"/> is false when the wallet could not be read, which is not
/// an answer: the caller must neither broadcast nor give up on it.
/// </summary>
internal readonly record struct PayjoinSenderOtherPayment(bool Known, uint256? TransactionId)
{
    internal static PayjoinSenderOtherPayment None => new(true, null);

    internal static PayjoinSenderOtherPayment Unknown => new(false, null);

    internal static PayjoinSenderOtherPayment PaidBy(uint256 transactionId) => new(true, transactionId);

    /// <summary>The failure message of a session whose fallback was held back.</summary>
    internal static string SkippedFallbackMessage(uint256 transactionId) =>
        $"the plain payment was not broadcast: this wallet already paid the destination in transaction {transactionId}";
}

/// <summary>
/// Answers whether the store's wallet has paid a session's destination another way since the
/// session started. Every automatic fallback asks first.
/// </summary>
internal interface IPayjoinSenderOtherPaymentLookup
{
    Task<PayjoinSenderOtherPayment> FindAsync(
        PayjoinSenderSessionState session,
        Transaction original,
        CancellationToken cancellationToken);
}

/// <summary>
/// An operator who gave up waiting on a payjoin may pay the same destination again with an
/// ordinary send. The session holds its own coins, so that second payment spends different
/// ones and conflicts with nothing: the original stays valid, and broadcasting it when the
/// session expires would pay twice. This reads the wallet's history since the session started
/// and reports such a payment.
///
/// Only this store's wallet is visible here. A payment made from any other wallet is not.
/// </summary>
internal sealed class PayjoinSenderOtherPaymentLookup(
    StoreRepository storeRepository,
    PaymentMethodHandlerDictionary handlers,
    BTCPayNetworkProvider networkProvider,
    BTCPayWalletProvider walletProvider) : IPayjoinSenderOtherPaymentLookup
{
    private readonly StoreRepository _storeRepository = storeRepository;
    private readonly PaymentMethodHandlerDictionary _handlers = handlers;
    private readonly BTCPayNetworkProvider _networkProvider = networkProvider;
    private readonly BTCPayWalletProvider _walletProvider = walletProvider;

    public async Task<PayjoinSenderOtherPayment> FindAsync(
        PayjoinSenderSessionState session,
        Transaction original,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(original);

        var network = _networkProvider.GetNetwork<BTCPayNetwork>(PayjoinConstants.BitcoinCode);
        var wallet = network is null ? null : _walletProvider.GetWallet(network);
        if (network is null || wallet is null)
        {
            return PayjoinSenderOtherPayment.Unknown;
        }

        Script destination;
        try
        {
            destination = BitcoinAddress.Create(session.DestinationAddress, network.NBitcoinNetwork).ScriptPubKey;
        }
        catch (FormatException)
        {
            // No readable destination means nothing can match it.
            return PayjoinSenderOtherPayment.None;
        }

        try
        {
            var store = await _storeRepository.FindStore(session.StoreId).ConfigureAwait(false);
            var paymentMethodId = PaymentTypes.CHAIN.GetPaymentMethodId(PayjoinConstants.BitcoinCode);
            var derivationScheme = store?.GetPaymentMethodConfig<DerivationSchemeSettings>(paymentMethodId, _handlers, true);
            if (derivationScheme is null)
            {
                // The store or its wallet is gone, so there is no wallet left to have paid from.
                return PayjoinSenderOtherPayment.None;
            }

            var history = await wallet.FetchTransactionHistory(
                derivationScheme.AccountDerivation,
                interval: DateTimeOffset.UtcNow - session.CreatedAt,
                cancellationToken: cancellationToken).ConfigureAwait(false);
            return await FindInHistoryAsync(
                history.Select(static line => line.TransactionId),
                async (transactionId, token) => await wallet.GetTransactionAsync(transactionId, token).ConfigureAwait(false),
                destination,
                original,
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or NBXplorerException
                                   or System.Data.Common.DbException or TimeoutException
                                   or OperationCanceledException or InvalidOperationException)
        {
            return PayjoinSenderOtherPayment.Unknown;
        }
    }

    /// <summary>
    /// Looks through the wallet history <paramref name="historyIds"/> for a payment to
    /// <paramref name="destination"/> other than <paramref name="original"/>.
    ///
    /// The history is read once and each transaction is fetched afterwards, so a payment can be
    /// fee-bumped in between: its fetched copy then says it was replaced, while the replacement
    /// is newer than the history that was read. A replaced transaction is therefore followed to
    /// the one that replaced it, and that one decides. A replacement the wallet cannot return,
    /// or a chain longer than <see cref="MaxReplacementHops"/>, is not an answer.
    /// </summary>
    internal static async Task<PayjoinSenderOtherPayment> FindInHistoryAsync(
        IEnumerable<uint256> historyIds,
        Func<uint256, CancellationToken, Task<TransactionResult?>> getTransaction,
        Script destination,
        Transaction original,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(historyIds);
        ArgumentNullException.ThrowIfNull(getTransaction);

        var originalId = original.GetHash();
        foreach (var transactionId in historyIds)
        {
            if (transactionId == originalId)
            {
                continue;
            }

            var candidateId = transactionId;
            var candidate = await getTransaction(candidateId, cancellationToken).ConfigureAwait(false);
            for (var hops = 0; candidate?.ReplacedBy is { } replacementId; hops++)
            {
                if (hops == MaxReplacementHops)
                {
                    return PayjoinSenderOtherPayment.Unknown;
                }

                candidateId = replacementId;
                candidate = await getTransaction(candidateId, cancellationToken).ConfigureAwait(false);
                if (candidate is null)
                {
                    return PayjoinSenderOtherPayment.Unknown;
                }
            }

            if (candidate?.Transaction is { } transaction &&
                PaysAnotherWay(transaction, destination, original))
            {
                return PayjoinSenderOtherPayment.PaidBy(candidateId);
            }
        }

        return PayjoinSenderOtherPayment.None;
    }

    /// <summary>How many fee bumps of one payment the lookup follows before it gives up for this tick.</summary>
    internal const int MaxReplacementHops = 25;

    /// <summary>
    /// True when <paramref name="candidate"/> pays <paramref name="destination"/> and can confirm
    /// alongside <paramref name="original"/>. A transaction that spends one of the original's
    /// inputs is left out: it is the payjoin or a replacement, the network already refuses the
    /// original next to it, and the broadcast path records that outcome.
    /// </summary>
    internal static bool PaysAnotherWay(Transaction candidate, Script destination, Transaction original)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentNullException.ThrowIfNull(original);

        if (candidate.GetHash() == original.GetHash() ||
            !candidate.Outputs.Any(output => output.ScriptPubKey == destination))
        {
            return false;
        }

        var originalInputs = original.Inputs.Select(input => input.PrevOut).ToHashSet();
        return !candidate.Inputs.Any(input => originalInputs.Contains(input.PrevOut));
    }
}
