using BTCPayServer.Abstractions;
using BTCPayServer.Controllers;
using BTCPayServer.Data;
using BTCPayServer.HostedServices;
using BTCPayServer.Plugins.Payjoin.Data;
using BTCPayServer.Plugins.Payjoin.IntegrationTests.TestUtils;
using BTCPayServer.Plugins.Payjoin.Services;
using BTCPayServer.Tests;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NBitcoin;
using Xunit;

namespace BTCPayServer.Plugins.Payjoin.IntegrationTests;

[Collection(nameof(NonParallelizableCollectionDefinition))]
public class PayjoinSenderIntegrationTests(ITestOutputHelper helper) : UnitTestBase(helper)
{
    // The sender records the base URL of the request that started it, so a background poller
    // can still build the links a pending transaction needs. Tests have no HttpContext.
    private static readonly RequestBaseUrl TestRequestBaseUrl = RequestBaseUrl.FromUrl(new Uri("http://127.0.0.1/"));

    [Theory]
    [InlineData(100, true)]
    [InlineData(1100, true)]
    [InlineData(5000, false)]
    [Trait("Integration", "Integration")]
    public async Task StoreHotWalletPaysPluginInvoiceThroughAsyncSenderSession(int feeRateSatPerKvB, bool selectInput)
    {
        // The full wallet-side loop inside one BTCPay instance: the merchant store receives
        // through the plugin's receiver sessions, and the payer store pays through the new
        // async sender session. Both background pollers run as hosted services, so after
        // StartAsync the payjoin completes with no further calls from the test.
        using var cts = new CancellationTokenSource(PayjoinIntegrationTestSupport.TestTimeout);
        using var tester = CreateServerTester(scope: $"{nameof(StoreHotWalletPaysPluginInvoiceThroughAsyncSenderSession)}-{feeRateSatPerKvB}", newDb: true);
        var feeRateSatPerVb = feeRateSatPerKvB / 1000m;
        var mempoolInfo = await tester.ExplorerNode.GetMempoolInfo(cts.Token).ConfigureAwait(true);
        Assert.NotNull(mempoolInfo?.MempoolMinfeeRate);
        Assert.SkipWhen(mempoolInfo.MempoolMinfeeRate.SatoshiPerByte > feeRateSatPerVb,
            $"This case needs a Core mempool minimum of at most {feeRateSatPerVb} sat/vB.");

        var context = await PayjoinAccountTestHelper.CreateInitializedTestContextAsync(tester, cancellationToken: cts.Token).ConfigureAwait(true);
        var payer = await PayjoinAccountTestHelper.CreateInitializedAccountAsync(tester, context.Network, cancellationToken: cts.Token).ConfigureAwait(true);
        string[]? selectedInputs = null;
        if (selectInput)
        {
            var payerOutpoints = await PayjoinIntegrationTestSupport.GetReceiverOutpointsAsync(tester, payer.StoreId, confirmedOnly: true, cts.Token).ConfigureAwait(true);
            selectedInputs = [payerOutpoints.OrderBy(outpoint => outpoint, StringComparer.Ordinal).First()];
        }

        await PayjoinIntegrationTestSupport.EnablePayjoinAsync(tester, context.Merchant.StoreId, cancellationToken: cts.Token).ConfigureAwait(true);
        // The payer store needs the OHTTP relay configuration; the sender session posts and
        // polls through the store's configured relays.
        await PayjoinIntegrationTestSupport.EnablePayjoinAsync(tester, payer.StoreId, cancellationToken: cts.Token).ConfigureAwait(true);

        var receiverOutpointsBeforePayment = await PayjoinIntegrationTestSupport.GetReceiverOutpointsAsync(
            tester,
            context.Merchant.StoreId,
            confirmedOnly: true,
            cts.Token).ConfigureAwait(true);
        Assert.NotEmpty(receiverOutpointsBeforePayment);

        var (invoiceId, bip21Response) = await PayjoinIntegrationTestSupport.CreateInvoiceAndGetBip21Async(tester, context.Merchant, cts.Token).ConfigureAwait(true);
        PayjoinIntegrationTestSupport.AssertPayjoinBip21(bip21Response);
        await PayjoinReceiverTestHelper.AssertReceiverSessionEventuallyCreatedAsync(tester, invoiceId, cts.Token).ConfigureAwait(true);

        var senderService = tester.PayTester.GetService<PayjoinSenderService>();
        var startResult = await senderService.StartAsync(payer.StoreId, bip21Response.Bip21, feeRateSatPerVb, TestRequestBaseUrl, selectedInputs, cts.Token).ConfigureAwait(true);
        Assert.True(startResult.Success, startResult.Error);
        Assert.NotNull(startResult.SenderSessionId);
        Assert.NotNull(startResult.OriginalTransactionId);

        // A duplicate submission of the same URI must be refused while the session runs.
        var duplicate = await senderService.StartAsync(payer.StoreId, bip21Response.Bip21, feeRateSatPerVb, TestRequestBaseUrl, selectedInputs, cts.Token).ConfigureAwait(true);
        Assert.False(duplicate.Success);

        var senderSessionStore = tester.PayTester.GetService<PayjoinSenderSessionStore>();

        // The session's coins are reserved where core can see them: a Signed pending
        // transaction holds the signed original, so an ordinary send cannot pick the same
        // outpoints, and its broadcast button is the operator's manual fallback.
        var pendingTransactionService = tester.PayTester.GetService<PendingTransactionService>();
        Assert.True(senderSessionStore.TryGetSession(startResult.SenderSessionId!, out var liveSession));
        Assert.NotNull(liveSession!.CoinReservationTransactionId);
        var reservations = await pendingTransactionService
            .GetPendingTransactions(PayjoinConstants.BitcoinCode, payer.StoreId)
            .WaitAsync(cts.Token).ConfigureAwait(true);
        var reservation = Assert.Single(reservations, p => p.Id == liveSession.CoinReservationTransactionId);
        Assert.Equal(PendingTransactionState.Signed, reservation.State);
        Assert.Equal(
            liveSession.OutpointsUsed.OrderBy(x => x, StringComparer.Ordinal),
            reservation.OutpointsUsed.OrderBy(x => x, StringComparer.Ordinal));
        if (selectedInputs is not null)
        {
            Assert.Equal(selectedInputs, liveSession.OutpointsUsed);
        }

        var originalPsbt = PSBT.Parse(reservation.GetBlob()!.PSBT, context.Network.NBitcoinNetwork);
        var original = Transaction.Parse(liveSession.OriginalTransactionHex!, context.Network.NBitcoinNetwork);
        var originalSize = original.GetVirtualSize();
        var originalFee = originalPsbt.GetFee().Satoshi;
        var minimumFee = Math.Ceiling(feeRateSatPerVb * originalSize);
        Assert.True(originalFee >= minimumFee, $"Original fee {originalFee} sat for {originalSize} vB is below {minimumFee} sat at {feeRateSatPerVb} sat/vB.");
        TestLogs.LogInformation($"Original {original.GetHash()} at {feeRateSatPerVb} sat/vB paid {originalFee} sat for {originalSize} vB.");

        PayjoinSenderSessionState? completedSession = null;
        await AsyncPolling.WaitUntilAsync(
            PayjoinIntegrationTestSupport.TestTimeout,
            TimeSpan.FromSeconds(1),
            _ =>
            {
                if (senderSessionStore.TryGetSession(startResult.SenderSessionId!, out var session) &&
                    session!.Status != PayjoinSenderSessionStatus.Pending)
                {
                    completedSession = session;
                    return Task.FromResult(true);
                }

                return Task.FromResult(false);
            },
            shouldRetry: null,
            _ => $"Sender session {startResult.SenderSessionId} did not complete. Last status: {(senderSessionStore.TryGetSession(startResult.SenderSessionId!, out var last) ? last!.Status.ToString() : "missing")}, failure: {last?.FailureMessage}",
            cts.Token).ConfigureAwait(true);

        Assert.NotNull(completedSession);
        Assert.Equal(PayjoinSenderSessionStatus.CompletedPayjoin, completedSession!.Status);
        Assert.NotNull(completedSession.BroadcastTransactionId);
        // A broadcast equal to the original would mean the fallback ran instead of the payjoin.
        Assert.NotEqual(startResult.OriginalTransactionId, completedSession.BroadcastTransactionId);

        var rewardAddress = await tester.ExplorerNode.GetNewAddressAsync(cts.Token).ConfigureAwait(true);
        await tester.ExplorerNode.GenerateToAddressAsync(1, rewardAddress, cts.Token).ConfigureAwait(true);

        await context.Merchant.WaitInvoicePaid(invoiceId).WaitAsync(cts.Token).ConfigureAwait(true);

        var bestBlock = await tester.ExplorerNode.GetBestBlockHashAsync(cts.Token).ConfigureAwait(true);
        var broadcastTransaction = await tester.ExplorerNode
            .GetRawTransactionAsync(uint256.Parse(completedSession.BroadcastTransactionId!), bestBlock, cancellationToken: cts.Token)
            .ConfigureAwait(true);

        // The defining property of the payjoin: the receiver contributed one of its own
        // confirmed inputs to the sender's transaction.
        Assert.Contains(
            broadcastTransaction.Inputs,
            input => receiverOutpointsBeforePayment.Contains(input.PrevOut.ToString()));
        TestLogs.LogInformation($"Payjoin {broadcastTransaction.GetHash()} confirmed in block {bestBlock}. Invoice {invoiceId} paid.");

        // The reservation settles on its own: the payjoin spent its coins, so core's chain
        // watcher invalidates the row and its outpoints stop being excluded from sends.
        await AsyncPolling.WaitUntilAsync(
            TimeSpan.FromSeconds(45),
            TimeSpan.FromSeconds(1),
            async _ =>
            {
                var stillHeld = await pendingTransactionService
                    .GetPendingTransactions(PayjoinConstants.BitcoinCode, payer.StoreId)
                    .ConfigureAwait(false);
                return stillHeld.All(p => p.Id != liveSession.CoinReservationTransactionId);
            },
            shouldRetry: null,
            _ =>
            {
                var row = pendingTransactionService.GetPendingTransaction(
                    new PendingTransactionService.PendingTransactionFullId(
                        PayjoinConstants.BitcoinCode, payer.StoreId, liveSession.CoinReservationTransactionId!))
                    .GetAwaiter().GetResult();
                return $"The coin reservation kept holding its outpoints after the payjoin completed. Row state: {row?.State.ToString() ?? "missing"}, outpoints: {string.Join(",", row?.OutpointsUsed ?? [])}, payjoin: {completedSession.BroadcastTransactionId}.";
            },
            cts.Token).ConfigureAwait(true);

        await PayjoinReceiverTestHelper.AssertReceiverSessionEventuallyRemovedAsync(tester, invoiceId, cts.Token).ConfigureAwait(true);
    }

