using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Payjoin;
using ReceiverAttemptOwner = BTCPayServer.Plugins.Payjoin.Services.PayjoinReceiverSessionStore.DatabaseBackedReceiverPersister;

namespace BTCPayServer.Plugins.Payjoin.Services;

internal interface IPayjoinReceiverStateProcessor
{
    Task ProcessInitializedAsync(
        PayjoinReceiverStateContext context,
        Initialized initialized,
        Func<WantsOutputs, PayjoinReceiverStateContext, CancellationToken, Task> continueWithOutputsAsync,
        CancellationToken cancellationToken,
        Func<Func<Task>, CancellationToken, Task>? runReadyAsync = null);

    Task ProcessReplyableErrorAsync(
        PayjoinReceiverStateContext context,
        HasReplyableError replyableError,
        CancellationToken cancellationToken);

    Task ProcessPendingFallbackAsync(
        PayjoinReceiverStateContext context,
        ReceiverPendingFallback pendingFallback,
        CancellationToken cancellationToken);

    Task ProcessUncheckedProposalAsync(
        PayjoinReceiverStateContext context,
        UncheckedOriginalPayload proposal,
        Func<WantsOutputs, PayjoinReceiverStateContext, CancellationToken, Task> continueWithOutputsAsync,
        CancellationToken cancellationToken);

    Task ProcessMaybeInputsOwnedAsync(
        PayjoinReceiverStateContext context,
        MaybeInputsOwned proposal,
        Func<WantsOutputs, PayjoinReceiverStateContext, CancellationToken, Task> continueWithOutputsAsync,
        CancellationToken cancellationToken);

    Task ProcessMaybeInputsSeenAsync(
        PayjoinReceiverStateContext context,
        MaybeInputsSeen proposal,
        Func<WantsOutputs, PayjoinReceiverStateContext, CancellationToken, Task> continueWithOutputsAsync,
        CancellationToken cancellationToken);

    Task ProcessOutputsUnknownAsync(
        PayjoinReceiverStateContext context,
        OutputsUnknown proposal,
        Func<WantsOutputs, PayjoinReceiverStateContext, CancellationToken, Task> continueWithOutputsAsync,
        CancellationToken cancellationToken);
}

// ScriptSigsAreEmpty: every sender input finalizes without a scriptSig (native SegWit or
// taproot). A legacy or nested SegWit input's scriptSig is re-signed with the payjoin
// proposal, so the payjoin txid is only predictable when this holds.
internal sealed record PayjoinOriginalTransactionFacts(
    NBitcoin.uint256 TransactionId,
    IReadOnlyList<NBitcoin.OutPoint> InputOutpoints,
    bool ScriptSigsAreEmpty);

internal sealed class PayjoinReceiverStateContext(
    PayjoinReceiverSessionState session,
    ReceiverAttemptOwner persister,
    byte[] receiverScript,
    string storeId,
    string invoiceId,
    Func<PayjoinReceiverSessionState, bool> removeCloseRequestedSession)
{
    internal PayjoinReceiverSessionState Session { get; } = session;

    internal ReceiverAttemptOwner Persister { get; } = persister;

    internal byte[] ReceiverScript { get; } = receiverScript;

    internal string StoreId { get; } = storeId;

    internal string InvoiceId { get; } = invoiceId;

    internal Func<PayjoinReceiverSessionState, bool> RemoveCloseRequestedSession { get; } = removeCloseRequestedSession;

    internal PayjoinOriginalTransactionFacts? OriginalTransaction { get; set; }

    internal IReadOnlyList<NBitcoin.OutPoint> OriginalInputOutpoints => OriginalTransaction?.InputOutpoints ?? Array.Empty<NBitcoin.OutPoint>();

    internal PayjoinInputOwnershipResolver? InputOwnershipResolver { get; set; }
}
