using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Services.Wallets;
using Payjoin;
using ReceiverAttemptOwner = BTCPayServer.Plugins.Payjoin.Services.PayjoinReceiverSessionStore.DatabaseBackedReceiverPersister;

namespace BTCPayServer.Plugins.Payjoin.Services;

internal interface IPayjoinReceiverProposalFinalizer
{
    Task FinalizeAsync(
        PayjoinReceiverProposalFinalizationContext context,
        WantsFeeRange proposal,
        ReceivedCoin[] receiverCoins,
        CancellationToken cancellationToken);

    Task FinalizeAsync(
        PayjoinReceiverProposalFinalizationContext context,
        ProvisionalProposal proposal,
        ReceivedCoin[] receiverCoins,
        CancellationToken cancellationToken);

    // Takes the generated proposal interface rather than the concrete FFI object so the
    // recording step can be exercised in tests, where native handles cannot be constructed.
    Task EnsureExpectedFinalTransactionAsync(
        PayjoinReceiverProposalFinalizationContext context,
        IPayjoinProposal proposal,
        CancellationToken cancellationToken);

    Task PostAsync(
        PayjoinReceiverProposalFinalizationContext context,
        IPayjoinProposal proposal,
        CancellationToken cancellationToken);
}

internal sealed class PayjoinReceiverProposalFinalizationContext(
    ReceiverAttemptOwner persister,
    string storeId,
    string invoiceId,
    string cryptoCode)
{
    internal ReceiverAttemptOwner Persister { get; } = persister;

    internal string StoreId { get; } = storeId;

    internal string InvoiceId { get; } = invoiceId;

    internal string CryptoCode { get; } = cryptoCode;
}