    // TODO: Re-enable together with the receiver's restart test when the integration test
    // harness can perform a real BTCPay server restart without disposing the shared service
    // provider. The body already passes its assertions; the harness fails in Dispose afterwards.
    [Fact(Skip = "Temporarily disabled: test harness restart disposes the shared service provider.")]
    [Trait("Integration", "Integration")]
    public async Task InFlightSenderSessionSurvivesServerRestartAndCompletesPayjoin()
    {
        // The sender's recovery line is its event log: every library transition persists before
        // anything acts on it, so a restart replays the log and resumes from the last persisted
        // state. The restart lands right after the session starts, which is the widest recovery
        // window a run can face.
        using var cts = new CancellationTokenSource(PayjoinIntegrationTestSupport.TestTimeout);
        using var tester = CreateServerTester(newDb: true);
        var context = await PayjoinAccountTestHelper.CreateInitializedTestContextAsync(tester, cancellationToken: cts.Token).ConfigureAwait(true);
        var payer = await PayjoinAccountTestHelper.CreateInitializedAccountAsync(tester, context.Network, cancellationToken: cts.Token).ConfigureAwait(true);

        await PayjoinIntegrationTestSupport.EnablePayjoinAsync(tester, context.Merchant.StoreId, cancellationToken: cts.Token).ConfigureAwait(true);
        await PayjoinIntegrationTestSupport.EnablePayjoinAsync(tester, payer.StoreId, cancellationToken: cts.Token).ConfigureAwait(true);

        var receiverOutpointsBeforePayment = await PayjoinIntegrationTestSupport.GetReceiverOutpointsAsync(
            tester,
            context.Merchant.StoreId,
            confirmedOnly: true,
            cts.Token).ConfigureAwait(true);
        Assert.NotEmpty(receiverOutpointsBeforePayment);

        var (invoiceId, bip21Response) = await PayjoinIntegrationTestSupport.CreateInvoiceAndGetBip21Async(tester, context.Merchant, cts.Token).ConfigureAwait(true);
        await PayjoinReceiverTestHelper.AssertReceiverSessionEventuallyCreatedAsync(tester, invoiceId, cts.Token).ConfigureAwait(true);

        var senderService = tester.PayTester.GetService<PayjoinSenderService>();
        var startResult = await senderService.StartAsync(payer.StoreId, bip21Response.Bip21, feeRateSatPerVb: 5m, TestRequestBaseUrl, selectedInputs: null, cts.Token).ConfigureAwait(true);
        Assert.True(startResult.Success, startResult.Error);

        tester.PayTester.Dispose();
        await tester.StartAsync().WaitAsync(cts.Token).ConfigureAwait(true);

        var senderSessionStore = tester.PayTester.GetService<PayjoinSenderSessionStore>();
        PayjoinSenderSessionState? completedSession = null;
        await AsyncPolling.WaitUntilAsync(
            PayjoinIntegrationTestSupport.TestTimeout,
            TimeSpan.FromSeconds(1),
            _ =>
            {
                if (senderSessionStore.TryGetSession(startResult.SenderSessionId!, out var session) &&
                    session!.Status != PayjoinSenderSessionStatus.Pending)
                {
                    completedSession = session;
                    return Task.FromResult(true);
                }

                return Task.FromResult(false);
            },
            shouldRetry: null,
            _ => $"Sender session {startResult.SenderSessionId} did not complete after the restart. Last status: {(senderSessionStore.TryGetSession(startResult.SenderSessionId!, out var last) ? last!.Status.ToString() : "missing")}, failure: {last?.FailureMessage}",
            cts.Token).ConfigureAwait(true);

        Assert.NotNull(completedSession);
        Assert.Equal(PayjoinSenderSessionStatus.CompletedPayjoin, completedSession!.Status);
        Assert.NotEqual(startResult.OriginalTransactionId, completedSession.BroadcastTransactionId);

        var rewardAddress = await tester.ExplorerNode.GetNewAddressAsync(cts.Token).ConfigureAwait(true);
        await tester.ExplorerNode.GenerateToAddressAsync(1, rewardAddress, cts.Token).ConfigureAwait(true);
        await context.Merchant.WaitInvoicePaid(invoiceId).WaitAsync(cts.Token).ConfigureAwait(true);

        var bestBlock = await tester.ExplorerNode.GetBestBlockHashAsync(cts.Token).ConfigureAwait(true);
        var broadcastTransaction = await tester.ExplorerNode
            .GetRawTransactionAsync(uint256.Parse(completedSession.BroadcastTransactionId!), bestBlock, cancellationToken: cts.Token)
            .ConfigureAwait(true);
        Assert.Contains(
            broadcastTransaction.Inputs,
            input => receiverOutpointsBeforePayment.Contains(input.PrevOut.ToString()));
    }

