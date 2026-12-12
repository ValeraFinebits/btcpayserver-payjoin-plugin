using BTCPayServer.Client.Models;
using BTCPayServer.Data;
using BTCPayServer.Events;
using BTCPayServer.Logging;
using BTCPayServer.Payments;
using BTCPayServer.Payments.Bitcoin;
using BTCPayServer.Plugins.Payjoin.Services;
using BTCPayServer.Services.Invoices;
using Microsoft.Extensions.Logging.Abstractions;
using NBitcoin;
using NBXplorer;
using NBXplorer.Models;
using Xunit;

namespace BTCPayServer.Plugins.Payjoin.Tests.Services;

public class PayjoinAccountingPaymentServiceTests
{
    private static readonly KeyPath ExpectedKeyPath = new("0/18");

    [Theory]
    [InlineData("missing-pin")]
    [InlineData("zero-pin")]
    [InlineData("negative-pin")]
    [InlineData("missing-original")]
    [InlineData("underpaid")]
    [InlineData("overpaid")]
    public async Task InconsistentAmountsRequireManualRecoveryWithoutWritingPayments(string kind)
    {
        using var fixture = EndToEndFixture.Create();
        fixture.SetFinalTransactionConfirmations(1);
        var bridge = fixture.Bridge with
        {
            EffectiveInvoiceValueSats = kind switch
            {
                "missing-pin" => null,
                "zero-pin" => 0,
                "negative-pin" => -1,
                _ => fixture.AccountedValueSats
            },
            FallbackValueSats = kind switch
            {
                "missing-original" => null,
                "underpaid" => fixture.AccountedValueSats - 1,
                "overpaid" => fixture.AccountedValueSats + 1,
                _ => fixture.AccountedValueSats
            }
        };
        var nativePayment = Assert.Single(fixture.World.Materialize().GetPayments(true));

        await Assert.ThrowsAsync<PayjoinAccountingReconciliationDataException>(() =>
            fixture.Service.ReconcileWithFinalTransactionAsync(bridge, TestContext.Current.CancellationToken));

        Assert.Single(fixture.World.Rows);
        var preserved = Assert.Single(fixture.World.Materialize().GetPayments(true));
        Assert.Equal(nativePayment.Value, preserved.Value);
        Assert.Equal(nativePayment.Status, preserved.Status);
        Assert.Equal(0, fixture.InvoiceNeedUpdateEvents);
        Assert.Equal(0, fixture.StalePaidOverCorrections);
    }

    [Fact]
    public void ResolveFinalOutputIndexFallsBackToSettlementScriptWhenExpectedFinalOutputIndexMissing()
    {
        // Arrange
        var finalTransaction = Network.RegTest.CreateTransaction();
        using var receiverKey = new Key();
        using var settlementKey = new Key();
        finalTransaction.Outputs.Add(Money.Satoshis(10_000), receiverKey.PubKey.WitHash.ScriptPubKey);
        var settlementScript = settlementKey.PubKey.WitHash.ScriptPubKey;
        finalTransaction.Outputs.Add(Money.Satoshis(20_000), settlementScript);

        var bridge = CreateBridge(settlementScript: Convert.ToHexString(settlementScript.ToBytes()), expectedFinalOutputIndex: null);

        // Act
        var outputIndex = InvokeResolveFinalOutputIndex(finalTransaction, bridge);

        // Assert
        Assert.Equal(1U, outputIndex);
    }

    [Fact]
    public void ResolveFinalOutputIndexReturnsNullWhenSettlementScriptOutputIsMissing()
    {
        // Arrange
        var finalTransaction = Network.RegTest.CreateTransaction();
        using var receiverKey = new Key();
        using var settlementKey = new Key();
        finalTransaction.Outputs.Add(Money.Satoshis(10_000), receiverKey.PubKey.WitHash.ScriptPubKey);

        var settlementScript = settlementKey.PubKey.WitHash.ScriptPubKey;
        var bridge = CreateBridge(settlementScript: Convert.ToHexString(settlementScript.ToBytes()), expectedFinalOutputIndex: null);

        // Act
        var outputIndex = InvokeResolveFinalOutputIndex(finalTransaction, bridge);

        // Assert
        Assert.Null(outputIndex);
    }

    [Theory]
    [InlineData(false, true, 0L, true)]
    [InlineData(false, true, 1L, false)]
    [InlineData(false, false, 0L, false)]
    [InlineData(true, true, 0L, false)]
    [InlineData(true, false, 5L, false)]
    public void ShouldWaitForFinalTransactionConfirmationDefersOnlyWhileAnUnconfirmedFallbackPaymentIsAccounted(
        bool finalPaymentExists,
        bool trackedPaymentExists,
        long confirmations,
        bool expected)
    {
        var shouldWait = PayjoinAccountingPaymentService.ShouldWaitForFinalTransactionConfirmation(finalPaymentExists, trackedPaymentExists, confirmations);

        Assert.Equal(expected, shouldWait);
    }

    [Fact]
    public void ResolveTrackedPaymentIdReturnsNullWhenFallbackOutPointIsMissing()
    {
        var bridge = CreateBridge(settlementScript: null, expectedFinalOutputIndex: null);

        var trackedPaymentId = PayjoinAccountingPaymentService.ResolveTrackedPaymentId(bridge);

        Assert.Null(trackedPaymentId);
    }

    [Fact]
    public void ResolveTrackedPaymentIdReturnsFallbackOutPointWhenPresent()
    {
        var bridge = CreateBridge(
            settlementScript: null,
            expectedFinalOutputIndex: null,
            fallbackTransactionId: "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
            fallbackOutputIndex: 3);

        var trackedPaymentId = PayjoinAccountingPaymentService.ResolveTrackedPaymentId(bridge);

        Assert.Equal("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa-3", trackedPaymentId);
    }

