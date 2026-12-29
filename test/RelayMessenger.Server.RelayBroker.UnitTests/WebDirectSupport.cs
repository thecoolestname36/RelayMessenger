using MQTTnet;
using MQTTnet.Formatter;
using MQTTnet.Packets;
using MQTTnet.Protocol;
using Org.BouncyCastle.Crypto.Parameters;
using RelayMessenger.Client.Services.Mesh;
using RelayMessenger.Shared;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.RelayBroker.UnitTests;

/// <summary>Helpers for the <c>web/</c> tests: sessions with their filters, topics, payloads, Direct channels and the two keys with one node number.</summary>
internal static class WebDirect
{
    // Two real X25519 keys whose public keys have the same node number (CRC-32), found by generating keys once. Made up for
    // these tests; nothing else uses them.
    public static readonly TestIdentity SameNodeOne = FromPrivate("780a41c347baaec0561cd66f317f20e2a7c66d5b5bf19dc8b853048594e91575");
    public static readonly TestIdentity SameNodeTwo = FromPrivate("98879972d26e005c16d28548f9452bd25bdb57f60e3a3969c4c78969620c6570");

    private static TestIdentity FromPrivate(string hex)
    {
        var priv = Convert.FromHexString(hex);
        return new TestIdentity(priv, new X25519PrivateKeyParameters(priv, 0).GeneratePublicKey().GetEncoded());
    }

    public static string Hex(TestIdentity who) => Convert.ToHexStringLower(who.PublicKey);

    public static WebTopic Topic(string kind, TestIdentity to, TestIdentity from) => WebTopic.ForMessage(kind, to.PublicKey, from.PublicKey);

    private static int _counter;

    /// <summary>Bytes the relay never reads; each call gives new ones, so a publish is never taken for a repeat.</summary>
    public static byte[] Payload(int length = 40)
    {
        var bytes = new byte[length];
        BitConverter.GetBytes(Interlocked.Increment(ref _counter)).CopyTo(bytes, 0);
        return bytes;
    }

    /// <summary>A proven web session subscribed to the two filters of its own key, as the app does after <c>web-dm</c> = 1.</summary>
    public static async Task<Probe> SessionAsync(this TestRelay relay, TestIdentity who, MqttQualityOfServiceLevel qos = MqttQualityOfServiceLevel.AtMostOnce)
    {
        var probe = await relay.WebAsync(who);
        await probe.SubscribeAsync(WebTopic.ToMeFilter(who.PublicKey), qos);
        await probe.SubscribeAsync(WebTopic.FromMeFilter(who.PublicKey), qos);
        await probe.SubscribeAsync("msh/#"); // so a sentinel (TestRelay.SentinelAsync) shows that nothing else is on its way
        return probe;
    }

    public static Task<MqttClientPublishResult> SendAsync(this Probe from, WebTopic topic, byte[]? payload = null, MqttQualityOfServiceLevel qos = MqttQualityOfServiceLevel.AtLeastOnce)
        => from.Client.PublishBinaryAsync(topic.Topic, payload ?? Payload(), qos);

    public static Received[] WebMessages(this Probe probe) => probe.Snapshot().Where(r => r.Topic.StartsWith("web/", StringComparison.Ordinal)).ToArray();

    public static async Task WaitForWebAsync(this Probe probe, int count)
    {
        for (var i = 0; i < 250 && probe.WebMessages().Length < count; i++) await Task.Delay(20);
        Assert.True(probe.WebMessages().Length >= count, $"expected {count} web messages, got {probe.WebMessages().Length}");
    }

    /// <summary>Waits until the relay has cut the connection.</summary>
    public static async Task AssertClosedAsync(this Probe probe)
    {
        for (var i = 0; i < 250 && probe.Client.IsConnected; i++) await Task.Delay(20);
        Assert.False(probe.Client.IsConnected);
    }

    // ---- Direct channels ----

    /// <summary>The keys every member's app makes from the channel's name and PSK.</summary>
    public static DirectChannelKey Channel(string name) => DirectChannelKeys.Derive(name, Enumerable.Range(0, 16).Select(i => (byte)i).ToArray());

    public static WebTopic Topic(string kind, DirectChannelKey channel, TestIdentity from) => WebTopic.ForChannel(kind, channel.ChannelId, from.PublicKey);

    /// <summary>The <c>member-proof</c> of this member of the channel.</summary>
    public static string Proof(DirectChannelKey channel, TestIdentity member) => DirectChannel.MemberProof(channel.ChannelId, DirectChannelKeys.SignMember(channel, member.PublicKey));

    /// <summary>One SUBSCRIBE to the channels, as the app sends it: a filter and a certificate for each, and "not my own" (<c>NoLocal</c>).</summary>
    public static Task<MqttClientSubscribeResult> JoinAsync(this Probe member, params DirectChannelKey[] channels)
        => member.SubscribeAsync(channels.Select(c => WebTopic.ChannelFilter(c.ChannelId)), channels.Select(c => Proof(c, member.Identity!)));

    /// <summary>One SUBSCRIBE to these filters with these <c>member-proof</c>s.</summary>
    public static Task<MqttClientSubscribeResult> SubscribeAsync(this Probe probe, IEnumerable<string> filters, IEnumerable<string> proofs)
        => probe.Client.SubscribeAsync(new MqttClientSubscribeOptions
        {
            TopicFilters = [.. filters.Select(f => new MqttTopicFilterBuilder().WithTopic(f).WithAtLeastOnceQoS().WithNoLocal().Build())],
            UserProperties = [.. proofs.Select(p => new MqttUserProperty(RelayProtocol.MemberProofProperty, (ReadOnlyMemory<byte>)System.Text.Encoding.UTF8.GetBytes(p)))],
        });

    /// <summary>Subscribes and reports whether the relay closed the connection for it. A SUBACK that comes first never says "granted".</summary>
    public static async Task<bool> SubscribeClosesAsync(this Probe probe, string filter, params string[] proofs)
    {
        MqttClientSubscribeResult? result = null;
        try { result = proofs.Length == 0 ? await probe.Client.SubscribeAsync(filter) : await probe.SubscribeAsync([filter], proofs); }
        catch (Exception) { /* the connection closed first */ }
        if (result is not null) Assert.False(result.Items.Single().ResultCode <= MqttClientSubscribeResultCode.GrantedQoS2);
        for (var i = 0; i < 100 && probe.Client.IsConnected; i++) await Task.Delay(20);
        return !probe.Client.IsConnected;
    }

    /// <summary>The CONNECT of a proven web session that carries a Will message.</summary>
    public static MqttClientOptions WithWill(int port, TestIdentity who, string willTopic, byte[] willPayload)
    {
        var clientId = "web-" + Guid.NewGuid().ToString("N");
        var builder = new MqttClientOptionsBuilder().WithTcpServer("127.0.0.1", port).WithProtocolVersion(MqttProtocolVersion.V500).WithCleanSession(true)
            .WithWillTopic(willTopic).WithWillPayload(willPayload);
        RelayAuthHandler.Apply(builder, who.PrivateKey, who.PublicKey, clientId);
        return builder.Build();
    }
}
