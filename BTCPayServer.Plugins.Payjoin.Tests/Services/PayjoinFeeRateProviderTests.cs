using BTCPayServer.Plugins.Payjoin.Models;
using BTCPayServer.Plugins.Payjoin.Services;
using BTCPayServer.Services;
using BTCPayServer.Services.Fees;
using Microsoft.Extensions.Logging.Abstractions;
using NBitcoin;
using Xunit;

namespace BTCPayServer.Plugins.Payjoin.Tests.Services;

public class PayjoinFeeRateProviderTests
{
    [Fact]
    public async Task GetMaxEffectiveFeeRateUsesTheProvidedStoreSettingsSnapshot()
    {
        var provider = new PayjoinFeeRateProvider(
            feeProviderFactory: null!,
            networkProvider: null!,
            NullLogger<PayjoinFeeRateProvider>.Instance);

        var result = await provider.GetMaxEffectiveFeeRateSatPerVbAsync(
            "store-1",
            storeOverrideSatPerVb: 42,
            TestContext.Current.CancellationToken);

        Assert.Equal(42UL, result);
    }

    [Fact]
    public void ResolveMaxFeeRatePrefersTheStoreOverride()
    {
        Assert.Equal(42UL, PayjoinFeeRateProvider.ResolveMaxFeeRate(42, estimatedSatPerVb: 100m));
    }

    [Fact]
    public void ResolveMaxFeeRateScalesTheEstimateWithHeadroom()
    {
        Assert.Equal(60UL, PayjoinFeeRateProvider.ResolveMaxFeeRate(null, estimatedSatPerVb: 20m));
    }

    [Fact]
    public void ResolveMaxFeeRateRoundsFractionalEstimatesUp()
    {
        Assert.Equal(63UL, PayjoinFeeRateProvider.ResolveMaxFeeRate(null, estimatedSatPerVb: 20.4m));
    }

    [Fact]
    public void ResolveMaxFeeRateNeverDropsBelowTheMinimum()
    {
        Assert.Equal(PayjoinFeeRateProvider.MinimumMaxEffectiveFeeRateSatPerVb, PayjoinFeeRateProvider.ResolveMaxFeeRate(null, estimatedSatPerVb: 1m));
    }

    [Fact]
    public void ResolveMaxFeeRateCapsPathologicalEstimatesWithoutOverflowing()
    {
        Assert.Equal(
            (ulong)PayjoinStoreSettings.MaxFeeRateSatPerVbLimit,
            PayjoinFeeRateProvider.ResolveMaxFeeRate(null, estimatedSatPerVb: decimal.MaxValue));
    }

    [Fact]
    public void ResolveMaxFeeRateCapsPersistedOverridesAtTheSharedLimit()
    {
        Assert.Equal(
            (ulong)PayjoinStoreSettings.MaxFeeRateSatPerVbLimit,
            PayjoinFeeRateProvider.ResolveMaxFeeRate(long.MaxValue, estimatedSatPerVb: null));
    }

    [Fact]
    public void ResolveMaxFeeRateUsesTheMinimumCapWithoutAnEstimate()
    {
        Assert.Equal(PayjoinFeeRateProvider.MinimumMaxEffectiveFeeRateSatPerVb, PayjoinFeeRateProvider.ResolveMaxFeeRate(null, estimatedSatPerVb: null));
        Assert.Equal(PayjoinFeeRateProvider.MinimumMaxEffectiveFeeRateSatPerVb, PayjoinFeeRateProvider.ResolveMaxFeeRate(null, estimatedSatPerVb: 0m));
    }

    [Fact]
    public void ResolveMaxFeeRateIgnoresNonPositiveOverrides()
    {
        Assert.Equal(PayjoinFeeRateProvider.MinimumMaxEffectiveFeeRateSatPerVb, PayjoinFeeRateProvider.ResolveMaxFeeRate(0, estimatedSatPerVb: null));
        Assert.Equal(PayjoinFeeRateProvider.MinimumMaxEffectiveFeeRateSatPerVb, PayjoinFeeRateProvider.ResolveMaxFeeRate(-5, estimatedSatPerVb: null));
    }

