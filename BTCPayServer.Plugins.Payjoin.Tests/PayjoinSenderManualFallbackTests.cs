using BTCPayServer.Plugins.Payjoin.Data;
using BTCPayServer.Plugins.Payjoin.Services;
using NBitcoin;
using Payjoin;
using Xunit;
using ExplorerFixture = BTCPayServer.Plugins.Payjoin.Tests.Services.PayjoinOriginalTransactionValidatorTests.ExplorerFixture;

namespace BTCPayServer.Plugins.Payjoin.Tests;

/// <summary>
/// The plugin never broadcasts a sender's original on its own. When the payjoin does not
/// complete, the operator pays without payjoin or cancels on-chain. The explorer stub records
/// every broadcast, so each test can tell that none was tried.
/// </summary>
public class PayjoinSenderManualFallbackTests
{
    [Fact]
    public async Task AnEndedSessionNobodyReceivedEndsWithNothingSent()
    {
        using var database = new RelationalPluginTestContext();
        using var explorer = new ExplorerFixture("");
        var store = database.CreateSenderStore();
        var session = PayjoinSenderSafetyTests.CreateSession(store, "manual-unshared");
        MoveToPendingFallback(store, session.SenderSessionId);

        await PayjoinSenderSafetyTests.CreateProcessor(store, explorer: explorer.Provider)
            .ProcessSessionGuardedAsync(session, TestContext.Current.CancellationToken);

        Assert.True(store.TryGetSession(session.SenderSessionId, out var ended));
        Assert.Equal(PayjoinSenderSessionStatus.Failed, ended!.Status);
        Assert.Null(ended.BroadcastTransactionId);
        Assert.False(ended.PaymentExposed);
        Assert.EndsWith(PayjoinSenderSessionTerminator.NothingSentMessage, ended.FailureMessage, StringComparison.Ordinal);
        Assert.Empty(store.GetOutpointsHeldByLiveSessions("store"));
        Assert.Empty(explorer.Handler.Requests);
    }

    [Fact]
    public async Task AnEndedSessionTheReceiverMayHoldWaitsForTheOperator()
    {
        using var database = new RelationalPluginTestContext();
        using var explorer = new ExplorerFixture("");
        var store = database.CreateSenderStore();
        var session = PayjoinSenderSafetyTests.CreateSession(store, "manual-waits");
        MoveToPendingFallback(store, session.SenderSessionId);
        Assert.True(store.TryMarkPaymentExposed(session.SenderSessionId));
        var processor = PayjoinSenderSafetyTests.CreateProcessor(store, explorer: explorer.Provider);

        await processor.ProcessSessionGuardedAsync(session, TestContext.Current.CancellationToken);
        Assert.True(store.TryGetSession(session.SenderSessionId, out var waiting));
        await processor.ProcessSessionGuardedAsync(session, TestContext.Current.CancellationToken);
        Assert.True(store.TryGetSession(session.SenderSessionId, out var stillWaiting));

        Assert.True(waiting!.AwaitsOperator);
        Assert.Equal(PayjoinSenderSessionStatus.Pending, waiting.Status);
        Assert.Null(waiting.BroadcastTransactionId);
        Assert.NotNull(waiting.FailureMessage);
        Assert.Single(store.GetOutpointsHeldByLiveSessions("store"));
        // Waiting is recorded once; the ticks after it only look for the original.
        Assert.Equal(waiting.FailureMessage, stillWaiting!.FailureMessage);
        Assert.Equal(waiting.UpdatedAt, stillWaiting.UpdatedAt);
        AssertOnlyLookedForTheOriginal(explorer, session, times: 2);
    }

    [Theory]
    [InlineData("http")]
    [InlineData("timeout")]
    public async Task AnExplorerThatCannotAnswerLeavesTheSessionWaiting(string failure)
    {
        using var database = new RelationalPluginTestContext();
        using var explorer = new ExplorerFixture("");
        explorer.Handler.FaultEndpoint = "lookup";
        explorer.Handler.Failure = failure;
        var store = database.CreateSenderStore();
        var session = CreateWaitingSession(store, $"manual-explorer-{failure}");

        await PayjoinSenderSafetyTests.CreateProcessor(store, explorer: explorer.Provider)
            .ProcessSessionGuardedAsync(session, TestContext.Current.CancellationToken);

        Assert.True(store.TryGetSession(session.SenderSessionId, out var waiting));
        Assert.True(waiting!.AwaitsOperator);
        Assert.Single(store.GetOutpointsHeldByLiveSessions("store"));
    }

