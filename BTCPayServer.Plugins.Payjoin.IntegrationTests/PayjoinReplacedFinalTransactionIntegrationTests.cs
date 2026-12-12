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

    // The poller may hold a "still valid" answer about the payjoin transaction from just before
    // the replacement, and only asks the node again once that answer expires. Allow for that plus
    // several poll ticks (5 seconds each).
    private static readonly TimeSpan OutcomeTimeout = PayjoinTransactionLivenessProbe.VerdictLifetime + TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ScenarioTimeout = PayjoinIntegrationTestSupport.TestTimeout + OutcomeTimeout;

    // Longer than two ticks of the receiver poller (5 seconds each), so a tick that re-credits
    // the payment from its confirmation count is caught.
    private static readonly TimeSpan ObservationWindow = TimeSpan.FromSeconds(12);
    private static readonly Money ReplacementFee = Money.Satoshis(50_000);
    private static readonly Money UntrackedWalletFunding = Money.Coins(1.0m);
    private static readonly FeeRate UntrackedOriginalFeeRate = new(1.0m);

    [Fact]
    [Trait("Integration", "Integration")]
    public async Task ReplacedPayjoinStopsCountingTowardTheInvoiceAndIsNotCreditedAgain()
    {
        using var cts = new CancellationTokenSource(ScenarioTimeout);
        using var tester = CreateServerTester(newDb: true);
        var context = await PayjoinAccountTestHelper.CreateInitializedTestContextAsync(tester, cancellationToken: cts.Token).ConfigureAwait(true);
        var payer = await PayjoinAccountTestHelper.CreateInitializedAccountAsync(tester, context.Network, cancellationToken: cts.Token).ConfigureAwait(true);
        var explorerClient = tester.PayTester.GetService<ExplorerClientProvider>().GetExplorerClient(context.Network);

        await RunReplacementScenarioAsync(
            tester,
            context,
            new PayjoinTestPayer(tester, payer, context.Network, mineBlockAfterBroadcast: false),
            async (senderTransaction, token) =>
            {
                var coins = new List<Coin>();
                foreach (var input in senderTransaction.Inputs)
                {
                    var funding = await explorerClient.GetTransactionAsync(input.PrevOut.Hash, token).ConfigureAwait(false);
                    Assert.NotNull(funding?.Transaction);
                    coins.Add(new Coin(funding.Transaction, input.PrevOut.N));
                }
                return coins;
            },
            (psbt, _) => payer.Sign(psbt),
            senderIsTracked: true,
            cts.Token).ConfigureAwait(true);
    }

    [Fact]
    [Trait("Integration", "Integration")]
    public async Task ReplacedPayjoinFromAWalletBtcPayDoesNotTrackStopsCountingTowardTheInvoice()
    {
        using var cts = new CancellationTokenSource(ScenarioTimeout);
        using var tester = CreateServerTester(newDb: true);
        var context = await PayjoinAccountTestHelper.CreateInitializedTestContextAsync(tester, cancellationToken: cts.Token).ConfigureAwait(true);

        // The sender's coin sits on a key that only this test holds, so BTCPay and NBXplorer never
        // learn about the replacement through a tracked wallet.
        using var senderKey = new Key();
        var senderAddress = senderKey.PubKey.GetAddress(ScriptPubKeyType.Segwit, context.Network.NBitcoinNetwork);
        var fundingTransactionId = await tester.ExplorerNode.SendToAddressAsync(senderAddress, UntrackedWalletFunding, cancellationToken: cts.Token).ConfigureAwait(true);
        var fundingTransaction = await tester.ExplorerNode.GetRawTransactionAsync(fundingTransactionId, cancellationToken: cts.Token).ConfigureAwait(true);
        var senderCoin = fundingTransaction.Outputs.AsCoins().Single(coin => coin.ScriptPubKey == senderAddress.ScriptPubKey);
        await tester.ExplorerNode.GenerateAsync(1, cts.Token).ConfigureAwait(true);

        Task<PSBT> SignWithSenderKey(PSBT psbt, CancellationToken _)
        {
            psbt.AddCoins(senderCoin);
            psbt.SignWithKeys(senderKey);
            return Task.FromResult(psbt);
        }

        // The payer account only names the sender in the helper's messages; its wallet is unused.
        var payer = await PayjoinAccountTestHelper.CreateInitializedAccountAsync(
            tester, context.Network, confirmFunding: false, initialFundingUtxoCount: 0, cancellationToken: cts.Token).ConfigureAwait(true);
        var untrackedPayer = new PayjoinTestPayer(tester, payer, context.Network, mineBlockAfterBroadcast: false)
        {
            FundFromUntrackedWalletAsync = (destination, amount, _) =>
            {
                var builder = context.Network.NBitcoinNetwork.CreateTransactionBuilder();
                builder.OptInRBF = true;
                var original = builder
                    .AddCoins(senderCoin)
                    .Send(destination, amount)
                    .SetChange(senderAddress)
                    .SendEstimatedFees(UntrackedOriginalFeeRate)
                    .BuildPSBT(false);
                return Task.FromResult(original);
            },
            SignWithUntrackedWalletAsync = SignWithSenderKey
        };

        var (payjoinTransactionId, replacementId) = await RunReplacementScenarioAsync(
            tester,
            context,
            untrackedPayer,
            (_, _) => Task.FromResult<IReadOnlyList<Coin>>([senderCoin]),
            SignWithSenderKey,
            senderIsTracked: false,
            cts.Token).ConfigureAwait(true);

        // NBXplorer never saw the replacement. It may still mark the payjoin transaction as
        // replaced once the node drops it, but only with a placeholder id, never the replacement.
        var explorerClient = tester.PayTester.GetService<ExplorerClientProvider>().GetExplorerClient(context.Network);
        var recorded = await explorerClient.GetTransactionAsync(payjoinTransactionId, cts.Token).ConfigureAwait(true);
        Assert.NotNull(recorded);
        Assert.NotEqual(replacementId, recorded.ReplacedBy);
    }

    private async Task<(uint256 PayjoinTransactionId, uint256 ReplacementId)> RunReplacementScenarioAsync(
        ServerTester tester,
        PayjoinAccountTestHelper.TestContext context,
        PayjoinTestPayer payjoinPayer,
        Func<Transaction, CancellationToken, Task<IReadOnlyList<Coin>>> senderCoinsOf,
        Func<PSBT, CancellationToken, Task<PSBT>> signSenderInputs,
        bool senderIsTracked,
        CancellationToken cancellationToken)
    {
        await PayjoinIntegrationTestSupport.EnablePayjoinAsync(tester, context.Merchant.StoreId, cancellationToken: cancellationToken).ConfigureAwait(true);
        var payjoinContext = await PayjoinInvoiceTestHelper.PreparePayjoinInvoiceAsync(tester, context.Merchant, context.Network, cancellationToken).ConfigureAwait(true);

        // Arrange: the sender broadcasts the payjoin transaction and leaves it unconfirmed.
        Transaction? payjoinTransaction = null;
        payjoinPayer.BeforeBroadcastAsync = (transaction, _) =>
        {
            payjoinTransaction = transaction;
            return Task.CompletedTask;
        };
        var payment = await payjoinPayer.PayAsync(payjoinContext.PaymentUrl, payjoinContext.OhttpRelayUrls, cancellationToken).ConfigureAwait(true);
        Assert.NotNull(payjoinTransaction);
        var payjoinTransactionId = payjoinTransaction.GetHash();
        Assert.Equal(payment.TransactionId, payjoinTransactionId.ToString());

        var credited = await WaitForPayjoinPaymentAsync(tester, payjoinContext, payjoinTransactionId, PaymentStatus.Processing, cancellationToken).ConfigureAwait(true);
        Assert.True(credited.Accounted);

        // Act: the sender's wallet replaces its transaction with one that pays a higher fee.
        var senderCoins = await senderCoinsOf(payment.SenderTransaction, cancellationToken).ConfigureAwait(true);
        var replacement = await ReplaceSenderTransactionAsync(tester, context.Network, payment.SenderTransaction, senderCoins, signSenderInputs, cancellationToken).ConfigureAwait(true);
        TestLogs.LogInformation($"Payjoin {payjoinTransactionId} replaced by {replacement.GetHash()} (sender tracked: {senderIsTracked}).");

        // Assert: the receiver's own polling finds the payjoin transaction gone, the payment stops
        // counting, and no later poll tick credits it again while it still shows zero confirmations.
        await WaitForPayjoinPaymentAsync(tester, payjoinContext, payjoinTransactionId, PaymentStatus.Unaccounted, cancellationToken).ConfigureAwait(true);
        await AssertPayjoinPaymentStaysUnaccountedAsync(tester, payjoinContext, payjoinTransactionId, cancellationToken).ConfigureAwait(true);

        // The replacement confirms: the platform re-examines the invoice on the new block, and
        // the plugin must still not credit the replaced payment.
        await tester.ExplorerNode.GenerateAsync(1, cancellationToken).ConfigureAwait(true);
        await AssertPayjoinPaymentStaysUnaccountedAsync(tester, payjoinContext, payjoinTransactionId, cancellationToken).ConfigureAwait(true);

        var invoice = await tester.PayTester.GetService<InvoiceRepository>().GetInvoice(payjoinContext.InvoiceId).WaitAsync(cancellationToken).ConfigureAwait(true);
        Assert.DoesNotContain(invoice.GetPayments(true), item => item.PaymentMethodId == payjoinContext.PaymentMethodId);
        Assert.Equal(payjoinContext.ExpectedDue, invoice.GetPaymentPrompt(payjoinContext.PaymentMethodId)!.Calculate().Due);

        // The bridge is not retired as settled; it stays open and later expires for review.
        var bridge = await tester.PayTester.GetService<IPayjoinAccountingBridgeService>()
            .TryGetByInvoiceIdAsync(payjoinContext.InvoiceId, cancellationToken).ConfigureAwait(true);
        Assert.NotNull(bridge);
        Assert.Equal(PayjoinAccountingBridgeStatus.PendingFinalTransaction, bridge.Status);
        return (payjoinTransactionId, replacement.GetHash());
    }

    private static async Task<Transaction> ReplaceSenderTransactionAsync(
        ServerTester tester,
        BTCPayNetwork network,
        Transaction senderTransaction,
        IReadOnlyList<Coin> senderCoins,
        Func<PSBT, CancellationToken, Task<PSBT>> signSenderInputs,
        CancellationToken cancellationToken)
    {
        var replacement = network.NBitcoinNetwork.CreateTransaction();
        foreach (var input in senderTransaction.Inputs)
        {
            Assert.Contains(senderCoins, coin => coin.Outpoint == input.PrevOut);
            replacement.Inputs.Add(new TxIn(input.PrevOut) { Sequence = Sequence.OptInRBF });
        }

        var total = senderCoins.Select(coin => coin.Amount).Sum();
        var refundAddress = await tester.ExplorerNode.GetNewAddressAsync(cancellationToken).ConfigureAwait(false);
        replacement.Outputs.Add(total - ReplacementFee, refundAddress);

        var psbt = PSBT.FromTransaction(replacement, network.NBitcoinNetwork);
        psbt.AddCoins(senderCoins.ToArray<ICoin>());
        var signed = await signSenderInputs(psbt, cancellationToken).ConfigureAwait(false);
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
