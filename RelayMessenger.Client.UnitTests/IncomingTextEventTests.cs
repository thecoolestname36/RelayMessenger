using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using RelayMessenger.Client.Interops;
using RelayMessenger.Client.Services;
using RelayMessenger.Client.Services.Mesh;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

/// <summary>
/// <see cref="MessageRouterService.OnIncomingText"/>: what a notification may be shown for. Live texts from others only:
/// never history, our own messages, repeats, deleted messages, or a held DM that was saved across a reload.
/// </summary>
public class IncomingTextEventTests
{
    private readonly Dictionary<string, string> _local = new();
    private readonly FakeMessageStore _store = new();
    private readonly NodeService _nodes = new(NullLogger<NodeService>.Instance);
    private readonly Mock<IStorageInterop> _storage = new();
    private readonly MeshChannel _chan = MeshChannel.FromBase64("LongFast", "AQ==");

    public IncomingTextEventTests()
    {
        _storage.Setup(s => s.GetItemAsync(It.IsAny<string>())).Returns<string>(k => Task.FromResult(_local.GetValueOrDefault(k)));
        _storage.Setup(s => s.SetItemAsync(It.IsAny<string>(), It.IsAny<string>())).Returns<string, string>((k, v) => { _local[k] = v; return Task.CompletedTask; });
        TestChannels.AlreadyParticipating(_storage);
    }

    private sealed class App
    {
        public required Mock<IMqttService> Mqtt { get; init; }
        public required MessageRouterService Router { get; init; }
        public required ConversationService Conversations { get; init; }
        public required MeshIdentity Me { get; init; }
        public List<ChatMessage> Incoming { get; } = [];

        public void Raise(MeshPublish pub, DateTime? relayTime = null, bool replayed = false)
            => Mqtt.Raise(m => m.RawMessageReceived += null, new MeshDelivery(pub.Topic, pub.Payload, relayTime!, replayed));
    }

    private async Task<App> StartAsync()
    {
        var mqtt = new Mock<IMqttService>();
        mqtt.SetupGet(m => m.Region).Returns("US");
        var archive = new MessageArchive(_store, _storage.Object, NullLogger<MessageArchive>.Instance) { WriteDelay = TimeSpan.FromMilliseconds(5) };
        var identity = new MeshIdentityService(_storage.Object, NullLogger<MeshIdentityService>.Instance);
        var channels = TestChannels.WithLongFast(_storage.Object);
        var router = new MessageRouterService(mqtt.Object, _nodes, identity, channels, NullLogger<MessageRouterService>.Instance,
            new OutboundQueue(mqtt.Object, interval: TimeSpan.Zero), archive, storage: _storage.Object) { InboundSlice = TimeSpan.MaxValue };
        var conversations = new ConversationService(router, channels, _nodes, archive);
        await router.StartAsync();
        var app = new App { Mqtt = mqtt, Router = router, Conversations = conversations, Me = identity.Current! };
        router.OnIncomingText += app.Incoming.Add;
        return app;
    }

    private MeshPublish ChannelText(MeshIdentity from, string text)
        => MeshPacketCodec.BuildChannelPacket("US", from, _chan, MeshPacketCodec.TextData(text));

    private static MeshPublish Dm(MeshIdentity from, MeshIdentity me, string text)
        => MeshPacketCodec.BuildPkiPacket("US", from, me.NodeNum, me.PublicKey, MeshPacketCodec.TextData(text));

    private void Know(MeshIdentity radio) => _nodes.UpdateUser(new MeshUser(radio.NodeNum, "Radio", "RAD", radio.PublicKey, "X", DateTime.UtcNow));

    [Fact]
    public async Task ALiveChannelText_RaisesItOnce_WithTheMessage()
    {
        var app = await StartAsync();
        var other = MeshPacketCodecTests.NewIdentity();

        app.Raise(ChannelText(other, "hello"));

        var m = Assert.Single(app.Incoming);
        Assert.Equal("hello", m.Text);
        Assert.Equal("LongFast", m.Channel);
        Assert.False(m.IsDirect);
        Assert.Equal(other.NodeNum, m.From);
    }

    [Fact]
    public async Task ALiveDirectMessage_RaisesIt()
    {
        var app = await StartAsync();
        var radio = MeshPacketCodecTests.NewIdentity();
        Know(radio);

        app.Raise(Dm(radio, app.Me, "psst"));

        var m = Assert.Single(app.Incoming);
        Assert.True(m.IsDirect);
        Assert.Equal("psst", m.Text);
    }

