using Microsoft.Extensions.Logging;
using MQTTnet;
using MQTTnet.Formatter;
using MQTTnet.Protocol;
using RelayMessenger.Server.RelayBroker.Broker;
using RelayMessenger.Server.RelayBroker.Settings;
using RelayMessenger.Shared;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.RelayBroker.UnitTests;

/// <summary>The modules of Relay Services prove their key, read <c>msh/</c> and never publish: a publishing one would reach radios.</summary>
public class ServiceAccountTests
{
    private static readonly string Topic = TestRelay.TopicOf();

    [Theory]
    [InlineData(true)]   // the raw radio port (1883)
    [InlineData(false)]  // the /msh endpoint (a connection with a username there)
    public async Task ServiceAccount_CannotPublish(bool asDevicePort)
    {
        await using var relay = await TestRelay.StartAsync(asDevicePort);
        var watcher = await relay.RadioAsync();
        await watcher.SubscribeAsync();
        var service = await relay.ServiceAsync();

        // QoS 1: refused, never acknowledged as accepted. Not on msh/ either way, and not on a relay topic.
        foreach (var topic in new[] { Topic, TestRelay.TopicOf("Other"), "relay/req", "other/topic" })
        {
            var result = await service.Client.PublishBinaryAsync(topic, TestEnvelope.Build(7, 1), MqttQualityOfServiceLevel.AtLeastOnce);
            Assert.Equal(MqttClientPublishReasonCode.NotAuthorized, result.ReasonCode);
        }
        // QoS 0: dropped silently.
        await service.Client.PublishBinaryAsync(Topic, TestEnvelope.Build(7, 2));
        Assert.True(service.Client.IsConnected);

        // A device sends the sentinel and everything the service tried must be absent before it.
        var device = await relay.RadioAsync();
        await relay.SentinelAsync(device, watcher);
        Assert.All(watcher.Mesh(), m => Assert.Equal(TestRelay.TopicOf("Sentinel"), m.Topic));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ServiceAccount_CannotPublish_ThroughAWillMessage(bool asDevicePort)
    {
        await using var relay = await TestRelay.StartAsync(asDevicePort);
        var watcher = await relay.RadioAsync();
        await watcher.SubscribeAsync();
        var sender = await relay.RadioAsync();

        // Control: a radio's Will, sent when its connection drops without a DISCONNECT, reaches the watcher.
        Assert.Equal(0, await relay.ConnectWithWillAndDropAsync(TestRelay.DeviceUser, TestRelay.DevicePassword, Topic, TestEnvelope.Build(7, 100)));
        await watcher.WaitForMeshAsync(1);
        Assert.Contains(watcher.Mesh(), m => m.Topic == Topic);

        // A service's Will is refused like any publish of the account.
        var service = new MqttClientFactory().CreateMqttClient();
        await service.ConnectAsync(TestRelay.ServiceOptions(new MqttClientOptionsBuilder().WithTcpServer("127.0.0.1", relay.Port).WithWillTopic(Topic).WithWillPayload(TestEnvelope.Build(7, 101))));
        service.Dispose(); // the socket closes without a DISCONNECT
        for (var i = 0; i < 250 && (await relay.Server.GetClientsAsync()).Count > 2; i++) await Task.Delay(20); // the two probes stay
        await Task.Delay(300); // the broker dispatches a Will just after the connection ends
        await relay.SentinelAsync(sender, watcher);
        Assert.Single(watcher.Mesh(), m => m.Topic == Topic); // only the radio's
        Assert.Contains(relay.Log.Snapshot(), l => l.Level == LogLevel.Warning && l.Text.Contains("unauthorized publish", StringComparison.Ordinal) && l.Text.Contains("Service"));
    }

    [Fact]
    public async Task ServiceAccount_ReceivesLiveTrafficOfEveryOrigin_WithTheRelaysProperties()
    {
        await using var relay = await TestRelay.StartAsync(limits: new RateLimitOptions());
        var service = await relay.ServiceAsync();
        Assert.Null(TestRelay.Property(service.Ack, RelayProtocol.RateIntervalProperty)); // no rate limit to advertise
        Assert.NotNull(TestRelay.Property(service.Ack, RelayProperties.ServerTime));
        await service.SubscribeAsync();
        var me = TestIdentity.Create();
        var web = await relay.WebAsync(me);
        var radio = await relay.RadioAsync();

        await relay.PublishAsync(web, me.Node, 1);
        await relay.PublishAsync(radio, 9, 2);
        await service.WaitForMeshAsync(2);

        Assert.Equal(RelayProperties.SourceWebProven, service.Mesh().Single(m => m.Id() == 1).Source);
        Assert.Equal(RelayProperties.SourceRadio, service.Mesh().Single(m => m.Id() == 2).Source);
    }

    [Fact]
    public async Task ServiceAccount_IsNotRateLimited_OnTheSubscribingSide()
    {
        await using var relay = await TestRelay.StartAsync(limits: new RateLimitOptions());
        var service = await relay.ServiceAsync();
        await service.SubscribeAsync();
        var radio = await relay.RadioAsync();
        for (uint i = 1; i <= 100; i++) await radio.Client.PublishBinaryAsync(Topic, TestEnvelope.Build(7, i));
        await service.WaitForMeshAsync(100);
        Assert.True(service.Client.IsConnected);
    }

    /// <summary>A connection on the endpoint for Relay Services that shows <paramref name="publicKey"/> and proves <paramref name="privateKey"/>.</summary>
    private static Task<MqttClientConnectResultCode> RefusedAsync(TestRelay relay, byte[] privateKey, byte[] publicKey, Func<MqttClientOptionsBuilder, MqttClientOptionsBuilder>? more = null)
        => TestRelay.RefusedWith(() =>
        {
            var builder = new MqttClientOptionsBuilder().WithTcpServer("127.0.0.1", relay.Port).WithProtocolVersion(MqttProtocolVersion.V500);
            RelayAuthHandler.Apply(builder, privateKey, publicKey, "relay-x", asServices: true);
            return new MqttClientFactory().CreateMqttClient().ConnectAsync((more?.Invoke(builder) ?? builder).Build());
        });

    [Fact]
    public async Task OnlyTheHolderOfTheKey_LogsInAsRelayServices()
    {
        await using var relay = await TestRelay.StartAsync();
        var (good, other) = (TestRelay.Services, TestIdentity.Create());

        Assert.Equal(MqttClientConnectResultCode.BadUserNameOrPassword, await RefusedAsync(relay, other.PrivateKey, other.PublicKey));     // another key pair
        Assert.Equal(MqttClientConnectResultCode.BadUserNameOrPassword, await RefusedAsync(relay, other.PrivateKey, good.PublicKey));      // the public key alone proves nothing
        Assert.Equal(MqttClientConnectResultCode.BadUserNameOrPassword, await RefusedAsync(relay, good.PrivateKey, good.PublicKey, b => b.WithEnhancedAuthentication(RelayProtocol.ServiceAuthMethod, good.PublicKey[..31])));
        // A name and a password beside it are no part of this login, not even a radio's.
        Assert.Equal(MqttClientConnectResultCode.BadUserNameOrPassword, await RefusedAsync(relay, good.PrivateKey, good.PublicKey, b => b.WithCredentials(TestRelay.DeviceUser, TestRelay.DevicePassword)));

        Assert.True((await relay.ServiceAsync()).Client.IsConnected);
        // The log names the key that was shown: the one to put into the settings, when the operator knows it. Never a private one.
        Assert.Contains(relay.Log.Snapshot(), l => l.Level == LogLevel.Warning && l.Text.Contains(other.PublicKeyBase64));
        Assert.DoesNotContain(relay.Log.Snapshot(), l => l.Text.Contains(Convert.ToBase64String(good.PrivateKey)) || l.Text.Contains(Convert.ToBase64String(other.PrivateKey)));
    }

    /// <summary>
    /// Somebody between the two servers hands the relay's MQTT challenge to Relay Services as one of <c>/approval</c>, and its answer back,
    /// under the name that answer is bound to. The answer opens no session that reads.
    /// </summary>
    [Fact]
    public async Task AProofForTheApprovalQuestion_OpensNoMqttSession()
    {
        await using var relay = await TestRelay.StartAsync();
        const byte success = 0, badUserNameOrPassword = 0x86;
        using (var handedOn = await RawMqttClient.ConnectAsync(relay.Port, BroadcastCheck.LoginName, services: TestRelay.Services, proof: RelayIdentityProof.LoginTo.RelayApproval))
            Assert.Equal(badUserNameOrPassword, handedOn.ConnackReason);
        using var own = await RawMqttClient.ConnectAsync(relay.Port, BroadcastCheck.LoginName, services: TestRelay.Services); // the control: the proof for this login
        Assert.Equal(success, own.ConnackReason);
    }

    [Fact]
    public async Task TheKeyOfRelayServices_ProvenAsAWebClient_IsAWebSession()
    {
        // The proof says which login it is for, and a web client's opens no more with this key than with any other.
        await using var relay = await TestRelay.StartAsync();
        var web = await relay.WebAsync(TestRelay.Services);
        Assert.Equal("1", TestRelay.Property(web.Ack, RelayProtocol.WebDmProperty));
        Assert.Equal(ClientKind.Web, ClientKinds.Get((await relay.Server.GetSessionAsync(web.Client.Options.ClientId)).Items));
    }

    [Fact]
    public async Task WithoutRelayServices_TheirLoginIsAnUnknownMethod()
    {
        await using var relay = await TestRelay.StartAsync(hasServices: false);
        Assert.Equal(MqttClientConnectResultCode.BadAuthenticationMethod, await TestRelay.RefusedWith(() => relay.ServiceAsync()));
    }

    [Theory, InlineData(""), InlineData("  "), InlineData(null)]
    public void NoKeyInTheSettings_IsNone(string? key) => Assert.Null(new RelayServicesOptions { PublicKey = key }.ReadKey());

    [Theory, InlineData("junk"), InlineData("AAAA"), InlineData("not base64!")]
    public void SomethingElseInTheSettings_StopsTheRelay_WithoutSayingIt(string key)
    {
        var ex = Assert.Throws<InvalidOperationException>(() => new RelayServicesOptions { PublicKey = key }.ReadKey());
        Assert.Contains("RelayServices:PublicKey", ex.Message);
        Assert.DoesNotContain(key, ex.Message); // a private key may have been put there
    }

    [Fact]
    public async Task ServiceAccount_FullQueue_IsLoggedWhenAMessageIsOverwritten()
    {
        // MQTTnet's queue per client is 1000 by default and drops the oldest message silently; the relay raises it to 2000
        // (Program.cs) and logs the overwrite for service accounts. A tiny queue and a service that stops reading shows it.
        await using var relay = await TestRelay.StartAsync(maxPendingMessagesPerClient: 5);
        using var stalled = await RawMqttClient.ConnectAsync(relay.Port, "relay-stalled", readsSlowly: true, services: TestRelay.Services);
        Assert.Equal(0, stalled.ConnackReason);
        await stalled.SubscribeAsync("msh/#"); // and reads nothing after this
        var radio = await relay.RadioAsync();
        var big = new byte[MeshTopic.MaxPayloadLength]; // enough of them fill the socket buffers, so the broker's queue for it builds up
        for (var i = 0; i < 20_000 && !relay.Log.Snapshot().Any(l => l.Text.Contains("overwritten")); i++)
            await radio.Client.PublishBinaryAsync(Topic, big);
        for (var i = 0; i < 100 && !relay.Log.Snapshot().Any(l => l.Text.Contains("overwritten")); i++) await Task.Delay(20);
        Assert.Contains(relay.Log.Snapshot(), l => l.Level == LogLevel.Warning && l.Text.Contains("service account") && l.Text.Contains("overwritten"));
    }
}
