using BTCPayServer.Logging;
using BTCPayServer.Plugins.Payjoin.Services;
using NBitcoin;
using NBXplorer;
using Xunit;

namespace BTCPayServer.Plugins.Payjoin.Tests.Services;

public class PayjoinReceiverOutputBuilderTests
{
    [Fact]
    public void CreateSettlementOutputsCreatesSingleSettlementOutput()
    {
        // Arrange
        var settlementScript = new byte[] { 0xAA, 0xBB };
        var settlementKeyPath = new KeyPath("1/18");

        // Act
        var result = PayjoinReceiverOutputBuilder.CreateSettlementOutputs(50_000UL, settlementScript, settlementKeyPath);

        // Assert
        Assert.Equal(settlementScript, result.SettlementScript);
        Assert.Equal(settlementKeyPath, result.SettlementKeyPath);
        Assert.Single(result.ReplacementOutputs);
        Assert.Equal<ulong>(50_000UL, result.ReplacementOutputs[0].ValueSat);
        Assert.Equal(settlementScript, result.ReplacementOutputs[0].ScriptPubkey);
    }

    [Fact]
    public void CreateSettlementOutputsSupportsPreservingReceiverScript()
    {
        var receiverScript = new byte[] { 0x01, 0x02, 0x03 };
        var receiverKeyPath = new KeyPath("0/7");

        var result = PayjoinReceiverOutputBuilder.CreateSettlementOutputs(75_000UL, receiverScript, receiverKeyPath);

        Assert.Equal(receiverScript, result.SettlementScript);
        Assert.Equal(receiverKeyPath, result.SettlementKeyPath);
        Assert.Single(result.ReplacementOutputs);
        Assert.Equal<ulong>(75_000UL, result.ReplacementOutputs[0].ValueSat);
        Assert.Equal(receiverScript, result.ReplacementOutputs[0].ScriptPubkey);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void StoreWithoutAColdWalletSettingHasNoneConfigured(string? setting)
    {
        var status = PayjoinReceiverOutputBuilder.ReadColdWalletSetting(setting, CreateNetwork(), out var derivation);

        Assert.Equal(PayjoinReceiverOutputBuilder.ColdWalletSetting.NotConfigured, status);
        Assert.Null(derivation);
    }

    [Fact]
    public void SavedColdWalletSettingIsRead()
    {
        var network = CreateNetwork();
        var accountKey = new ExtKey().Neuter().GetWif(network.NBitcoinNetwork).ToString();

        var status = PayjoinReceiverOutputBuilder.ReadColdWalletSetting(accountKey, network, out var derivation);

        Assert.Equal(PayjoinReceiverOutputBuilder.ColdWalletSetting.Readable, status);
        Assert.NotNull(derivation);
    }

    // A setting that no longer parses is still a cold wallet setting. Reading it as "none
    // configured" would send the settlement to the hot wallet without the owner knowing.
    [Fact]
    public void ColdWalletSettingThatCannotBeReadIsNotTreatedAsMissing()
    {
        var status = PayjoinReceiverOutputBuilder.ReadColdWalletSetting("not-a-derivation-scheme", CreateNetwork(), out var derivation);

        Assert.Equal(PayjoinReceiverOutputBuilder.ColdWalletSetting.Unreadable, status);
        Assert.Null(derivation);
    }

    [Fact]
    public void ColdWalletAddressBecomesTheSettlementDestination()
    {
        var coldScript = new byte[] { 0xAA, 0xBB };
        var keyPath = new KeyPath("1/4");

        var (destination, status) = PayjoinReceiverOutputBuilder.ResolveColdWalletDestination(coldScript, keyPath, [0x01, 0x02]);

        Assert.Equal(PayjoinReceiverOutputBuilder.OutputBuildStatus.Ready, status);
        Assert.NotNull(destination);
        Assert.Equal(coldScript, destination.Script);
        Assert.Equal(keyPath, destination.KeyPath);
    }

    [Fact]
    public void MissingColdWalletAddressIsRetriedInsteadOfReplaced()
    {
        var (destination, status) = PayjoinReceiverOutputBuilder.ResolveColdWalletDestination(null, null, [0x01, 0x02]);

        Assert.Equal(PayjoinReceiverOutputBuilder.OutputBuildStatus.RetryableFailure, status);
        Assert.Null(destination);
    }

    [Theory]
    [InlineData("")]
    [InlineData("0102")]
    public void ColdWalletAddressThatCannotReceiveThePaymentGivesNoDestination(string coldScriptHex)
    {
        var (destination, status) = PayjoinReceiverOutputBuilder.ResolveColdWalletDestination(
            Convert.FromHexString(coldScriptHex), new KeyPath("1/4"), [0x01, 0x02]);

        Assert.Equal(PayjoinReceiverOutputBuilder.OutputBuildStatus.InvalidDestination, status);
        Assert.Null(destination);
    }

    private static BTCPayNetwork CreateNetwork()
    {
        var nbxplorerNetworkProvider = new NBXplorerNetworkProvider(ChainName.Regtest);
        return new BTCPayNetwork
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
    }
}
