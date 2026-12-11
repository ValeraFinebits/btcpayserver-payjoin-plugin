using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Data;
using BTCPayServer.Payments;
using BTCPayServer.Payments.Bitcoin;
using BTCPayServer.Services.Invoices;
using BTCPayServer.Services.Stores;
using Microsoft.Extensions.Logging;
using NBitcoin;
using NBXplorer.DerivationStrategy;
using PayjoinTxOut = Payjoin.TxOut;

namespace BTCPayServer.Plugins.Payjoin.Services;

internal sealed class PayjoinReceiverOutputBuilder(
    BTCPayNetworkProvider networkProvider,
    StoreRepository storeRepository,
    InvoiceRepository invoiceRepository,
    PaymentMethodHandlerDictionary handlers,
    ExplorerClientProvider explorerClientProvider,
    IPayjoinStoreSettingsRepository storeSettingsRepository,
    ILogger<PayjoinReceiverOutputBuilder> logger) : IPayjoinReceiverOutputBuilder
{
    private static readonly Action<ILogger, string, Exception?> LogColdWalletUnreadable =
        LoggerMessage.Define<string>(LogLevel.Warning, new EventId(1, nameof(LogColdWalletUnreadable)),
            "Payjoin skipped for store {StoreId}: the saved cold wallet setting cannot be read. Save the Async Payjoin settings again to correct it.");

    private static readonly Action<ILogger, string, Exception?> LogColdWalletAddressUnusable =
        LoggerMessage.Define<string>(LogLevel.Warning, new EventId(2, nameof(LogColdWalletAddressUnusable)),
            "Payjoin skipped for store {StoreId}: the cold wallet returned an address that cannot receive this payment.");

    private static readonly Action<ILogger, string, Exception?> LogColdWalletAddressUnavailable =
        LoggerMessage.Define<string>(LogLevel.Debug, new EventId(3, nameof(LogColdWalletAddressUnavailable)),
            "Payjoin for store {StoreId} is waiting for an address from the cold wallet.");


    internal sealed record SettlementDestination(byte[] Script, KeyPath? KeyPath);

    internal enum OutputBuildStatus
    {
        Ready,
        RetryableFailure,
        InvalidDestination
    }

    internal enum ColdWalletSetting
    {
        NotConfigured,
        Readable,
        Unreadable
    }

    internal sealed record OutputBuildResult(OutputBuildStatus Status, OutputReplacement? Outputs = null);

    internal sealed class OutputReplacement
    {
        internal OutputReplacement(PayjoinTxOut[] replacementOutputs, byte[] settlementScript, ulong settlementAmountSats, KeyPath? settlementKeyPath)
        {
            ReplacementOutputs = replacementOutputs;
            SettlementScript = settlementScript;
            SettlementAmountSats = settlementAmountSats;
            SettlementKeyPath = settlementKeyPath;
        }

        internal PayjoinTxOut[] ReplacementOutputs { get; }

        internal byte[] SettlementScript { get; }

        internal ulong SettlementAmountSats { get; }

        internal KeyPath? SettlementKeyPath { get; }
    }

    private readonly BTCPayNetworkProvider _networkProvider = networkProvider;
    private readonly StoreRepository _storeRepository = storeRepository;
    private readonly InvoiceRepository _invoiceRepository = invoiceRepository;
    private readonly PaymentMethodHandlerDictionary _handlers = handlers;
    private readonly ExplorerClientProvider _explorerClientProvider = explorerClientProvider;
    private readonly IPayjoinStoreSettingsRepository _storeSettingsRepository = storeSettingsRepository;
    private readonly ILogger<PayjoinReceiverOutputBuilder> _logger = logger;

    public async Task<OutputBuildResult> TryCreateSettlementOutputsAsync(
        string storeId,
        string invoiceId,
        byte[] receiverScript,
        bool preserveReceiverScript,
        long? pinnedSettlementAmountSats,
        CancellationToken cancellationToken)
    {
        if (pinnedSettlementAmountSats is not > 0) return new OutputBuildResult(OutputBuildStatus.InvalidDestination);
        (SettlementDestination? Destination, OutputBuildStatus Status) destinationResult;
        if (preserveReceiverScript)
        {
            destinationResult = await GetReceiverDestinationAsync(invoiceId, receiverScript).ConfigureAwait(false);
        }
        else
        {
            destinationResult = await GetSettlementDestinationAsync(storeId, receiverScript, cancellationToken).ConfigureAwait(false);
        }

        if (destinationResult.Destination is not { } settlementDestination)
        {
            return new OutputBuildResult(destinationResult.Status);
        }

        // The processor supplies the verified session URI pin. Live invoice accounting can drift
        // between replays and cannot replace the amount committed with these outputs.
        var exactPaymentAmountSats = checked((ulong)pinnedSettlementAmountSats.Value);
        return new OutputBuildResult(
            OutputBuildStatus.Ready,
            CreateSettlementOutputs(exactPaymentAmountSats, settlementDestination.Script, settlementDestination.KeyPath));
    }


    internal static OutputReplacement CreateSettlementOutputs(
        ulong exactPaymentAmountSats,
        byte[] settlementScript,
        KeyPath? settlementKeyPath)
    {
        return new OutputReplacement(
            new[]
            {
                new PayjoinTxOut(exactPaymentAmountSats, settlementScript)
            },
            settlementScript,
            exactPaymentAmountSats,
            settlementKeyPath is { Indexes.Length: > 0 } ? settlementKeyPath : null);
    }

    private async Task<(SettlementDestination? Destination, OutputBuildStatus Status)> GetSettlementDestinationAsync(
        string storeId,
        byte[] receiverScript,
        CancellationToken cancellationToken)
    {
        var network = _networkProvider.GetNetwork<BTCPayNetwork>(PayjoinConstants.BitcoinCode);
        if (network is null)
        {
            return (null, OutputBuildStatus.InvalidDestination);
        }

        var client = _explorerClientProvider.GetExplorerClient(network);

        // A store that names a cold wallet gets its payjoin settlement there or gets no payjoin.
        // The hot wallet below is the destination only for a store that names none.
        var storeSettings = await _storeSettingsRepository.GetAsync(storeId).ConfigureAwait(false);
        switch (ReadColdWalletSetting(storeSettings?.ColdWalletDerivationScheme, network, out var coldWalletDerivation))
        {
            case ColdWalletSetting.Unreadable:
                LogColdWalletUnreadable(_logger, storeId, null);
                return (null, OutputBuildStatus.InvalidDestination);
            case ColdWalletSetting.Readable:
                var coldChangeAddress = await client.GetUnusedAsync(coldWalletDerivation!, DerivationFeature.Change, 0, true, cancellationToken).ConfigureAwait(false);
                var coldDestination = ResolveColdWalletDestination(coldChangeAddress?.ScriptPubKey?.ToBytes(), coldChangeAddress?.KeyPath, receiverScript);
                switch (coldDestination.Status)
                {
                    case OutputBuildStatus.RetryableFailure:
                        LogColdWalletAddressUnavailable(_logger, storeId, null);
                        break;
                    case OutputBuildStatus.InvalidDestination:
                        LogColdWalletAddressUnusable(_logger, storeId, null);
                        break;
                }

                return coldDestination;
        }

        var store = await _storeRepository.FindStore(storeId).ConfigureAwait(false);
        if (store is null)
        {
            return (null, OutputBuildStatus.InvalidDestination);
        }

        var paymentMethodId = PaymentTypes.CHAIN.GetPaymentMethodId(PayjoinConstants.BitcoinCode);
        var derivationScheme = store.GetPaymentMethodConfig<DerivationSchemeSettings>(paymentMethodId, _handlers, true);
        if (derivationScheme is null)
        {
            return (null, OutputBuildStatus.InvalidDestination);
        }

        var changeAddress = await client.GetUnusedAsync(derivationScheme.AccountDerivation, DerivationFeature.Change, 0, true, cancellationToken).ConfigureAwait(false);
        var generatedReceiverChangeScriptPubKey = changeAddress?.ScriptPubKey;
        if (generatedReceiverChangeScriptPubKey is null)
        {
            return (null, OutputBuildStatus.RetryableFailure);
        }

        var generatedReceiverChangeScript = generatedReceiverChangeScriptPubKey.ToBytes();
        if (generatedReceiverChangeScript.Length == 0 || generatedReceiverChangeScript.SequenceEqual(receiverScript))
        {
            return (null, OutputBuildStatus.InvalidDestination);
        }

        return (new SettlementDestination(generatedReceiverChangeScript, changeAddress!.KeyPath), OutputBuildStatus.Ready);
    }

    private async Task<(SettlementDestination? Destination, OutputBuildStatus Status)> GetReceiverDestinationAsync(string invoiceId, byte[] receiverScript)
    {
        var invoice = await _invoiceRepository.GetInvoice(invoiceId).ConfigureAwait(false);
        var paymentMethodId = PaymentTypes.CHAIN.GetPaymentMethodId(PayjoinConstants.BitcoinCode);
        var prompt = invoice?.GetPaymentPrompt(paymentMethodId);
        var network = _networkProvider.GetNetwork<BTCPayNetwork>(PayjoinConstants.BitcoinCode);
        if (prompt is null || network is null ||
            _handlers.ParsePaymentPromptDetails(prompt) is not BitcoinPaymentPromptDetails details)
        {
            return (null, OutputBuildStatus.InvalidDestination);
        }

        try
        {
            var promptScript = BitcoinAddress.Create(prompt.Destination, network.NBitcoinNetwork).ScriptPubKey.ToBytes();
            return promptScript.SequenceEqual(receiverScript)
                ? (new SettlementDestination(receiverScript, details.KeyPath), OutputBuildStatus.Ready)
                : (null, OutputBuildStatus.InvalidDestination);
        }
        catch (FormatException)
        {
            return (null, OutputBuildStatus.InvalidDestination);
        }
    }

    internal static ColdWalletSetting ReadColdWalletSetting(string? coldWalletDerivationScheme, BTCPayNetwork network, out DerivationStrategyBase? derivation)
    {
        derivation = null;
        if (string.IsNullOrWhiteSpace(coldWalletDerivationScheme))
        {
            return ColdWalletSetting.NotConfigured;
        }

        try
        {
            derivation = DerivationSchemeHelper.Parse(coldWalletDerivationScheme, network).AccountDerivation;
            return ColdWalletSetting.Readable;
        }
        catch (FormatException)
        {
            return ColdWalletSetting.Unreadable;
        }
    }

    internal static (SettlementDestination? Destination, OutputBuildStatus Status) ResolveColdWalletDestination(byte[]? coldChangeScript, KeyPath? keyPath, byte[] receiverScript)
    {
        if (coldChangeScript is null)
        {
            return (null, OutputBuildStatus.RetryableFailure);
        }

        if (coldChangeScript.Length == 0 || coldChangeScript.SequenceEqual(receiverScript))
        {
            return (null, OutputBuildStatus.InvalidDestination);
        }

        return (new SettlementDestination(coldChangeScript, keyPath), OutputBuildStatus.Ready);
    }
}