    [Fact]
    public async Task BtcPayFixedRateIsNotAnEstimate()
    {
        // A fresh node has no estimate, so BTCPay's chain falls through to its fixed rate.
        var chain = new FallbackFeeProvider([new NoEstimate(), new StaticFeeProvider(new FeeRate(100L, 1))]);

        await Assert.ThrowsAnyAsync<Exception>(() =>
            PayjoinFeeRateProvider.EstimateWithoutFixedRateAsync(chain, TestContext.Current.CancellationToken));
        Assert.Null(PayjoinFeeRateProvider.WithoutFixedRate(new FallbackFeeProvider([new StaticFeeProvider(new FeeRate(100L, 1))])));
    }

    [Fact]
    public async Task BtcPaySourcesAreAskedInTheirOrderBeforeTheFixedRate()
    {
        var chain = new FallbackFeeProvider([
            new NoEstimate(),
            new FixedEstimate(12m),
            new StaticFeeProvider(new FeeRate(100L, 1))
        ]);

        Assert.Equal(12m, await PayjoinFeeRateProvider.EstimateWithoutFixedRateAsync(chain, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task BtcPayClampAroundTheChainIsLookedThrough()
    {
        var clamp = new Clamp(new FallbackFeeProvider([new FixedEstimate(7m), new StaticFeeProvider(new FeeRate(100L, 1))]));

        Assert.Equal(7m, await PayjoinFeeRateProvider.EstimateWithoutFixedRateAsync(clamp, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task AChainOfAnotherShapeGivesNoEstimate()
    {
        Assert.Null(await PayjoinFeeRateProvider.EstimateWithoutFixedRateAsync(
            new FixedEstimate(7m), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task WithoutAnEstimateTheCapIs25()
    {
        var nbx = new NBXplorer.NBXplorerNetworkProvider(ChainName.Regtest);
        var network = new BTCPayNetworkProvider(
            [new BTCPayNetwork { CryptoCode = "BTC", NBXplorerNetwork = nbx.GetFromCryptoCode("BTC") }], nbx, new BTCPayServer.Logging.Logs());
        var factory = new FixedFactory(new FallbackFeeProvider([new NoEstimate(), new StaticFeeProvider(new FeeRate(100L, 1))]));
        var provider = new PayjoinFeeRateProvider(factory, network, NullLogger<PayjoinFeeRateProvider>.Instance);

        Assert.Equal(
            PayjoinFeeRateProvider.MinimumMaxEffectiveFeeRateSatPerVb,
            await provider.GetMaxEffectiveFeeRateSatPerVbAsync("store-1", null, TestContext.Current.CancellationToken));
    }

    private sealed class NoEstimate : IFeeProvider
    {
        public Task<FeeRate> GetFeeRateAsync(int blockTarget = 20) =>
            Task.FromException<FeeRate>(new InvalidOperationException("Fee estimation unavailable"));
    }

    private sealed class FixedEstimate(decimal satPerVb) : IFeeProvider
    {
        public Task<FeeRate> GetFeeRateAsync(int blockTarget = 20) => Task.FromResult(new FeeRate(satPerVb));
    }

    // Stands in for BTCPay's own clamp, whose type the plugin cannot name.
    private sealed class Clamp(IFeeProvider inner) : IFeeProvider
    {
        public IFeeProvider Inner { get; } = inner;

        public Task<FeeRate> GetFeeRateAsync(int blockTarget = 20) => Inner.GetFeeRateAsync(blockTarget);
    }

    private sealed class FixedFactory(IFeeProvider feeProvider) : IFeeProviderFactory
    {
        public IFeeProvider CreateFeeProvider(BTCPayNetworkBase network) => feeProvider;
    }
}
