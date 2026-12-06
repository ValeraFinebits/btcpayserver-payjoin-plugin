using Microsoft.Extensions.Localization;
using NSubstitute;
using Xunit;

namespace BTCPayServer.Plugins.Payjoin.Tests;

public class UIPayjoinOverviewStatusTests
{
    private static UIPayjoinOverviewController CreateController()
    {
        var localizer = Substitute.For<IStringLocalizer>();
        localizer[Arg.Any<string>()].Returns(callInfo => new LocalizedString((string)callInfo[0], (string)callInfo[0]));
        return new UIPayjoinOverviewController(null!, null!, null!, null!, null!, null!, localizer);
    }

    [Theory]
    [InlineData(true, "standard Bitcoin payment")]
    [InlineData(false, "BTC network is not available")]
    public void DisabledStoreIsReportedAsDisabledRatherThanAsAMissingPrerequisite(
        bool networkAvailable,
        string expectedMessageWording)
    {
        using var controller = CreateController();

        var status = controller.ResolveStatus(
            payjoinV2Enabled: false,
            directoryConfigured: true,
            relayConfigured: true,
            networkAvailable: networkAvailable,
            hasConfirmedReceiverInputs: false);

        Assert.Equal("secondary", status.Severity);
        Assert.Equal("Disabled", status.Title);
        Assert.Contains("disabled", status.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(expectedMessageWording, status.Message, StringComparison.Ordinal);
        if (!networkAvailable)
        {
            Assert.DoesNotContain("standard Bitcoin payment", status.Message, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData(false, "warning")]
    [InlineData(true, "success")]
    public void StatusNamesStandardBitcoinAsTheFallback(bool hasConfirmedReceiverInputs, string expectedSeverity)
    {
        using var controller = CreateController();
        var status = controller.ResolveStatus(
            payjoinV2Enabled: true,
            directoryConfigured: true,
            relayConfigured: true,
            networkAvailable: true,
            hasConfirmedReceiverInputs: hasConfirmedReceiverInputs);

        Assert.Equal(expectedSeverity, status.Severity);
        Assert.Contains("standard Bitcoin payment", status.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false, true, true, "danger")]   // BTC network unavailable
    [InlineData(true, false, true, "danger")]   // directory URL missing
    [InlineData(true, true, false, "danger")]   // OHTTP relay URL missing
    public void SeverityFollowsTheMissingPrerequisite(bool networkAvailable, bool directoryConfigured, bool relayConfigured, string expectedSeverity)
    {
        using var controller = CreateController();
        var status = controller.ResolveStatus(
            payjoinV2Enabled: true,
            directoryConfigured: directoryConfigured,
            relayConfigured: relayConfigured,
            networkAvailable: networkAvailable,
            hasConfirmedReceiverInputs: true);

        Assert.Equal(expectedSeverity, status.Severity);
    }
}
