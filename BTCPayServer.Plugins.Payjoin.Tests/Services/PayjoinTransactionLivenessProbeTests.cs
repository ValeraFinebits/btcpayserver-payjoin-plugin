using BTCPayServer.Plugins.Payjoin.Services;
using Microsoft.Extensions.Logging.Abstractions;
using NBitcoin;
using NBitcoin.RPC;
using NBXplorer;
using NBXplorer.Models;
using Xunit;

namespace BTCPayServer.Plugins.Payjoin.Tests.Services;

public class PayjoinTransactionLivenessProbeTests
{
    [Theory]
    [InlineData(true, null, null, "Live")]
    [InlineData(false, RPCErrorCode.RPC_VERIFY_ALREADY_IN_CHAIN, "Transaction already in block chain", "Live")]
    [InlineData(false, RPCErrorCode.RPC_TRANSACTION_REJECTED, "txn-already-in-mempool", "Live")]
    [InlineData(false, RPCErrorCode.RPC_TRANSACTION_ERROR, "bad-txns-inputs-missingorspent", "Dead")]
    [InlineData(false, RPCErrorCode.RPC_TRANSACTION_REJECTED, "txn-mempool-conflict", "Dead")]
    [InlineData(false, RPCErrorCode.RPC_TRANSACTION_REJECTED, "insufficient fee, rejecting replacement", "Dead")]
    [InlineData(false, RPCErrorCode.RPC_IN_WARMUP, "Loading block index", "Unknown")]
    [InlineData(false, null, null, "Unknown")]
    public void ClassifyReadsTheNodeAnswerTheWayThePlatformDoes(bool success, RPCErrorCode? code, string? message, string expected)
    {
        var result = new BroadcastResult(success) { RPCCode = code, RPCMessage = message };

        Assert.Equal(Enum.Parse<PayjoinTransactionLiveness>(expected), PayjoinTransactionLivenessProbe.Classify(result));
    }

    [Fact]
    public async Task ALiveVerdictIsRememberedUntilItExpiresOrAFreshOneIsRequired()
    {
        var harness = new Harness();

        Assert.Equal(PayjoinTransactionLiveness.Live, await harness.ProbeAsync(requireFresh: false));
        Assert.Equal(PayjoinTransactionLiveness.Live, await harness.ProbeAsync(requireFresh: false));
        Assert.Equal(1, harness.Broadcasts);

        // The transaction is replaced. A caller about to revive a retired payment must not
        // be answered from memory.
        harness.Answer = Refused();
        Assert.Equal(PayjoinTransactionLiveness.Dead, await harness.ProbeAsync(requireFresh: true));
        Assert.Equal(2, harness.Broadcasts);
    }

    [Fact]
    public async Task ALiveVerdictExpires()
    {
        var harness = new Harness();
        await harness.ProbeAsync(requireFresh: false);

        harness.Answer = Refused();
        harness.Clock.Advance(PayjoinTransactionLivenessProbe.VerdictLifetime - TimeSpan.FromSeconds(1));
        Assert.Equal(PayjoinTransactionLiveness.Live, await harness.ProbeAsync(requireFresh: false));

        harness.Clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(PayjoinTransactionLiveness.Dead, await harness.ProbeAsync(requireFresh: false));
        Assert.Equal(2, harness.Broadcasts);
    }

    [Fact]
    public async Task ADeadVerdictIsRememberedEvenWhenAFreshLiveOneIsRequired()
    {
        // A retired payment is probed on every poll tick; the node must not be handed the dead
        // transaction every few seconds.
        var harness = new Harness { Answer = Refused() };

        Assert.Equal(PayjoinTransactionLiveness.Dead, await harness.ProbeAsync(requireFresh: true));
        Assert.Equal(PayjoinTransactionLiveness.Dead, await harness.ProbeAsync(requireFresh: true));
        Assert.Equal(1, harness.Broadcasts);

        // Once it expires the node is asked again, so a transaction that became valid is revived.
        harness.Answer = new BroadcastResult(true);
        harness.Clock.Advance(PayjoinTransactionLivenessProbe.VerdictLifetime);
        Assert.Equal(PayjoinTransactionLiveness.Live, await harness.ProbeAsync(requireFresh: true));
        Assert.Equal(2, harness.Broadcasts);
    }

    [Fact]
    public async Task ANodeThatCannotBeAskedGivesNoVerdictAndNothingIsRemembered()
    {
        var harness = new Harness { Failure = new HttpRequestException("node unreachable") };

        Assert.Equal(PayjoinTransactionLiveness.Unknown, await harness.ProbeAsync(requireFresh: false));

        harness.Failure = null;
        Assert.Equal(PayjoinTransactionLiveness.Live, await harness.ProbeAsync(requireFresh: false));
        Assert.Equal(2, harness.Broadcasts);
    }

    private static BroadcastResult Refused() => new(false)
    {
        RPCCode = RPCErrorCode.RPC_TRANSACTION_ERROR,
        RPCMessage = "bad-txns-inputs-missingorspent"
    };

    private sealed class Harness
    {
        private readonly BTCPayNetwork _network;
        private readonly Transaction _transaction;
        private readonly PayjoinTransactionLivenessProbe _probe;

        public Harness()
        {
            _network = new BTCPayNetwork
            {
                CryptoCode = PayjoinConstants.BitcoinCode,
                NBXplorerNetwork = new NBXplorerNetworkProvider(ChainName.Regtest).GetFromCryptoCode(PayjoinConstants.BitcoinCode)
            };
            _transaction = Network.RegTest.CreateTransaction();
            _transaction.Outputs.Add(Money.Satoshis(1_000), Script.Empty);
            _probe = new PayjoinTransactionLivenessProbe(
                (_, _, _) =>
                {
                    Broadcasts++;
                    return Failure is null ? Task.FromResult(Answer) : Task.FromException<BroadcastResult>(Failure);
                },
                Clock,
                NullLogger<PayjoinTransactionLivenessProbe>.Instance);
        }

        public ManualClock Clock { get; } = new();

        public BroadcastResult Answer { get; set; } = new(true);

        public Exception? Failure { get; set; }

        public int Broadcasts { get; private set; }

        public Task<PayjoinTransactionLiveness> ProbeAsync(bool requireFresh) =>
            _probe.ProbeAsync(_network, _transaction, requireFresh, TestContext.Current.CancellationToken);
    }

    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset _utcNow = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public void Advance(TimeSpan elapsed) => _utcNow += elapsed;
    }
}
