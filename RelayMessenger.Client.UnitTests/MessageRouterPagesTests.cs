using Google.Protobuf;
using Meshtastic.Protobufs;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using RelayMessenger.Client.Interops;
using RelayMessenger.Client.Services;
using RelayMessenger.Client.Services.Direct;
using RelayMessenger.Client.Services.Mesh;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

/// <summary>Stored packets from Relay Services (history pages) through the router: replayed, never answered; and the DMs held for a key.</summary>
public class MessageRouterPagesTests
{
    private readonly Mock<IMqttService> _mqtt = new();
    private readonly Mock<IStorageInterop> _storage = new();
    private readonly NodeService _nodes = new(NullLogger<NodeService>.Instance);
    private readonly MeshIdentityService _identity;
    private readonly ChannelService _channels;
    private readonly MessageRouterService _router;
    private readonly MeshChannel _chan = MeshChannel.FromBase64("LongFast", "AQ==");

    public MessageRouterPagesTests()
    {
        _mqtt.SetupGet(m => m.Region).Returns("US");
        _mqtt.SetupGet(m => m.IsConnected).Returns(true);
        _identity = new MeshIdentityService(_storage.Object, NullLogger<MeshIdentityService>.Instance);
        TestChannels.AlreadyAnnounced(_storage, _identity);
        _channels = TestChannels.WithLongFast(_storage.Object).OnBroadcast();
        _router = new MessageRouterService(_mqtt.Object, _nodes, _identity, _channels, NullLogger<MessageRouterService>.Instance,
            new OutboundQueue(_mqtt.Object, interval: TimeSpan.Zero)) { InboundSlice = TimeSpan.MaxValue, AskRadioDelay = () => TimeSpan.Zero };
    }

    private static MeshIdentity Other() => MeshPacketCodecTests.NewIdentity();

    private void Live(string topic, byte[] payload) => _mqtt.Raise(m => m.RawMessageReceived += null, new MeshDelivery(topic, payload, null, false));

    private void KnowKeyOf(MeshIdentity friend)
    {
        var info = MeshPacketCodec.BuildChannelPacket("US", friend, _chan, MeshPacketCodec.NodeInfoData(friend));
        Live(info.Topic, info.Payload);
    }

    private static async Task Until(Func<bool> condition)
    {
        for (var i = 0; i < 300 && !condition(); i++) await Task.Delay(10);
        Assert.True(condition());
    }

    private int Publishes() => _mqtt.Invocations.Count(i => i.Method.Name == nameof(IMqttService.PublishAsync));

    private List<DecodedMeshPacket> UserInfoRequests()
        => _mqtt.Invocations.Where(i => i.Method.Name == nameof(IMqttService.PublishAsync))
            .Select(i => MeshPacketCodec.TryDecode((byte[])i.Arguments[1], [_chan]))
            .Where(d => d?.Data is { Portnum: PortNum.NodeinfoApp, WantResponse: true }).Select(d => d!).ToList();

    [Fact]
    public async Task PagedPacket_NeverTriggersAckPositionOrNodeInfoReply()
    {
        await _router.StartAsync();
        var me = _identity.Current!;
        var friend = Other();
        KnowKeyOf(friend);
        _mqtt.Invocations.Clear();
        var at = DateTime.UtcNow.AddSeconds(-5);

        // A DM that asks for an acknowledgment.
        var dm = MeshPacketCodec.BuildPkiPacket("US", friend, me.NodeNum, me.PublicKey, MeshPacketCodec.TextData("hi"));
        var envelope = ServiceEnvelope.Parser.ParseFrom(dm.Payload);
        envelope.Packet.WantAck = true;
        envelope.Packet.HopLimit = 3;
        envelope.Packet.HopStart = 3;
        await _router.HandleReplayedAsync(dm.Topic, envelope.ToByteArray(), at);

        // A position request and a node info request, both asking for an answer.
        var position = MeshPacketCodec.BuildChannelPacket("US", friend, _chan, new Data
        {
            Portnum = PortNum.PositionApp, Payload = new Position { LatitudeI = 400000000, LongitudeI = -750000000 }.ToByteString(), WantResponse = true,
        }, me.NodeNum);
        await _router.HandleReplayedAsync(position.Topic, position.Payload, at);
        var nodeInfo = MeshPacketCodec.BuildChannelPacket("US", friend, _chan, MeshPacketCodec.NodeInfoData(friend, wantResponse: true), me.NodeNum);
        await _router.HandleReplayedAsync(nodeInfo.Topic, nodeInfo.Payload, at);

        Assert.Equal(0, Publishes());
        Assert.Equal("hi", Assert.Single(_router.Messages).Text); // but it is shown, as history
    }

