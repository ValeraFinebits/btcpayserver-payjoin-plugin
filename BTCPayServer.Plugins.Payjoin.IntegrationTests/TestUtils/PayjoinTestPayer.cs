using System.Text;
using BTCPayServer.Services.Wallets;
using BTCPayServer.Tests;
using NBitcoin;
using NBXplorer;
using NBXplorer.Models;
using Payjoin;
using PayjoinUri = Payjoin.Uri;
using SystemUri = System.Uri;

namespace BTCPayServer.Plugins.Payjoin.IntegrationTests.TestUtils;

internal sealed class PayjoinTestPayer
{
    private static readonly TimeSpan ProposalPollDelay = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan RelayRequestTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ProposalPollRequestTimeout = TimeSpan.FromSeconds(45);
    private const int MaxProposalPollAttempts = 100;
    private const int RecommendedFeeContributionRate = 250;
    private const decimal ExplicitFeeRateSatoshiPerByte = 1.0m;
    private static readonly Money FeeBuffer = Money.Satoshis(1000);

    private readonly ServerTester _tester;
    private readonly TestAccount _payer;
    private readonly BTCPayNetwork _network;
    private readonly ExplorerClient _explorerClient;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly PayjoinTestRelaySender _relaySender;
    private readonly BTCPayWalletProvider _walletProvider;
    private readonly bool _useReservedSenderChangeAddress;
    private readonly bool _mineBlockAfterBroadcast;
    private readonly bool _disableOutputSubstitution;
    private readonly Func<PSBT, CancellationToken, Task>? _beforeOriginalAsync;
    private readonly IReadOnlyList<CreatePSBTDestination> _additionalDestinations;

    public TaskCompletionSource OriginalPosted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Func<Transaction, CancellationToken, Task>? BeforeBroadcastAsync { get; set; }
    public Func<PSBT, CancellationToken, Task>? BeforeOriginalPostAsync { get; set; }

    /// <summary>
    /// Funds the original from a wallet BTCPay does not track instead of the payer store. Given the
    /// payment address and amount, returns the unsigned original PSBT. Set together with
    /// <see cref="SignWithUntrackedWalletAsync"/>.
    /// </summary>
    public Func<BitcoinAddress, Money, CancellationToken, Task<PSBT>>? FundFromUntrackedWalletAsync { get; set; }

    /// <summary>Signs the sender's inputs when <see cref="FundFromUntrackedWalletAsync"/> funds the original.</summary>
    public Func<PSBT, CancellationToken, Task<PSBT>>? SignWithUntrackedWalletAsync { get; set; }

    public PayjoinTestPayer(
        ServerTester tester,
        TestAccount payer,
        BTCPayNetwork network,
        bool useReservedSenderChangeAddress = false,
        bool mineBlockAfterBroadcast = true,
        Func<PSBT, CancellationToken, Task>? beforeOriginalAsync = null,
        IReadOnlyList<CreatePSBTDestination>? additionalDestinations = null,
        bool disableOutputSubstitution = false)
    {
        ArgumentNullException.ThrowIfNull(tester);
        ArgumentNullException.ThrowIfNull(payer);
        ArgumentNullException.ThrowIfNull(network);

        _tester = tester;
        _payer = payer;
        _network = network;
        _explorerClient = tester.PayTester.GetService<ExplorerClientProvider>().GetExplorerClient(network);
        _httpClientFactory = tester.PayTester.GetService<IHttpClientFactory>();
        _relaySender = new PayjoinTestRelaySender(payer.StoreId, ProposalPollDelay);
        _walletProvider = tester.PayTester.GetService<BTCPayWalletProvider>();
        _useReservedSenderChangeAddress = useReservedSenderChangeAddress;
        _mineBlockAfterBroadcast = mineBlockAfterBroadcast;
        _disableOutputSubstitution = disableOutputSubstitution;
        _beforeOriginalAsync = beforeOriginalAsync;
        _additionalDestinations = additionalDestinations ?? [];
    }

