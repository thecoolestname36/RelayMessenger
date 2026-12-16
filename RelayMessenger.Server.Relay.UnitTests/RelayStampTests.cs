using System.Text;
using MQTTnet;
using MQTTnet.Formatter;
using MQTTnet.Protocol;
using RelayMessenger.Shared;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Relay.UnitTests;

/// <summary>What every subscriber can trust: the relay strips what clients send as <c>relay-*</c> and sets its own.</summary>
public class RelayStampTests
{
    private static readonly string Topic = TestRelay.TopicOf();

    [Fact]
    public async Task RelaySrc_ProvenOnlyWhenFromMatches()
    {
        await using var relay = await TestRelay.StartAsync();
        var sub = await relay.ServiceAsync();
        await sub.SubscribeAsync();

        var me = TestIdentity.Create();
        var other = TestIdentity.Create();
        var web = await relay.WebAsync(me);
        var impostor = await relay.WebAsync(other.Impersonating(me)); // claims my key, cannot answer the challenge
        var radio = await relay.RadioAsync();

        await relay.PublishAsync(web, me.Node, 1);              // proven, and from is its own node
        await relay.PublishAsync(web, other.Node, 2);           // proven, but the packet claims another node
        await relay.PublishAsync(impostor, me.Node, 3);         // from matches the claimed key, which was never proven
        await relay.PublishAsync(impostor, other.Node, 4);
        await relay.PublishAsync(radio, me.Node, 5);            // a radio proves nothing about from, even this one
        await sub.WaitForMeshAsync(5);

        var proven = sub.Mesh().Single(m => m.Id() == 1);
        Assert.Equal(RelayProperties.SourceWebProven, proven.Source);
        Assert.Equal(me.PublicKeyBase64, proven.Key);
        foreach (var id in new uint[] { 2, 3, 4 })
        {
            var m = sub.Mesh().Single(m => m.Id() == id);
            Assert.Equal(RelayProperties.SourceWeb, m.Source);
            Assert.Null(m.Key);
        }
        var fromRadio = sub.Mesh().Single(m => m.Id() == 5);
        Assert.Equal(RelayProperties.SourceRadio, fromRadio.Source);
        Assert.Null(fromRadio.Key);
        // every packet carries the relay time
        Assert.All(sub.Mesh(), m => Assert.NotNull(m.RelayTime));
    }

    [Fact]
    public async Task RelaySrc_DirectMessage_IsProvenWhenFromMatches()
    {
        await using var relay = await TestRelay.StartAsync();
        var sub = await relay.ServiceAsync();
        await sub.SubscribeAsync();
        var me = TestIdentity.Create();
        var web = await relay.WebAsync(me);

        // A PKI direct message: topic channel "PKI", channel id "PKI", to = the other node.
        await web.Client.PublishBinaryAsync(TestRelay.TopicOf("PKI"), TestEnvelope.Build(me.Node, 1, "PKI", 0, to: 0x01020304), MqttQualityOfServiceLevel.AtLeastOnce);
        await sub.WaitForMeshAsync(1);
        Assert.Equal(RelayProperties.SourceWebProven, sub.Mesh()[0].Source);
        Assert.Equal(me.PublicKeyBase64, sub.Mesh()[0].Key);
    }