    [Fact]
    public async Task ReplayedHistory_NeverRaisesIt_ButStillShowsInTheThread()
    {
        var app = await StartAsync();
        var other = MeshPacketCodecTests.NewIdentity();

        app.Raise(ChannelText(other, "old"), DateTime.UtcNow.AddMinutes(-3), replayed: true);

        Assert.Empty(app.Incoming);
        Assert.Equal("old", Assert.Single(app.Router.Messages).Text);
    }

    [Fact]
    public async Task OurOwnMessages_NeverRaiseIt()
    {
        var app = await StartAsync();

        await app.Router.SendTextAsync("from me");

        Assert.Single(app.Router.Messages);
        Assert.Empty(app.Incoming);
    }

    [Fact]
    public async Task OurOwnMessageFromAnotherDevice_NeverRaisesIt()
    {
        var app = await StartAsync();
        // Another browser on the same node: it arrives as a live packet from us, and is shown as ours.
        app.Raise(MeshPacketCodec.BuildChannelPacket("US", app.Me, _chan, MeshPacketCodec.TextData("from my other device")));

        Assert.True(Assert.Single(app.Router.Messages).IsOutgoing);
        Assert.Empty(app.Incoming);
    }

    [Fact]
    public async Task ARepeat_RaisesItOnlyOnce()
    {
        var app = await StartAsync();
        var other = MeshPacketCodecTests.NewIdentity();
        var pub = ChannelText(other, "twice");

        app.Raise(pub);
        app.Raise(pub); // another gateway's copy
        app.Raise(pub, DateTime.UtcNow.AddSeconds(-1), replayed: true);

        Assert.Single(app.Incoming);
        Assert.Single(app.Router.Messages);
    }

    [Fact]
    public async Task ADeletedMessage_ComingAgain_NeverRaisesIt()
    {
        var app = await StartAsync();
        var other = MeshPacketCodecTests.NewIdentity();
        var pub = ChannelText(other, "drop");
        app.Raise(pub);
        Assert.Single(app.Incoming);

        Assert.Equal(1, app.Conversations.DeleteMessages(app.Router.Messages));
        app.Raise(pub); // a late copy from another gateway

        Assert.Single(app.Incoming);
        Assert.Empty(app.Router.Messages);
    }

    [Fact]
    public async Task AHeldDmSavedAcrossAReload_ComesBackAsHistory_AndNeverRaisesIt()
    {
        var first = await StartAsync();
        var friend = MeshPacketCodecTests.NewIdentity();
        // Its sender's key is unknown, so the DM is held (acknowledged, kept encrypted) and saved.
        first.Raise(Dm(friend, first.Me, "while you were away"));
        Assert.Empty(first.Router.Messages);
        Assert.Empty(first.Incoming);
        await first.Router.SaveHeldAsync();
        Assert.Contains("Payload", _local[MessageRouterService.HeldKey]);

        var reloaded = await StartAsync();
        Assert.Empty(reloaded.Router.Messages);
        // The key arrives later, in this same session.
        var info = MeshPacketCodec.BuildChannelPacket("US", friend, _chan, MeshPacketCodec.NodeInfoData(friend));
        reloaded.Raise(info);

        Assert.Equal("while you were away", Assert.Single(reloaded.Router.Messages).Text);
        Assert.Empty(reloaded.Incoming);
    }

    [Fact]
    public async Task ALiveHeldDm_IsRaisedWhenItsKeyArrivesInTheSameSession_CarryingItsOwnTime()
    {
        // The router only reports a live message when it lands; how old it may be is the notification service's check, on
        // the message's own relay time.
        var app = await StartAsync();
        var friend = MeshPacketCodecTests.NewIdentity();
        var sentAt = DateTime.UtcNow.AddMinutes(-20);
        app.Raise(Dm(friend, app.Me, "late"), sentAt, replayed: false);
        Assert.Empty(app.Incoming);

        app.Raise(MeshPacketCodec.BuildChannelPacket("US", friend, _chan, MeshPacketCodec.NodeInfoData(friend)));

        var m = Assert.Single(app.Incoming);
        Assert.Equal("late", m.Text);
        Assert.Equal(new DateTimeOffset(sentAt, TimeSpan.Zero).ToUnixTimeMilliseconds(), m.RelayMs);
    }
}
