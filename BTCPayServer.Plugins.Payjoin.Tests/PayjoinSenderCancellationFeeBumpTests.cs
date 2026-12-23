using System.Net;
using BTCPayServer.Logging;
using BTCPayServer.Plugins.Payjoin.Data;
using BTCPayServer.Plugins.Payjoin.Services;
using NBitcoin;
using NBXplorer;
using Newtonsoft.Json.Linq;
using Xunit;

namespace BTCPayServer.Plugins.Payjoin.Tests;

public class PayjoinSenderCancellationFeeBumpTests
{
    private sealed class Chain : HttpMessageHandler
    {
        public Dictionary<string, string> Known { get; } = [];
        public int Broadcasts { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string? body;
            if (request.Method == HttpMethod.Post)
            {
                Broadcasts++;
                body = """{"success":false,"rpcCode":-26,"rpcCodeMessage":"Transaction was rejected by network rules","rpcMessage":"insufficient fee, rejecting replacement"}""";
            }
            else
            {
                body = Known.GetValueOrDefault(request.RequestUri!.AbsolutePath.Split('/')[^1]);
            }
            return Task.FromResult(new HttpResponseMessage(body is null ? HttpStatusCode.NotFound : HttpStatusCode.OK)
            { Content = new StringContent(body ?? "", System.Text.Encoding.UTF8, "application/json") });
        }
        public void Add(Transaction tx, int confirmations, uint256? replacedBy) => Known[tx.GetHash().ToString()] = new JObject
        {
            ["confirmations"] = confirmations,
            ["transactionId"] = tx.GetHash().ToString(),
            ["transactionHash"] = tx.GetHash().ToString(),
            ["transaction"] = tx.ToHex(),
            ["timestamp"] = 1_700_000_000,
            ["replacedBy"] = replacedBy?.ToString()
        }.ToString();
    }

    private static async Task<(PayjoinSenderSessionState Session, int Broadcasts, int Held, uint256 Cancellation, uint256 Bump)> RunAsync(bool bumped, int confirmations, bool elsewhere = false)
    {
        using var database = new RelationalPluginTestContext();
        var store = database.CreateSenderStore();
        var id = PayjoinSenderSafetyTests.CreateSession(store, "bump").SenderSessionId;
        Assert.True(store.TryMarkPaymentExposed(id));
        Assert.True(store.TryAwaitOperator(id, "the payjoin ended"));
        Assert.True(store.TryGetSession(id, out var waiting));
        var original = Transaction.Parse(waiting!.OriginalTransactionHex!, Network.TestNet);
        using var key = new Key();
        var cancellation = PayjoinSenderSessionProcessor.BuildCancellation(Network.TestNet, original, key.PubKey.WitHash.ScriptPubKey);
        var bump = cancellation.Clone();
        bump.Outputs[0].Value -= Money.Satoshis(1000);
        using var other = new Key();
        if (elsewhere) bump.Outputs[0].ScriptPubKey = other.PubKey.WitHash.ScriptPubKey;
        Assert.True(store.BeginCancellation(id, cancellation.ToHex(), null));

        using var chain = new Chain();
        var winner = bumped ? bump : cancellation;
        chain.Add(original, 0, winner.GetHash());
        if (bumped) chain.Add(cancellation, 0, bump.GetHash());
        chain.Add(winner, confirmations, null);
        using var http = new HttpClient(chain);
        var nbx = new NBXplorerNetworkProvider(ChainName.Testnet);
        var networks = new BTCPayNetworkProvider([new BTCPayNetwork { CryptoCode = "BTC", NBXplorerNetwork = nbx.GetFromCryptoCode("BTC") }], nbx, new Logs());
        var client = nbx.GetFromCryptoCode("BTC").CreateExplorerClient(new Uri("http://explorer/"));
        client.SetClient(http);
        client.SetNoAuth();
        var processor = PayjoinSenderSafetyTests.CreateProcessor(store,
            explorer: new Services.PayjoinOriginalTransactionValidatorTests.FixtureProvider(networks, client));
        for (var tick = 0; tick < 3; tick++)
        {
            Assert.True(store.TryGetSession(id, out var current));
            await processor.ProcessSessionGuardedAsync(current!, TestContext.Current.CancellationToken).ConfigureAwait(true);
        }
        Assert.True(store.TryGetSession(id, out var after));
        return (after!, chain.Broadcasts, store.GetOutpointsHeldByLiveSessions("store").Count, cancellation.GetHash(), bump.GetHash());
    }

    [Fact]
    public async Task ConfirmedCancellationCompletes()
    {
        var r = await RunAsync(bumped: false, confirmations: 1).ConfigureAwait(true);
        Assert.Equal(PayjoinSenderSessionStatus.Cancelled, r.Session.Status);
        Assert.Equal(r.Cancellation.ToString(), r.Session.BroadcastTransactionId);
        Assert.Equal(0, r.Held);
    }

    [Fact]
    public async Task ConfirmedFeeBumpOfTheCancellationCompletes()
    {
        var r = await RunAsync(bumped: true, confirmations: 1).ConfigureAwait(true);
        Assert.Equal(PayjoinSenderSessionStatus.Cancelled, r.Session.Status);
        Assert.Equal(r.Bump.ToString(), r.Session.BroadcastTransactionId);
        Assert.Equal(0, r.Broadcasts);
        Assert.Equal(0, r.Held);
    }

    [Fact]
    public async Task UnconfirmedFeeBumpKeepsTheCoinsWithoutRebroadcasting()
    {
        var r = await RunAsync(bumped: true, confirmations: 0).ConfigureAwait(true);
        Assert.True(r.Session.Cancelling);
        Assert.Null(r.Session.FailureMessage);
        Assert.Equal(0, r.Broadcasts);
        Assert.Equal(1, r.Held);
    }

    [Fact]
    public async Task ConfirmedReplacementThatPaysElsewhereIsNotRecordedAsCancelled()
    {
        var r = await RunAsync(bumped: true, confirmations: 1, elsewhere: true).ConfigureAwait(true);
        Assert.Equal(PayjoinSenderSessionStatus.Failed, r.Session.Status);
        Assert.Contains(r.Bump.ToString(), r.Session.FailureMessage, StringComparison.Ordinal);
        Assert.Equal(0, r.Held);
    }
}
