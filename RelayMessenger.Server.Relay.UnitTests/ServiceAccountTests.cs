using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MQTTnet;
using MQTTnet.Formatter;
using MQTTnet.Protocol;
using MQTTnet.Server;
using RelayMessenger.Server.Relay.Broker;
using RelayMessenger.Server.Relay.Settings;
using RelayMessenger.Shared;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Relay.UnitTests;

/// <summary>Service accounts (<c>RelayAuth:Services</c>) read <c>msh/</c> and never publish: a publishing account would reach radios.</summary>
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
        Assert.Equal(0, await relay.ConnectWithWillAndDropAsync(TestRelay.ServiceUser, TestRelay.ServicePassword, Topic, TestEnvelope.Build(7, 101)));
        for (var i = 0; i < 250 && (await relay.Server.GetClientsAsync()).Count > 2; i++) await Task.Delay(20); // the two probes stay
        await Task.Delay(300); // the broker dispatches a Will just after the connection ends
        await relay.SentinelAsync(sender, watcher);
        Assert.Single(watcher.Mesh(), m => m.Topic == Topic); // only the radio's
        Assert.Contains(relay.Log.Snapshot(), l => l.Level == LogLevel.Warning && l.Text.Contains("unauthorized publish", StringComparison.Ordinal) && l.Text.Contains("Service"));
    }

    [Fact]
    public async Task ServiceAccount_WithTheAuthMethod_IsStillAService()
    {
        // Like a radio, a username makes a service whatever else the CONNECT carries.
        await using var relay = await TestRelay.StartAsync();
        var identity = TestIdentity.Create();
        var builder = new MqttClientOptionsBuilder().WithTcpServer("127.0.0.1", relay.Port).WithProtocolVersion(MqttProtocolVersion.V500)
            .WithCredentials(TestRelay.ServiceUser, TestRelay.ServicePassword);
        RelayAuthHandler.Apply(builder, identity.PrivateKey, identity.PublicKey, "svc-with-method");
        var client = new MqttClientFactory().CreateMqttClient();
        Assert.Equal(MqttClientConnectResultCode.Success, (await client.ConnectAsync(builder.Build())).ResultCode);
        var result = await client.PublishBinaryAsync(Topic, TestEnvelope.Build(identity.Node, 1), MqttQualityOfServiceLevel.AtLeastOnce);
        Assert.Equal(MqttClientPublishReasonCode.NotAuthorized, result.ReasonCode);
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

    [Fact]
    public async Task ServiceAccount_NeedsItsOwnPassword_AndTheDeviceLoginIsNotAService()
    {
        await using var relay = await TestRelay.StartAsync();
        Assert.Equal(MqttClientConnectResultCode.BadUserNameOrPassword, await TestRelay.RefusedWith(() => relay.ServiceAsync(password: "nope")));
        Assert.Equal(MqttClientConnectResultCode.BadUserNameOrPassword, await TestRelay.RefusedWith(() => relay.ServiceAsync(password: TestRelay.DevicePassword)));
        Assert.Equal(MqttClientConnectResultCode.BadUserNameOrPassword, await TestRelay.RefusedWith(() => relay.ServiceAsync(user: "unknown")));
        Assert.Equal(MqttClientConnectResultCode.BadUserNameOrPassword, await TestRelay.RefusedWith(() => relay.RadioAsync(TestRelay.ServiceUser, "nope")));

        // The device login still publishes, so it is not mistaken for a service.
        var sub = await relay.ServiceAsync();
        await sub.SubscribeAsync();
        var radio = await relay.RadioAsync(version: MqttProtocolVersion.V500);
        Assert.True((await radio.Client.PublishBinaryAsync(Topic, TestEnvelope.Build(7, 1), MqttQualityOfServiceLevel.AtLeastOnce)).IsSuccess);
        await sub.WaitForMeshAsync(1);
    }

    [Fact]
    public async Task ServiceAccounts_SeveralWork_AndIncompleteOrDuplicateEntriesAreIgnored()
    {
        var auth = TestRelay.DefaultAuth();
        auth.Services =
        [
            new ServiceAccountOptions { Username = "history", Password = "h-pw" },
            new ServiceAccountOptions { Username = "push", Password = "p-pw" },
            new ServiceAccountOptions { Username = "history", Password = "other-pw" }, // duplicate name: ignored
            new ServiceAccountOptions { Username = "broken" },                          // no password: ignored
            new ServiceAccountOptions { Password = "no-name" },
        ];
        await using var relay = await TestRelay.StartAsync(auth: auth);
        Assert.True((await relay.ServiceAsync("history", "h-pw")).Client.IsConnected);
        Assert.True((await relay.ServiceAsync("push", "p-pw")).Client.IsConnected);
        Assert.Equal(MqttClientConnectResultCode.BadUserNameOrPassword, await TestRelay.RefusedWith(() => relay.ServiceAsync("history", "other-pw")));
        Assert.Equal(MqttClientConnectResultCode.BadUserNameOrPassword, await TestRelay.RefusedWith(() => relay.ServiceAsync("broken", "")));
        // No username at all is not a login: on the web endpoint that is a connection without our auth method.
        Assert.Equal(MqttClientConnectResultCode.BadAuthenticationMethod, await TestRelay.RefusedWith(() => relay.ServiceAsync("", "no-name")));
        Assert.Contains(relay.Log.Snapshot(), l => l.Level == LogLevel.Warning && l.Text.Contains("without both Username and Password"));
    }

    [Fact]
    public async Task ServiceAccount_WithTheDeviceLoginsUsername_RefusesToStart()
    {
        var auth = TestRelay.DefaultAuth();
        auth.Services = [new ServiceAccountOptions { Username = TestRelay.DeviceUser, Password = "something-else" }];
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => TestRelay.StartAsync(auth: auth));
        Assert.Contains("device login", ex.Message);
        Assert.Contains(TestRelay.DeviceUser, ex.Message);

        // The same name is fine while no device login is set (nothing to clash with).
        var noDevice = new RelayAuthOptions { Services = [new ServiceAccountOptions { Username = "relay", Password = "pw" }] };
        Assert.Single(noDevice.ValidateServices(NullLogger.Instance));
        // And the check logs why.
        var log = new CapturingLogger();
        Assert.Throws<InvalidOperationException>(() => auth.ValidateServices(log));
        Assert.Contains(log.Snapshot(), l => l.Level == LogLevel.Critical && l.Text.Contains("device login"));
    }

    [Fact]
    public async Task ServiceAccount_FullQueue_IsLoggedWhenAMessageIsOverwritten()
    {
        // MQTTnet's queue per client is 1000 by default and drops the oldest message silently; the relay raises it to 2000
        // (Program.cs) and logs the overwrite for service accounts. A tiny queue and a service that stops reading shows it.
        await using var relay = await TestRelay.StartAsync(maxPendingMessagesPerClient: 5);
        using var stalled = await relay.ConnectNonReadingSubscriberAsync(TestRelay.ServiceUser, TestRelay.ServicePassword);
        var radio = await relay.RadioAsync();
        var big = new byte[64 * 1024]; // enough to fill the socket buffers, so the broker's queue for it builds up
        for (var i = 0; i < 2000 && !relay.Log.Snapshot().Any(l => l.Text.Contains("overwritten")); i++)
            await radio.Client.PublishBinaryAsync(Topic, big);
        for (var i = 0; i < 100 && !relay.Log.Snapshot().Any(l => l.Text.Contains("overwritten")); i++) await Task.Delay(20);
        Assert.Contains(relay.Log.Snapshot(), l => l.Level == LogLevel.Warning && l.Text.Contains("service account") && l.Text.Contains("overwritten"));
    }
}