    [Fact]
    [Trait("Integration", "Integration")]
    public async Task StoreColdWalletPaysPluginInvoiceAfterTwoOffServerSignatures()
    {
        // The same loop with a wallet the server cannot sign for. The payer store holds a
        // watch-only derivation scheme, so the session parks on a BTCPay pending transaction
        // twice: once for the original, and once more for the receiver's proposal, which is a
        // different transaction. The test plays the operator and signs both off the server.
        using var cts = new CancellationTokenSource(PayjoinIntegrationTestSupport.TestTimeout);
        using var tester = CreateServerTester(newDb: true);
        var context = await PayjoinAccountTestHelper.CreateInitializedTestContextAsync(tester, cancellationToken: cts.Token).ConfigureAwait(true);
        var payer = await PayjoinAccountTestHelper.CreateInitializedAccountAsync(
            tester,
            context.Network,
            serverHoldsKeys: false,
            cancellationToken: cts.Token).ConfigureAwait(true);

        await PayjoinIntegrationTestSupport.EnablePayjoinAsync(tester, context.Merchant.StoreId, cancellationToken: cts.Token).ConfigureAwait(true);
        await PayjoinIntegrationTestSupport.EnablePayjoinAsync(tester, payer.StoreId, cancellationToken: cts.Token).ConfigureAwait(true);

        var receiverOutpointsBeforePayment = await PayjoinIntegrationTestSupport.GetReceiverOutpointsAsync(
            tester,
            context.Merchant.StoreId,
            confirmedOnly: true,
            cts.Token).ConfigureAwait(true);
        Assert.NotEmpty(receiverOutpointsBeforePayment);

        var (invoiceId, bip21Response) = await PayjoinIntegrationTestSupport.CreateInvoiceAndGetBip21Async(tester, context.Merchant, cts.Token).ConfigureAwait(true);
        PayjoinIntegrationTestSupport.AssertPayjoinBip21(bip21Response);
        await PayjoinReceiverTestHelper.AssertReceiverSessionEventuallyCreatedAsync(tester, invoiceId, cts.Token).ConfigureAwait(true);

        var senderService = tester.PayTester.GetService<PayjoinSenderService>();
        var startResult = await senderService.StartAsync(payer.StoreId, bip21Response.Bip21, feeRateSatPerVb: 5m, TestRequestBaseUrl, selectedInputs: null, cts.Token).ConfigureAwait(true);
        Assert.True(startResult.Success, startResult.Error);
        // Nothing was signed on the server, so the session waits instead of starting.
        Assert.NotNull(startResult.PendingTransactionId);

        var senderSessionStore = tester.PayTester.GetService<PayjoinSenderSessionStore>();
        var senderSessionId = startResult.SenderSessionId!;
        Assert.True(senderSessionStore.TryGetSession(senderSessionId, out var awaitingSession));
        Assert.Equal(PayjoinSenderSessionStatus.AwaitingSignature, awaitingSession!.Status);
        Assert.Empty(awaitingSession.Events);

        // The first signature is the original. It starts the session, and the poller takes over.
        await SignPendingTransactionAsync(tester, payer, startResult.PendingTransactionId!, cts.Token).ConfigureAwait(true);

        // The second signature is the receiver's proposal, which the processor parks on a new
        // pending transaction as soon as the proposal comes back through the directory.
        var proposalPendingTransactionId = await WaitForNextPendingTransactionAsync(
            senderSessionStore,
            senderSessionId,
            startResult.PendingTransactionId!,
            cts.Token).ConfigureAwait(true);
        await SignPendingTransactionAsync(tester, payer, proposalPendingTransactionId, cts.Token).ConfigureAwait(true);

        var completedSession = await WaitForTerminalSessionAsync(senderSessionStore, senderSessionId, cts.Token).ConfigureAwait(true);
        Assert.Equal(PayjoinSenderSessionStatus.CompletedPayjoin, completedSession.Status);
        Assert.NotNull(completedSession.BroadcastTransactionId);
        Assert.NotEqual(startResult.OriginalTransactionId, completedSession.BroadcastTransactionId);

        // Nothing actionable stays behind: neither signing round's row, nor the coin
        // reservation, may keep asking the operator for anything or keep holding coins.
        await AssertNoActionablePendingTransactionEventuallyAsync(tester, payer.StoreId, cts.Token).ConfigureAwait(true);

        var rewardAddress = await tester.ExplorerNode.GetNewAddressAsync(cts.Token).ConfigureAwait(true);
        await tester.ExplorerNode.GenerateToAddressAsync(1, rewardAddress, cts.Token).ConfigureAwait(true);

        await context.Merchant.WaitInvoicePaid(invoiceId).WaitAsync(cts.Token).ConfigureAwait(true);
        await PayjoinReceiverTestHelper.AssertReceiverSessionEventuallyRemovedAsync(tester, invoiceId, cts.Token).ConfigureAwait(true);

        var bestBlock = await tester.ExplorerNode.GetBestBlockHashAsync(cts.Token).ConfigureAwait(true);
        var broadcastTransaction = await tester.ExplorerNode
            .GetRawTransactionAsync(uint256.Parse(completedSession.BroadcastTransactionId!), bestBlock, cancellationToken: cts.Token)
            .ConfigureAwait(true);

        Assert.Contains(
            broadcastTransaction.Inputs,
            input => receiverOutpointsBeforePayment.Contains(input.PrevOut.ToString()));
    }

