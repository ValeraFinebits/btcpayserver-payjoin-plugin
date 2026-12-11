using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Data;
using BTCPayServer.Events;
using BTCPayServer.Payments;
using BTCPayServer.Payments.Bitcoin;
using BTCPayServer.Services.Invoices;
using Microsoft.Extensions.Logging;
using NBitcoin;

namespace BTCPayServer.Plugins.Payjoin.Services;

internal interface IPayjoinAccountingPaymentService
{
    Task<PaymentEntity?> ReconcileWithFinalTransactionAsync(PayjoinAccountingBridgeState bridge, CancellationToken cancellationToken);
}

public sealed class PayjoinAccountingReconciliationDataException : Exception
{
    public PayjoinAccountingReconciliationDataException()
    {
    }

    public PayjoinAccountingReconciliationDataException(string message)
        : base(message)
    {
    }

    public PayjoinAccountingReconciliationDataException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}

internal sealed class PayjoinAccountingPaymentService(
    IPayjoinInvoiceLookup invoiceLookup,
    IPayjoinStalePaidOverCorrectionService stalePaidOverCorrectionService,
    IPayjoinPlatformPaymentRecorder paymentRecorder,
    EventAggregator eventAggregator,
    PaymentMethodHandlerDictionary handlers,
    BTCPayNetworkProvider networkProvider,
    IPayjoinWalletTransactionReader transactionReader,
    IPayjoinTransactionLabeler transactionLabeler,
    IPayjoinTransactionLivenessProbe livenessProbe,
    IPayjoinInvoiceEventPublisher invoiceEventPublisher,
    ILogger<PayjoinAccountingPaymentService> logger) : IPayjoinAccountingPaymentService
{
    private static readonly Action<ILogger, string, string, Exception?> LogPayjoinAccountingFinalTransactionUnavailable =
        LoggerMessage.Define<string, string>(LogLevel.Debug, new EventId(12, nameof(LogPayjoinAccountingFinalTransactionUnavailable)),
            "Payjoin accounting final transaction {TransactionId} is not yet available for {InvoiceId}");
    private static readonly Action<ILogger, string, Exception?> LogPayjoinAccountingSettlementOutputUnavailable =
        LoggerMessage.Define<string>(LogLevel.Warning, new EventId(13, nameof(LogPayjoinAccountingSettlementOutputUnavailable)),
            "Payjoin accounting could not resolve a settlement output for {InvoiceId}");
    private static readonly Action<ILogger, string, Exception?> LogPayjoinAccountingFinalPaymentUnavailable =
        LoggerMessage.Define<string>(LogLevel.Warning, new EventId(14, nameof(LogPayjoinAccountingFinalPaymentUnavailable)),
            "Payjoin accounting could not record a payment for the final transaction of {InvoiceId}");
    private static readonly Action<ILogger, string, string, Exception?> LogPayjoinAccountingFinalTransactionReplaced =
        LoggerMessage.Define<string, string>(LogLevel.Warning, new EventId(15, nameof(LogPayjoinAccountingFinalTransactionReplaced)),
            "Payjoin accounting final transaction {TransactionId} for {InvoiceId} was replaced or dropped by the node and is not credited");
    private readonly IPayjoinInvoiceLookup _invoiceLookup = invoiceLookup;
    private readonly IPayjoinStalePaidOverCorrectionService _stalePaidOverCorrectionService = stalePaidOverCorrectionService;
    private readonly IPayjoinPlatformPaymentRecorder _paymentRecorder = paymentRecorder;
    private readonly EventAggregator _eventAggregator = eventAggregator;
    private readonly PaymentMethodHandlerDictionary _handlers = handlers;
    private readonly BTCPayNetworkProvider _networkProvider = networkProvider;
    private readonly IPayjoinWalletTransactionReader _transactionReader = transactionReader;
    private readonly IPayjoinTransactionLabeler _transactionLabeler = transactionLabeler;
    private readonly IPayjoinTransactionLivenessProbe _livenessProbe = livenessProbe;
    private readonly IPayjoinInvoiceEventPublisher _invoiceEventPublisher = invoiceEventPublisher;
    private readonly ILogger<PayjoinAccountingPaymentService> _logger = logger;

    // A final transaction that was refused before it was ever credited has no payment to mark, and
    // reconciliation sees it again on every tick, so what was already written to the invoice is
    // remembered here. The memory lasts as long as the process: after a restart the invoice can
    // get the same line once more.
    private const int MaxRememberedUncreditedTransactions = 1024;
    private readonly ConcurrentDictionary<(string InvoiceId, string TransactionId), bool> _announcedUncreditedTransactions = new();

    public async Task<PaymentEntity?> ReconcileWithFinalTransactionAsync(PayjoinAccountingBridgeState bridge, CancellationToken cancellationToken)
    {
        var contextResult = await CreateAccountingContextAsync(bridge).ConfigureAwait(false);
        if (!contextResult.Success ||
            bridge.ExpectedFinalTransactionId is null)
        {
            return null;
        }

        var accountingContext = contextResult.Context;

        var finalTx = await _transactionReader.GetTransactionAsync(accountingContext.Network, uint256.Parse(bridge.ExpectedFinalTransactionId), cancellationToken).ConfigureAwait(false);
        if (finalTx?.Transaction is null)
        {
            LogPayjoinAccountingFinalTransactionUnavailable(_logger, bridge.ExpectedFinalTransactionId, bridge.InvoiceId, null);
            return null;
        }

        var finalTransactionId = finalTx.Transaction.GetHash();

        // TODO: This tags every settled payjoin as "Async Payjoin" (v2/BIP 77), but the receiver is
        // backwards-compatible with v1 (BIP 78): a v1 sender is processed by the same session, arms the
        // bridge, and lands here too - so v1 payjoins are currently mislabeled as v2. Distinguish them by
        // the sender's reply key (present = v2, absent = v1), recorded in the rust-payjoin session event
        // RetrievedOriginalPayload.reply_key (payjoin/src/core/receive/v2/session.rs). That flag is not yet
        // exposed through the FFI SessionHistory (only FallbackTx/PjUri/Status). Once available, gate the
        // label: v2 -> "Async Payjoin", v1 -> the platform's plain "payjoin" label (Attachment.Payjoin()).
        var walletId = new WalletId(bridge.StoreId, accountingContext.Network.CryptoCode);
        await _transactionLabeler.LabelAsyncPayjoinAsync(walletId, finalTransactionId, bridge.InvoiceId, cancellationToken).ConfigureAwait(false);

        var outputIndex = ResolveFinalOutputIndex(finalTx.Transaction, bridge);
        if (outputIndex is null)
        {
            LogPayjoinAccountingSettlementOutputUnavailable(_logger, bridge.InvoiceId, null);
            return null;
        }

        // The raw settlement output value is not the amount the sender paid - in a payjoin it also
        // carries the receiver's contributed input (minus the receiver's fee share) - so the credited
        // amount is the value pinned when the outputs were committed. What the chain must agree on is
        // the exact output value recorded from the finalized proposal: any divergence means the
        // transaction that confirmed is not the proposal this record described, and crediting stops
        // in a reviewable state instead of proceeding on assumption.
        var observedValueSats = finalTx.Transaction.Outputs[(int)outputIndex.Value].Value.Satoshi;
        EnsureObservedSettlementValueMatchesExpected(bridge, observedValueSats);
        var settlementDestination = GetSettlementDestination(
            accountingContext,
            finalTx.Transaction.Outputs[(int)outputIndex.Value].ScriptPubKey,
            bridge.InvoiceId);

        var accountedValueSats = ResolveAccountedValueSats(bridge);
        var finalTransactionRbf = finalTx.Transaction.RBF;
        var finalOutPoint = new OutPoint(finalTransactionId, outputIndex.Value);

        var finalPayment = FindPaymentByOutPoint(accountingContext, finalOutPoint);
        var trackedPayment = FindTrackedPayment(accountingContext, bridge);
        if (ShouldWaitForFinalTransactionConfirmation(finalPayment is not null, trackedPayment is not null, finalTx.Confirmations))
        {
            // The tracked fallback payment reflects what is currently observable on-chain, and the
            // final transaction conflicts with it. The fallback payment keeps crediting the invoice
            // until the final transaction confirms; it then receives its own payment record below.
            return null;
        }

        // When the settlement output pays the invoice address, the platform's own listener records
        // the payment at the whole output value, which includes the receiver's contributed coin.
        // Bring it down to the pinned amount before anything else, so the larger value never
        // stands while the node gives no verdict.
        var accountedValue = Money.Satoshis(accountedValueSats).ToDecimal(MoneyUnit.BTC);
        if (finalPayment is not null && finalPayment.Value != accountedValue)
        {
            finalPayment.Value = accountedValue;
            await _paymentRecorder.UpdatePaymentsAsync([finalPayment]).ConfigureAwait(false);
            await _stalePaidOverCorrectionService.ClearStalePaidOverAsync(bridge.InvoiceId).ConfigureAwait(false);
            _eventAggregator.Publish(new InvoiceNeedUpdateEvent(accountingContext.Invoice.Id));
        }

        // Zero confirmations says only that the wallet index once saw the transaction, not that it
        // can still confirm. A transaction that was replaced keeps reporting zero
        // confirmations, so the confirmation count alone must never credit or re-credit a payment.
        switch (await GetFinalTransactionLivenessAsync(accountingContext, finalTx, finalPayment, trackedPayment, cancellationToken).ConfigureAwait(false))
        {
            case PayjoinTransactionLiveness.Dead:
                return await RetireReplacedFinalPaymentAsync(accountingContext, bridge, finalPayment).ConfigureAwait(false);
            case PayjoinTransactionLiveness.Unknown:
                // No verdict from the node: change nothing and ask again on the next tick.
                return finalPayment;
        }

        var keyPath = GetRecordedKeyPath(accountingContext, finalPayment) ?? GetPersistedKeyPath(bridge);

        var finalPaymentIsNew = false;
        if (finalPayment is null)
        {
            var paymentData = CreateObservedPaymentData(accountingContext, accountedValueSats, finalTransactionId, outputIndex.Value, finalTx.Confirmations, finalTransactionRbf, keyPath, settlementDestination);
            finalPayment = await _paymentRecorder.AddPaymentAsync(paymentData, [bridge.ExpectedFinalTransactionId]).ConfigureAwait(false);
            finalPaymentIsNew = finalPayment is not null;
            if (finalPayment is null)
            {
                var refreshedContextResult = await CreateAccountingContextAsync(bridge).ConfigureAwait(false);
                if (refreshedContextResult.Success)
                {
                    accountingContext = refreshedContextResult.Context;
                    finalPayment = FindPaymentByOutPoint(accountingContext, finalOutPoint);
                    trackedPayment = FindTrackedPayment(accountingContext, bridge);
                    keyPath = GetRecordedKeyPath(accountingContext, finalPayment) ?? keyPath;
                }
            }

            if (finalPayment is null)
            {
                LogPayjoinAccountingFinalPaymentUnavailable(_logger, bridge.InvoiceId, null);
                return null;
            }
        }

        var previousStatus = finalPayment.Status;
        var previousValue = finalPayment.Value;
        var previousDestination = finalPayment.Destination;
        var previousDetails = finalPayment.Details?.ToString(Newtonsoft.Json.Formatting.None);
        ApplyFinalPaymentState(accountingContext, finalPayment, finalTx.Confirmations, finalTransactionId, outputIndex.Value, accountedValueSats, finalTransactionRbf, keyPath, settlementDestination);
        var finalPaymentChanged = finalPaymentIsNew ||
                                  finalPayment.Status != previousStatus ||
                                  finalPayment.Value != previousValue ||
                                  !string.Equals(finalPayment.Destination, previousDestination, StringComparison.Ordinal) ||
                                  !string.Equals(finalPayment.Details?.ToString(Newtonsoft.Json.Formatting.None), previousDetails, StringComparison.Ordinal);

        var updatedPayments = new List<PaymentEntity> { finalPayment };
        if (trackedPayment is not null &&
            trackedPayment.Id != finalPayment.Id &&
            trackedPayment.Accounted &&
            finalTx.Confirmations >= 1)
        {
            // Once the final transaction has confirmed, the fallback transaction it replaces can no
            // longer confirm, so its payment stops counting toward the invoice. This mirrors how the
            // platform retires payments whose transaction was replaced, and keeps the fallback payment
            // record intact under its own id in case the fallback ever needs to be re-examined.
            trackedPayment.Status = PaymentStatus.Unaccounted;
            updatedPayments.Add(trackedPayment);
        }

        // The bridge stays pending until the payment settles, so this method re-runs every poll tick.
        // Skip the payment writes and invoice events when the tick observed nothing new.
        if (!finalPaymentChanged && updatedPayments.Count == 1)
        {
            return finalPayment;
        }

        await _paymentRecorder.UpdatePaymentsAsync(updatedPayments).ConfigureAwait(false);
        await _stalePaidOverCorrectionService.ClearStalePaidOverAsync(bridge.InvoiceId).ConfigureAwait(false);
        _eventAggregator.Publish(new InvoiceNeedUpdateEvent(accountingContext.Invoice.Id));
        return finalPayment;
    }

    private async Task<PayjoinTransactionLiveness> GetFinalTransactionLivenessAsync(AccountingContext accountingContext, NBXplorer.Models.TransactionResult finalTx, PaymentEntity? finalPayment, PaymentEntity? trackedPayment, CancellationToken cancellationToken)
    {
        if (finalTx.Confirmations >= 1)
        {
            return PayjoinTransactionLiveness.Live;
        }

        if (finalTx.Confirmations < 0 || finalTx.ReplacedBy is not null)
        {
            return PayjoinTransactionLiveness.Dead;
        }

        // The wallet index reports a replacement only when the conflict spends a coin of a tracked
        // wallet. A replacement that only spends the sender's coins is invisible to it, so the node is
        // asked directly. A payment that is currently not counted is revived only on a fresh answer.
        // The fallback and the final transaction spend the same coins, so when both payments count
        // at once one of them is already gone, and a remembered answer cannot tell which.
        var bothPaymentsCount = finalPayment is { Accounted: true } &&
                                trackedPayment is { Accounted: true } &&
                                trackedPayment.Id != finalPayment.Id;
        var requireFreshLiveVerdict = finalPayment is { Status: PaymentStatus.Unaccounted } || bothPaymentsCount;
        return await _livenessProbe.ProbeAsync(accountingContext.Network, finalTx.Transaction, requireFreshLiveVerdict, cancellationToken).ConfigureAwait(false);
    }

    private async Task<PaymentEntity?> RetireReplacedFinalPaymentAsync(AccountingContext accountingContext, PayjoinAccountingBridgeState bridge, PaymentEntity? finalPayment)
    {
        // The bridge stays pending either way: if the transaction becomes valid again (for example
        // after a reorg) a later tick credits it, and otherwise the bridge expires into the
        // attention list like any other payjoin that never settled.
        if (finalPayment is null)
        {
            if (_announcedUncreditedTransactions.Count >= MaxRememberedUncreditedTransactions)
            {
                _announcedUncreditedTransactions.Clear();
            }

            if (_announcedUncreditedTransactions.TryAdd((bridge.InvoiceId, bridge.ExpectedFinalTransactionId!), true))
            {
                LogPayjoinAccountingFinalTransactionReplaced(_logger, bridge.ExpectedFinalTransactionId!, bridge.InvoiceId, null);
                _invoiceEventPublisher.Publish(PayjoinInvoiceEventKind.SettlementTransactionReplaced, bridge.InvoiceId, bridge.ExpectedFinalTransactionId);
            }

            return null;
        }

        if (finalPayment.Status == PaymentStatus.Unaccounted)
        {
            return finalPayment;
        }

        finalPayment.Status = PaymentStatus.Unaccounted;
        await _paymentRecorder.UpdatePaymentsAsync([finalPayment]).ConfigureAwait(false);
        await _stalePaidOverCorrectionService.ClearStalePaidOverAsync(bridge.InvoiceId).ConfigureAwait(false);
        LogPayjoinAccountingFinalTransactionReplaced(_logger, bridge.ExpectedFinalTransactionId!, bridge.InvoiceId, null);
        _invoiceEventPublisher.Publish(PayjoinInvoiceEventKind.SettlementTransactionReplaced, bridge.InvoiceId, bridge.ExpectedFinalTransactionId);
        _eventAggregator.Publish(new InvoiceNeedUpdateEvent(accountingContext.Invoice.Id));
        return finalPayment;
    }

    internal static void EnsureObservedSettlementValueMatchesExpected(PayjoinAccountingBridgeState bridge, long observedValueSats)
    {
        if (bridge.ExpectedFinalValueSats is { } expectedValueSats && expectedValueSats != observedValueSats)
        {
            throw new PayjoinAccountingReconciliationDataException(
                $"Settlement output value for invoice '{bridge.InvoiceId}' does not match the recorded expectation: observed {observedValueSats} sats, expected {expectedValueSats} sats.");
        }
    }

    internal static bool ShouldWaitForFinalTransactionConfirmation(bool finalPaymentExists, bool trackedPaymentExists, long confirmations)
    {
        return !finalPaymentExists && trackedPaymentExists && confirmations < 1;
    }

    private static PaymentEntity? FindPaymentByOutPoint(AccountingContext accountingContext, OutPoint outPoint)
    {
        return accountingContext.Invoice.GetPayments(false)
            .FirstOrDefault(p => p.Id == outPoint.ToString() && p.PaymentMethodId == accountingContext.PaymentMethodId);
    }

    private static PaymentData CreateObservedPaymentData(AccountingContext accountingContext, long accountedValueSats, uint256 transactionId, uint outputIndex, long confirmations, bool rbf, KeyPath? keyPath, string settlementDestination)
    {
        var details = CreatePaymentDetails(transactionId, outputIndex, rbf, keyPath, confirmations);
        var paymentData = new PaymentData
        {
            Id = new OutPoint(transactionId, outputIndex).ToString(),
            Created = DateTimeOffset.UtcNow,
            Status = confirmations >= NBXplorerListener.ConfirmationRequired(accountingContext.Invoice, details)
                ? PaymentStatus.Settled
                : PaymentStatus.Processing,
            Amount = Money.Satoshis(accountedValueSats).ToDecimal(MoneyUnit.BTC),
            Currency = accountingContext.Network.CryptoCode
        }.Set(accountingContext.Invoice, accountingContext.Handler, details);

        var payment = paymentData.GetBlob();
        payment.Destination = settlementDestination;
        paymentData.SetBlob(accountingContext.PaymentMethodId, payment);
        return paymentData;
    }

    internal static uint? ResolveFinalOutputIndex(Transaction finalTransaction, PayjoinAccountingBridgeState bridge)
    {
        if (!bridge.ExpectedFinalOutputIndex.HasValue)
        {
            return FindSettlementOutputIndex(finalTransaction, bridge);
        }

        var expectedOutputIndex = bridge.ExpectedFinalOutputIndex.Value;
        if (expectedOutputIndex >= 0 && expectedOutputIndex < finalTransaction.Outputs.Count)
        {
            if (string.IsNullOrWhiteSpace(bridge.SettlementScript))
            {
                return checked((uint)expectedOutputIndex);
            }

            var settlementScript = GetSettlementScript(bridge);
            if (finalTransaction.Outputs[(int)expectedOutputIndex].ScriptPubKey == settlementScript)
            {
                return checked((uint)expectedOutputIndex);
            }
        }

        return FindSettlementOutputIndex(finalTransaction, bridge);
    }

    private static long ResolveAccountedValueSats(PayjoinAccountingBridgeState bridge)
    {
        if (bridge.EffectiveInvoiceValueSats is not > 0 ||
            bridge.FallbackValueSats != bridge.EffectiveInvoiceValueSats)
        {
            throw new PayjoinAccountingReconciliationDataException(
                $"Missing or inconsistent original/session amount for invoice '{bridge.InvoiceId}'; manual recovery required.");
        }

        return bridge.EffectiveInvoiceValueSats.Value;
    }

    private static PaymentEntity? FindTrackedPayment(AccountingContext accountingContext, PayjoinAccountingBridgeState bridge)
    {
        var trackedPaymentId = ResolveTrackedPaymentId(bridge);
        if (trackedPaymentId is null)
        {
            return null;
        }

        return accountingContext.Invoice.GetPayments(false)
            .FirstOrDefault(p => p.PaymentMethodId == accountingContext.PaymentMethodId &&
                                 p.Id == trackedPaymentId);
    }

    private static KeyPath? GetRecordedKeyPath(AccountingContext accountingContext, PaymentEntity? payment)
    {
        if (payment?.Details is null)
        {
            return null;
        }

        var details = accountingContext.Handler.ParsePaymentDetails(payment.Details);
        return details.KeyPath is null || details.KeyPath.Indexes.Length == 0 ? null : details.KeyPath;
    }

    private static KeyPath? GetPersistedKeyPath(PayjoinAccountingBridgeState bridge)
    {
        if (string.IsNullOrWhiteSpace(bridge.SettlementKeyPath))
        {
            return null;
        }

        if (!KeyPath.TryParse(bridge.SettlementKeyPath, out var keyPath) ||
            keyPath is null ||
            keyPath.Indexes.Length == 0)
        {
            throw new PayjoinAccountingReconciliationDataException(
                $"Invalid settlement key path persisted for invoice '{bridge.InvoiceId}'.");
        }

        return keyPath;
    }

    private static void ApplyFinalPaymentState(AccountingContext accountingContext, PaymentEntity payment, long confirmations, uint256 transactionId, uint outputIndex, long accountedValueSats, bool rbf, KeyPath? keyPath, string settlementDestination)
    {
        var details = CreatePaymentDetails(transactionId, outputIndex, rbf, keyPath, confirmations);
        if (keyPath is null && payment.Details is not null)
        {
            details.KeyIndex = accountingContext.Handler.ParsePaymentDetails(payment.Details).KeyIndex;
        }

        payment.Value = Money.Satoshis(accountedValueSats).ToDecimal(MoneyUnit.BTC);
        payment.Destination = settlementDestination;
        payment.Status = confirmations >= NBXplorerListener.ConfirmationRequired(accountingContext.Invoice, details)
            ? PaymentStatus.Settled
            : PaymentStatus.Processing;
        payment.SetDetails(accountingContext.Handler, details);
    }

    private static string GetSettlementDestination(AccountingContext accountingContext, Script settlementScript, string invoiceId)
    {
        return settlementScript.GetDestinationAddress(accountingContext.Network.NBitcoinNetwork)?.ToString()
            ?? throw new PayjoinAccountingReconciliationDataException(
                $"Settlement script for invoice '{invoiceId}' does not encode a Bitcoin address.");
    }

    private static uint? FindSettlementOutputIndex(Transaction finalTransaction, PayjoinAccountingBridgeState bridge)
    {
        if (string.IsNullOrWhiteSpace(bridge.SettlementScript))
        {
            return null;
        }

        var settlementScript = GetSettlementScript(bridge);
        var matches = finalTransaction.Outputs
            .Select((output, index) => new { output.ScriptPubKey, Index = index })
            .Where(x => x.ScriptPubKey == settlementScript)
            .Take(2)
            .ToArray();

        return matches.Length switch
        {
            0 => null,
            1 => checked((uint)matches[0].Index),
            _ => throw new PayjoinAccountingReconciliationDataException($"Ambiguous settlement script persisted for invoice '{bridge.InvoiceId}': multiple final transaction outputs matched.")
        };
    }

    private static Script GetSettlementScript(PayjoinAccountingBridgeState bridge)
    {
        try
        {
            return Script.FromBytesUnsafe(Convert.FromHexString(bridge.SettlementScript!));
        }
        catch (FormatException ex)
        {
            throw new PayjoinAccountingReconciliationDataException($"Invalid settlement script persisted for invoice '{bridge.InvoiceId}'.", ex);
        }
    }

    private async Task<(bool Success, AccountingContext Context)> CreateAccountingContextAsync(PayjoinAccountingBridgeState bridge)
    {
        var paymentMethodId = PaymentMethodId.Parse(bridge.PaymentMethodId);
        if (!_handlers.TryGetValue(paymentMethodId, out var paymentHandler) || paymentHandler is not BitcoinLikePaymentHandler handler)
        {
            return default;
        }

        var network = _networkProvider.GetNetwork<BTCPayNetwork>(bridge.CryptoCode);
        if (network is null)
        {
            return default;
        }

        var invoice = await _invoiceLookup.GetInvoiceAsync(bridge.InvoiceId).ConfigureAwait(false);
        if (invoice is null)
        {
            return default;
        }

        return (true, new AccountingContext(invoice, handler, paymentMethodId, network));
    }

    internal static string? ResolveTrackedPaymentId(PayjoinAccountingBridgeState bridge)
    {
        return bridge.FallbackTransactionId is not null && bridge.FallbackOutputIndex.HasValue
            ? new OutPoint(uint256.Parse(bridge.FallbackTransactionId), checked((uint)bridge.FallbackOutputIndex.Value)).ToString()
            : null;
    }

    private static BitcoinLikePaymentData CreatePaymentDetails(uint256 txId, uint outputIndex, bool rbf, KeyPath? keyPath, long confirmations = -1)
    {
        return new BitcoinLikePaymentData
        {
            Outpoint = new OutPoint(txId, outputIndex),
            RBF = rbf,
            ConfirmationCount = confirmations,
            KeyPath = keyPath,
            KeyIndex = keyPath is null ? null : checked((int)keyPath.Indexes[^1])
        };
    }

    private readonly record struct AccountingContext(
        InvoiceEntity Invoice,
        BitcoinLikePaymentHandler Handler,
        PaymentMethodId PaymentMethodId,
        BTCPayNetwork Network);
}