    [Fact]
    public async Task APage_IsHandledThroughTheSameDedupe_AsLiveCopies()
    {
        await _router.StartAsync();
        var friend = Other();
        var text = MeshPacketCodec.BuildChannelPacket("US", friend, _chan, MeshPacketCodec.TextData("once"));
        Live(text.Topic, text.Payload);
        await _router.HandleReplayedAsync(text.Topic, text.Payload, DateTime.UtcNow.AddMinutes(-1));
        Assert.Single(_router.Messages);
    }

    [Fact]
    public async Task HandleReplayed_CompletesOnlyOnceHandled_AndNeverThrowsForGarbage()
    {
        await _router.StartAsync();
        await _router.HandleReplayedAsync("msh/US/2/e/LongFast/!1", [1, 2, 3], DateTime.UtcNow);
        await _router.HandleReplayedAsync("other/topic", [], null);
        Assert.Empty(_router.Messages);
    }

    [Fact]
    public async Task HeldDm_ShowsWaiting_AndAsksOnce()
    {
        await _router.StartAsync();
        var me = _identity.Current!;
        var friend = Other();
        _nodes.NoteHeardOn(friend.NodeNum, "LongFast", DateTime.UtcNow, null); // where to reach it
        var changes = 0;
        _router.Changed += () => changes++;
        Assert.False(_router.IsWaitingForNodeInfo(friend.NodeNum));

        for (var i = 0; i < 3; i++)
        {
            var dm = MeshPacketCodec.BuildPkiPacket("US", friend, me.NodeNum, me.PublicKey, MeshPacketCodec.TextData("m" + i));
            await _router.HandleReplayedAsync(dm.Topic, dm.Payload, DateTime.UtcNow.AddMinutes(-3 + i));
        }

        Assert.True(_router.IsWaitingForNodeInfo(friend.NodeNum));
        Assert.True(changes > 0);
        await Until(() => UserInfoRequests().Count >= 1);
        await Task.Delay(100);
        var request = Assert.Single(UserInfoRequests()); // once for the sender, however many DMs wait
        Assert.Equal(friend.NodeNum, request.Packet.To);

        KnowKeyOf(friend); // its node info arrives live: the DMs are shown
        Assert.False(_router.IsWaitingForNodeInfo(friend.NodeNum));
        Assert.Equal(3, _router.Messages.Count);
    }

    [Fact]
    public async Task HeldDm_FromANodeWeCannotReachYet_IsAskedWhenMqttConnects()
    {
        await _router.StartAsync();
        var me = _identity.Current!;
        var friend = Other();
        var dm = MeshPacketCodec.BuildPkiPacket("US", friend, me.NodeNum, me.PublicKey, MeshPacketCodec.TextData("hi"));
        await _router.HandleReplayedAsync(dm.Topic, dm.Payload, DateTime.UtcNow.AddMinutes(-3));
        Assert.Empty(UserInfoRequests()); // no channel is known for it: nothing could be sent

        _nodes.NoteHeardOn(friend.NodeNum, "LongFast", DateTime.UtcNow, null);
        _mqtt.Raise(m => m.OnConnectionStatusChanged += null, true);

        await Until(() => UserInfoRequests().Count == 1);
    }

    /// <summary>A request carries our NodeInfo: a user who sends Direct in the only channel the radio was heard on tells it nothing.</summary>
    [Fact]
    public async Task HeldDm_AsksNobody_UntilTheUserSendsOnBroadcastThere()
    {
        await _channels.SetModeAsync("LongFast", DeliveryMode.Direct);
        await _router.StartAsync();
        var me = _identity.Current!;
        var friend = Other();
        _nodes.NoteHeardOn(friend.NodeNum, "LongFast", DateTime.UtcNow, null);
        var dm = MeshPacketCodec.BuildPkiPacket("US", friend, me.NodeNum, me.PublicKey, MeshPacketCodec.TextData("hi"));

        await _router.HandleReplayedAsync(dm.Topic, dm.Payload, DateTime.UtcNow.AddMinutes(-3));
        _mqtt.Raise(m => m.OnConnectionStatusChanged += null, true);
        await Task.Delay(100);
        Assert.Equal(0, Publishes());

        await _channels.SetModeAsync("LongFast", DeliveryMode.Broadcast);
        await Until(() => UserInfoRequests().Count == 1);
    }