    [Fact]
    public async Task AWaitingSessionCompletesOnceTheReceiverBroadcastsTheOriginal()
    {
        using var database = new RelationalPluginTestContext();
        using var explorer = new ExplorerFixture("");
        var store = database.CreateSenderStore();
        var session = CreateWaitingSession(store, "manual-settles");
        explorer.Handler.Known = KnownTransaction(session);

        await PayjoinSenderSafetyTests.CreateProcessor(store, explorer: explorer.Provider)
            .ProcessSessionGuardedAsync(session, TestContext.Current.CancellationToken);

        AssertCompletedByTheOriginal(store, session);
        AssertOnlyLookedForTheOriginal(explorer, session, times: 1);
    }

    [Fact]
    public async Task AReplacedOriginalIsNotAPayment()
    {
        using var database = new RelationalPluginTestContext();
        using var explorer = new ExplorerFixture("");
        var store = database.CreateSenderStore();
        var session = CreateWaitingSession(store, "manual-replaced");
        explorer.Handler.Known = KnownTransaction(session, replacedBy: uint256.One);

        await PayjoinSenderSafetyTests.CreateProcessor(store, explorer: explorer.Provider)
            .ProcessSessionGuardedAsync(session, TestContext.Current.CancellationToken);

        Assert.True(store.TryGetSession(session.SenderSessionId, out var waiting));
        Assert.True(waiting!.AwaitsOperator);
    }

    [Fact]
    public void CancellationUsesOnlyTheOriginalInputsAndPaysOneWalletOutput()
    {
        var original = Transaction.Parse(OriginalHex(), Network.TestNet);
        using var key = new Key();
        var change = key.PubKey.WitHash.ScriptPubKey;
        var tx = PayjoinSenderSessionProcessor.BuildCancellation(Network.TestNet, original, change);
        Assert.Equal(original.Inputs.Select(i => i.PrevOut), tx.Inputs.Select(i => i.PrevOut));
        Assert.Equal(change, Assert.Single(tx.Outputs).ScriptPubKey);
        Assert.Equal(original.GetVirtualSize(), (original.TotalOut - tx.TotalOut).Satoshi);
        Assert.True(tx.RBF);
        original.Outputs.Clear();
        original.Outputs.Add(Money.Satoshis(1), change);
        Assert.Throws<InvalidOperationException>(() => PayjoinSenderSessionProcessor.BuildCancellation(Network.TestNet, original, change));
    }

    private static string OriginalHex()
    {
        var psbt = PSBT.Parse(PayjoinMethods.OriginalPsbt(), Network.TestNet);
        Assert.True(psbt.TryFinalize(out _));
        return psbt.ExtractTransaction().ToHex();
    }

    [Fact]
    public async Task CancellationSurvivesReloadAndRefusesStalePaymentActions()
    {
        using var database = new RelationalPluginTestContext();
        var store = database.CreateSenderStore();
        var session = CreateWaitingSession(store, "cancel-reload");
        var id = session.SenderSessionId;
        Assert.True(store.BeginCancellation(id, OriginalHex(), "request"));
        store = database.CreateSenderStore();
        Assert.True(store.TryGetSession(id, out var pending));
        Assert.True(pending!.Cancelling);
        Assert.False(pending.AwaitsOperator);
        Assert.True(store.ProtectsReservation("store", "request"));
        Assert.False(store.ProtectsReservation("another", "request"));
        Assert.False(store.BeginCancellation(id, OriginalHex(), null));
        Assert.False(store.TryMarkPaymentExposed(id));
        Assert.False(store.AwaitSignature(id, "late-proposal"));
        var processor = PayjoinSenderSafetyTests.CreateProcessor(store);
        Assert.False((await processor.PayNowAsync("store", id, CancellationToken.None)).Success);
        Assert.False((await processor.CancelOnChainAsync("store", id, 1, CancellationToken.None)).Success);
        Assert.Single(store.GetOutpointsHeldByLiveSessions("store"));
        Assert.True(store.HasPendingSessionForBip21("store", session.Bip21));
        Assert.True(store.CompleteSession(id, PayjoinSenderSessionStatus.Cancelled, "winner", null));
        Assert.Empty(store.GetOutpointsHeldByLiveSessions("store"));
        Assert.False(store.ProtectsReservation("store", "request"));
    }

