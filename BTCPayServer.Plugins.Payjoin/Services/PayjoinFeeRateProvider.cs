using System;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Plugins.Payjoin.Models;
using Microsoft.Extensions.Logging;
using NBitcoin;

namespace BTCPayServer.Plugins.Payjoin.Services;

/// <summary>
/// Resolves the maximum effective fee rate a receiver session is willing to reach. A per-store
/// override wins; otherwise the node's fee estimate drives the cap so it tracks the network
/// instead of sitting at a fixed ceiling, bounding how far a sender's requested fee rate can pull
/// the receiver's own contribution.
/// </summary>
internal interface IPayjoinFeeRateProvider
{
    Task<ulong> GetMaxEffectiveFeeRateSatPerVbAsync(
        string storeId,
        long? storeOverrideSatPerVb,
        CancellationToken cancellationToken);
}

internal sealed class PayjoinFeeRateProvider(
    ExplorerClientProvider explorerClientProvider,
    BTCPayNetworkProvider networkProvider,
    ILogger<PayjoinFeeRateProvider> logger) : IPayjoinFeeRateProvider
{
    // Headroom over the next-block estimate: senders legitimately pay above the estimate, and the
    // receiver only bears the extra fee on its own contribution, so a generous multiple avoids
    // failing honest payjoins while still tracking the prevailing rate.
    internal const int EstimateSafetyMultiplier = 3;

    // A quiet mempool can estimate 1 sat/vB; refusing every sender above 3 sat/vB would fail
    // payjoins needlessly, so the estimate-driven cap never drops below this. It is also the cap
    // when the node has no estimate: the receiver pays at most this rate on its own input. A
    // sender who needs more than this gets no payjoin and its original still pays the invoice.
    internal const ulong MinimumMaxEffectiveFeeRateSatPerVb = 25;

    private const int EstimationBlockTarget = 1;

    // Same limit BTCPay's own node fee lookup uses.
    private static readonly TimeSpan EstimationTimeout = TimeSpan.FromSeconds(10);

    private static readonly Action<ILogger, string, Exception?> LogEstimationUnavailable =
        LoggerMessage.Define<string>(LogLevel.Debug, new EventId(1, nameof(LogEstimationUnavailable)),
            "Payjoin fee estimation unavailable for store {StoreId}; using the 25 sat/vB cap.");

    private readonly ExplorerClientProvider _explorerClientProvider = explorerClientProvider;
    private readonly BTCPayNetworkProvider _networkProvider = networkProvider;
    private readonly ILogger<PayjoinFeeRateProvider> _logger = logger;

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Fee estimation failing for any reason must degrade to the 25 sat/vB cap, not break session creation.")]
    public async Task<ulong> GetMaxEffectiveFeeRateSatPerVbAsync(
        string storeId,
        long? storeOverrideSatPerVb,
        CancellationToken cancellationToken)
    {
        decimal? estimatedSatPerVb = null;
        if (storeOverrideSatPerVb is null or <= 0)
        {
            // The node is asked directly rather than through BTCPay's fee provider, which ends in a
            // fixed 100 sat/vB when no source has an estimate. That value is not a market rate,
            // and tripled it would set a 300 sat/vB cap. No estimate from the node means the
            // 25 sat/vB cap.
            try
            {
                var network = _networkProvider.GetNetwork<BTCPayNetwork>(PayjoinConstants.BitcoinCode);
                var client = network is null ? null : _explorerClientProvider.GetExplorerClient(network);
                if (client is not null)
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    timeout.CancelAfter(EstimationTimeout);
                    var estimate = await client.RPCClient.TryEstimateSmartFeeAsync(EstimationBlockTarget, cancellationToken: timeout.Token).ConfigureAwait(false);
                    estimatedSatPerVb = estimate?.FeeRate?.SatoshiPerByte;
                    if (estimatedSatPerVb is null) LogEstimationUnavailable(_logger, storeId, null);
                }
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                LogEstimationUnavailable(_logger, storeId, ex);
            }
        }

        return ResolveMaxFeeRate(storeOverrideSatPerVb, estimatedSatPerVb);
    }

    internal static ulong ResolveMaxFeeRate(long? storeOverrideSatPerVb, decimal? estimatedSatPerVb)
    {
        if (storeOverrideSatPerVb is > 0)
        {
            return (ulong)Math.Min(storeOverrideSatPerVb.Value, PayjoinStoreSettings.MaxFeeRateSatPerVbLimit);
        }

        if (estimatedSatPerVb is > 0m)
        {
            // Clamp before multiplying: decimal.MaxValue * EstimateSafetyMultiplier would overflow
            // before a final clamp could run. The result uses the same ceiling as the settings form
            // and API, so even a pathological provider result remains a valid session cap.
            var roundedEstimate = Math.Ceiling(estimatedSatPerVb.Value);
            var boundedEstimate = Math.Min(roundedEstimate, PayjoinStoreSettings.MaxFeeRateSatPerVbLimit);
            var scaled = boundedEstimate * EstimateSafetyMultiplier;
            var bounded = Math.Clamp(scaled, MinimumMaxEffectiveFeeRateSatPerVb, PayjoinStoreSettings.MaxFeeRateSatPerVbLimit);
            return (ulong)bounded;
        }

        return MinimumMaxEffectiveFeeRateSatPerVb;
    }
}