    [Fact]
    [Trait("Integration", "Integration")]
    public async Task ColdWalletSessionReconcilesSignaturesCollectedWhilePollingIsStopped()
    {
        // Sign while no sender worker is running, then drive recovery explicitly. Neither
        // signing round may require an in-memory event to reach the sender.
        using var cts = new CancellationTokenSource(PayjoinIntegrationTestSupport.TestTimeout);
        using var tester = CreateServerTester(newDb: true);
        var context = await PayjoinAccountTestHelper.CreateInitializedTestContextAsync(tester, cancellationToken: cts.Token).ConfigureAwait(true);
        var payer = await PayjoinAccountTestHelper.CreateInitializedAccountAsync(
            tester,
            context.Network,
            serverHoldsKeys: false,
            cancellationToken: cts.Token).ConfigureAwait(true);

        await PayjoinIntegrationTestSupport.EnablePayjoinAsync(tester, context.Merchant.StoreId, cancellationToken: cts.Token).ConfigureAwait(true);
        await PayjoinIntegrationTestSupport.EnablePayjoinAsync(tester, payer.StoreId, cancellationToken: cts.Token).ConfigureAwait(true);

        var poller = tester.PayTester.ServiceProvider
            .GetServices<IHostedService>()
            .OfType<PayjoinSenderPoller>()
            .Single();
        await poller.StopAsync(cts.Token).ConfigureAwait(true);
        var processor = tester.PayTester.GetService<IPayjoinSenderSessionProcessor>();

        var (invoiceId, bip21Response) = await PayjoinIntegrationTestSupport.CreateInvoiceAndGetBip21Async(tester, context.Merchant, cts.Token).ConfigureAwait(true);
        await PayjoinReceiverTestHelper.AssertReceiverSessionEventuallyCreatedAsync(tester, invoiceId, cts.Token).ConfigureAwait(true);

        var senderService = tester.PayTester.GetService<PayjoinSenderService>();
        var startResult = await senderService.StartAsync(payer.StoreId, bip21Response.Bip21, feeRateSatPerVb: 5m, TestRequestBaseUrl, selectedInputs: null, cts.Token).ConfigureAwait(true);
        Assert.True(startResult.Success, startResult.Error);
        Assert.NotNull(startResult.PendingTransactionId);

        var senderSessionStore = tester.PayTester.GetService<PayjoinSenderSessionStore>();
        var senderSessionId = startResult.SenderSessionId!;

        await SignPendingTransactionAsync(tester, payer, startResult.PendingTransactionId!, cts.Token).ConfigureAwait(true);
        var proposalPendingTransactionId = await WaitForNextPendingTransactionAsync(
            senderSessionStore,
            senderSessionId,
            startResult.PendingTransactionId!,
            cts.Token, processor).ConfigureAwait(true);
        await SignPendingTransactionAsync(tester, payer, proposalPendingTransactionId, cts.Token).ConfigureAwait(true);

        var completedSession = await WaitForTerminalSessionAsync(senderSessionStore, senderSessionId, cts.Token, processor).ConfigureAwait(true);
        Assert.Equal(PayjoinSenderSessionStatus.CompletedPayjoin, completedSession.Status);
        Assert.NotEqual(startResult.OriginalTransactionId, completedSession.BroadcastTransactionId);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [Trait("Integration", "Integration")]
    public async Task HotWalletCancellationWaitsForTheConfirmedWinner(bool originalWins, bool receiverBroadcasts)
    {
        using var cts = new CancellationTokenSource(PayjoinIntegrationTestSupport.TestTimeout);
        var token = cts.Token;
        using var tester = CreateServerTester(newDb: true);
        var context = await PayjoinAccountTestHelper.CreateInitializedTestContextAsync(tester, cancellationToken: token);
        var payer = await PayjoinAccountTestHelper.CreateInitializedAccountAsync(tester, context.Network, serverHoldsKeys: true, cancellationToken: token);
        await PayjoinIntegrationTestSupport.EnablePayjoinAsync(tester, context.Merchant.StoreId, cancellationToken: token);
        await PayjoinIntegrationTestSupport.EnablePayjoinAsync(tester, payer.StoreId, cancellationToken: token);
        await tester.PayTester.ServiceProvider.GetServices<IHostedService>().OfType<PayjoinSenderPoller>().Single().StopAsync(token);
        var (_, invoice) = await PayjoinIntegrationTestSupport.CreateInvoiceAndGetBip21Async(tester, context.Merchant, token);
        var started = await tester.PayTester.GetService<PayjoinSenderService>()
            .StartAsync(payer.StoreId, invoice.Bip21, 5m, TestRequestBaseUrl, null, token);
        Assert.True(started.Success, started.Error);
        var id = started.SenderSessionId!;
        var store = tester.PayTester.GetService<PayjoinSenderSessionStore>();
        var processor = tester.PayTester.GetService<IPayjoinSenderSessionProcessor>();
        Assert.True(store.TryMarkPaymentExposed(id));
        Assert.True(store.TryGetSession(id, out var shared));
        await AssertWalletAbortBlockedAsync(payer, store, shared!.CoinReservationTransactionId!);
        var fee = await processor.CancellationFeeAsync(payer.StoreId, id);
        Assert.NotNull(fee);
        Assert.False((await processor.CancelOnChainAsync(payer.StoreId, id, fee.Value + 1, token)).Success);
        var request = await processor.CancelOnChainAsync(payer.StoreId, id, fee.Value, token);
        Assert.True(request.Success, request.Error);
        Assert.True(store.TryGetSession(id, out var session));
        Assert.True(session!.Cancelling);
        Assert.True(store.ProtectsReservation(payer.StoreId, session.CoinReservationTransactionId!));
        Assert.Null(session.CancellationRequestId);
        await AssertWalletAbortBlockedAsync(payer, store, session.CoinReservationTransactionId!);
        var original = Transaction.Parse(session.OriginalTransactionHex!, Network.RegTest);
        var cancel = Transaction.Parse(session.CancellationTransactionHex!, Network.RegTest);
        var miner = await tester.ExplorerNode.GetNewAddressAsync(token);
        if (receiverBroadcasts)
            await tester.ExplorerNode.SendRawTransactionAsync(original, token);
        if (!originalWins)
        {
            await processor.ProcessTickAsync(token);
            Assert.Contains(cancel.GetHash(), await tester.ExplorerNode.GetRawMempoolAsync(token));
            await processor.ProcessTickAsync(token);
            Assert.NotEmpty(store.GetOutpointsHeldByLiveSessions(payer.StoreId));
        }
        await tester.ExplorerNode.GenerateToAddressAsync(1, miner, token);
        var ended = await WaitForTerminalSessionAsync(store, id, token, processor);
        Assert.Equal(originalWins ? PayjoinSenderSessionStatus.CompletedFallback : PayjoinSenderSessionStatus.Cancelled, ended.Status);
        Assert.Equal((originalWins ? original : cancel).GetHash().ToString(), ended.BroadcastTransactionId);
        Assert.Empty(store.GetOutpointsHeldByLiveSessions(payer.StoreId));
        await AssertNoActionablePendingTransactionEventuallyAsync(tester, payer.StoreId, token);
    }

    private static async Task AssertWalletAbortBlockedAsync(TestAccount payer, PayjoinSenderSessionStore store, string reservation)
    {
        using var controller = payer.GetController<UIWalletsController>();
        var filter = new PayjoinSenderAbortFilter(store);
        foreach (var action in new[] { nameof(UIWalletsController.CancelPendingTransaction), nameof(UIWalletsController.CancelPendingTransactionConfirmed) })
        {
            var descriptor = new ActionDescriptor { RouteValues = { ["action"] = action } };
            var context = new ActionContext(new DefaultHttpContext(), new RouteData(), descriptor);
            var request = new ActionExecutingContext(context, [], new Dictionary<string, object?>
            {
                ["walletId"] = new WalletId(payer.StoreId, PayjoinConstants.BitcoinCode),
                ["pendingTransactionId"] = reservation
            }, controller);
            await filter.OnActionExecutionAsync(request, () => throw new InvalidOperationException("Wallet released a payjoin reservation.")).ConfigureAwait(true);
            Assert.Equal("UIPayjoinSender", Assert.IsType<RedirectToActionResult>(request.Result).ControllerName);
        }
    }

    [Fact]
    [Trait("Integration", "Integration")]
    public async Task CoinSelectionFromTheSendScreenDecidesWhichCoinsThePayjoinSpends()
    {
        // The send screen is where a payment starts, and the coins the operator picks there have
        // to be the coins the payjoin spends. The receiver adds an input of its own on top; every
        // other input must be the one that was chosen.
        using var cts = new CancellationTokenSource(PayjoinIntegrationTestSupport.TestTimeout);
        using var tester = CreateServerTester(newDb: true);
        var context = await PayjoinAccountTestHelper.CreateInitializedTestContextAsync(tester, cancellationToken: cts.Token).ConfigureAwait(true);
        var payer = await PayjoinAccountTestHelper.CreateInitializedAccountAsync(tester, context.Network, cancellationToken: cts.Token).ConfigureAwait(true);

        await PayjoinIntegrationTestSupport.EnablePayjoinAsync(tester, context.Merchant.StoreId, cancellationToken: cts.Token).ConfigureAwait(true);
        await PayjoinIntegrationTestSupport.EnablePayjoinAsync(tester, payer.StoreId, cancellationToken: cts.Token).ConfigureAwait(true);

        // The payer wallet is funded with more than one coin, so a choice is a real choice.
        var payerOutpoints = await PayjoinIntegrationTestSupport.GetReceiverOutpointsAsync(
            tester,
            payer.StoreId,
            confirmedOnly: true,
            cts.Token).ConfigureAwait(true);
        Assert.True(payerOutpoints.Count > 1, "the payer wallet needs more than one coin for this test to mean anything");
        var chosenOutpoint = payerOutpoints.OrderBy(x => x, StringComparer.Ordinal).First();

        var (invoiceId, bip21Response) = await PayjoinIntegrationTestSupport.CreateInvoiceAndGetBip21Async(tester, context.Merchant, cts.Token).ConfigureAwait(true);
        await PayjoinReceiverTestHelper.AssertReceiverSessionEventuallyCreatedAsync(tester, invoiceId, cts.Token).ConfigureAwait(true);

        var senderService = tester.PayTester.GetService<PayjoinSenderService>();
        var startResult = await senderService.StartAsync(
            payer.StoreId,
            bip21Response.Bip21,
            feeRateSatPerVb: 5m,
            TestRequestBaseUrl,
            selectedInputs: [chosenOutpoint],
            cts.Token).ConfigureAwait(true);
        Assert.True(startResult.Success, startResult.Error);

        var senderSessionStore = tester.PayTester.GetService<PayjoinSenderSessionStore>();
        Assert.True(senderSessionStore.TryGetSession(startResult.SenderSessionId!, out var session));
        // The session records what it committed, and it committed only what was chosen.
        Assert.Equal([chosenOutpoint], session!.OutpointsUsed);

        var completedSession = await WaitForTerminalSessionAsync(senderSessionStore, startResult.SenderSessionId!, cts.Token).ConfigureAwait(true);
        Assert.Equal(PayjoinSenderSessionStatus.CompletedPayjoin, completedSession.Status);

        var rewardAddress = await tester.ExplorerNode.GetNewAddressAsync(cts.Token).ConfigureAwait(true);
        await tester.ExplorerNode.GenerateToAddressAsync(1, rewardAddress, cts.Token).ConfigureAwait(true);
        var bestBlock = await tester.ExplorerNode.GetBestBlockHashAsync(cts.Token).ConfigureAwait(true);
        var broadcastTransaction = await tester.ExplorerNode
            .GetRawTransactionAsync(uint256.Parse(completedSession.BroadcastTransactionId!), bestBlock, cancellationToken: cts.Token)
            .ConfigureAwait(true);

        var spentByThisWallet = broadcastTransaction.Inputs
            .Select(x => x.PrevOut.ToString())
            .Where(payerOutpoints.Contains)
            .ToArray();
        Assert.Equal([chosenOutpoint], spentByThisWallet);
    }

    [Fact]
    [Trait("Integration", "Integration")]
    public async Task CancelRefusesASharedPaymentUntilTheOperatorExplicitlyPaysNow()
    {
        // Stopping a session stops the payjoin, not the payment. The operator signs the original,
        // refuses the receiver's proposal, and the original goes to the network on its own.
        using var cts = new CancellationTokenSource(PayjoinIntegrationTestSupport.TestTimeout);
        using var tester = CreateServerTester(newDb: true);
        var context = await PayjoinAccountTestHelper.CreateInitializedTestContextAsync(tester, cancellationToken: cts.Token).ConfigureAwait(true);
        var payer = await PayjoinAccountTestHelper.CreateInitializedAccountAsync(
            tester,
            context.Network,
            serverHoldsKeys: false,
            cancellationToken: cts.Token).ConfigureAwait(true);

        await PayjoinIntegrationTestSupport.EnablePayjoinAsync(tester, context.Merchant.StoreId, cancellationToken: cts.Token).ConfigureAwait(true);
        await PayjoinIntegrationTestSupport.EnablePayjoinAsync(tester, payer.StoreId, cancellationToken: cts.Token).ConfigureAwait(true);

        var (invoiceId, bip21Response) = await PayjoinIntegrationTestSupport.CreateInvoiceAndGetBip21Async(tester, context.Merchant, cts.Token).ConfigureAwait(true);
        await PayjoinReceiverTestHelper.AssertReceiverSessionEventuallyCreatedAsync(tester, invoiceId, cts.Token).ConfigureAwait(true);

        var senderService = tester.PayTester.GetService<PayjoinSenderService>();
        var startResult = await senderService.StartAsync(payer.StoreId, bip21Response.Bip21, feeRateSatPerVb: 5m, TestRequestBaseUrl, selectedInputs: null, cts.Token).ConfigureAwait(true);
        Assert.True(startResult.Success, startResult.Error);

        var senderSessionStore = tester.PayTester.GetService<PayjoinSenderSessionStore>();
        var senderSessionId = startResult.SenderSessionId!;
        await SignPendingTransactionAsync(tester, payer, startResult.PendingTransactionId!, cts.Token).ConfigureAwait(true);

        // Wait until the receiver's proposal is back and parked for its own signature. The session
        // is idle there, so the stop below races with nothing.
        await WaitForNextPendingTransactionAsync(
            senderSessionStore,
            senderSessionId,
            startResult.PendingTransactionId!,
            cts.Token).ConfigureAwait(true);

        var processor = tester.PayTester.GetService<IPayjoinSenderSessionProcessor>();
        var cancelResult = await processor.CancelAsync(payer.StoreId, senderSessionId, cts.Token).ConfigureAwait(true);
        Assert.False(cancelResult.Success);
        Assert.True(senderSessionStore.TryGetSession(senderSessionId, out var stillLive));
        Assert.Equal(PayjoinSenderSessionStatus.AwaitingSignature, stillLive!.Status);
        cancelResult = await processor.PayNowAsync(payer.StoreId, senderSessionId, cts.Token).ConfigureAwait(true);
        Assert.True(cancelResult.Success, cancelResult.Error);
        Assert.Equal(startResult.OriginalTransactionId, cancelResult.BroadcastTransactionId);

        Assert.True(senderSessionStore.TryGetSession(senderSessionId, out var stopped));
        Assert.Equal(PayjoinSenderSessionStatus.CompletedFallback, stopped!.Status);
        Assert.Equal(startResult.OriginalTransactionId, stopped.BroadcastTransactionId);

        // The plain payment is a real transaction on the network, and it pays the merchant.
        var rewardAddress = await tester.ExplorerNode.GetNewAddressAsync(cts.Token).ConfigureAwait(true);
        await tester.ExplorerNode.GenerateToAddressAsync(1, rewardAddress, cts.Token).ConfigureAwait(true);
        await context.Merchant.WaitInvoicePaid(invoiceId).WaitAsync(cts.Token).ConfigureAwait(true);
    }

    [Fact]
    [Trait("Integration", "Integration")]
    public async Task ASpentReceiverInputLeavesThePaymentToTheOperatorUntilTheOriginalIsBroadcast()
    {
        // Between the proposal coming back and its broadcast, the receiver's contributed input
        // can be spent by something else. The payjoin is then refused permanently. The session
        // must not send the original by itself: it waits for the operator. The receiver holds
        // that original too, and once it broadcasts it the session completes.
        using var cts = new CancellationTokenSource(PayjoinIntegrationTestSupport.TestTimeout);
        using var tester = CreateServerTester(newDb: true);
        var context = await PayjoinAccountTestHelper.CreateInitializedTestContextAsync(tester, cancellationToken: cts.Token).ConfigureAwait(true);
        var payer = await PayjoinAccountTestHelper.CreateInitializedAccountAsync(
            tester,
            context.Network,
            serverHoldsKeys: false,
            cancellationToken: cts.Token).ConfigureAwait(true);

        await PayjoinIntegrationTestSupport.EnablePayjoinAsync(tester, context.Merchant.StoreId, cancellationToken: cts.Token).ConfigureAwait(true);
        await PayjoinIntegrationTestSupport.EnablePayjoinAsync(tester, payer.StoreId, cancellationToken: cts.Token).ConfigureAwait(true);

        var (invoiceId, bip21Response) = await PayjoinIntegrationTestSupport.CreateInvoiceAndGetBip21Async(tester, context.Merchant, cts.Token).ConfigureAwait(true);
        await PayjoinReceiverTestHelper.AssertReceiverSessionEventuallyCreatedAsync(tester, invoiceId, cts.Token).ConfigureAwait(true);

        var senderService = tester.PayTester.GetService<PayjoinSenderService>();
        var startResult = await senderService.StartAsync(payer.StoreId, bip21Response.Bip21, feeRateSatPerVb: 5m, TestRequestBaseUrl, selectedInputs: null, cts.Token).ConfigureAwait(true);
        Assert.True(startResult.Success, startResult.Error);
        await SignPendingTransactionAsync(tester, payer, startResult.PendingTransactionId!, cts.Token).ConfigureAwait(true);

        var senderSessionStore = tester.PayTester.GetService<PayjoinSenderSessionStore>();
        var proposalPendingTransactionId = await WaitForNextPendingTransactionAsync(
            senderSessionStore,
            startResult.SenderSessionId!,
            startResult.PendingTransactionId!,
            cts.Token).ConfigureAwait(true);

        // The session is parked for its second signature, so nothing races this: find the
        // receiver's contributed input and spend it first.
        Assert.True(senderSessionStore.TryGetSession(startResult.SenderSessionId!, out var parkedSession));
        var pendingTransactionService = tester.PayTester.GetService<PendingTransactionService>();
        var proposalRow = await pendingTransactionService.GetPendingTransaction(
            new PendingTransactionService.PendingTransactionFullId(
                PayjoinConstants.BitcoinCode, payer.StoreId, proposalPendingTransactionId)).ConfigureAwait(true);
        var network = tester.NetworkProvider.GetNetwork<BTCPayNetwork>(PayjoinConstants.BitcoinCode);
        Assert.NotNull(network);
        var proposalPsbt = PSBT.Parse(proposalRow!.GetBlob()!.PSBT, network!.NBitcoinNetwork);
        var receiverInput = proposalPsbt.Inputs
            .Select(i => i.PrevOut.ToString())
            .Single(o => !parkedSession!.OutpointsUsed.Contains(o));
        await SpendOutpointAsync(tester, context.Merchant, network, receiverInput, cts.Token).ConfigureAwait(true);
        // Mine the double-spend: an unconfirmed conflict could still be replaced by the
        // payjoin's higher fee, but a mined one makes the receiver's input permanently gone.
        var minerAddress = await tester.ExplorerNode.GetNewAddressAsync(cts.Token).ConfigureAwait(true);
        await tester.ExplorerNode.GenerateToAddressAsync(1, minerAddress, cts.Token).ConfigureAwait(true);

        await SignPendingTransactionAsync(tester, payer, proposalPendingTransactionId, cts.Token).ConfigureAwait(true);

        var waitingSession = await WaitForOperatorDecisionAsync(senderSessionStore, startResult.SenderSessionId!, cts.Token).ConfigureAwait(true);
        // More sweeps change nothing: the original stays unsent.
        await tester.PayTester.GetService<IPayjoinSenderSessionProcessor>().ProcessTickAsync(cts.Token).ConfigureAwait(true);
        Assert.DoesNotContain(uint256.Parse(startResult.OriginalTransactionId!), await tester.ExplorerNode.GetRawMempoolAsync(cts.Token).ConfigureAwait(true));

        // Play the receiver, who broadcasts the original it was given.
        await tester.ExplorerNode.SendRawTransactionAsync(
            Transaction.Parse(waitingSession.OriginalTransactionHex!, network.NBitcoinNetwork), cts.Token).ConfigureAwait(true);

        var completedSession = await WaitForTerminalSessionAsync(senderSessionStore, startResult.SenderSessionId!, cts.Token).ConfigureAwait(true);
        Assert.Equal(PayjoinSenderSessionStatus.CompletedFallback, completedSession.Status);
        Assert.Equal(startResult.OriginalTransactionId, completedSession.BroadcastTransactionId);
        await AssertNoActionablePendingTransactionEventuallyAsync(tester, payer.StoreId, cts.Token).ConfigureAwait(true);

        // The plain payment is real and pays the merchant.
        var rewardAddress = await tester.ExplorerNode.GetNewAddressAsync(cts.Token).ConfigureAwait(true);
        await tester.ExplorerNode.GenerateToAddressAsync(1, rewardAddress, cts.Token).ConfigureAwait(true);
        await context.Merchant.WaitInvoicePaid(invoiceId).WaitAsync(cts.Token).ConfigureAwait(true);
    }

    [Fact]
    [Trait("Integration", "Integration")]
    public async Task AnOperatorWhoPaidAnotherWaySignsACancellationWithoutPayingAgain()
    {
        // An operator who stopped waiting on a payjoin pays the invoice with an ordinary send.
        // The session holds its own coins, so that send spends different ones and the signed
        // original stays valid. When the payjoin then fails, broadcasting the original would
        // pay the merchant a second time: the session waits, and the operator cancels on-chain.
        using var cts = new CancellationTokenSource(PayjoinIntegrationTestSupport.TestTimeout);
        using var tester = CreateServerTester(newDb: true);
        var context = await PayjoinAccountTestHelper.CreateInitializedTestContextAsync(tester, cancellationToken: cts.Token).ConfigureAwait(true);
        var payer = await PayjoinAccountTestHelper.CreateInitializedAccountAsync(
            tester,
            context.Network,
            serverHoldsKeys: false,
            cancellationToken: cts.Token).ConfigureAwait(true);

        await PayjoinIntegrationTestSupport.EnablePayjoinAsync(tester, context.Merchant.StoreId, cancellationToken: cts.Token).ConfigureAwait(true);
        await PayjoinIntegrationTestSupport.EnablePayjoinAsync(tester, payer.StoreId, cancellationToken: cts.Token).ConfigureAwait(true);

        var (invoiceId, bip21Response) = await PayjoinIntegrationTestSupport.CreateInvoiceAndGetBip21Async(tester, context.Merchant, cts.Token).ConfigureAwait(true);
        await PayjoinReceiverTestHelper.AssertReceiverSessionEventuallyCreatedAsync(tester, invoiceId, cts.Token).ConfigureAwait(true);

        var senderService = tester.PayTester.GetService<PayjoinSenderService>();
        var startResult = await senderService.StartAsync(payer.StoreId, bip21Response.Bip21, feeRateSatPerVb: 5m, TestRequestBaseUrl, selectedInputs: null, cts.Token).ConfigureAwait(true);
        Assert.True(startResult.Success, startResult.Error);
        await SignPendingTransactionAsync(tester, payer, startResult.PendingTransactionId!, cts.Token).ConfigureAwait(true);

        var senderSessionStore = tester.PayTester.GetService<PayjoinSenderSessionStore>();
        var proposalPendingTransactionId = await WaitForNextPendingTransactionAsync(
            senderSessionStore,
            startResult.SenderSessionId!,
            startResult.PendingTransactionId!,
            cts.Token).ConfigureAwait(true);

        // The session is parked for its second signature, so nothing races this. Pay the same
        // address from coins the session does not hold.
        Assert.True(senderSessionStore.TryGetSession(startResult.SenderSessionId!, out var parkedSession));
        var network = tester.NetworkProvider.GetNetwork<BTCPayNetwork>(PayjoinConstants.BitcoinCode);
        Assert.NotNull(network);
        var sessionOutpoints = parkedSession!.OutpointsUsed.Select(OutPoint.Parse).ToList();
        await PayFromOtherCoinsAsync(
            tester,
            payer,
            network!,
            BitcoinAddress.Create(parkedSession.DestinationAddress, network!.NBitcoinNetwork),
            Money.Satoshis(parkedSession.AmountSats),
            sessionOutpoints,
            cts.Token).ConfigureAwait(true);

        // Make the payjoin fail the way the test above does: spend the receiver's input.
        var pendingTransactionService = tester.PayTester.GetService<PendingTransactionService>();
        var proposalRow = await pendingTransactionService.GetPendingTransaction(
            new PendingTransactionService.PendingTransactionFullId(
                PayjoinConstants.BitcoinCode, payer.StoreId, proposalPendingTransactionId)).ConfigureAwait(true);
        var proposalPsbt = PSBT.Parse(proposalRow!.GetBlob()!.PSBT, network.NBitcoinNetwork);
        var receiverInput = proposalPsbt.Inputs
            .Select(i => i.PrevOut.ToString())
            .Single(o => !parkedSession.OutpointsUsed.Contains(o));
        await SpendOutpointAsync(tester, context.Merchant, network, receiverInput, cts.Token).ConfigureAwait(true);
        var minerAddress = await tester.ExplorerNode.GetNewAddressAsync(cts.Token).ConfigureAwait(true);
        await tester.ExplorerNode.GenerateToAddressAsync(1, minerAddress, cts.Token).ConfigureAwait(true);

        await SignPendingTransactionAsync(tester, payer, proposalPendingTransactionId, cts.Token).ConfigureAwait(true);

        await WaitForOperatorDecisionAsync(senderSessionStore, startResult.SenderSessionId!, cts.Token).ConfigureAwait(true);
        var processor = tester.PayTester.GetService<IPayjoinSenderSessionProcessor>();
        var id = startResult.SenderSessionId!;
        var fee = await processor.CancellationFeeAsync(payer.StoreId, id).ConfigureAwait(true);
        Assert.NotNull(fee);
        PayjoinSenderCancelResult? result = null;
        await AsyncPolling.WaitUntilAsync(TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(1),
            async _ => (result = await processor.CancelOnChainAsync(payer.StoreId, id, fee.Value, cts.Token).ConfigureAwait(false)).Success,
            shouldRetry: null, _ => $"Cancellation failed: {result?.Error}", cts.Token).ConfigureAwait(true);
        Assert.True(senderSessionStore.TryGetSession(id, out var cancelling));
        Assert.True(cancelling!.Cancelling);
        Assert.NotNull(cancelling.CancellationRequestId);
        Assert.True(cancelling.NeedsCancellationSignature);
        var cancellation = Transaction.Parse(cancelling.CancellationTransactionHex!, network.NBitcoinNetwork);
        Assert.Equal(sessionOutpoints, cancellation.Inputs.Select(i => i.PrevOut));
        Assert.NotNull(await tester.ExplorerClient.GetKeyInformationAsync(payer.DerivationScheme,
            Assert.Single(cancellation.Outputs).ScriptPubKey, cts.Token).ConfigureAwait(true));
        await SignPendingTransactionAsync(tester, payer, cancelling.CancellationRequestId!, cts.Token).ConfigureAwait(true);
        await AsyncPolling.WaitUntilAsync(TimeSpan.FromSeconds(45), TimeSpan.FromSeconds(1),
            async _ => (await tester.ExplorerNode.GetRawMempoolAsync(cts.Token).ConfigureAwait(false)).Contains(cancellation.GetHash()),
            shouldRetry: null, _ => "Cancellation did not reach the mempool", cts.Token).ConfigureAwait(true);
        Assert.NotEmpty(senderSessionStore.GetOutpointsHeldByLiveSessions(payer.StoreId));
        Assert.True(senderSessionStore.ProtectsReservation(payer.StoreId, startResult.PendingTransactionId!));
        await tester.ExplorerNode.GenerateToAddressAsync(1, minerAddress, cts.Token).ConfigureAwait(true);
        var ended = await WaitForTerminalSessionAsync(senderSessionStore, id, cts.Token).ConfigureAwait(true);
        Assert.Equal(PayjoinSenderSessionStatus.Cancelled, ended.Status);
        Assert.Equal(cancellation.GetHash().ToString(), ended.BroadcastTransactionId);
        Assert.Empty(senderSessionStore.GetOutpointsHeldByLiveSessions(payer.StoreId));
        await AssertNoActionablePendingTransactionEventuallyAsync(tester, payer.StoreId, cts.Token).ConfigureAwait(true);
        foreach (var outpoint in sessionOutpoints)
            Assert.Null(await tester.ExplorerNode.GetTxOutAsync(outpoint.Hash, (int)outpoint.N, cancellationToken: cts.Token).ConfigureAwait(true));

        await context.Merchant.WaitInvoicePaid(invoiceId).WaitAsync(cts.Token).ConfigureAwait(true);
    }

    /// <summary>
    /// Plays the operator at BTCPay's ordinary send screen: pay an address from this wallet,
    /// leaving alone the coins a payjoin session holds.
    /// </summary>
    private static async Task PayFromOtherCoinsAsync(
        ServerTester tester,
        TestAccount account,
        BTCPayNetwork network,
        BitcoinAddress destination,
        Money amount,
        List<OutPoint> heldOutpoints,
        CancellationToken cancellationToken)
    {
        var explorerClient = tester.PayTester.GetService<ExplorerClientProvider>().GetExplorerClient(network);
        var psbtResponse = await explorerClient.CreatePSBTAsync(
            account.DerivationScheme,
            new NBXplorer.Models.CreatePSBTRequest
            {
                ExcludeOutpoints = heldOutpoints,
                Destinations =
                {
                    new NBXplorer.Models.CreatePSBTDestination
                    {
                        Destination = destination,
                        Amount = amount
                    }
                },
                FeePreference = new NBXplorer.Models.FeePreference { ExplicitFeeRate = new FeeRate(2m) }
            },
            cancellationToken).ConfigureAwait(true);
        Assert.NotNull(psbtResponse);

        var signedPsbt = await account.Sign(psbtResponse!.PSBT).ConfigureAwait(true);
        Assert.True(signedPsbt.TryFinalize(out var errors), string.Join("; ", (errors ?? []).Select(e => e.ToString())));
        var broadcast = await explorerClient.BroadcastAsync(signedPsbt.ExtractTransaction(), cancellationToken).ConfigureAwait(true);
        Assert.True(broadcast.Success, broadcast.RPCCodeMessage ?? broadcast.RPCMessage);
    }

    /// <summary>
    /// Spends one specific outpoint of an account's wallet to a throwaway address, which is the
    /// double-spend the tests above need to arrange.
    /// </summary>
    private static async Task SpendOutpointAsync(
        ServerTester tester,
        TestAccount account,
        BTCPayNetwork network,
        string outpoint,
        CancellationToken cancellationToken)
    {
        var explorerClient = tester.PayTester.GetService<ExplorerClientProvider>().GetExplorerClient(network);
        var destination = await tester.ExplorerNode.GetNewAddressAsync(cancellationToken).ConfigureAwait(true);
        var psbtResponse = await explorerClient.CreatePSBTAsync(
            account.DerivationScheme,
            new NBXplorer.Models.CreatePSBTRequest
            {
                IncludeOnlyOutpoints = [OutPoint.Parse(outpoint)],
                Destinations =
                {
                    new NBXplorer.Models.CreatePSBTDestination
                    {
                        Destination = destination,
                        SweepAll = true
                    }
                },
                FeePreference = new NBXplorer.Models.FeePreference { ExplicitFeeRate = new FeeRate(2m) }
            },
            cancellationToken).ConfigureAwait(true);
        Assert.NotNull(psbtResponse);

        var signedPsbt = await account.Sign(psbtResponse!.PSBT).ConfigureAwait(true);
        Assert.True(signedPsbt.TryFinalize(out var errors), string.Join("; ", (errors ?? []).Select(e => e.ToString())));
        var broadcast = await explorerClient
            .BroadcastAsync(signedPsbt.ExtractTransaction(), cancellationToken).ConfigureAwait(true);
        Assert.True(broadcast.Success, broadcast.RPCCodeMessage ?? broadcast.RPCMessage);
    }

    /// <summary>
    /// Waits until the store has no Pending or Signed pending transaction left: nothing that
    /// asks the operator for anything, and nothing that keeps holding coins.
    /// </summary>
    private static async Task AssertNoActionablePendingTransactionEventuallyAsync(
        ServerTester tester,
        string storeId,
        CancellationToken cancellationToken)
    {
        var pendingTransactionService = tester.PayTester.GetService<PendingTransactionService>();
        await AsyncPolling.WaitUntilAsync(
            TimeSpan.FromSeconds(45),
            TimeSpan.FromSeconds(1),
            async _ =>
            {
                var actionable = await pendingTransactionService
                    .GetPendingTransactions(PayjoinConstants.BitcoinCode, storeId)
                    .ConfigureAwait(false);
                return !actionable.Any();
            },
            shouldRetry: null,
            _ => "A pending transaction stayed actionable after the session completed.",
            cancellationToken).ConfigureAwait(true);
    }

    /// <summary>
    /// Plays the operator at BTCPay's pending-transaction screen: read the transaction, sign it
    /// with the seed the server does not hold, and hand the signature back.
    /// </summary>
    private static async Task SignPendingTransactionAsync(
        ServerTester tester,
        TestAccount payer,
        string pendingTransactionId,
        CancellationToken cancellationToken)
    {
        var pendingTransactionService = tester.PayTester.GetService<PendingTransactionService>();
        var fullId = new PendingTransactionService.PendingTransactionFullId(
            PayjoinConstants.BitcoinCode,
            payer.StoreId,
            pendingTransactionId);
        var pendingTransaction = await pendingTransactionService.GetPendingTransaction(fullId).ConfigureAwait(true);
        Assert.NotNull(pendingTransaction);

        var network = tester.NetworkProvider.GetNetwork<BTCPayNetwork>(PayjoinConstants.BitcoinCode);
        Assert.NotNull(network);
        var blob = pendingTransaction!.GetBlob();
        Assert.NotNull(blob);
        var unsignedPsbt = PSBT.Parse(blob!.PSBT, network!.NBitcoinNetwork);
        var signedPsbt = await payer.Sign(unsignedPsbt).ConfigureAwait(true);

        var collected = await pendingTransactionService
            .CollectSignature(fullId, signedPsbt, cancellationToken)
            .ConfigureAwait(true);
        Assert.NotNull(collected);
        Assert.Equal(PendingTransactionState.Signed, collected!.State);
    }

    private static async Task<string> WaitForNextPendingTransactionAsync(
        PayjoinSenderSessionStore senderSessionStore,
        string senderSessionId,
        string previousPendingTransactionId,
        CancellationToken cancellationToken,
        IPayjoinSenderSessionProcessor? processor = null)
    {
        string? pendingTransactionId = null;
        await AsyncPolling.WaitUntilAsync(
            PayjoinIntegrationTestSupport.TestTimeout,
            TimeSpan.FromSeconds(1),
            async _ =>
            {
                if (processor is not null)
                    await processor.ProcessTickAsync(cancellationToken).ConfigureAwait(false);
                if (senderSessionStore.TryGetSession(senderSessionId, out var session) &&
                    session!.Status == PayjoinSenderSessionStatus.AwaitingSignature &&
                    session.PendingTransactionId is not null &&
                    session.PendingTransactionId != previousPendingTransactionId)
                {
                    pendingTransactionId = session.PendingTransactionId;
                    return true;
                }

                return false;
            },
            shouldRetry: null,
            _ => $"Sender session {senderSessionId} never asked for a signature on the proposal. Last status: {(senderSessionStore.TryGetSession(senderSessionId, out var last) ? last!.Status.ToString() : "missing")}, failure: {last?.FailureMessage}",
            cancellationToken).ConfigureAwait(true);

        Assert.NotNull(pendingTransactionId);
        return pendingTransactionId!;
    }

    private static async Task<PayjoinSenderSessionState> WaitForOperatorDecisionAsync(
        PayjoinSenderSessionStore senderSessionStore,
        string senderSessionId,
        CancellationToken cancellationToken)
    {
        PayjoinSenderSessionState? session = null;
        await AsyncPolling.WaitUntilAsync(
            TimeSpan.FromSeconds(120),
            TimeSpan.FromSeconds(1),
            _ => Task.FromResult(senderSessionStore.TryGetSession(senderSessionId, out session) && session!.AwaitsOperator),
            shouldRetry: null,
            _ => $"Sender session {senderSessionId} never waited for the operator. Last status: {session?.Status.ToString() ?? "missing"}, failure: {session?.FailureMessage}",
            cancellationToken).ConfigureAwait(true);
        Assert.Null(session!.BroadcastTransactionId);
        return session;
    }

    private static async Task<PayjoinSenderSessionState> WaitForTerminalSessionAsync(
        PayjoinSenderSessionStore senderSessionStore,
        string senderSessionId,
        CancellationToken cancellationToken,
        IPayjoinSenderSessionProcessor? processor = null)
    {
        PayjoinSenderSessionState? completedSession = null;
        await AsyncPolling.WaitUntilAsync(
            PayjoinIntegrationTestSupport.TestTimeout,
            TimeSpan.FromSeconds(1),
            async _ =>
            {
                if (processor is not null)
                    await processor.ProcessTickAsync(cancellationToken).ConfigureAwait(false);
                if (senderSessionStore.TryGetSession(senderSessionId, out var session) &&
                    session!.Status is not PayjoinSenderSessionStatus.Pending
                        and not PayjoinSenderSessionStatus.AwaitingSignature)
                {
                    completedSession = session;
                    return true;
                }

                return false;
            },
            shouldRetry: null,
            _ => $"Sender session {senderSessionId} did not complete. Last status: {(senderSessionStore.TryGetSession(senderSessionId, out var last) ? last!.Status.ToString() : "missing")}, failure: {last?.FailureMessage}",
            cancellationToken).ConfigureAwait(true);

        Assert.NotNull(completedSession);
        return completedSession!;
    }
}