    /// <summary>A request goes on the air: a page load does not repeat it, a day later one more goes.</summary>
    [Fact]
    public async Task HeldDm_IsNotAskedAboutAgain_ByTheNextPageLoad()
    {
        var saved = new Dictionary<string, string>();
        var storage = new Mock<IStorageInterop>();
        storage.Setup(s => s.GetItemAsync(It.IsAny<string>())).ReturnsAsync((string k) => { lock (saved) return saved.GetValueOrDefault(k); });
        storage.Setup(s => s.SetItemAsync(It.IsAny<string>(), It.IsAny<string>())).Returns((string k, string v) => { lock (saved) saved[k] = v; return Task.CompletedTask; });
        var friend = Other();
        var now = DateTime.UtcNow;
        async Task<MessageRouterService> LoadPageAsync()
        {
            var identity = new MeshIdentityService(storage.Object, NullLogger<MeshIdentityService>.Instance);
            var nodes = new NodeService(NullLogger<NodeService>.Instance);
            var router = new MessageRouterService(_mqtt.Object, nodes, identity, TestChannels.WithLongFast(storage.Object).OnBroadcast(), NullLogger<MessageRouterService>.Instance,
                new OutboundQueue(_mqtt.Object, interval: TimeSpan.Zero), storage: storage.Object) { InboundSlice = TimeSpan.MaxValue, Clock = () => now, AskRadioDelay = () => TimeSpan.Zero };
            nodes.NoteHeardOn(friend.NodeNum, "LongFast", now, null);
            await router.StartAsync();
            return router;
        }

        var first = await LoadPageAsync();
        var me = first.Me!;
        var dm = MeshPacketCodec.BuildPkiPacket("US", friend, me.NodeNum, me.PublicKey, MeshPacketCodec.TextData("hi"));
        await first.HandleReplayedAsync(dm.Topic, dm.Payload, now.AddMinutes(-3));
        await Until(() => UserInfoRequests().Count == 1);
        await first.SaveHeldAsync();

        var second = await LoadPageAsync();
        Assert.True(second.IsWaitingForNodeInfo(friend.NodeNum));
        await Task.Delay(100);
        Assert.Single(UserInfoRequests());

        now = now.AddHours(25);
        await LoadPageAsync();
        await Until(() => UserInfoRequests().Count == 2);
    }

    [Fact]
    public async Task DeletingAConversation_DropsWhatWaitedInIt()
    {
        await _router.StartAsync();
        var me = _identity.Current!;
        var friend = Other();
        var dm = MeshPacketCodec.BuildPkiPacket("US", friend, me.NodeNum, me.PublicKey, MeshPacketCodec.TextData("hi"));
        await _router.HandleReplayedAsync(dm.Topic, dm.Payload, DateTime.UtcNow.AddMinutes(-3));

        _router.ForgetDelivery([friend.NodeNum]);
        Assert.False(_router.IsWaitingForNodeInfo(friend.NodeNum));
        KnowKeyOf(friend);

        Assert.Empty(_router.Messages);
    }

    [Fact]
    public async Task ALivePacket_IsReportedOnceHandled_MeshAndWeb_NeverAReplayedOrUntimedOne()
    {
        await _router.StartAsync();
        var friend = Other();
        var info = MeshPacketCodec.BuildChannelPacket("US", friend, _chan, MeshPacketCodec.NodeInfoData(friend));
        var reported = new List<DateTime>();
        _router.LiveHandled += d => { lock (reported) reported.Add(d.RelayTime!.Value); };
        var meshAt = new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var webAt = new DateTime(2031, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        await _router.HandleReplayedAsync(info.Topic, info.Payload, meshAt.AddDays(1)); // replayed: never reported
        var other = Other();
        var live = MeshPacketCodec.BuildChannelPacket("US", other, _chan, MeshPacketCodec.NodeInfoData(other));
        _mqtt.Raise(m => m.RawMessageReceived += null, new MeshDelivery(live.Topic, live.Payload, null, false)); // no relay time: not reported
        _mqtt.Raise(m => m.RawMessageReceived += null, new MeshDelivery(live.Topic, live.Payload, meshAt, false));
        _mqtt.Raise(m => m.WebMessageReceived += null, new WebDelivery("web/1/dm/text/aa/bb", [1], webAt));

        await Until(() => { lock (reported) return reported.Count == 2; });
        await Task.Delay(50);
        lock (reported) Assert.Equal([meshAt, webAt], reported.ToArray()); // arrival order, the live ones with a time
    }
}