    [Fact]
    public async Task OnChainCancellationRequiresALiveSharedPaymentInThisStore()
    {
        using var database = new RelationalPluginTestContext();
        var store = database.CreateSenderStore();
        var unshared = PayjoinSenderSafetyTests.CreateSession(store, "manual-close-unshared");
        var shared = PayjoinSenderSafetyTests.CreateSession(store, "manual-close-other-store");
        Assert.True(store.TryMarkPaymentExposed(shared.SenderSessionId));
        var processor = PayjoinSenderSafetyTests.CreateProcessor(store);

        Assert.False((await processor.CancelOnChainAsync("store", unshared.SenderSessionId, 1, CancellationToken.None)).Success);
        Assert.False((await processor.CancelOnChainAsync("other-store", shared.SenderSessionId, 1, CancellationToken.None)).Success);
        Assert.Equal(2, store.GetOutpointsHeldByLiveSessions("store").Count);

        Assert.True(store.CompleteSession(shared.SenderSessionId, PayjoinSenderSessionStatus.CompletedPayjoin, "payjoin", null));
        Assert.False((await processor.CancelOnChainAsync("store", shared.SenderSessionId, 1, CancellationToken.None)).Success);
        Assert.True(store.TryGetSession(shared.SenderSessionId, out var completed));
        Assert.Equal(PayjoinSenderSessionStatus.CompletedPayjoin, completed!.Status);
    }

    [Fact]
    public void OnlyALiveSharedSessionCanWaitForTheOperator()
    {
        using var database = new RelationalPluginTestContext();
        var store = database.CreateSenderStore();
        var id = PayjoinSenderSafetyTests.CreateSession(store, "manual-marker").SenderSessionId;

        Assert.False(store.TryAwaitOperator(id, "not shared"));
        Assert.True(store.TryMarkPaymentExposed(id));
        Assert.True(store.TryAwaitOperator(id, "first reason"));
        Assert.False(store.TryAwaitOperator(id, "later reason"));
        Assert.True(store.TryGetSession(id, out var waiting));
        Assert.Equal("first reason", waiting!.FailureMessage);

        Assert.True(store.CompleteSession(id, PayjoinSenderSessionStatus.CompletedFallback, "paid", null));
        Assert.False(store.TryAwaitOperator(id, "too late"));
        Assert.True(store.TryGetSession(id, out var completed));
        Assert.False(completed!.AwaitsOperator);
        Assert.Null(completed.FailureMessage);
    }

    private static PayjoinSenderSessionState CreateWaitingSession(PayjoinSenderSessionStore store, string id)
    {
        PayjoinSenderSafetyTests.CreateSession(store, id);
        MoveToPendingFallback(store, id);
        Assert.True(store.TryMarkPaymentExposed(id));
        Assert.True(store.TryAwaitOperator(id, "the payjoin ended"));
        Assert.True(store.TryGetSession(id, out var waiting));
        return waiting!;
    }

    /// <summary>Expiry and cancellation both leave the library waiting to hand over the fallback.</summary>
    private static void MoveToPendingFallback(PayjoinSenderSessionStore store, string id)
    {
        var persister = store.CreatePersister(id);
        using var replay = PayjoinMethods.ReplaySenderEventLog(persister);
        using var state = replay.State();
        using var cancelled = Assert.IsType<SendSession.WithReplyKey>(state).Inner.Cancel();
        using var saved = cancelled.Save(persister);
    }

    private static uint256 OriginalId(PayjoinSenderSessionState session)
        => Transaction.Parse(session.OriginalTransactionHex!, Network.TestNet).GetHash();

    private static string KnownTransaction(PayjoinSenderSessionState session, uint256? replacedBy = null)
        => new Newtonsoft.Json.Linq.JObject
        {
            ["confirmations"] = 0,
            ["transactionId"] = OriginalId(session).ToString(),
            ["transactionHash"] = OriginalId(session).ToString(),
            ["transaction"] = session.OriginalTransactionHex,
            ["timestamp"] = 1_700_000_000,
            ["replacedBy"] = replacedBy?.ToString()
        }.ToString();

    private static void AssertCompletedByTheOriginal(PayjoinSenderSessionStore store, PayjoinSenderSessionState session)
    {
        Assert.True(store.TryGetSession(session.SenderSessionId, out var completed));
        Assert.Equal(PayjoinSenderSessionStatus.CompletedFallback, completed!.Status);
        Assert.Equal(OriginalId(session).ToString(), completed.BroadcastTransactionId);
        Assert.Empty(store.GetOutpointsHeldByLiveSessions("store"));
        AssertReplayIsClosed(store, session.SenderSessionId);
    }

    private static void AssertReplayIsClosed(PayjoinSenderSessionStore store, string id)
    {
        using var replay = PayjoinMethods.ReplaySenderEventLog(store.CreatePersister(id));
        using var state = replay.State();
        Assert.IsType<SendSession.Closed>(state);
    }

    private static void AssertOnlyLookedForTheOriginal(ExplorerFixture explorer, PayjoinSenderSessionState session, int times)
    {
        Assert.Empty(explorer.Handler.Originals);
        Assert.Equal(times, explorer.Handler.Requests.Count);
        Assert.All(explorer.Handler.Requests, request => Assert.Contains(OriginalId(session).ToString(), request, StringComparison.Ordinal));
    }
}
