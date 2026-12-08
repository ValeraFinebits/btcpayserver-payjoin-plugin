using BTCPayServer.Plugins.Payjoin.Data;
using BTCPayServer.Plugins.Payjoin.Services;
using NBitcoin;
using Payjoin;
using Xunit;
using OutPoint = NBitcoin.OutPoint;

namespace BTCPayServer.Plugins.Payjoin.Tests;

/// <summary>
/// The sender's automatic fallback must not pay a destination the wallet has already paid
/// another way. None of these tests supplies a broadcaster: a fallback that goes out anyway
/// fails the call.
/// </summary>
public class PayjoinSenderOtherPaymentTests
{
    private static readonly uint256 OtherPaymentId = uint256.Parse("aa00000000000000000000000000000000000000000000000000000000000001");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnEndedSessionKeepsItsFallbackWhenTheWalletAlreadyPaid(bool exposed)
    {
        using var database = new RelationalPluginTestContext();
        var store = database.CreateSenderStore();
        var session = PayjoinSenderSafetyTests.CreateSession(store);
        if (exposed) Assert.True(store.TryMarkPaymentExposed(session.SenderSessionId));
        var lookup = new StubLookup(PayjoinSenderOtherPayment.PaidBy(OtherPaymentId));

        Assert.Equal(PayjoinSenderTerminalOutcome.Failed,
            await PayjoinSenderSessionTerminator.EndAsync(store, null!, null!, Network.TestNet, lookup,
                session, "the transaction expired before it was signed", CancellationToken.None));

        Assert.True(store.TryGetSession(session.SenderSessionId, out var ended));
        Assert.Equal(PayjoinSenderSessionStatus.Failed, ended!.Status);
        Assert.Null(ended.BroadcastTransactionId);
        Assert.Equal(
            $"the transaction expired before it was signed; the plain payment was not broadcast: this wallet already paid the destination in transaction {OtherPaymentId}",
            ended.FailureMessage);
        // The coins are free again, and the library session is over with them.
        Assert.Empty(store.GetOutpointsHeldByLiveSessions("store"));
        AssertReplayState<SendSession.Closed>(store, session.SenderSessionId);
        // The lookup was asked about the signed original, so it can tell it from another payment.
        Assert.Equal(session.OriginalTransactionHex, lookup.Asked.Single().ToHex());
    }

    [Fact]
    public async Task AnEndedSessionWaitsWhileTheWalletCannotBeRead()
    {
        using var database = new RelationalPluginTestContext();
        var store = database.CreateSenderStore();
        var session = PayjoinSenderSafetyTests.CreateSession(store);
        var lookup = new StubLookup(PayjoinSenderOtherPayment.Unknown);

        Assert.Equal(PayjoinSenderTerminalOutcome.RetryLater,
            await PayjoinSenderSessionTerminator.EndAsync(store, null!, null!, Network.TestNet, lookup,
                session, "replay failed", CancellationToken.None));

        Assert.True(store.TryGetSession(session.SenderSessionId, out var waiting));
        Assert.Equal(PayjoinSenderSessionStatus.Pending, waiting!.Status);
        Assert.False(waiting.PaymentExposed);
        Assert.Single(store.GetOutpointsHeldByLiveSessions("store"));
    }