    [Theory]
    [InlineData(false)] // a web client
    [InlineData(true)]  // a radio
    public async Task ClientCannotForgeRelayProperties(bool fromRadio)
    {
        await using var relay = await TestRelay.StartAsync();
        var sub = await relay.ServiceAsync();
        await sub.SubscribeAsync();
        var liar = TestIdentity.Create();
        var victim = TestIdentity.Create();
        var forged = new (string, string)[]
        {
            (RelayProperties.Source, RelayProperties.SourceWebProven),
            (RelayProperties.Key, victim.PublicKeyBase64),
            (RelayProperties.Time, "1"),
            (RelayProperties.Time, "2"),
            ("relay-access", "admin"),
            ("relay-replay", "1"),
            ("relay-epoch-ms", "0"),
            ("relay-hole", "s:h"),
            ("RELAY-SRC", "radio"),
            ("relay-", "x"),
            ("x-keep", "kept"),
        };

        var from = fromRadio ? null : await relay.WebAsync(liar);
        var message = new MqttApplicationMessageBuilder().WithTopic(Topic).WithPayload(TestEnvelope.Build(victim.Node, 1)).WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce);
        foreach (var (name, value) in forged) message.WithUserProperty(name, (ReadOnlyMemory<byte>)Encoding.UTF8.GetBytes(value));
        // A non-envelope topic: the forged properties go too, and nothing is added.
        var json = new MqttApplicationMessageBuilder().WithTopic("msh/US/2/json/LongFast/!gate").WithPayload("{}"u8.ToArray()).WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce);
        foreach (var (name, value) in forged) json.WithUserProperty(name, (ReadOnlyMemory<byte>)Encoding.UTF8.GetBytes(value));
        var client = fromRadio ? (await relay.RadioAsync(version: MqttProtocolVersion.V500)).Client : from!.Client;
        await client.PublishAsync(message.Build());
        await client.PublishAsync(json.Build());
        await sub.WaitForMeshAsync(2);

        var env = sub.Mesh().Single(m => m.Topic == Topic);
        Assert.Equal(fromRadio ? RelayProperties.SourceRadio : RelayProperties.SourceWeb, env.Source); // the liar is not proven for the victim's node
        Assert.Single(env.All(RelayProperties.Source));
        Assert.Null(env.Key);
        Assert.Single(env.All(RelayProperties.Time));
        Assert.NotEqual("1", env.RelayTime);
        Assert.NotEqual("2", env.RelayTime);
        Assert.Equal(["kept"], env.All("x-keep"));
        Assert.DoesNotContain(env.Props, p => p.Name is "relay-access" or "relay-replay" or "relay-epoch-ms" or "relay-hole" or "RELAY-SRC" or "relay-");

        var plain = sub.Mesh().Single(m => m.Topic.Contains("/json/"));
        Assert.Equal(["kept"], plain.Props.Select(p => p.Value).ToArray()); // only the client's own property survives
    }

    [Fact]
    public async Task RelayTime_IsStrictlyIncreasing_ForEveryPublish_EvenWithAFrozenClock()
    {
        await using var relay = await TestRelay.StartAsync();
        var sub = await relay.ServiceAsync();
        await sub.SubscribeAsync();
        var radio = await relay.RadioAsync();
        for (uint i = 1; i <= 30; i++) await radio.Client.PublishBinaryAsync(Topic, TestEnvelope.Build(7, i)); // the clock never moves
        await sub.WaitForMeshAsync(30);

        var times = sub.Mesh().Select(m => long.Parse(m.RelayTime!)).ToArray();
        Assert.Equal(times.OrderBy(t => t).ToArray(), times);
        Assert.Equal(30, times.Distinct().Count());
        // The CONNACK's server time and the stamps are one clock: a stamp is never older than the time a session was told.
        Assert.True(times[0] > long.Parse(TestRelay.Property(sub.Ack, RelayProperties.ServerTime)!));
    }

    [Fact]
    public async Task NonEnvelopeTopics_AreNotStamped()
    {
        await using var relay = await TestRelay.StartAsync();
        var sub = await relay.ServiceAsync();
        await sub.SubscribeAsync();
        var radio = await relay.RadioAsync(version: MqttProtocolVersion.V500);
        await radio.Client.PublishBinaryAsync("msh/US/2/stat/!abcd", [1, 2, 3], MqttQualityOfServiceLevel.AtLeastOnce);
        await sub.WaitForMeshAsync(1);
        Assert.Empty(sub.Mesh()[0].Props);
    }
}

internal static class ReceivedEnvelopeExtensions
{
    public static uint From(this Received m) { MeshEnvelope.TryRead(m.Topic, m.Payload, out _, out var from, out _); return from; }
    public static uint Id(this Received m) { MeshEnvelope.TryRead(m.Topic, m.Payload, out _, out _, out var id); return id; }
}