    public async Task<PayjoinTestPaymentResult> PayAsync(SystemUri paymentUrl, SystemUri ohttpRelayUrl, CancellationToken cancellationToken)
    {
        return await PayAsync(paymentUrl, [ohttpRelayUrl], preProposalPollDelay: null, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PayjoinTestPaymentResult> PayAsync(SystemUri paymentUrl, SystemUri ohttpRelayUrl, TimeSpan? preProposalPollDelay, CancellationToken cancellationToken)
    {
        return await PayAsync(paymentUrl, [ohttpRelayUrl], preProposalPollDelay, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PayjoinTestPaymentResult> PayAsync(SystemUri paymentUrl, IReadOnlyList<SystemUri> ohttpRelayUrls, CancellationToken cancellationToken)
    {
        return await PayAsync(paymentUrl, ohttpRelayUrls, preProposalPollDelay: null, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PayjoinTestPaymentResult> PayAsync(SystemUri paymentUrl, IReadOnlyList<SystemUri> ohttpRelayUrls, TimeSpan? preProposalPollDelay, CancellationToken cancellationToken)
    {
        return await PayAsync(paymentUrl, ohttpRelayUrls, preProposalPollDelay, amountOverride: null, onOriginalPrepared: null, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PayjoinTestPaymentResult> PayAsync(
        SystemUri paymentUrl,
        IReadOnlyList<SystemUri> ohttpRelayUrls,
        TimeSpan? preProposalPollDelay,
        Money? amountOverride,
        Action<Transaction>? onOriginalPrepared,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(paymentUrl);
        ArgumentNullException.ThrowIfNull(ohttpRelayUrls);
        if (ohttpRelayUrls.Count == 0)
        {
            throw new InvalidOperationException($"No OHTTP relays configured for payer store '{_payer.StoreId}'.");
        }

        var senderPsbtResult = await CreateSenderPsbtAsync(paymentUrl, amountOverride, cancellationToken).ConfigureAwait(false);
        // BIP 78 requires the original PSBT to be a fully signed, broadcastable transaction: it is
        // the fallback the receiver can put on-chain if the payjoin never completes. Sign it before
        // it is handed to the payjoin sender.
        var signedOriginal = await SignAsync(senderPsbtResult.Psbt, cancellationToken).ConfigureAwait(false);
        if (!signedOriginal.TryFinalize(out _))
        {
            throw new InvalidOperationException($"Original PSBT could not be finalized for payer store '{_payer.StoreId}'.");
        }

        if (BeforeOriginalPostAsync is { } beforeOriginal)
            await beforeOriginal(signedOriginal, cancellationToken).ConfigureAwait(false);
        senderPsbtResult = senderPsbtResult with { Psbt = signedOriginal };
        if (_beforeOriginalAsync is not null)
        {
            await _beforeOriginalAsync(signedOriginal, cancellationToken).ConfigureAwait(false);
        }
        onOriginalPrepared?.Invoke(signedOriginal.ExtractTransaction());
        var proposalPsbt = await RequestProposalAsync(paymentUrl, ohttpRelayUrls, senderPsbtResult.Psbt, preProposalPollDelay, amountOverride, cancellationToken).ConfigureAwait(false);

        return await FinalizeAndBroadcastAsync(senderPsbtResult, proposalPsbt, cancellationToken).ConfigureAwait(false);
    }

    private async Task<PayjoinTestPaymentResult> FinalizeAndBroadcastAsync(CreateSenderPsbtResult senderPsbtResult, PSBT proposalPsbt, CancellationToken cancellationToken)
    {
        var signedProposal = await SignAsync(proposalPsbt, cancellationToken).ConfigureAwait(false);

        if (!signedProposal.TryFinalize(out _))
        {
            throw new InvalidOperationException($"PSBT could not be finalized for payer store '{_payer.StoreId}'.");
        }

        var transaction = signedProposal.ExtractTransaction();
        if (BeforeBroadcastAsync is { } beforeBroadcast)
        {
            await beforeBroadcast(transaction, cancellationToken).ConfigureAwait(false);
        }
        await BroadcastTransactionAsync(transaction, cancellationToken).ConfigureAwait(false);
        if (_mineBlockAfterBroadcast)
        {
            await MineBlockAsync(cancellationToken).ConfigureAwait(false);
        }

        return new PayjoinTestPaymentResult(
            transaction.GetHash().ToString(),
            senderPsbtResult.Psbt.GetGlobalTransaction(),
            proposalPsbt.GetGlobalTransaction(),
            senderPsbtResult.AmountToSend);
    }

    private Task<PSBT> SignAsync(PSBT psbt, CancellationToken cancellationToken)
    {
        return SignWithUntrackedWalletAsync is { } sign ? sign(psbt, cancellationToken) : _payer.Sign(psbt);
    }

    private async Task BroadcastTransactionAsync(Transaction transaction, CancellationToken cancellationToken)
    {
        var broadcast = await _explorerClient.BroadcastAsync(transaction, cancellationToken).ConfigureAwait(false);
        if (!broadcast.Success)
        {
            throw new InvalidOperationException($"Broadcast failed for payer store '{_payer.StoreId}': {broadcast.RPCCode} {broadcast.RPCCodeMessage} {broadcast.RPCMessage}");
        }
    }

    private async Task<CreateSenderPsbtResult> CreateSenderPsbtAsync(SystemUri paymentUrl, Money? amountOverride, CancellationToken cancellationToken)
    {
        string paymentAddress;
        decimal paymentAmount;
        try
        {
            using var parsedUri = PayjoinUri.Parse(paymentUrl.ToString());
            paymentAddress = parsedUri.Address();
            var amountSats = parsedUri.AmountSats() ?? throw new InvalidOperationException("payment amount missing in paymentUrl");
            paymentAmount = (amountOverride ?? Money.Satoshis(checked((long)amountSats))).ToDecimal(MoneyUnit.BTC);
            using var _ = parsedUri.CheckPjSupported();
        }
        catch (UriParseException ex)
        {
            throw new InvalidOperationException($"Invalid BIP21 URI '{paymentUrl}': {ex.Message}", ex);
        }
        catch (PjNotSupported ex)
        {
            throw new InvalidOperationException($"Payjoin not available in URI '{paymentUrl}': {ex.Message}", ex);
        }

        if (FundFromUntrackedWalletAsync is { } fund)
        {
            var amount = Money.Coins(paymentAmount);
            var original = await fund(BitcoinAddress.Create(paymentAddress, _network.NBitcoinNetwork), amount, cancellationToken).ConfigureAwait(false);
            return new CreateSenderPsbtResult(original, amount);
        }

        var wallet = _walletProvider.GetWallet(_network)
            ?? throw new InvalidOperationException("wallet not available");
        var confirmedCoins = await wallet.GetUnspentCoins(_payer.DerivationScheme, true, cancellationToken).ConfigureAwait(false);
        var allCoins = await wallet.GetUnspentCoins(_payer.DerivationScheme, false, cancellationToken).ConfigureAwait(false);
        var confirmedTotal = confirmedCoins.Sum(coin => coin.Value.GetValue(_network));
        var allTotal = allCoins.Sum(coin => coin.Value.GetValue(_network));

        var psbtRequest = new CreatePSBTRequest
        {
            RBF = _network.SupportRBF ? true : null,
            ReserveChangeAddress = _useReservedSenderChangeAddress,
            FeePreference = new FeePreference
            {
                ExplicitFeeRate = new FeeRate(ExplicitFeeRateSatoshiPerByte)
            }
        };

        var available = confirmedTotal < paymentAmount && allTotal >= paymentAmount ? allTotal : confirmedTotal;
        var feeBuffer = FeeBuffer.ToDecimal(MoneyUnit.BTC);
        var spendable = Math.Max(available - feeBuffer, 0.0m);
        if (spendable <= 0.0m)
        {
            throw new InvalidOperationException($"Payer store '{_payer.StoreId}' has no spendable funds after reserving a {FeeBuffer.Satoshi} sat fee buffer. Confirmed={confirmedTotal:0.########}, Total={allTotal:0.########}, Required={paymentAmount:0.########} BTC.");
        }

        if (spendable < paymentAmount)
        {
            throw new InvalidOperationException($"Payer store '{_payer.StoreId}' does not have enough spendable BTC for the invoice amount. Spendable={spendable:0.########}, Required={paymentAmount:0.########}, Confirmed={confirmedTotal:0.########}, Total={allTotal:0.########}, FeeBufferSats={FeeBuffer.Satoshi}.");
        }

        psbtRequest.Destinations.Add(new CreatePSBTDestination
        {
            Destination = BitcoinAddress.Create(paymentAddress, _network.NBitcoinNetwork),
            Amount = Money.Coins(paymentAmount)
        });

        foreach (var destination in _additionalDestinations)
        {
            psbtRequest.Destinations.Add(destination);
        }

        if (confirmedTotal < paymentAmount && allTotal >= paymentAmount && allCoins.Length > 0)
        {
            psbtRequest.IncludeOnlyOutpoints = allCoins.Select(coin => coin.OutPoint).ToList();
        }

        CreatePSBTResponse? createResult;
        try
        {
            createResult = await _explorerClient.CreatePSBTAsync(_payer.DerivationScheme, psbtRequest, cancellationToken).ConfigureAwait(false);
        }
        catch (NBXplorerException ex)
        {
            throw new InvalidOperationException($"Failed to create sender PSBT for payer store '{_payer.StoreId}': {ex.Message}", ex);
        }

        if (createResult?.PSBT is null)
        {
            throw new InvalidOperationException($"Sender PSBT creation returned no PSBT for payer store '{_payer.StoreId}'.");
        }

        return new CreateSenderPsbtResult(createResult.PSBT, Money.Coins(paymentAmount));
    }

    private async Task<PSBT> RequestProposalAsync(SystemUri paymentUrl, IReadOnlyList<SystemUri> ohttpRelayUrls, PSBT senderPsbt, TimeSpan? preProposalPollDelay, Money? amountOverride, CancellationToken cancellationToken)
    {
        string? proposalPsbtBase64 = null;
        var senderPersister = new InMemorySenderPersister();
        using var parsedUri = PayjoinUri.Parse(paymentUrl.ToString());
        using var pjUri = parsedUri.CheckPjSupported();
        using var senderUri = amountOverride is { } amount
            ? pjUri.SetAmountSats(checked((ulong)amount.Satoshi))
            : null;
        using var senderBuilder = new SenderBuilder(senderPsbt.ToBase64(), senderUri ?? pjUri);
        using var configuredBuilder = _disableOutputSubstitution ? senderBuilder.AlwaysDisableOutputSubstitution() : null;
        using var initial = (configuredBuilder ?? senderBuilder).BuildRecommended(RecommendedFeeContributionRate);
        using var withReplyKey = initial.Save(senderPersister);

        var (postResponse, postContext) = await SendViaRelaysAsync(
            ohttpRelayUrls,
            relayUrl => withReplyKey.CreateV2PostRequest(relayUrl.ToString()),
            requestResponse => requestResponse.Request,
            RelayRequestTimeout,
            retryTransientFailures: false,
            cancellationToken).ConfigureAwait(false);
        using var postRequestContext = postContext;
        using var withReplyTransition = withReplyKey.ProcessResponse(postResponse, postContext.OhttpCtx);

        try
        {
            var current = withReplyTransition.Save(senderPersister);
            OriginalPosted.TrySetResult();
            if (preProposalPollDelay is { } delay && delay > TimeSpan.Zero)
            {
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
            }
            proposalPsbtBase64 = await PollForProposalAsync(current, senderPersister, ohttpRelayUrls, cancellationToken).ConfigureAwait(false);
        }
        catch (SenderPersistedException ex) when (SenderResponseOf(ex) is { } senderResponse)
        {
            throw CreateSenderResponseFailure(ex, senderResponse);
        }

        if (string.IsNullOrWhiteSpace(proposalPsbtBase64))
        {
            throw new InvalidOperationException($"No payjoin proposal was received after {MaxProposalPollAttempts} poll attempts for payer store '{_payer.StoreId}' via relays '{string.Join(", ", ohttpRelayUrls)}'.");
        }

        try
        {
            return PSBT.Parse(proposalPsbtBase64, _network.NBitcoinNetwork);
        }
        catch (FormatException ex)
        {
            throw new InvalidOperationException($"Invalid payjoin proposal PSBT for payer store '{_payer.StoreId}': {ex.Message}", ex);
        }
        catch (ArgumentException ex)
        {
            throw new InvalidOperationException($"Invalid payjoin proposal PSBT for payer store '{_payer.StoreId}': {ex.Message}", ex);
        }
    }

    private async Task<string?> PollForProposalAsync(
        PollingForProposal current,
        InMemorySenderPersister senderPersister,
        IReadOnlyList<SystemUri> ohttpRelayUrls,
        CancellationToken cancellationToken)
    {
        string? proposalPsbtBase64 = null;

        try
        {
            for (var attempt = 0; attempt < MaxProposalPollAttempts; attempt++)
            {
                var (pollResponse, pollRequest) = await SendViaRelaysAsync(
                    ohttpRelayUrls,
                    relayUrl => current.CreatePollRequest(relayUrl.ToString()),
                    requestResponse => requestResponse.Request,
                    ProposalPollRequestTimeout,
                    retryTransientFailures: true,
                    cancellationToken).ConfigureAwait(false);
                using var pollRequestContext = pollRequest;
                using var pollTransition = current.ProcessResponse(pollResponse, pollRequest.OhttpCtx);

                var outcome = pollTransition.Save(senderPersister);

                try
                {
                    switch (outcome)
                    {
                        case PollingForProposalTransitionOutcome.Progress progress:
                            proposalPsbtBase64 = progress.PsbtBase64;
                            break;
                        case PollingForProposalTransitionOutcome.Stasis stasis:
                            current.Dispose();
                            current = stasis.Inner;
                            outcome = null;
                            break;
                    }
                }
                finally
                {
                    outcome?.Dispose();
                }

                if (proposalPsbtBase64 is not null)
                {
                    break;
                }

                await Task.Delay(ProposalPollDelay, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            current.Dispose();
        }

        return proposalPsbtBase64;
    }

    private Task<(byte[] Response, TContext Context)> SendViaRelaysAsync<TContext>(
        IReadOnlyList<SystemUri> relayUrls,
        Func<SystemUri, TContext> createContext,
        Func<TContext, Request> getRequest,
        TimeSpan requestTimeout,
        bool retryTransientFailures,
        CancellationToken cancellationToken)
        where TContext : IDisposable
    {
        return _relaySender.SendAsync(relayUrls, createContext,
            (context, token) => SendRequestAsync(getRequest(context), requestTimeout, token),
            retryTransientFailures, cancellationToken);
    }

    private InvalidOperationException CreateSenderResponseFailure(SenderPersistedException ex, global::Payjoin.ResponseException senderResponse)
    {
        return new InvalidOperationException(
            $"Payjoin receiver rejected the proposal for payer store '{_payer.StoreId}': {FormatSenderResponseException(senderResponse)}",
            ex);
    }

    private static global::Payjoin.ResponseException? SenderResponseOf(SenderPersistedException exception)
    {
        return exception switch
        {
            SenderPersistedException.Fatal { v1: SenderException.Response response } => response.v1,
            SenderPersistedException.Transient { v1: SenderException.Response response } => response.v1,
            _ => null
        };
    }

    private static string FormatSenderResponseException(global::Payjoin.ResponseException responseException)
    {
        return responseException switch
        {
            global::Payjoin.ResponseException.WellKnown wellKnown => wellKnown.v1.ToString() ?? nameof(global::Payjoin.ResponseException.WellKnown),
            global::Payjoin.ResponseException.Validation validation => validation.v1.ToString() ?? nameof(global::Payjoin.ResponseException.Validation),
            global::Payjoin.ResponseException.Unrecognized unrecognized => $"{unrecognized.errorCode}: {unrecognized.msg}",
            _ => responseException.ToString() ?? responseException.GetType().Name
        };
    }

    private async Task<byte[]> SendRequestAsync(Request request, TimeSpan requestTimeout, CancellationToken cancellationToken)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, request.Url)
        {
            Content = new ByteArrayContent(request.Body)
        };
        message.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(request.ContentType);

        var client = _httpClientFactory.CreateClient(nameof(PayjoinTestPayer));
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(requestTimeout);

        try
        {
            using var response = await client.SendAsync(message, timeoutCts.Token).ConfigureAwait(false);
            var responseBody = await response.Content.ReadAsByteArrayAsync(timeoutCts.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                throw CreateHttpRequestFailure(request, response, responseBody);
            }

            return responseBody;
        }
        catch (OperationCanceledException ex) when (timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new HttpRequestException($"Payjoin HTTP request timed out after {requestTimeout.TotalSeconds:0} seconds. RequestUrl='{request.Url}', RequestContentType='{request.ContentType}'.", ex);
        }
    }

    private static HttpRequestException CreateHttpRequestFailure(Request request, HttpResponseMessage response, byte[] responseBody)
    {
        var responseContentType = response.Content.Headers.ContentType?.ToString() ?? "<none>";
        var diagnosticBody = FormatResponseBody(responseBody, responseContentType);

        return new HttpRequestException(
            $"Payjoin HTTP request failed. RequestUrl='{request.Url}', RequestContentType='{request.ContentType}', ResponseStatusCode={(int)response.StatusCode} ({response.StatusCode}), ResponseContentType='{responseContentType}', ResponseBody='{diagnosticBody}'.",
            null, response.StatusCode);
    }

    private static string FormatResponseBody(byte[] responseBody, string responseContentType)
    {
        if (responseBody.Length == 0)
        {
            return "<empty>";
        }

        const int maxBodyLength = 512;
        var bodyPrefix = responseBody.Length > maxBodyLength
            ? responseBody[..maxBodyLength]
            : responseBody;

        if (responseContentType.Contains("json", StringComparison.OrdinalIgnoreCase) ||
            responseContentType.Contains("text", StringComparison.OrdinalIgnoreCase) ||
            responseContentType.Contains("xml", StringComparison.OrdinalIgnoreCase) ||
            responseContentType.Contains("html", StringComparison.OrdinalIgnoreCase))
        {
            var text = Encoding.UTF8.GetString(bodyPrefix)
                .Replace("\r", "\\r", StringComparison.Ordinal)
                .Replace("\n", "\\n", StringComparison.Ordinal);
            return responseBody.Length > maxBodyLength ? $"{text}... [truncated]" : text;
        }

        var hex = Convert.ToHexString(bodyPrefix);
        return responseBody.Length > maxBodyLength ? $"{hex}... [truncated hex]" : hex;
    }

    private async Task MineBlockAsync(CancellationToken cancellationToken)
    {
        var rpc = _tester.ExplorerNode;
        var rewardAddress = await rpc.GetNewAddressAsync(cancellationToken).ConfigureAwait(false);
        await rpc.GenerateToAddressAsync(1, rewardAddress, cancellationToken).ConfigureAwait(false);
    }

    private sealed class InMemorySenderPersister : JsonSenderSessionPersister
    {
        private readonly List<string> _events = [];

        public void Save(string @event) => _events.Add(@event);

        public string[] Load() => _events.ToArray();

        public void Close()
        {
        }
    }
}

internal sealed record PayjoinTestPaymentResult(string TransactionId, Transaction SenderTransaction, Transaction ProposalTransaction, Money AmountToSend);

internal sealed record CreateSenderPsbtResult(PSBT Psbt, Money AmountToSend);
