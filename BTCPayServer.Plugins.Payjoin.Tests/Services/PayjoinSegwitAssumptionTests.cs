using BTCPayServer.Plugins.Payjoin.Services;
using NBitcoin;
using Xunit;

namespace BTCPayServer.Plugins.Payjoin.Tests.Services;

public class PayjoinSegwitAssumptionTests
{
    // Sender-side txid stability: legacy and nested SegWit inputs finalize through the scriptSig,
    // which the sender re-signs with the payjoin proposal, so the payjoin txid cannot be predicted.
    [Theory]
    [InlineData("p2wpkh", true)]
    [InlineData("taproot", true)]
    [InlineData("p2sh-p2wpkh", false)]
    [InlineData("p2pkh", false)]
    [InlineData("p2wpkh+p2pkh", false)]
    [InlineData("p2wpkh+taproot", true)]
    public void OriginalFactsReportWhetherEverySenderScriptSigIsEmpty(string kinds, bool expected)
    {
        ArgumentNullException.ThrowIfNull(kinds);
        var inputKinds = kinds.Split('+');
        var keys = inputKinds.Select(_ => new Key()).ToArray();
        try
        {
            var coins = inputKinds.Select((kind, index) => new Coin(
                new OutPoint(RandomUtils.GetUInt256(), (uint)index),
                new TxOut(Money.Satoshis(100_000), CreateScript(kind, keys[index])))).ToArray();
            using var destination = new Key();
            var transaction = Network.RegTest.CreateTransactionBuilder()
                .AddCoins(coins).AddKeys(keys)
                // More than all but one coin holds, so every input is spent.
                .Send(destination.PubKey.WitHash.ScriptPubKey, Money.Satoshis(coins.Length * 100_000L - 50_000))
                .SetChange(coins[0].ScriptPubKey).SendFees(Money.Satoshis(1_000))
                .BuildTransaction(true);

            var facts = PayjoinReceiverStateProcessor.ExtractTransactionFacts(transaction.ToBytes());

            Assert.Equal(expected, facts.ScriptSigsAreEmpty);
            Assert.Equal(transaction.GetHash(), facts.TransactionId);
            Assert.Equal(transaction.Inputs.Select(input => input.PrevOut), facts.InputOutpoints);
            Assert.Equivalent(coins.Select(coin => coin.Outpoint), facts.InputOutpoints, strict: true);
        }
        finally
        {
            foreach (var key in keys) key.Dispose();
        }
    }

    [Theory]
    [InlineData("p2wpkh", true)]
    [InlineData("p2wsh", false)]
    [InlineData("taproot", true)]
    [InlineData("p2pkh", false)]
    [InlineData("p2sh-p2wpkh", false)]
    public void IsSupportedReceiverCoinAcceptsConstructibleReceiverScripts(string kind, bool expected)
    {
        using var key = new Key();
        Assert.Equal(expected, PayjoinAvailabilityService.IsSupportedReceiverCoin(CreateScript(kind, key)));
    }

    private static Script CreateScript(string kind, Key key) => kind switch
    {
        "p2wpkh" => key.PubKey.WitHash.ScriptPubKey,
        "p2wsh" => key.PubKey.ScriptPubKey.WitHash.ScriptPubKey,
        "taproot" => key.PubKey.GetTaprootFullPubKey().ScriptPubKey,
        "p2pkh" => key.PubKey.Hash.ScriptPubKey,
        "p2sh-p2wpkh" => key.PubKey.WitHash.ScriptPubKey.Hash.ScriptPubKey,
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };
}