    [Fact]
    public async Task AnExpiredSessionAsksTheWalletBeforeItsFallback()
    {
        using var database = new RelationalPluginTestContext();
        var store = database.CreateSenderStore();
        // The session lock is process-wide by id, so this id is no other test's.
        var session = PayjoinSenderSafetyTests.CreateSession(store, "expired-after-other-payment");
        MoveToPendingFallback(store, session.SenderSessionId);

        // The wallet cannot be read: nothing is broadcast and nothing is given up.
        var lookup = new StubLookup(PayjoinSenderOtherPayment.Unknown);
        var processor = PayjoinSenderSafetyTests.CreateProcessor(store, otherPaymentLookup: lookup);
        await processor.ProcessSessionGuardedAsync(session, CancellationToken.None);
        Assert.True(store.TryGetSession(session.SenderSessionId, out var waiting));
        Assert.Equal(PayjoinSenderSessionStatus.Pending, waiting!.Status);
        Assert.Single(store.GetOutpointsHeldByLiveSessions("store"));
        AssertReplayState<SendSession.SenderPendingFallback>(store, session.SenderSessionId);

        // The next tick gets an answer: the wallet paid the destination with other coins.
        lookup.Answer = PayjoinSenderOtherPayment.PaidBy(OtherPaymentId);
        await processor.ProcessSessionGuardedAsync(session, CancellationToken.None);
        Assert.True(store.TryGetSession(session.SenderSessionId, out var ended));
        Assert.Equal(PayjoinSenderSessionStatus.Failed, ended!.Status);
        Assert.Null(ended.BroadcastTransactionId);
        Assert.Equal(
            $"the plain payment was not broadcast: this wallet already paid the destination in transaction {OtherPaymentId}",
            ended.FailureMessage);
        Assert.Empty(store.GetOutpointsHeldByLiveSessions("store"));
        AssertReplayState<SendSession.Closed>(store, session.SenderSessionId);
        Assert.Equal(2, lookup.Asked.Count);
        Assert.All(lookup.Asked, original => Assert.Equal(session.OriginalTransactionHex, original.ToHex()));
    }

    [Fact]
    public void OnlyAPaymentThatCanConfirmNextToTheOriginalCounts()
    {
        using var destinationKey = new Key();
        using var changeKey = new Key();
        var destination = destinationKey.GetScriptPubKey(ScriptPubKeyType.Segwit);
        var change = changeKey.GetScriptPubKey(ScriptPubKeyType.Segwit);
        var sessionCoin = new OutPoint(uint256.One, 0);
        var otherCoin = new OutPoint(uint256.One, 1);
        var receiverCoin = new OutPoint(uint256.One, 2);
        var original = CreateTransaction([sessionCoin], [destination, change]);

        // An ordinary send from other coins of the wallet: the double payment.
        Assert.True(PayjoinSenderOtherPaymentLookup.PaysAnotherWay(
            CreateTransaction([otherCoin], [destination, change]), destination, original));

        // The original itself, which the receiver may have broadcast.
        Assert.False(PayjoinSenderOtherPaymentLookup.PaysAnotherWay(original, destination, original));
        // The payjoin, or any replacement: it spends the session's coin, so the original
        // cannot confirm next to it.
        Assert.False(PayjoinSenderOtherPaymentLookup.PaysAnotherWay(
            CreateTransaction([sessionCoin, receiverCoin], [destination, change]), destination, original));
        // A send from the same wallet to somewhere else.
        Assert.False(PayjoinSenderOtherPaymentLookup.PaysAnotherWay(
            CreateTransaction([otherCoin], [change]), destination, original));
    }

    private static Transaction CreateTransaction(OutPoint[] inputs, Script[] outputs)
    {
        var transaction = Network.RegTest.CreateTransaction();
        foreach (var input in inputs) transaction.Inputs.Add(input);
        foreach (var output in outputs) transaction.Outputs.Add(Money.Satoshis(10_000), output);
        return transaction;
    }

    /// <summary>Expiry and cancellation both leave the library waiting to hand over the fallback.</summary>
    private static void MoveToPendingFallback(PayjoinSenderSessionStore store, string senderSessionId)
    {
        var persister = store.CreatePersister(senderSessionId);
        using var replay = PayjoinMethods.ReplaySenderEventLog(persister);
        using var state = replay.State();
        using var cancelled = Assert.IsType<SendSession.WithReplyKey>(state).Inner.Cancel();
        using var saved = cancelled.Save(persister);
    }

    private static void AssertReplayState<TState>(PayjoinSenderSessionStore store, string senderSessionId)
        where TState : SendSession
    {
        using var replay = PayjoinMethods.ReplaySenderEventLog(store.CreatePersister(senderSessionId));
        using var state = replay.State();
        Assert.IsType<TState>(state);
    }

    private sealed class StubLookup(PayjoinSenderOtherPayment answer) : IPayjoinSenderOtherPaymentLookup
    {
        public PayjoinSenderOtherPayment Answer { get; set; } = answer;

        public List<Transaction> Asked { get; } = [];

        public Task<PayjoinSenderOtherPayment> FindAsync(
            PayjoinSenderSessionState session,
            Transaction original,
            CancellationToken cancellationToken)
        {
            Asked.Add(original);
            return Task.FromResult(Answer);
        }
    }
}
