using System;
using System.Threading;
using System.Threading.Tasks;
using Payjoin;
using ReceiverAttemptOwner = BTCPayServer.Plugins.Payjoin.Services.PayjoinReceiverSessionStore.DatabaseBackedReceiverPersister;

namespace BTCPayServer.Plugins.Payjoin.Services;

internal interface IPayjoinReceiverSessionGuard
{
    Task<PayjoinReceiverSessionGuardResult?> TryPrepareAsync(
        PayjoinReceiverSessionState session,
        CancellationToken cancellationToken);
}

internal sealed class PayjoinReceiverSessionGuardResult(
    PayjoinReceiverSessionState session,
    ReceiverAttemptOwner persister,
    byte[] receiverScript,
    ReplayResult replay,
    ReceiveSession state,
    Func<PayjoinReceiverSessionState, bool> removeCloseRequestedSession) : IDisposable
{
    private readonly ReplayResult _replay = replay;
    private readonly ReceiveSession _state = state;

    internal PayjoinReceiverSessionState Session { get; } = session;

    internal ReceiverAttemptOwner Persister { get; } = persister;

    internal byte[] ReceiverScript { get; } = receiverScript;

    internal ReceiveSession State => _state;

    internal ReplayResult Replay => _replay;

    internal PayjoinReceiverStateContext StateContext { get; } = new PayjoinReceiverStateContext(
            session,
            persister,
            receiverScript,
            session.StoreId,
            session.InvoiceId,
            removeCloseRequestedSession);

    public void Dispose()
    {
        // Null-tolerant so tests can build a guard result around a replayed state
        // without constructing native replay handles.
        _state?.Dispose();
        _replay?.Dispose();
    }
}