    [Fact]
    public void ResolveFinalOutputIndexThrowsWhenSettlementScriptMatchesMultipleOutputs()
    {
        // Arrange
        var finalTransaction = Network.RegTest.CreateTransaction();
        using var settlementKey = new Key();
        var settlementScript = settlementKey.PubKey.WitHash.ScriptPubKey;
        finalTransaction.Outputs.Add(Money.Satoshis(10_000), settlementScript);
        finalTransaction.Outputs.Add(Money.Satoshis(20_000), settlementScript);

        var bridge = CreateBridge(settlementScript: Convert.ToHexString(settlementScript.ToBytes()), expectedFinalOutputIndex: null);

        // Act + Assert
        var ex = Assert.Throws<PayjoinAccountingReconciliationDataException>(() => InvokeResolveFinalOutputIndex(finalTransaction, bridge));
        Assert.Contains("Ambiguous settlement script persisted", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ResolveFinalOutputIndexFallsBackToSettlementScriptWhenExpectedFinalOutputIndexPointsToDifferentScript()
    {
        // Arrange
        var finalTransaction = Network.RegTest.CreateTransaction();
        using var wrongKey = new Key();
        using var settlementKey = new Key();
        finalTransaction.Outputs.Add(Money.Satoshis(10_000), wrongKey.PubKey.WitHash.ScriptPubKey);
        var settlementScript = settlementKey.PubKey.WitHash.ScriptPubKey;
        finalTransaction.Outputs.Add(Money.Satoshis(20_000), settlementScript);

        var bridge = CreateBridge(settlementScript: Convert.ToHexString(settlementScript.ToBytes()), expectedFinalOutputIndex: 0);

        // Act
        var outputIndex = InvokeResolveFinalOutputIndex(finalTransaction, bridge);

        // Assert
        Assert.Equal(1U, outputIndex);
    }

    [Fact]
    public void ResolveFinalOutputIndexFallsBackToSettlementScriptWhenExpectedFinalOutputIndexIsOutOfRange()
    {
        // Arrange
        var finalTransaction = Network.RegTest.CreateTransaction();
        using var receiverKey = new Key();
        using var settlementKey = new Key();
        finalTransaction.Outputs.Add(Money.Satoshis(10_000), receiverKey.PubKey.WitHash.ScriptPubKey);
        var settlementScript = settlementKey.PubKey.WitHash.ScriptPubKey;
        finalTransaction.Outputs.Add(Money.Satoshis(20_000), settlementScript);

        var bridge = CreateBridge(settlementScript: Convert.ToHexString(settlementScript.ToBytes()), expectedFinalOutputIndex: 99);

        // Act
        var outputIndex = InvokeResolveFinalOutputIndex(finalTransaction, bridge);

        // Assert
        Assert.Equal(1U, outputIndex);
    }

    [Fact]
    public void ResolveFinalOutputIndexReturnsNullWhenExpectedFinalOutputIndexIsOutOfRangeAndSettlementScriptDoesNotMatch()
    {
        // Arrange
        var finalTransaction = Network.RegTest.CreateTransaction();
        using var receiverKey = new Key();
        using var settlementKey = new Key();
        finalTransaction.Outputs.Add(Money.Satoshis(10_000), receiverKey.PubKey.WitHash.ScriptPubKey);

        var settlementScript = settlementKey.PubKey.WitHash.ScriptPubKey;
        var bridge = CreateBridge(settlementScript: Convert.ToHexString(settlementScript.ToBytes()), expectedFinalOutputIndex: 99);

        // Act
        var outputIndex = InvokeResolveFinalOutputIndex(finalTransaction, bridge);

        // Assert
        Assert.Null(outputIndex);
    }

    [Fact]
    public async Task ReconcileMovesTheInvoiceFromTheFallbackPaymentToTheFinalPaymentOnceTheFinalTransactionConfirms()
    {
        // Arrange: an invoice whose accounted fallback payment is the only payment on record,
        // and a final transaction that pays the settlement script but has not confirmed yet.
        using var fixture = EndToEndFixture.Create();
        Assert.Single(fixture.World.Materialize().GetPayments(true));

        // Act + Assert: while the final transaction is unconfirmed, reconciliation waits and
        // does not touch the payment records.
        fixture.SetFinalTransactionConfirmations(0);
        var pendingResult = await fixture.Service.ReconcileWithFinalTransactionAsync(fixture.Bridge, TestContext.Current.CancellationToken);

        Assert.Null(pendingResult);
        Assert.Single(fixture.World.Rows);
        var pendingAccounted = Assert.Single(fixture.World.Materialize().GetPayments(true));
        Assert.Equal(fixture.FallbackOutPoint.ToString(), pendingAccounted.Id);

        // Act: the final transaction confirms.
        fixture.SetFinalTransactionConfirmations(1);
        var finalPayment = await fixture.Service.ReconcileWithFinalTransactionAsync(fixture.Bridge, TestContext.Current.CancellationToken);

        // Assert: the final outpoint received its own payment record, the fallback payment was
        // retired to Unaccounted, and the invoice ends up with exactly one accounted payment.
        Assert.NotNull(finalPayment);
        Assert.Equal(fixture.FinalOutPoint.ToString(), finalPayment.Id);
        Assert.Equal(2, fixture.World.Rows.Count);

        var invoice = fixture.World.Materialize();
        var accountedPayment = Assert.Single(invoice.GetPayments(true));
        Assert.Equal(fixture.FinalOutPoint.ToString(), accountedPayment.Id);
        Assert.Equal(PaymentStatus.Settled, accountedPayment.Status);
        Assert.Equal(Money.Satoshis(fixture.AccountedValueSats).ToDecimal(MoneyUnit.BTC), accountedPayment.Value);
        var paymentDetails = fixture.Handler.ParsePaymentDetails(accountedPayment.Details);
        Assert.Equal(ExpectedKeyPath, paymentDetails.KeyPath);
        Assert.Equal(18, paymentDetails.KeyIndex);

        var fallbackPayment = invoice.GetPayments(false).Single(p => p.Id == fixture.FallbackOutPoint.ToString());
        Assert.Equal(PaymentStatus.Unaccounted, fallbackPayment.Status);

        Assert.Equal(1, fixture.InvoiceNeedUpdateEvents);
        Assert.Equal(1, fixture.StalePaidOverCorrections);
    }

    [Fact]
    public async Task ReconcileRecordsTheSettlementOutputAsThePaymentDestination()
    {
        using var fixture = EndToEndFixture.Create(useDistinctInvoiceDestination: true);
        var settlementScript = Script.FromBytesUnsafe(Convert.FromHexString(fixture.Bridge.SettlementScript!));
        var settlementDestination = settlementScript.GetDestinationAddress(Network.RegTest)!.ToString();
        var invoiceDestination = fixture.World.Materialize().GetPaymentPrompt(fixture.Handler.PaymentMethodId)!.Destination;
        Assert.NotEqual(invoiceDestination, settlementDestination);
        fixture.SetFinalTransactionConfirmations(1);

        var payment = await fixture.Service.ReconcileWithFinalTransactionAsync(
            fixture.Bridge,
            TestContext.Current.CancellationToken);

        Assert.NotNull(payment);
        Assert.Equal(settlementDestination, payment.Destination);
    }

    [Fact]
    public async Task ReconcileCreditsBridgeWithoutPersistedKeyPathOnceAndLeavesMetadataUnknown()
    {
        using var fixture = EndToEndFixture.Create(includePersistedKeyPath: false, useDistinctInvoiceDestination: true);
        fixture.SetFinalTransactionConfirmations(0);
        Assert.Null(await fixture.Service.ReconcileWithFinalTransactionAsync(fixture.Bridge, TestContext.Current.CancellationToken));
        Assert.Single(fixture.World.Rows);

        fixture.SetFinalTransactionConfirmations(1);
        var first = await fixture.Service.ReconcileWithFinalTransactionAsync(fixture.Bridge, TestContext.Current.CancellationToken);
        var second = await fixture.Service.ReconcileWithFinalTransactionAsync(fixture.Bridge, TestContext.Current.CancellationToken);

        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.Equal(first.Id, second.Id);
        Assert.Equal(2, fixture.World.Rows.Count);
        var payment = Assert.Single(fixture.World.Materialize().GetPayments(true));
        Assert.Equal(fixture.FinalOutPoint.ToString(), payment.Id);
        Assert.Equal(PaymentStatus.Settled, payment.Status);
        Assert.Equal(Money.Satoshis(fixture.AccountedValueSats).ToDecimal(MoneyUnit.BTC), payment.Value);
        var script = Script.FromBytesUnsafe(Convert.FromHexString(fixture.Bridge.SettlementScript!));
        Assert.Equal(script.GetDestinationAddress(Network.RegTest)!.ToString(), payment.Destination);
        var details = fixture.Handler.ParsePaymentDetails(payment.Details);
        Assert.Null(details.KeyPath);
        Assert.Null(details.KeyIndex);
        Assert.Equal(PaymentStatus.Unaccounted, fixture.World.Materialize().GetPayments(false).Single(p => p.Id == fixture.FallbackOutPoint.ToString()).Status);
        Assert.Equal(1, fixture.InvoiceNeedUpdateEvents);
        Assert.Equal(1, fixture.StalePaidOverCorrections);
    }

    [Theory]
    [InlineData("1/31", 99, true, 31)]
    [InlineData("1/31", 31, false, 31)]
    [InlineData(null, 23, false, 23)]
    [InlineData(null, 23, true, 18)]
    public async Task ReconcilePreservesRecordedMetadataAndDerivesIndexFromTheSelectedPath(
        string? recordedKeyPath, int recordedKeyIndex, bool includePersistedKeyPath, int expectedKeyIndex)
    {
        using var fixture = EndToEndFixture.Create(includePersistedKeyPath: includePersistedKeyPath);
        fixture.RecordFinalPayment(recordedKeyPath is null ? null : new KeyPath(recordedKeyPath), recordedKeyIndex);
        fixture.SetFinalTransactionConfirmations(1);

        var payment = await fixture.Service.ReconcileWithFinalTransactionAsync(fixture.Bridge, TestContext.Current.CancellationToken);

        Assert.NotNull(payment);
        Assert.Equal(2, fixture.World.Rows.Count);
        Assert.Single(fixture.World.Materialize().GetPayments(true));
        var details = fixture.Handler.ParsePaymentDetails(payment.Details);
        Assert.Equal(recordedKeyPath ?? (includePersistedKeyPath ? ExpectedKeyPath.ToString() : null), details.KeyPath?.ToString());
        Assert.Equal(expectedKeyIndex, details.KeyIndex);
    }

    [Fact]
    public async Task ReconcileEnrichesAPendingPaymentWithoutCreditingItAgain()
    {
        using var fixture = EndToEndFixture.Create(includePersistedKeyPath: false, speedPolicy: SpeedPolicy.LowSpeed);
        fixture.SetFinalTransactionConfirmations(1);
        var first = await fixture.Service.ReconcileWithFinalTransactionAsync(fixture.Bridge, TestContext.Current.CancellationToken);
        Assert.NotNull(first);
        Assert.Equal(PaymentStatus.Processing, first.Status);
        Assert.Equal(Data.PayjoinAccountingBridgeStatus.PendingFinalTransaction, fixture.Bridge.Status);
        Assert.Null(fixture.Handler.ParsePaymentDetails(first.Details).KeyPath);

        var bridge = fixture.Bridge with { SettlementKeyPath = ExpectedKeyPath.ToString() };
        var enriched = await fixture.Service.ReconcileWithFinalTransactionAsync(bridge, TestContext.Current.CancellationToken);
        var repeated = await fixture.Service.ReconcileWithFinalTransactionAsync(bridge, TestContext.Current.CancellationToken);

        Assert.NotNull(enriched);
        Assert.NotNull(repeated);
        Assert.Equal(first.Id, enriched.Id);
        Assert.Equal(first.Value, enriched.Value);
        Assert.Equal(PaymentStatus.Processing, enriched.Status);
        Assert.Equal(2, fixture.World.Rows.Count);
        Assert.Single(fixture.World.Materialize().GetPayments(true));
        var details = fixture.Handler.ParsePaymentDetails(enriched.Details);
        Assert.Equal(ExpectedKeyPath, details.KeyPath);
        Assert.Equal(18, details.KeyIndex);
        Assert.Equal(2, fixture.InvoiceNeedUpdateEvents);
    }

    [Fact]
    public async Task ReconcileWithoutKeyPathStillRejectsAMismatchedSettlementValue()
    {
        using var fixture = EndToEndFixture.Create(includePersistedKeyPath: false);
        fixture.SetFinalTransactionConfirmations(1);
        var bridge = fixture.Bridge with { ExpectedFinalValueSats = fixture.AccountedValueSats + 1 };

        await Assert.ThrowsAsync<PayjoinAccountingReconciliationDataException>(() =>
            fixture.Service.ReconcileWithFinalTransactionAsync(bridge, TestContext.Current.CancellationToken));
        Assert.Single(fixture.World.Rows);
        Assert.Equal(0, fixture.InvoiceNeedUpdateEvents);
    }

    [Fact]
    public async Task ReconcileIsIdempotentOnceTheFinalTransactionHasConfirmed()
    {
        // Arrange: reconcile once after confirmation so the fallback-to-final transition is done.
        using var fixture = EndToEndFixture.Create();
        fixture.SetFinalTransactionConfirmations(1);
        var firstResult = await fixture.Service.ReconcileWithFinalTransactionAsync(fixture.Bridge, TestContext.Current.CancellationToken);
        Assert.NotNull(firstResult);

        // Act: reconcile repeatedly in the already-reconciled state.
        var secondResult = await fixture.Service.ReconcileWithFinalTransactionAsync(fixture.Bridge, TestContext.Current.CancellationToken);
        var thirdResult = await fixture.Service.ReconcileWithFinalTransactionAsync(fixture.Bridge, TestContext.Current.CancellationToken);

        // Assert: repeated runs return the same payment, create no duplicate records, and leave
        // the final state untouched.
        Assert.NotNull(secondResult);
        Assert.NotNull(thirdResult);
        Assert.Equal(firstResult.Id, secondResult.Id);
        Assert.Equal(firstResult.Id, thirdResult.Id);
        Assert.Equal(2, fixture.World.Rows.Count);

        var invoice = fixture.World.Materialize();
        var accountedPayment = Assert.Single(invoice.GetPayments(true));
        Assert.Equal(fixture.FinalOutPoint.ToString(), accountedPayment.Id);
        Assert.Equal(PaymentStatus.Settled, accountedPayment.Status);
        var paymentDetails = fixture.Handler.ParsePaymentDetails(accountedPayment.Details);
        Assert.Equal(ExpectedKeyPath, paymentDetails.KeyPath);
        Assert.Equal(18, paymentDetails.KeyIndex);

        var fallbackPayment = invoice.GetPayments(false).Single(p => p.Id == fixture.FallbackOutPoint.ToString());
        Assert.Equal(PaymentStatus.Unaccounted, fallbackPayment.Status);
    }

    [Fact]
    public void EnsureObservedSettlementValueMatchesExpectedAcceptsAMatchingValue()
    {
        var bridge = CreateBridge(settlementScript: null, expectedFinalOutputIndex: null);

        PayjoinAccountingPaymentService.EnsureObservedSettlementValueMatchesExpected(bridge, 1000);
    }

    [Fact]
    public void EnsureObservedSettlementValueMatchesExpectedThrowsOnMismatch()
    {
        var bridge = CreateBridge(settlementScript: null, expectedFinalOutputIndex: null);

        var ex = Assert.Throws<PayjoinAccountingReconciliationDataException>(() =>
            PayjoinAccountingPaymentService.EnsureObservedSettlementValueMatchesExpected(bridge, 999));
        Assert.Contains("observed 999", ex.Message, StringComparison.Ordinal);
        Assert.Contains("expected 1000", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void EnsureObservedSettlementValueMatchesExpectedAcceptsAnyValueWithoutARecordedExpectation()
    {
        var bridge = CreateBridge(settlementScript: null, expectedFinalOutputIndex: null, expectedFinalValueSats: null);

        PayjoinAccountingPaymentService.EnsureObservedSettlementValueMatchesExpected(bridge, 999);
    }

    [Fact]
    public async Task ReconcileTagsTheSettlementTransactionAsAsyncPayjoinOnceObservable()
    {
        using var fixture = EndToEndFixture.Create();

        var beforeObservable = await fixture.Service.ReconcileWithFinalTransactionAsync(fixture.Bridge, TestContext.Current.CancellationToken);
        Assert.Null(beforeObservable);
        Assert.Empty(fixture.Labeler.Calls);

        fixture.SetFinalTransactionConfirmations(0);
        await fixture.Service.ReconcileWithFinalTransactionAsync(fixture.Bridge, TestContext.Current.CancellationToken);

        var call = Assert.Single(fixture.Labeler.Calls);
        Assert.Equal(new WalletId(fixture.Bridge.StoreId, PayjoinConstants.BitcoinCode), call.WalletId);
        Assert.Equal(fixture.FinalOutPoint.Hash, call.TransactionId);
        Assert.Equal(fixture.Bridge.InvoiceId, call.InvoiceId);
    }

    private static uint? InvokeResolveFinalOutputIndex(Transaction finalTransaction, PayjoinAccountingBridgeState bridge)
    {
        return PayjoinAccountingPaymentService.ResolveFinalOutputIndex(finalTransaction, bridge);
    }

    [Fact]
    public async Task ReconcileDoesNotCreditAnUnconfirmedFinalTransactionTheWalletReportsAsReplaced()
    {
        using var fixture = EndToEndFixture.Create();
        fixture.ForgetFallbackPayment();
        fixture.SetFinalTransactionConfirmations(0, replacedBy: uint256.Parse("cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc"));

        var result = await fixture.Service.ReconcileWithFinalTransactionAsync(fixture.Bridge, TestContext.Current.CancellationToken);

        Assert.Null(result);
        Assert.Empty(fixture.World.Rows);
        Assert.Empty(fixture.Probe.Calls);
        Assert.Equal(0, fixture.InvoiceNeedUpdateEvents);
    }

    [Fact]
    public async Task ReconcileDoesNotCreditAnUnconfirmedFinalTransactionTheNodeRefuses()
    {
        // The replacement only spends the sender's coins: the wallet index still shows the payjoin
        // transaction as unconfirmed and not replaced, and only the node knows it is gone.
        using var fixture = EndToEndFixture.Create();
        fixture.ForgetFallbackPayment();
        fixture.SetFinalTransactionConfirmations(0);
        fixture.Probe.Verdict = PayjoinTransactionLiveness.Dead;

        var result = await fixture.Service.ReconcileWithFinalTransactionAsync(fixture.Bridge, TestContext.Current.CancellationToken);
        var repeated = await fixture.Service.ReconcileWithFinalTransactionAsync(fixture.Bridge, TestContext.Current.CancellationToken);

        // No payment exists to mark, so the invoice log is where the owner learns of it: one
        // line, not one per tick.
        Assert.Null(result);
        Assert.Null(repeated);
        Assert.Empty(fixture.World.Rows);
        Assert.Equal(0, fixture.InvoiceNeedUpdateEvents);
        var invoiceEvent = Assert.Single(fixture.InvoiceEvents.Published);
        Assert.Equal(PayjoinInvoiceEventKind.SettlementTransactionReplaced, invoiceEvent.Kind);
        Assert.Equal(fixture.Bridge.ExpectedFinalTransactionId, invoiceEvent.TransactionId);
    }

    [Fact]
    public async Task ReconcileStopsCreditingAFinalPaymentOnceItsTransactionIsReplaced()
    {
        // Arrange: the payjoin transaction is in the mempool and credited as Processing.
        using var fixture = EndToEndFixture.Create();
        fixture.ForgetFallbackPayment();
        fixture.SetFinalTransactionConfirmations(0);
        var credited = await fixture.Service.ReconcileWithFinalTransactionAsync(fixture.Bridge, TestContext.Current.CancellationToken);
        Assert.NotNull(credited);
        Assert.Equal(PaymentStatus.Processing, credited.Status);
        Assert.Equal(1, fixture.InvoiceNeedUpdateEvents);

        // Act: the transaction is replaced. The confirmation count stays at zero on every tick.
        fixture.Probe.Verdict = PayjoinTransactionLiveness.Dead;
        var retired = await fixture.Service.ReconcileWithFinalTransactionAsync(fixture.Bridge, TestContext.Current.CancellationToken);
        var repeated = await fixture.Service.ReconcileWithFinalTransactionAsync(fixture.Bridge, TestContext.Current.CancellationToken);

        // Assert: the payment stops counting toward the invoice, the bridge stays pending (the
        // returned payment is not settled), and later ticks do not write or announce it again.
        Assert.NotNull(retired);
        Assert.NotNull(repeated);
        Assert.Equal(PaymentStatus.Unaccounted, retired.Status);
        Assert.Equal(PaymentStatus.Unaccounted, repeated.Status);
        Assert.Equal(PaymentStatus.Unaccounted, fixture.FinalPayment!.Status);
        Assert.Empty(fixture.World.Materialize().GetPayments(true));
        Assert.Equal(2, fixture.InvoiceNeedUpdateEvents);
        Assert.Equal(2, fixture.StalePaidOverCorrections);
        var invoiceEvent = Assert.Single(fixture.InvoiceEvents.Published);
        Assert.Equal(PayjoinInvoiceEventKind.SettlementTransactionReplaced, invoiceEvent.Kind);
        Assert.Equal(fixture.Bridge.ExpectedFinalTransactionId, invoiceEvent.TransactionId);
    }

    [Fact]
    public async Task ReconcileDoesNotReviveAFinalPaymentThePlatformRetired()
    {
        // Arrange: the payjoin payment was credited, then the platform found its transaction
        // replaced and retired it. The wallet index still reports zero confirmations.
        using var fixture = EndToEndFixture.Create();
        fixture.ForgetFallbackPayment();
        fixture.SetFinalTransactionConfirmations(0);
        await fixture.Service.ReconcileWithFinalTransactionAsync(fixture.Bridge, TestContext.Current.CancellationToken);
        fixture.RetireFinalPaymentAsThePlatformWould();
        fixture.Probe.Verdict = PayjoinTransactionLiveness.Dead;
        fixture.Probe.Calls.Clear();

        // Act: several poll ticks.
        for (var tick = 0; tick < 3; tick++)
        {
            var result = await fixture.Service.ReconcileWithFinalTransactionAsync(fixture.Bridge, TestContext.Current.CancellationToken);
            Assert.NotNull(result);
            Assert.Equal(PaymentStatus.Unaccounted, result.Status);
        }

        // Assert: the payment stays retired, nothing is rewritten, and each tick insisted on a
        // fresh answer from the node instead of an earlier "still valid" one.
        Assert.Equal(PaymentStatus.Unaccounted, fixture.FinalPayment!.Status);
        Assert.Equal(1, fixture.InvoiceNeedUpdateEvents);
        Assert.Empty(fixture.InvoiceEvents.Published);
        Assert.Equal(3, fixture.Probe.Calls.Count);
        Assert.All(fixture.Probe.Calls, call => Assert.True(call.RequireFreshLiveVerdict));
    }

    [Fact]
    public async Task ReconcileCreditsARetiredFinalPaymentAgainOnceItsTransactionIsValidAgain()
    {
        using var fixture = EndToEndFixture.Create();
        fixture.ForgetFallbackPayment();
        fixture.SetFinalTransactionConfirmations(0);
        await fixture.Service.ReconcileWithFinalTransactionAsync(fixture.Bridge, TestContext.Current.CancellationToken);
        fixture.Probe.Verdict = PayjoinTransactionLiveness.Dead;
        await fixture.Service.ReconcileWithFinalTransactionAsync(fixture.Bridge, TestContext.Current.CancellationToken);
        Assert.Equal(PaymentStatus.Unaccounted, fixture.FinalPayment!.Status);

        // The node accepts the transaction again (for example the conflicting block was reorged out).
        fixture.Probe.Verdict = PayjoinTransactionLiveness.Live;
        var revived = await fixture.Service.ReconcileWithFinalTransactionAsync(fixture.Bridge, TestContext.Current.CancellationToken);
        Assert.NotNull(revived);
        Assert.Equal(PaymentStatus.Processing, revived.Status);
        Assert.True(fixture.Probe.Calls[^1].RequireFreshLiveVerdict);

        fixture.SetFinalTransactionConfirmations(1);
        var settled = await fixture.Service.ReconcileWithFinalTransactionAsync(fixture.Bridge, TestContext.Current.CancellationToken);
        Assert.NotNull(settled);
        Assert.Equal(PaymentStatus.Settled, settled.Status);
        Assert.Single(fixture.World.Materialize().GetPayments(true));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReconcileChangesNothingWhileTheNodeGivesNoVerdict(bool retiredBefore)
    {
        using var fixture = EndToEndFixture.Create();
        fixture.ForgetFallbackPayment();
        fixture.SetFinalTransactionConfirmations(0);

        // No payment yet and no verdict: nothing is recorded.
        fixture.Probe.Verdict = PayjoinTransactionLiveness.Unknown;
        Assert.Null(await fixture.Service.ReconcileWithFinalTransactionAsync(fixture.Bridge, TestContext.Current.CancellationToken));
        Assert.Empty(fixture.World.Rows);

        fixture.Probe.Verdict = PayjoinTransactionLiveness.Live;
        await fixture.Service.ReconcileWithFinalTransactionAsync(fixture.Bridge, TestContext.Current.CancellationToken);
        if (retiredBefore)
        {
            fixture.RetireFinalPaymentAsThePlatformWould();
        }

        var expectedStatus = retiredBefore ? PaymentStatus.Unaccounted : PaymentStatus.Processing;
        var eventsBefore = fixture.InvoiceNeedUpdateEvents;

        // A recorded payment and no verdict: it keeps the status it had.
        fixture.Probe.Verdict = PayjoinTransactionLiveness.Unknown;
        var result = await fixture.Service.ReconcileWithFinalTransactionAsync(fixture.Bridge, TestContext.Current.CancellationToken);

        Assert.NotNull(result);
        Assert.Equal(expectedStatus, result.Status);
        Assert.Equal(expectedStatus, fixture.FinalPayment!.Status);
        Assert.Equal(eventsBefore, fixture.InvoiceNeedUpdateEvents);
    }

    [Fact]
    public async Task ReconcileDoesNotAskTheNodeAboutAConfirmedFinalTransaction()
    {
        using var fixture = EndToEndFixture.Create();
        fixture.Probe.Verdict = PayjoinTransactionLiveness.Dead;
        fixture.SetFinalTransactionConfirmations(1);

        var result = await fixture.Service.ReconcileWithFinalTransactionAsync(fixture.Bridge, TestContext.Current.CancellationToken);

        Assert.NotNull(result);
        Assert.Equal(PaymentStatus.Settled, result.Status);
        Assert.Empty(fixture.Probe.Calls);
    }

    [Fact]
    public async Task ReconcileDoesNotHandTheFinalTransactionToTheNodeWhileOnlyTheFallbackIsCredited()
    {
        // While the fallback payment is the one on record, the unconfirmed payjoin transaction
        // conflicts with it; rebroadcasting it here would make the plugin fight the mempool.
        using var fixture = EndToEndFixture.Create();
        fixture.SetFinalTransactionConfirmations(0);

        Assert.Null(await fixture.Service.ReconcileWithFinalTransactionAsync(fixture.Bridge, TestContext.Current.CancellationToken));
        Assert.Empty(fixture.Probe.Calls);
    }

    [Fact]
    public async Task ReconcileDoesNotCreditAgainARetiredFinalPaymentTheWalletReportsAsReplaced()
    {
        // Arrange: the payjoin payment was credited, then the platform found its transaction
        // replaced and retired it. The wallet index reports the replacement.
        using var fixture = EndToEndFixture.Create();
        fixture.ForgetFallbackPayment();
        fixture.SetFinalTransactionConfirmations(0);
        var credited = await fixture.Service.ReconcileWithFinalTransactionAsync(fixture.Bridge, TestContext.Current.CancellationToken);
        Assert.NotNull(credited);
        Assert.Equal(PaymentStatus.Processing, credited.Status);
        fixture.RetireFinalPaymentAsThePlatformWould();
        fixture.SetFinalTransactionConfirmations(0, replacedBy: uint256.One);

        await fixture.Service.ReconcileWithFinalTransactionAsync(fixture.Bridge, TestContext.Current.CancellationToken);

        Assert.Empty(fixture.World.Materialize().GetPayments(true));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReconcileCountsOnlyTheOriginalOnceItReplacedThePayjoin(bool walletReportsTheReplacement)
    {
        // Arrange: the payjoin transaction was seen first and credited.
        using var fixture = EndToEndFixture.Create();
        fixture.ForgetFallbackPayment();
        fixture.SetFinalTransactionConfirmations(0);
        Assert.NotNull(await fixture.Service.ReconcileWithFinalTransactionAsync(fixture.Bridge, TestContext.Current.CancellationToken));

        // Act: the original replaces it and the platform credits the original. Either the wallet
        // index reports the replacement or only the node knows.
        fixture.RecordFallbackPaymentAsThePlatformWould();
        if (walletReportsTheReplacement)
        {
            fixture.SetFinalTransactionConfirmations(0, replacedBy: fixture.FallbackOutPoint.Hash);
        }
        else
        {
            fixture.Probe.Verdict = PayjoinTransactionLiveness.Dead;
        }

        await fixture.Service.ReconcileWithFinalTransactionAsync(fixture.Bridge, TestContext.Current.CancellationToken);

        // Assert: one transfer, one counted payment.
        var accounted = Assert.Single(fixture.World.Materialize().GetPayments(true));
        Assert.Equal(fixture.FallbackOutPoint.ToString(), accounted.Id);
    }

    [Fact]
    public async Task ReconcileAsksTheNodeAgainWhileTheOriginalAndThePayjoinBothCount()
    {
        // Both transactions spend the same coins, so one of the two payments is already gone and
        // an earlier "still valid" answer about the payjoin cannot be trusted.
        using var fixture = EndToEndFixture.Create();
        fixture.ForgetFallbackPayment();
        fixture.SetFinalTransactionConfirmations(0);
        Assert.NotNull(await fixture.Service.ReconcileWithFinalTransactionAsync(fixture.Bridge, TestContext.Current.CancellationToken));
        Assert.False(Assert.Single(fixture.Probe.Calls).RequireFreshLiveVerdict);

        fixture.RecordFallbackPaymentAsThePlatformWould();
        fixture.Probe.Calls.Clear();
        await fixture.Service.ReconcileWithFinalTransactionAsync(fixture.Bridge, TestContext.Current.CancellationToken);

        Assert.True(Assert.Single(fixture.Probe.Calls).RequireFreshLiveVerdict);
    }

    [Fact]
    public async Task ReconcileRetiresThePayjoinPaymentWhenAReorgConfirmsTheOriginalInstead()
    {
        // Arrange: the payjoin confirmed once (not yet settled at this speed policy) and the
        // fallback payment was retired.
        using var fixture = EndToEndFixture.Create(speedPolicy: SpeedPolicy.LowSpeed);
        fixture.SetFinalTransactionConfirmations(1);
        var credited = await fixture.Service.ReconcileWithFinalTransactionAsync(fixture.Bridge, TestContext.Current.CancellationToken);
        Assert.NotNull(credited);
        Assert.Equal(PaymentStatus.Processing, credited.Status);
        var fallback = fixture.World.Materialize().GetPayments(false).Single(p => p.Id == fixture.FallbackOutPoint.ToString());
        Assert.Equal(PaymentStatus.Unaccounted, fallback.Status);

        // Act: a reorg confirms the original in the new chain and the payjoin conflicts with it.
        fixture.SetFinalTransactionConfirmations(-1, replacedBy: fixture.FallbackOutPoint.Hash);
        fixture.Probe.Calls.Clear();
        var result = await fixture.Service.ReconcileWithFinalTransactionAsync(fixture.Bridge, TestContext.Current.CancellationToken);

        // Assert: the payjoin payment stops counting without asking the node. The fallback payment
        // is left to the platform's listener, which recomputes it from its own confirmations.
        Assert.NotNull(result);
        Assert.Equal(PaymentStatus.Unaccounted, fixture.FinalPayment!.Status);
        Assert.Empty(fixture.Probe.Calls);
        Assert.DoesNotContain(fixture.World.Materialize().GetPayments(true), p => p.Id == fixture.FinalOutPoint.ToString());
    }

    [Theory]
    [InlineData("Live")]
    [InlineData("Unknown")]
    [InlineData("Dead")]
    public async Task ReconcileBringsAPlatformRecordedFinalPaymentDownToThePinnedAmount(string verdict)
    {
        // Arrange: the settlement output pays the invoice address, so the platform's listener
        // recorded the payment itself at the whole output value: 50,000 sats for a 40,000 sat pin.
        using var fixture = EndToEndFixture.Create();
        fixture.ForgetFallbackPayment();
        fixture.RecordFinalPayment(keyPath: null, keyIndex: null);
        var bridge = fixture.Bridge with { EffectiveInvoiceValueSats = 40_000, FallbackValueSats = 40_000 };
        Assert.Equal(0.0005m, fixture.FinalPayment!.Value);

        fixture.SetFinalTransactionConfirmations(0);
        fixture.Probe.Verdict = Enum.Parse<PayjoinTransactionLiveness>(verdict);
        await fixture.Service.ReconcileWithFinalTransactionAsync(bridge, TestContext.Current.CancellationToken);

        // Assert: whatever the node says, the recorded value is the pinned amount.
        Assert.Equal(0.0004m, fixture.FinalPayment!.Value);
        Assert.True(fixture.World.Materialize().GetPayments(true).Sum(p => p.Value) <= 0.0004m);
    }

    private static PayjoinAccountingBridgeState CreateBridge(
        string? settlementScript,
        long? expectedFinalOutputIndex,
        string? fallbackTransactionId = null,
        long? fallbackOutputIndex = null,
        long? expectedFinalValueSats = 1000)
    {
        return new PayjoinAccountingBridgeState(
            Id: 1,
            InvoiceId: "invoice-1",
            StoreId: "store-1",
            CryptoCode: PayjoinConstants.BitcoinCode,
            PaymentMethodId: "BTC-BTC",
            FallbackTransactionId: fallbackTransactionId,
            FallbackOutputIndex: fallbackOutputIndex,
            FallbackValueSats: 1000,
            EffectiveInvoiceValueSats: 1000,
            SettlementScript: settlementScript,
            ExpectedFinalTransactionId: "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
            ExpectedFinalOutputIndex: expectedFinalOutputIndex,
            ExpectedFinalValueSats: expectedFinalValueSats,
            FailureMessage: null,
            Status: Data.PayjoinAccountingBridgeStatus.PendingFinalTransaction,
            CreatedAt: DateTimeOffset.UtcNow,
            UpdatedAt: DateTimeOffset.UtcNow,
            ReconciledAt: null,
            ExpiresAt: DateTimeOffset.UtcNow.AddMinutes(5));
    }

    // Exercises the real service against the platform's own PaymentData <-> PaymentEntity
    // conversion pipeline; only persistence and the chain view are replaced by fakes that
    // mirror the platform semantics (duplicate inserts surface as null, updates rewrite the
    // stored row, invoices materialize their payments from the stored rows).
    private sealed class EndToEndFixture : IDisposable
    {
        private readonly ScriptedWalletTransactionReader _transactionReader;
        private readonly Transaction _finalTransaction;

        private EndToEndFixture(
            PayjoinAccountingPaymentService service,
            InMemoryPaymentWorld world,
            BitcoinLikePaymentHandler handler,
            PayjoinAccountingBridgeState bridge,
            OutPoint fallbackOutPoint,
            OutPoint finalOutPoint,
            long accountedValueSats,
            ScriptedWalletTransactionReader transactionReader,
            Transaction finalTransaction,
            RecordingStalePaidOverCorrectionService staleCorrections,
            EventCounter invoiceNeedUpdateEvents,
            EventAggregator eventAggregator,
            RecordingTransactionLabeler transactionLabeler,
            ScriptedLivenessProbe livenessProbe,
            RecordingInvoiceEventPublisher invoiceEvents)
        {
            Service = service;
            World = world;
            Handler = handler;
            Bridge = bridge;
            FallbackOutPoint = fallbackOutPoint;
            FinalOutPoint = finalOutPoint;
            AccountedValueSats = accountedValueSats;
            _transactionReader = transactionReader;
            _finalTransaction = finalTransaction;
            _staleCorrections = staleCorrections;
            _invoiceNeedUpdateEvents = invoiceNeedUpdateEvents;
            _eventAggregator = eventAggregator;
            Labeler = transactionLabeler;
            Probe = livenessProbe;
            InvoiceEvents = invoiceEvents;
        }

        private readonly RecordingStalePaidOverCorrectionService _staleCorrections;
        private readonly EventCounter _invoiceNeedUpdateEvents;
        private readonly EventAggregator _eventAggregator;

        public void Dispose()
        {
            _eventAggregator.Dispose();
        }

        public PayjoinAccountingPaymentService Service { get; }

        public RecordingTransactionLabeler Labeler { get; }

        public ScriptedLivenessProbe Probe { get; }

        public RecordingInvoiceEventPublisher InvoiceEvents { get; }

        public InMemoryPaymentWorld World { get; }

        public BitcoinLikePaymentHandler Handler { get; }

        public PayjoinAccountingBridgeState Bridge { get; }

        public OutPoint FallbackOutPoint { get; }

        public OutPoint FinalOutPoint { get; }

        public long AccountedValueSats { get; }

        public int StalePaidOverCorrections => _staleCorrections.Count;

        public int InvoiceNeedUpdateEvents => _invoiceNeedUpdateEvents.Count;

        public void SetFinalTransactionConfirmations(long confirmations, uint256? replacedBy = null)
        {
            _transactionReader.Result = new TransactionResult
            {
                Transaction = _finalTransaction,
                TransactionHash = _finalTransaction.GetHash(),
                Confirmations = confirmations,
                ReplacedBy = replacedBy
            };
        }

        // The sender broadcast the payjoin transaction itself, so the platform never recorded a
        // payment for the fallback transaction.
        public void ForgetFallbackPayment()
        {
            World.Rows.RemoveAll(row => row.Id == FallbackOutPoint.ToString());
        }

        // What the platform does to a payment when it finds its transaction replaced.
        public void RetireFinalPaymentAsThePlatformWould()
        {
            var payment = World.Materialize().GetPayments(false).Single(p => p.Id == FinalOutPoint.ToString());
            payment.Status = PaymentStatus.Unaccounted;
            World.Rows.Single(row => row.Id == payment.Id).SetBlob(payment);
        }

        // What the platform does when the fallback transaction reaches the mempool later.
        public void RecordFallbackPaymentAsThePlatformWould()
        {
            var invoice = World.Materialize();
            World.Rows.Add(new PaymentData
            {
                Id = FallbackOutPoint.ToString(),
                Created = DateTimeOffset.UtcNow,
                Status = PaymentStatus.Processing,
                Amount = Money.Satoshis(AccountedValueSats).ToDecimal(MoneyUnit.BTC),
                Currency = PayjoinConstants.BitcoinCode
            }.Set(invoice, Handler, new BitcoinLikePaymentData { Outpoint = FallbackOutPoint, RBF = true, ConfirmationCount = 0 }));
        }

        public PaymentEntity? FinalPayment => World.Materialize().GetPayments(false).SingleOrDefault(p => p.Id == FinalOutPoint.ToString());

        public void RecordFinalPayment(KeyPath? keyPath, int? keyIndex)
        {
            var invoice = World.Materialize();
            var payment = new PaymentData
            {
                Id = FinalOutPoint.ToString(),
                Created = DateTimeOffset.UtcNow,
                Status = PaymentStatus.Processing,
                Amount = Money.Satoshis(AccountedValueSats).ToDecimal(MoneyUnit.BTC),
                Currency = PayjoinConstants.BitcoinCode
            }.Set(invoice, Handler, new BitcoinLikePaymentData { Outpoint = FinalOutPoint, KeyPath = keyPath, KeyIndex = keyIndex });
            World.Rows.Add(payment);
        }

        public static EndToEndFixture Create(bool includePersistedKeyPath = true, bool useDistinctInvoiceDestination = false, SpeedPolicy speedPolicy = SpeedPolicy.MediumSpeed)
        {
            const long accountedValueSats = 50_000;
            var nbxplorerNetworkProvider = new NBXplorerNetworkProvider(ChainName.Regtest);
            var network = new BTCPayNetwork
            {
                CryptoCode = PayjoinConstants.BitcoinCode,
                DisplayName = "Bitcoin",
                NBXplorerNetwork = nbxplorerNetworkProvider.GetFromCryptoCode(PayjoinConstants.BitcoinCode),
                CryptoImagePath = "imlegacy/bitcoin.svg",
                LightningImagePath = "imlegacy/bitcoin-lightning.svg",
                DefaultSettings = new BTCPayDefaultSettings(),
                CoinType = new KeyPath("1'"),
                SupportRBF = true,
                VaultSupported = true
            }.SetDefaultElectrumMapping(ChainName.Regtest);
            var networkProvider = new BTCPayNetworkProvider([network], nbxplorerNetworkProvider, new Logs());

            var paymentMethodId = PaymentMethodId.Parse("BTC-CHAIN");
            var handler = new BitcoinLikePaymentHandler(paymentMethodId, null!, network, null!, null!, null!, null!);

            using var settlementKey = new Key();
            using var changeKey = new Key();
            using var invoiceKey = new Key();
            var settlementScript = settlementKey.PubKey.WitHash.ScriptPubKey;
            var invoiceScript = useDistinctInvoiceDestination
                ? invoiceKey.PubKey.WitHash.ScriptPubKey
                : settlementScript;

            var invoice = new InvoiceEntity
            {
                Id = "invoice-1",
                StoreId = "store-1",
                SpeedPolicy = speedPolicy
            };
            invoice.SetPaymentPrompt(paymentMethodId, new PaymentPrompt
            {
                Currency = PayjoinConstants.BitcoinCode,
                Divisibility = 8,
                Destination = invoiceScript.GetDestinationAddress(Network.RegTest)!.ToString()
            });

            var fallbackOutPoint = new OutPoint(
                uint256.Parse("bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"), 0);
            var finalTransaction = Network.RegTest.CreateTransaction();
            finalTransaction.Outputs.Add(Money.Satoshis(10_000), changeKey.PubKey.WitHash.ScriptPubKey);
            finalTransaction.Outputs.Add(Money.Satoshis(accountedValueSats), settlementScript);
            var finalOutPoint = new OutPoint(finalTransaction.GetHash(), 1);

            var world = new InMemoryPaymentWorld(invoice);
            var fallbackDetails = new BitcoinLikePaymentData
            {
                Outpoint = fallbackOutPoint,
                RBF = true,
                ConfirmationCount = 0
            };
            world.Rows.Add(new PaymentData
            {
                Id = fallbackOutPoint.ToString(),
                Created = DateTimeOffset.UtcNow,
                Status = PaymentStatus.Processing,
                Amount = Money.Satoshis(accountedValueSats).ToDecimal(MoneyUnit.BTC),
                Currency = PayjoinConstants.BitcoinCode
            }.Set(invoice, handler, fallbackDetails));

            var bridge = new PayjoinAccountingBridgeState(
                Id: 1,
                InvoiceId: invoice.Id,
                StoreId: invoice.StoreId,
                CryptoCode: PayjoinConstants.BitcoinCode,
                PaymentMethodId: paymentMethodId.ToString(),
                FallbackTransactionId: fallbackOutPoint.Hash.ToString(),
                FallbackOutputIndex: fallbackOutPoint.N,
                FallbackValueSats: accountedValueSats,
                EffectiveInvoiceValueSats: accountedValueSats,
                SettlementScript: Convert.ToHexString(settlementScript.ToBytes()),
                ExpectedFinalTransactionId: finalTransaction.GetHash().ToString(),
                ExpectedFinalOutputIndex: 1,
                ExpectedFinalValueSats: accountedValueSats,
                FailureMessage: null,
                Status: Data.PayjoinAccountingBridgeStatus.PendingFinalTransaction,
                CreatedAt: DateTimeOffset.UtcNow,
                UpdatedAt: DateTimeOffset.UtcNow,
                ReconciledAt: null,
                ExpiresAt: DateTimeOffset.UtcNow.AddMinutes(5))
            {
                SettlementKeyPath = includePersistedKeyPath ? ExpectedKeyPath.ToString() : null
            };

            var transactionReader = new ScriptedWalletTransactionReader();
            var transactionLabeler = new RecordingTransactionLabeler();
            var livenessProbe = new ScriptedLivenessProbe();
            var invoiceEvents = new RecordingInvoiceEventPublisher();
            var staleCorrections = new RecordingStalePaidOverCorrectionService();
            var eventAggregator = new EventAggregator(new Logs());
            var invoiceNeedUpdateEvents = new EventCounter();
            eventAggregator.Subscribe<InvoiceNeedUpdateEvent>(_ => invoiceNeedUpdateEvents.Count++);

            var service = new PayjoinAccountingPaymentService(
                world,
                staleCorrections,
                world,
                eventAggregator,
                new PaymentMethodHandlerDictionary([handler]),
                networkProvider,
                transactionReader,
                transactionLabeler,
                livenessProbe,
                invoiceEvents,
                NullLogger<PayjoinAccountingPaymentService>.Instance);

            return new EndToEndFixture(
                service,
                world,
                handler,
                bridge,
                fallbackOutPoint,
                finalOutPoint,
                accountedValueSats,
                transactionReader,
                finalTransaction,
                staleCorrections,
                invoiceNeedUpdateEvents,
                eventAggregator,
                transactionLabeler,
                livenessProbe,
                invoiceEvents);
        }

        private sealed class EventCounter
        {
            public int Count { get; set; }
        }
    }

    private sealed class InMemoryPaymentWorld(InvoiceEntity invoice) : IPayjoinInvoiceLookup, IPayjoinPlatformPaymentRecorder
    {
        private readonly InvoiceEntity _invoice = invoice;

        public List<PaymentData> Rows { get; } = [];

        public Task<InvoiceEntity?> GetInvoiceAsync(string invoiceId)
        {
            return Task.FromResult<InvoiceEntity?>(invoiceId == _invoice.Id ? Materialize() : null);
        }

        public Task<PaymentEntity?> AddPaymentAsync(PaymentData paymentData, HashSet<string> searchTerms)
        {
            // The platform surfaces a duplicate insert (unique key violation) as a null result.
            if (Rows.Any(row => row.Id == paymentData.Id))
            {
                return Task.FromResult<PaymentEntity?>(null);
            }

            Rows.Add(paymentData);
            return Task.FromResult<PaymentEntity?>(Materialize().GetPayments(false).Single(p => p.Id == paymentData.Id));
        }

        public Task UpdatePaymentsAsync(List<PaymentEntity> payments)
        {
            foreach (var payment in payments)
            {
                Rows.Single(row => row.Id == payment.Id).SetBlob(payment);
            }

            return Task.CompletedTask;
        }

        public InvoiceEntity Materialize()
        {
            // The platform's invoice repository materializes payments onto this property the
            // same way; the setter is only obsolete for consumers reading payments.
#pragma warning disable CS0618
            _invoice.Payments = Rows.Select(row => row.GetBlob()).ToList();
#pragma warning restore CS0618
            return _invoice;
        }
    }

    private sealed class ScriptedWalletTransactionReader : IPayjoinWalletTransactionReader
    {
        public TransactionResult? Result { get; set; }

        public Task<TransactionResult?> GetTransactionAsync(BTCPayNetwork network, uint256 transactionId, CancellationToken cancellationToken)
        {
            return Task.FromResult(Result is not null && Result.TransactionHash == transactionId ? Result : null);
        }
    }

    private sealed class RecordingTransactionLabeler : IPayjoinTransactionLabeler
    {
        public List<(WalletId WalletId, uint256 TransactionId, string InvoiceId)> Calls { get; } = [];

        public Task LabelAsyncPayjoinAsync(WalletId walletId, uint256 transactionId, string invoiceId, CancellationToken cancellationToken)
        {
            Calls.Add((walletId, transactionId, invoiceId));
            return Task.CompletedTask;
        }
    }

    private sealed class ScriptedLivenessProbe : IPayjoinTransactionLivenessProbe
    {
        public PayjoinTransactionLiveness Verdict { get; set; } = PayjoinTransactionLiveness.Live;

        public List<(uint256 TransactionId, bool RequireFreshLiveVerdict)> Calls { get; } = [];

        public Task<PayjoinTransactionLiveness> ProbeAsync(BTCPayNetwork network, Transaction transaction, bool requireFreshLiveVerdict, CancellationToken cancellationToken)
        {
            Calls.Add((transaction.GetHash(), requireFreshLiveVerdict));
            return Task.FromResult(Verdict);
        }
    }

    private sealed class RecordingInvoiceEventPublisher : IPayjoinInvoiceEventPublisher
    {
        public List<(PayjoinInvoiceEventKind Kind, string InvoiceId, string? TransactionId)> Published { get; } = [];

        public void Publish(PayjoinInvoiceEventKind kind, string invoiceId, string? transactionId = null)
        {
            Published.Add((kind, invoiceId, transactionId));
        }
    }

    private sealed class RecordingStalePaidOverCorrectionService : IPayjoinStalePaidOverCorrectionService
    {
        public int Count { get; private set; }

        public Task ClearStalePaidOverAsync(string invoiceId)
        {
            Count++;
            return Task.CompletedTask;
        }
    }
}
