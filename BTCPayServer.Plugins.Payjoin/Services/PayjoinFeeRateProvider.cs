using System;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Plugins.Payjoin.Models;
using BTCPayServer.Services;
using BTCPayServer.Services.Fees;
using Microsoft.Extensions.Logging;
using NBitcoin;

namespace BTCPayServer.Plugins.Payjoin.Services;

/// <summary>
/// Resolves the maximum effective fee rate a receiver session is willing to reach. A per-store
/// override wins; otherwise the platform's fee estimation drives the cap so it tracks the network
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
    IFeeProviderFactory feeProviderFactory,
    BTCPayNetworkProvider networkProvider,
    ILogger<PayjoinFeeRateProvider> logger) : IPayjoinFeeRateProvider
{
    // Headroom over the next-block estimate: senders legitimately pay above the estimate, and the
    // receiver only bears the extra fee on its own contribution, so a generous multiple avoids
    // failing honest payjoins while still tracking the prevailing rate.
    internal const int EstimateSafetyMultiplier = 3;

    // A quiet mempool can estimate 1 sat/vB; refusing every sender above 3 sat/vB would fail
    // payjoins needlessly, so the estimate-driven cap never drops below this. It is also the cap
    // when no estimate is available: the receiver pays at most this rate on its own input. A
    // sender who needs more than this gets no payjoin and its original still pays the invoice.
    internal const ulong MinimumMaxEffectiveFeeRateSatPerVb = 25;

    private const int EstimationBlockTarget = 1;

    // Covers the node's own 10 s limit and one mempool.space request after it.
    private static readonly TimeSpan EstimationTimeout = TimeSpan.FromSeconds(20);

    private static readonly Action<ILogger, string, Exception?> LogEstimationUnavailable =
        LoggerMessage.Define<string>(LogLevel.Debug, new EventId(1, nameof(LogEstimationUnavailable)),
            "Payjoin fee estimation unavailable for store {StoreId}; using the 25 sat/vB cap.");

    private readonly IFeeProviderFactory _feeProviderFactory = feeProviderFactory;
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
            try
            {
                var network = _networkProvider.GetNetwork<BTCPayNetwork>(PayjoinConstants.BitcoinCode);
                if (network is not null)
                {
                    estimatedSatPerVb = await EstimateWithoutFixedRateAsync(
                        _feeProviderFactory.CreateFeeProvider(network), cancellationToken).ConfigureAwait(false);
                }

                if (estimatedSatPerVb is null) LogEstimationUnavailable(_logger, storeId, null);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                LogEstimationUnavailable(_logger, storeId, ex);
            }
        }

        return ResolveMaxFeeRate(storeOverrideSatPerVb, estimatedSatPerVb);
    }

    /// <summary>
    /// Asks BTCPay's fee sources for the next-block rate, in BTCPay's order and through its
    /// caches, but without the fixed rate the chain ends in. That rate (100 sat/vB) is what BTCPay
    /// returns when no source has an estimate; it is not a market rate, and tripled it would set a
    /// 300 sat/vB cap. Null when no source has an estimate, or when the chain is not built the
    /// way this expects.
    /// </summary>
    internal static async Task<decimal?> EstimateWithoutFixedRateAsync(IFeeProvider feeProvider, CancellationToken cancellationToken)
    {
        var sources = WithoutFixedRate(feeProvider);
        if (sources is null)
        {
            return null;
        }

        var feeRate = await sources.GetFeeRateAsync(EstimationBlockTarget)
            .WaitAsync(EstimationTimeout, cancellationToken).ConfigureAwait(false);
        return feeRate.SatoshiPerByte;
    }

    /// <summary>
    /// The sources of BTCPay's fee chain without its fixed rates. BTCPay wraps the chain in a
    /// clamp whose type is not public but whose <c>Inner</c> property is. Leaving the clamp out
    /// changes nothing here: it only raises a rate to the mempool minimum, and a next-block
    /// estimate is not below that.
    /// </summary>
    internal static IFeeProvider? WithoutFixedRate(IFeeProvider feeProvider)
    {
        ArgumentNullException.ThrowIfNull(feeProvider);

        var chain = feeProvider as FallbackFeeProvider ??
                    feeProvider.GetType().GetProperty("Inner")?.GetValue(feeProvider) as FallbackFeeProvider;
        var sources = chain?.Providers.Where(static source => source is not StaticFeeProvider).ToArray();
        return sources is { Length: > 0 } ? new FallbackFeeProvider(sources) : null;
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
