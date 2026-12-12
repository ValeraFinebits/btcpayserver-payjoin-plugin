using BTCPayServer.Plugins.Payjoin.IntegrationTests.TestUtils;
using BTCPayServer.Plugins.Payjoin.Services;
using BTCPayServer.Tests;
using Xunit;

namespace BTCPayServer.Plugins.Payjoin.IntegrationTests;

[Collection(nameof(NonParallelizableCollectionDefinition))]
public class PayjoinFeeRateProviderIntegrationTests(ITestOutputHelper helper) : UnitTestBase(helper)
{
    [Fact]
    [Trait("Integration", "Integration")]
    public async Task MaxFeeRateUsesBtcPayEstimatesButNotItsFixedRate()
    {
        using var cts = new CancellationTokenSource(PayjoinIntegrationTestSupport.TestTimeout);
        using var tester = CreateServerTester(newDb: true);
        var context = await PayjoinAccountTestHelper
            .CreateInitializedTestContextAsync(tester, cancellationToken: cts.Token)
            .ConfigureAwait(true);

        // BTCPay's own fee chain still has the shape the plugin looks through.
        var network = tester.NetworkProvider.GetNetwork<BTCPayNetwork>(PayjoinConstants.BitcoinCode);
        var feeProvider = tester.PayTester.GetService<BTCPayServer.Services.IFeeProviderFactory>().CreateFeeProvider(network!);
        Assert.NotNull(PayjoinFeeRateProvider.WithoutFixedRate(feeProvider));

        var maxFeeRate = await tester.PayTester.GetService<IPayjoinFeeRateProvider>()
            .GetMaxEffectiveFeeRateSatPerVbAsync(context.Merchant.StoreId, storeOverrideSatPerVb: null, cts.Token)
            .ConfigureAwait(true);
        var nodeEstimate = await tester.ExplorerNode.TryEstimateSmartFeeAsync(1, cancellationToken: cts.Token).ConfigureAwait(true);
        var nodeEstimateSatPerVb = nodeEstimate?.FeeRate?.SatoshiPerByte;
        TestLogs.LogInformation($"Node estimate={nodeEstimateSatPerVb?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "none"} sat/vB, cap={maxFeeRate} sat/vB");

        Assert.Equal(PayjoinFeeRateProvider.ResolveMaxFeeRate(null, nodeEstimateSatPerVb), maxFeeRate);
        if (nodeEstimateSatPerVb is null)
        {
            Assert.Equal(PayjoinFeeRateProvider.MinimumMaxEffectiveFeeRateSatPerVb, maxFeeRate);
        }
    }
}
