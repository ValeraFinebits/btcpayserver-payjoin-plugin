using System.Diagnostics;
using BTCPayServer.Data;
using BTCPayServer.Payments.Bitcoin;
using BTCPayServer.Plugins.Payjoin.Data;
using BTCPayServer.Plugins.Payjoin.IntegrationTests.TestUtils;
using BTCPayServer.Plugins.Payjoin.Services;
using BTCPayServer.Services.Invoices;
using BTCPayServer.Tests;
using NBitcoin;
using Xunit;

namespace BTCPayServer.Plugins.Payjoin.IntegrationTests;

[Collection(nameof(NonParallelizableCollectionDefinition))]
public sealed class PayjoinReplacedFinalTransactionIntegrationTests(ITestOutputHelper helper) : UnitTestBase(helper)
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan OutcomeTimeout = TimeSpan.FromSeconds(40);

    // Longer than two ticks of the receiver poller (5 seconds each), so a tick that re-credits
    // the payment from its confirmation count is caught.
    private static readonly TimeSpan ObservationWindow = TimeSpan.FromSeconds(12);
    private static readonly Money ReplacementFee = Money.Satoshis(50_000);

    [Fact]
    [Trait("Integration", "Integration")]
    public async Task ReplacedPayjoinStopsCountingTowardTheInvoiceAndIsNotCreditedAgain()
    {
        using var cts = new CancellationTokenSource(PayjoinIntegrationTestSupport.TestTimeout);
        using var tester = CreateServerTester(newDb: true);
        var context = await PayjoinAccountTestHelper.CreateInitializedTestContextAsync(tester, cancellationToken: cts.Token).ConfigureAwait(true);
        var payer = await PayjoinAccountTestHelper.CreateInitializedAccountAsync(tester, context.Network, cancellationToken: cts.Token).ConfigureAwait(true);
        await PayjoinIntegrationTestSupport.EnablePayjoinAsync(tester, context.Merchant.StoreId, cancellationToken: cts.Token).ConfigureAwait(true);
        var payjoinContext = await PayjoinInvoiceTestHelper.PreparePayjoinInvoiceAsync(tester, context.Merchant, context.Network, cts.Token).ConfigureAwait(true);

        // Arrange: the sender broadcasts the payjoin transaction and leaves it unconfirmed.
        Transaction? payjoinTransaction = null;
        var payjoinPayer = new PayjoinTestPayer(tester, payer, context.Network, mineBlockAfterBroadcast: false)
        {
            BeforeBroadcastAsync = (transaction, _) =>
            {
                payjoinTransaction = transaction;
                return Task.CompletedTask;
            }
        };
        var payment = await payjoinPayer.PayAsync(payjoinContext.PaymentUrl, payjoinContext.OhttpRelayUrls, cts.Token).ConfigureAwait(true);
        Assert.NotNull(payjoinTransaction);
        var payjoinTransactionId = payjoinTransaction.GetHash();
        Assert.Equal(payment.TransactionId, payjoinTransactionId.ToString());

        var credited = await WaitForPayjoinPaymentAsync(tester, payjoinContext, payjoinTransactionId, PaymentStatus.Processing, cts.Token).ConfigureAwait(true);
        Assert.True(credited.Accounted);

        var probe = tester.PayTester.GetService<IPayjoinTransactionLivenessProbe>();
        Assert.Equal(
            PayjoinTransactionLiveness.Live,
            await probe.ProbeAsync(context.Network, payjoinTransaction, requireFreshLiveVerdict: true, cts.Token).ConfigureAwait(true));

        // Act: the sender's wallet replaces its transaction with one that pays a higher fee.
        var replacement = await ReplaceSenderTransactionAsync(tester, payer, context.Network, payment.SenderTransaction, cts.Token).ConfigureAwait(true);
        TestLogs.LogInformation($"Payjoin {payjoinTransactionId} replaced by {replacement.GetHash()}.");

        // Assert: the node refuses the payjoin transaction, the payment stops counting, and no
        // later poll tick credits it again while it still shows zero confirmations.
        Assert.Equal(
            PayjoinTransactionLiveness.Dead,
            await probe.ProbeAsync(context.Network, payjoinTransaction, requireFreshLiveVerdict: true, cts.Token).ConfigureAwait(true));
        await WaitForPayjoinPaymentAsync(tester, payjoinContext, payjoinTransactionId, PaymentStatus.Unaccounted, cts.Token).ConfigureAwait(true);
        await AssertPayjoinPaymentStaysUnaccountedAsync(tester, payjoinContext, payjoinTransactionId, cts.Token).ConfigureAwait(true);

        // The replacement confirms: the platform re-examines the invoice on the new block, and
        // the plugin must still not credit the replaced payment.
        await tester.ExplorerNode.GenerateAsync(1, cts.Token).ConfigureAwait(true);
        Assert.Equal(
            PayjoinTransactionLiveness.Dead,
            await probe.ProbeAsync(context.Network, payjoinTransaction, requireFreshLiveVerdict: true, cts.Token).ConfigureAwait(true));
        await AssertPayjoinPaymentStaysUnaccountedAsync(tester, payjoinContext, payjoinTransactionId, cts.Token).ConfigureAwait(true);

        var invoice = await tester.PayTester.GetService<InvoiceRepository>().GetInvoice(payjoinContext.InvoiceId).WaitAsync(cts.Token).ConfigureAwait(true);
        Assert.DoesNotContain(invoice.GetPayments(true), item => item.PaymentMethodId == payjoinContext.PaymentMethodId);
        Assert.Equal(payjoinContext.ExpectedDue, invoice.GetPaymentPrompt(payjoinContext.PaymentMethodId)!.Calculate().Due);

        // The bridge is not retired as settled; it stays open and later expires for review.
        var bridge = await tester.PayTester.GetService<IPayjoinAccountingBridgeService>()
            .TryGetByInvoiceIdAsync(payjoinContext.InvoiceId, cts.Token).ConfigureAwait(true);
        Assert.NotNull(bridge);
        Assert.Equal(PayjoinAccountingBridgeStatus.PendingFinalTransaction, bridge.Status);
    }

    private static async Task<Transaction> ReplaceSenderTransactionAsync(
        ServerTester tester, TestAccount payer, BTCPayNetwork network, Transaction senderTransaction, CancellationToken cancellationToken)
    {
        var explorerClient = tester.PayTester.GetService<ExplorerClientProvider>().GetExplorerClient(network);
        var replacement = network.NBitcoinNetwork.CreateTransaction();
        var spentCoins = new List<Coin>();
        foreach (var input in senderTransaction.Inputs)
        {
            var funding = await explorerClient.GetTransactionAsync(input.PrevOut.Hash, cancellationToken).ConfigureAwait(false);
            Assert.NotNull(funding?.Transaction);
            spentCoins.Add(new Coin(funding.Transaction, input.PrevOut.N));
            replacement.Inputs.Add(new TxIn(input.PrevOut) { Sequence = Sequence.OptInRBF });
        }

        var total = spentCoins.Select(coin => coin.Amount).Sum();
        var refundAddress = await tester.ExplorerNode.GetNewAddressAsync(cancellationToken).ConfigureAwait(false);
        replacement.Outputs.Add(total - ReplacementFee, refundAddress);

        var psbt = PSBT.FromTransaction(replacement, network.NBitcoinNetwork);
        psbt.AddCoins(spentCoins.ToArray<ICoin>());
        var signed = await payer.Sign(psbt).ConfigureAwait(false);
        Assert.True(signed.TryFinalize(out var errors), $"Replacement could not be finalized: {string.Join("; ", errors?.Select(error => error.ToString()) ?? [])}");

        var transaction = signed.ExtractTransaction();
        await tester.ExplorerNode.SendRawTransactionAsync(transaction, cancellationToken).ConfigureAwait(false);
        return transaction;
    }

    private static async Task<PaymentEntity> WaitForPayjoinPaymentAsync(
        ServerTester tester, PayjoinInvoiceTestHelper.PayjoinInvoiceContext context, uint256 transactionId, PaymentStatus expectedStatus, CancellationToken cancellationToken)
    {
        PaymentEntity? latest = null;
        await AsyncPolling.WaitUntilAsync(OutcomeTimeout, PollInterval, async token =>
        {
            latest = await FindPayjoinPaymentAsync(tester, context, transactionId, token).ConfigureAwait(false);
            return latest?.Status == expectedStatus;
        }, shouldRetry: null, _ => $"Payjoin payment for {transactionId} did not become {expectedStatus}; current status: {latest?.Status.ToString() ?? "not recorded"}.", cancellationToken).ConfigureAwait(false);
        Assert.NotNull(latest);
        return latest;
    }

    private static async Task AssertPayjoinPaymentStaysUnaccountedAsync(
        ServerTester tester, PayjoinInvoiceTestHelper.PayjoinInvoiceContext context, uint256 transactionId, CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed < ObservationWindow)
        {
            var payment = await FindPayjoinPaymentAsync(tester, context, transactionId, cancellationToken).ConfigureAwait(false);
            Assert.NotNull(payment);
            Assert.True(
                payment.Status == PaymentStatus.Unaccounted,
                $"Payjoin payment for the replaced transaction {transactionId} was credited again as {payment.Status} after {stopwatch.Elapsed.TotalSeconds:0.0}s.");
            await Task.Delay(PollInterval, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task<PaymentEntity?> FindPayjoinPaymentAsync(
        ServerTester tester, PayjoinInvoiceTestHelper.PayjoinInvoiceContext context, uint256 transactionId, CancellationToken cancellationToken)
    {
        var invoice = await tester.PayTester.GetService<InvoiceRepository>().GetInvoice(context.InvoiceId).WaitAsync(cancellationToken).ConfigureAwait(false);
        var handler = tester.PayTester.GetService<PaymentMethodHandlerDictionary>().GetBitcoinHandler(PayjoinConstants.BitcoinCode);
        return invoice?.GetPayments(false).SingleOrDefault(payment =>
            payment.PaymentMethodId == context.PaymentMethodId &&
            payment.GetDetails<BitcoinLikePaymentData>(handler).Outpoint.Hash == transactionId);
    }
}
