using Google.Protobuf;
using Meshtastic.Protobufs;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using RelayMessenger.Client.Interops;
using RelayMessenger.Client.Services;
using RelayMessenger.Client.Services.Mesh;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

public class MessageRouterServiceTests
{
    private readonly Mock<IMqttService> _mqtt = new();
    private readonly Mock<IStorageInterop> _storage = new();
    private readonly NodeService _nodes = new(NullLogger<NodeService>.Instance);
    private readonly MeshIdentityService _identity;
    private readonly ChannelService _channels;
    private readonly MessageRouterService _router;
    private readonly MeshChannel _chan = MeshChannel.FromBase64("LongFast", "AQ==");

    public MessageRouterServiceTests()
    {
        _mqtt.SetupGet(m => m.Region).Returns("US");
        TestChannels.AlreadyParticipating(_storage); // tests of the silent start reset this
        _identity = new MeshIdentityService(_storage.Object, NullLogger<MeshIdentityService>.Instance);
        _channels = TestChannels.WithLongFast(_storage.Object);
        _router = new MessageRouterService(_mqtt.Object, _nodes, _identity, _channels, NullLogger<MessageRouterService>.Instance, new OutboundQueue(_mqtt.Object, interval: TimeSpan.Zero));
        _router.InboundSlice = TimeSpan.MaxValue; // handle each raised packet synchronously
    }

    private async Task<MeshIdentity> StartAsync()
    {
        await _router.StartAsync();
        return _identity.Current!;
    }

    // Handlers run synchronously with mocked dependencies, so no waiting is needed.
    private void Raise(string topic, byte[] payload) => _mqtt.Raise(m => m.RawMessageReceived += null, new object[] { topic, payload, null!, false }); // no relay time, live

    private static MeshIdentity Other() => MeshPacketCodecTests.NewIdentity();

    private void NotYetParticipating() => _storage.Setup(s => s.GetItemAsync("mesh_participating")).ReturnsAsync((string?)null);

    private int Published(string topicPart = "/LongFast/")
        => _mqtt.Invocations.Count(i => i.Method.Name == nameof(IMqttService.PublishAsync) && ((string)i.Arguments[0]).Contains(topicPart));

    private static bool IsNodeInfo(MeshChannel chan, Moq.IInvocation i)
        => MeshPacketCodec.TryDecode((byte[])i.Arguments[1], [chan])?.Data?.Portnum == PortNum.NodeinfoApp;

    [Fact]
    public async Task StartAsync_BeforeTheUserHasSentAnything_StaysSilent()
    {
        NotYetParticipating();
        await StartAsync();
        Assert.True(_router.IsStarted);
        Assert.Equal(0, Published());
        _mqtt.Raise(m => m.OnConnectionStatusChanged += null, true); // a reconnect stays silent too
        Assert.Equal(0, Published());
    }

    [Fact]
    public async Task FirstText_AnnouncesNodeInfoFirst_ThenOnlyTheTexts()
    {
        NotYetParticipating();
        await StartAsync();
        await _router.SendTextAsync("hello");
        await _router.SendTextAsync("again");
        var sent = _mqtt.Invocations.Where(i => i.Method.Name == nameof(IMqttService.PublishAsync)).ToList();
        Assert.Equal(3, sent.Count);
        Assert.True(IsNodeInfo(_chan, sent[0]));
        Assert.False(IsNodeInfo(_chan, sent[1]));
        Assert.False(IsNodeInfo(_chan, sent[2]));
        _storage.Verify(s => s.SetItemAsync("mesh_participating", "1"), Times.Once);
    }

    [Fact]
    public async Task NotAnnounced_IsKnownFromTheSavedFlag_AndClearsWithTheFirstSend()
    {
        NotYetParticipating();
        var changes = 0;
        _identity.OnParticipatingChanged += () => changes++;
        Assert.False(_identity.NotAnnounced); // unknown until read: no flash of a warning
        await _identity.IsParticipatingAsync();
        Assert.True(_identity.NotAnnounced);
        await StartAsync();
        await _router.SendTextAsync("hi");
        Assert.False(_identity.NotAnnounced);
        Assert.Equal(2, changes);
    }

    [Fact]
    public async Task MarkParticipating_CalledTogether_IsFirstForOnlyOneCaller()
    {
        var read = new TaskCompletionSource<string?>();
        _storage.Setup(s => s.GetItemAsync("mesh_participating")).Returns(read.Task);
        var first = _identity.MarkParticipatingAsync();
        var second = _identity.MarkParticipatingAsync();
        read.SetResult(null); // both started while the saved flag was still being read
        var results = await Task.WhenAll(first, second);
        Assert.Equal(1, results.Count(r => r));
        _storage.Verify(s => s.SetItemAsync("mesh_participating", "1"), Times.Once);
    }

    [Fact]
    public async Task AFailedReadOfTheFlag_IsNotCached_AndShowsNoWarning()
    {
        _storage.Setup(s => s.GetItemAsync("mesh_participating")).ThrowsAsync(new InvalidOperationException("storage"));
        Assert.False(await _identity.IsParticipatingAsync());
        Assert.False(_identity.NotAnnounced); // unknown, not "not announced"
        TestChannels.AlreadyParticipating(_storage);
        Assert.True(await _identity.IsParticipatingAsync()); // read again, not the cached failure
    }

    [Fact]
    public async Task FirstPosition_AnnouncesNodeInfoFirst()
    {
        NotYetParticipating();
        await StartAsync();
        Assert.True(await _router.SendPositionAsync(47.6, -122.3));
        var sent = _mqtt.Invocations.Where(i => i.Method.Name == nameof(IMqttService.PublishAsync)).ToList();
        Assert.Equal(2, sent.Count);
        Assert.True(IsNodeInfo(_chan, sent[0]));
    }

    [Fact]
    public async Task APositionWithNoChannelToShareOn_DoesNotAnnounce()
    {
        NotYetParticipating();
        await StartAsync();
        await _channels.SetPositionAsync(null);
        Assert.False(await _router.SendPositionAsync(47.6, -122.3));
        Assert.Equal(0, Published());
    }

    [Fact]
    public async Task NodeInfoRequest_FromAnotherNode_IsNotAnswered_BeforeParticipating()
    {
        NotYetParticipating();
        await StartAsync();
        var other = Other();
        var req = MeshPacketCodec.BuildChannelPacket("US", other, _chan, MeshPacketCodec.NodeInfoData(other, wantResponse: true));
        Raise($"msh/US/2/e/LongFast/{other.UserId}", req.Payload);
        Assert.Equal(0, Published());
    }

    [Fact]
    public async Task StartAsync_ConnectsSubscribesAndAnnounces()
    {
        await StartAsync();
        _mqtt.Verify(m => m.ConnectAsync(It.IsAny<CancellationToken>()), Times.Once);
        _mqtt.Verify(m => m.SubscribeAsync("msh/US/2/e/#"), Times.Once);
        _mqtt.Verify(m => m.PublishAsync(It.Is<string>(t => t.StartsWith("msh/US/2/e/LongFast/")), It.IsAny<byte[]>(), It.IsAny<CancellationToken>()), Times.Once);
        await _router.StartAsync();
        _mqtt.Verify(m => m.ConnectAsync(It.IsAny<CancellationToken>()), Times.Once);
        Assert.True(_router.IsStarted);
    }

    [Fact]
    public async Task OnPacketDecoded_SaysWhetherThePacketIsFetchedHistory()
    {
        await StartAsync();
        var seen = new List<bool>();
        _router.OnPacketDecoded += (_, _, replayed) => seen.Add(replayed);
        var live = MeshPacketCodec.BuildChannelPacket("US", Other(), _chan, MeshPacketCodec.TextData("live"));
        var stored = MeshPacketCodec.BuildChannelPacket("US", Other(), _chan, MeshPacketCodec.TextData("stored"));

        Raise(live.Topic, live.Payload);
        _mqtt.Raise(m => m.RawMessageReceived += null, new object[] { stored.Topic, stored.Payload, null!, true });

        Assert.Equal([false, true], seen);
    }

    [Fact]
    public async Task InboundText_ProducesChatMessage_AndDuplicatesDropped()
    {
        await StartAsync();
        var other = Other();
        var pub = MeshPacketCodec.BuildChannelPacket("US", other, _chan, MeshPacketCodec.TextData("hello"));
        var got = new List<ChatMessage>();
        _router.OnChatMessage += got.Add;

        Raise(pub.Topic, pub.Payload);
        Raise(pub.Topic.Replace(other.UserId, "!000000ff"), pub.Payload);

        var m = Assert.Single(got);
        Assert.Equal("hello", m.Text);
        Assert.Equal("LongFast", m.Channel);
        Assert.False(m.IsDirect);
        Assert.Equal(other.UserId, m.FromName);
        Assert.Single(_router.Messages);
    }

    [Fact]
    public async Task OwnText_FromTheRelay_IsShownOnceAsOutgoing()
    {
        // e.g. our own message replayed after a reload: it restores our side of the conversation.
        var me = await StartAsync();
        var pub = MeshPacketCodec.BuildChannelPacket("US", me, _chan, MeshPacketCodec.TextData("echo"));
        Raise(pub.Topic, pub.Payload);
        Raise(pub.Topic, pub.Payload); // live echo + replay overlap

        var msg = Assert.Single(_router.Messages);
        Assert.True(msg.IsOutgoing);
        Assert.Equal("echo", msg.Text);
    }

    [Fact]
    public async Task OwnNonText_IsIgnored()
    {
        var me = await StartAsync();
        var pub = MeshPacketCodec.BuildChannelPacket("US", me, _chan, MeshPacketCodec.PositionData(40.0, -75.0));
        Raise(pub.Topic, pub.Payload);
        Assert.Empty(_nodes.GetNodes());
    }

    [Fact]
    public async Task NonMeshTopics_AreIgnored()
    {
        await StartAsync();
        var pub = MeshPacketCodec.BuildChannelPacket("US", Other(), _chan, MeshPacketCodec.TextData("x"));
        Raise("other/topic", pub.Payload);
        Assert.Empty(_router.Messages);
    }

    [Fact]
    public async Task InboundPosition_UpdatesNodes()
    {
        await StartAsync();
        var other = Other();
        var pub = MeshPacketCodec.BuildChannelPacket("US", other, _chan, MeshPacketCodec.PositionData(40.0, -75.0));
        Raise(pub.Topic, pub.Payload);

        var n = Assert.Single(_nodes.GetNodes());
        Assert.Equal(other.NodeNum, n.Id);
        Assert.Equal(40.0, n.Latitude, 5);
        Assert.Equal(-75.0, n.Longitude, 5);
    }

    [Fact]
    public async Task InboundPosition_RecordsItsChannel_ForTheMapFilter()
    {
        await StartAsync();
        var pub = MeshPacketCodec.BuildChannelPacket("US", Other(), _chan, MeshPacketCodec.PositionData(40.0, -75.0));
        Raise(pub.Topic, pub.Payload);

        Assert.Single(_nodes.GetNodesOnChannel("LongFast"));
        Assert.Empty(_nodes.GetNodesOnChannel("Elsewhere"));
    }

    [Fact]
    public async Task InboundWaypoint_RecordsItsChannel()
    {
        await StartAsync();
        var wp = new Waypoint { Id = 78, LatitudeI = 450000000, LongitudeI = -930000000, Name = "Camp", Expire = (uint)DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds() };
        var pub = MeshPacketCodec.BuildChannelPacket("US", Other(), _chan, new Data { Portnum = PortNum.WaypointApp, Payload = wp.ToByteString() });
        Raise(pub.Topic, pub.Payload);

        Assert.Equal("LongFast", Assert.Single(_nodes.GetWaypoints()).Channel);
    }

    [Fact]
    public async Task InboundPosition_KeepsPrecisionBits()
    {
        await StartAsync();
        var other = Other();
        var data = new Data
        {
            Portnum = PortNum.PositionApp,
            Payload = new Position { LatitudeI = 400000000, LongitudeI = -750000000, PrecisionBits = 14 }.ToByteString(),
        };
        var pub = MeshPacketCodec.BuildChannelPacket("US", other, _chan, data);
        Raise(pub.Topic, pub.Payload);

        Assert.Equal(14, Assert.Single(_nodes.GetNodes()).PrecisionBits);
    }

    [Fact]
    public async Task InboundNeighborInfo_StoresLinks()
    {
        await StartAsync();
        var other = Other();
        var info = new NeighborInfo { NodeId = other.NodeNum };
        info.Neighbors.Add(new Neighbor { NodeId = 0xAAAA, Snr = 6.5f });
        info.Neighbors.Add(new Neighbor { NodeId = 0xBBBB, Snr = -9f });
        var pub = MeshPacketCodec.BuildChannelPacket("US", other, _chan, new Data { Portnum = PortNum.NeighborinfoApp, Payload = info.ToByteString() });
        Raise(pub.Topic, pub.Payload);

        var links = _nodes.GetLinks();
        Assert.Equal(2, links.Count);
        Assert.Contains(links, l => l.From == other.NodeNum && l.To == 0xAAAA && l.Snr == 6.5f);
    }

    private void RaisePosition(MeshIdentity from, double lat, double lon, DateTimeOffset time)
    {
        var pub = MeshPacketCodec.BuildChannelPacket("US", from, _chan, MeshPacketCodec.PositionData(lat, lon, null, time));
        Raise(pub.Topic, pub.Payload);
    }

    [Fact]
    public async Task PositionStampedInTheFuture_DoesNotFreezeTheNode()
    {
        await StartAsync();
        var other = Other();
        RaisePosition(other, 45, -93, DateTimeOffset.UtcNow.AddYears(4)); // bad clock (or spoofed)
        // Wait until it is handled (under heavy test load the inbound pump can lag), then leave a whole second: reports
        // carry whole seconds, as a real node's next report (minutes later) would.
        for (var i = 0; i < 200 && !_nodes.GetNodes().Any(n => n.Id == other.NodeNum); i++) await Task.Delay(10);
        await Task.Delay(1100);
        RaisePosition(other, 46, -94, DateTimeOffset.UtcNow); // a real, later report

        var node = Assert.Single(_nodes.GetNodes(), n => n.Id == other.NodeNum);
        Assert.Equal((46.0, -94.0), (node.Latitude, node.Longitude));
        Assert.True(node.Timestamp <= DateTime.UtcNow);
    }

    [Fact]
    public async Task InboundWaypoint_IsStored_AndExpiredOneRemovesIt()
    {
        await StartAsync();
        var other = Other();
        var future = (uint)DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds();
        var wp = new Waypoint { Id = 77, LatitudeI = 450000000, LongitudeI = -930000000, Name = "Camp", Expire = future };
        var pub = MeshPacketCodec.BuildChannelPacket("US", other, _chan, new Data { Portnum = PortNum.WaypointApp, Payload = wp.ToByteString() });
        Raise(pub.Topic, pub.Payload);
        Assert.Equal("Camp", Assert.Single(_nodes.GetWaypoints()).Name);

        wp.Expire = 1; // epoch second 1 = already expired = delete
        var del = MeshPacketCodec.BuildChannelPacket("US", other, _chan, new Data { Portnum = PortNum.WaypointApp, Payload = wp.ToByteString() });
        Raise(del.Topic, del.Payload);
        Assert.Empty(_nodes.GetWaypoints());
    }

    [Theory]
    [InlineData(true, 0)]   // history delivered by a fetch (relay-replay flag): the request was answered long ago
    [InlineData(false, 1)]  // live: we answer with our own node info
    public async Task NodeInfoRequest_IsAnsweredOnlyWhenLive(bool replayed, int expectedPublishes)
    {
        await StartAsync();
        _mqtt.Invocations.Clear();
        var other = Other();
        var request = new Data
        {
            Portnum = PortNum.NodeinfoApp,
            Payload = new User { Id = other.UserId, LongName = "Other", ShortName = "OTH" }.ToByteString(),
            WantResponse = true,
        };
        var pub = MeshPacketCodec.BuildChannelPacket("US", other, _chan, request);
        _mqtt.Raise(m => m.RawMessageReceived += null, pub.Topic, pub.Payload, (DateTime?)null!, replayed);

        _mqtt.Verify(m => m.PublishAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<CancellationToken>()), Times.Exactly(expectedPublishes));
    }

    [Fact]
    public async Task InboundNodeInfo_StoresTheRole()
    {
        await StartAsync();
        var other = Other();
        var user = new User { Id = other.UserId, LongName = "Base", ShortName = "BASE", Role = Config.Types.DeviceConfig.Types.Role.ClientBase };
        var pub = MeshPacketCodec.BuildChannelPacket("US", other, _chan, new Data { Portnum = PortNum.NodeinfoApp, Payload = user.ToByteString() });
        Raise(pub.Topic, pub.Payload);

        Assert.Equal("ClientBase", _nodes.GetUser(other.NodeNum)!.Role);
    }

    [Fact]
    public async Task InboundDeviceMetrics_AreStored_OtherTelemetryIgnored()
    {
        await StartAsync();
        var other = Other();
        var metrics = new Telemetry { DeviceMetrics = new DeviceMetrics { BatteryLevel = 95, Voltage = 4.1f, ChannelUtilization = 12.5f, AirUtilTx = 1.5f } };
        var pub = MeshPacketCodec.BuildChannelPacket("US", other, _chan, new Data { Portnum = PortNum.TelemetryApp, Payload = metrics.ToByteString() });
        Raise(pub.Topic, pub.Payload);
        var env = new Telemetry { EnvironmentMetrics = new EnvironmentMetrics { Temperature = 20 } };
        var pub2 = MeshPacketCodec.BuildChannelPacket("US", other, _chan, new Data { Portnum = PortNum.TelemetryApp, Payload = env.ToByteString() });
        Raise(pub2.Topic, pub2.Payload);

        var t = _nodes.GetTelemetry(other.NodeNum)!;
        Assert.Equal(95u, t.BatteryLevel);
        Assert.Equal(4.1f, t.Voltage);
        Assert.Equal(12.5f, t.ChannelUtilization);
        Assert.Equal(1.5f, t.AirUtilTx);
    }

    [Fact]
    public async Task HopsAway_ComeFromTheHeader_OfAnyPacket()
    {
        await StartAsync();
        var other = Other();
        var pub = MeshPacketCodec.BuildChannelPacket("US", other, _chan, MeshPacketCodec.TextData("relayed"));
        var envelope = ServiceEnvelope.Parser.ParseFrom(pub.Payload);
        envelope.Packet.HopStart = 3;
        envelope.Packet.HopLimit = 1; // two hops used on the way
        Raise(pub.Topic, envelope.ToByteArray());

        Assert.Equal(2, _nodes.GetHops(other.NodeNum)!.Hops);
    }

    [Fact]
    public async Task InboundNodeInfo_StoresPublicKey_ThenDirectMessageSucceeds()
    {
        await StartAsync();
        var other = Other();
        var pub = MeshPacketCodec.BuildChannelPacket("US", other, _chan, MeshPacketCodec.NodeInfoData(other));
        Raise(pub.Topic, pub.Payload);

        Assert.Equal(other.PublicKey, _nodes.GetPublicKey(other.NodeNum));
        await _router.SendDirectTextAsync(other.NodeNum, "psst");
        _mqtt.Verify(m => m.PublishAsync(It.Is<string>(t => t.StartsWith("msh/US/2/e/PKI/")), It.IsAny<byte[]>(), It.IsAny<CancellationToken>()), Times.Once);
        Assert.Contains(_router.Messages, m => m.IsDirect && m.IsOutgoing);
    }

    [Fact]
    public async Task InboundPkiDirectMessage_IsDecrypted()
    {
        var me = await StartAsync();
        var other = Other();
        _nodes.UpdateUser(new MeshUser(other.NodeNum, "Other", "OTH", other.PublicKey, "X", DateTime.UtcNow));
        var pub = MeshPacketCodec.BuildPkiPacket("US", other, me.NodeNum, me.PublicKey, MeshPacketCodec.TextData("for you"));
        Raise(pub.Topic, pub.Payload);

        var m = Assert.Single(_router.Messages);
        Assert.True(m.IsDirect);
        Assert.Equal("Other", m.FromName);
    }

    [Fact]
    public async Task OwnDirectMessage_FromTheRelay_IsDecryptedWithTheRecipientKey()
    {
        // After a reload our sent DMs come back as history: X25519 lets us decrypt them with the recipient's public key.
        var me = await StartAsync();
        var other = Other();
        _nodes.UpdateUser(new MeshUser(other.NodeNum, "Other", "OTH", other.PublicKey, "X", DateTime.UtcNow));
        var pub = MeshPacketCodec.BuildPkiPacket("US", me, other.NodeNum, other.PublicKey, MeshPacketCodec.TextData("sent earlier"));
        Raise(pub.Topic, pub.Payload);

        var m = Assert.Single(_router.Messages);
        Assert.True(m.IsDirect);
        Assert.True(m.IsOutgoing);
        Assert.Equal(other.NodeNum, m.To);
        Assert.Equal("sent earlier", m.Text);
    }

    [Fact]
    public async Task SameChat_ManyPacketsLater_IsStillShownOnce()
    {
        // The packet dedupe window is bounded; chat has its own (From, Id) dedupe for long replays.
        await StartAsync();
        var other = Other();
        var first = MeshPacketCodec.BuildChannelPacket("US", other, _chan, MeshPacketCodec.TextData("hello"));
        Raise(first.Topic, first.Payload);
        for (var i = 0; i < 2100; i++)
        {
            var noise = MeshPacketCodec.BuildChannelPacket("US", Other(), _chan, MeshPacketCodec.PositionData(40.0, -75.0));
            Raise(noise.Topic, noise.Payload);
        }
        Raise(first.Topic, first.Payload);

        Assert.Single(_router.Messages, m => m.Text == "hello");
    }

    [Fact]
    public async Task RelayTime_IsUsedWhenTheGatewaySetNoRxTime()
    {
        await StartAsync();
        var other = Other();
        var stored = DateTime.UtcNow.AddHours(-3);
        var pub = MeshPacketCodec.BuildChannelPacket("US", other, _chan, MeshPacketCodec.TextData("old"));
        _mqtt.Raise(m => m.RawMessageReceived += null, pub.Topic, pub.Payload, (DateTime?)stored, false);

        var m = Assert.Single(_router.Messages);
        Assert.Equal(stored, m.TimestampUtc, TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task Chat_IsKeptForThePageLoad_EvenWhenOld()
    {
        await StartAsync();
        var other = Other();
        var old = MeshPacketCodec.BuildChannelPacket("US", other, _chan, MeshPacketCodec.TextData("old"));
        _mqtt.Raise(m => m.RawMessageReceived += null, old.Topic, old.Payload, (DateTime?)DateTime.UtcNow.AddDays(-3), true);
        var recent = MeshPacketCodec.BuildChannelPacket("US", other, _chan, MeshPacketCodec.TextData("recent"));
        _mqtt.Raise(m => m.RawMessageReceived += null, recent.Topic, recent.Payload, (DateTime?)DateTime.UtcNow.AddHours(-1), false);

        Assert.Equal(["old", "recent"], _router.Messages.Select(m => m.Text));
    }

    private void RaiseNodeInfo(MeshIdentity from)
    {
        var pub = MeshPacketCodec.BuildChannelPacket("US", from, _chan, MeshPacketCodec.NodeInfoData(from));
        Raise(pub.Topic, pub.Payload);
    }

    [Fact]
    public async Task ForgedDm_CarryingItsOwnKey_IsNeverShown_WhileTheRealOneWaitsForTheSendersNodeInfo()
    {
        var me = await StartAsync();
        var friend = Other();
        var forger = Other(); // claims to be the friend, with its own keys

        // Neither sender's key is known yet (e.g. history replayed before the friend's NODEINFO).
        var forged = MeshPacketCodecTests.ForgedPkiPacket("US", friend.NodeNum, forger, me.NodeNum, me.PublicKey, MeshPacketCodec.TextData("send money"));
        Raise(forged.Topic, forged.Payload);
        var real = MeshPacketCodec.BuildPkiPacket("US", friend, me.NodeNum, me.PublicKey, MeshPacketCodec.TextData("hi, it's me"));
        Raise(real.Topic, real.Payload);
        Assert.Empty(_router.Messages); // the key inside a packet is never trusted

        RaiseNodeInfo(friend); // the friend's real key arrives: held DMs are decoded with it

        var m = Assert.Single(_router.Messages);
        Assert.Equal(("hi, it's me", friend.NodeNum), (m.Text, m.From));
    }

    [Fact]
    public async Task SpoofedNodeInfo_CannotReplaceAKnownKey()
    {
        var me = await StartAsync();
        var friend = Other();
        RaiseNodeInfo(friend);
        var forged = MeshPacketCodecTests.ForgedChannelPacket("US", friend.NodeNum, _chan, MeshPacketCodecTests.NodeInfoFor(friend.NodeNum, Other().PublicKey));
        Raise(forged.Topic, forged.Payload); // newer NODEINFO "from" the friend, another key

        Assert.Equal(friend.PublicKey, _nodes.GetPublicKey(friend.NodeNum));
        await _router.SendDirectTextAsync(friend.NodeNum, "still only for you");
        var mine = Assert.Single(_router.Messages);
        Assert.True(mine.IsOutgoing);
    }

    [Fact]
    public async Task SendDirectText_WithoutKey_Throws()
    {
        await StartAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => _router.SendDirectTextAsync(0x9999, "hi"));
    }

    [Fact]
    public async Task SendText_PublishesOnPrimaryChannel_AndRecordsMessage()
    {
        var me = await StartAsync();
        string? topic = null;
        _mqtt.Setup(m => m.PublishAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<CancellationToken>()))
            .Callback<string, byte[], CancellationToken>((t, _, _) => topic = t).Returns(Task.CompletedTask);

        await _router.SendTextAsync("hello");

        Assert.Equal($"msh/US/2/e/LongFast/{me.UserId}", topic);
        var m = Assert.Single(_router.Messages);
        Assert.True(m.IsOutgoing);
        await Assert.ThrowsAsync<ArgumentException>(() => _router.SendTextAsync(new string('a', 201)));
    }

    private List<byte[]> CapturePublishes()
    {
        var sent = new List<byte[]>();
        _mqtt.Setup(m => m.PublishAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<CancellationToken>()))
            .Callback<string, byte[], CancellationToken>((_, p, _) => sent.Add(p)).Returns(Task.CompletedTask);
        return sent;
    }

    private Waypoint SentWaypoint(byte[] payload)
    {
        var d = MeshPacketCodec.TryDecode(payload, _channels.Channels);
        Assert.NotNull(d);
        Assert.Equal(PortNum.WaypointApp, d!.Data!.Portnum);
        return Waypoint.Parser.ParseFrom(d.Data.Payload);
    }

    private void RaiseWaypoint(MeshIdentity from, Waypoint wp)
    {
        var pub = MeshPacketCodec.BuildChannelPacket("US", from, _chan, MeshPacketCodec.WaypointData(wp));
        Raise(pub.Topic, pub.Payload);
    }

    [Fact]
    public async Task SendWaypoint_BroadcastsOnPrimary_AndShowsItAtOnce()
    {
        var me = await StartAsync();
        var sent = CapturePublishes();
        sent.Clear();
        var expires = DateTime.UtcNow.AddHours(8);

        var id = await _router.SendWaypointAsync(new WaypointDraft(0, 45.1, -93.2, "  Camp  ", "Meet here", 0x1F3D5, true, expires));

        Assert.NotEqual(0u, id);
        var wp = SentWaypoint(Assert.Single(sent));
        Assert.Equal((id, "Camp", "Meet here", 0x1F3D5u, me.NodeNum), (wp.Id, wp.Name, wp.Description, wp.Icon, wp.LockedTo));
        Assert.Equal((451000000, -932000000), (wp.LatitudeI, wp.LongitudeI));
        Assert.Equal((uint)new DateTimeOffset(expires).ToUnixTimeSeconds(), wp.Expire);
        var stored = Assert.Single(_nodes.GetWaypoints());
        Assert.Equal((id, "Camp", me.NodeNum, me.NodeNum), (stored.Id, stored.Name, stored.From, stored.LockedTo));
    }

    [Fact]
    public async Task SendWaypoint_NoExpiry_SendsIntMax_LikeTheApps_AndDefaultsThePin()
    {
        await StartAsync();
        var sent = CapturePublishes();
        sent.Clear();

        await _router.SendWaypointAsync(new WaypointDraft(0, 45, -93, "Pin", "", 0, false, null));

        var wp = SentWaypoint(Assert.Single(sent));
        Assert.Equal((uint)int.MaxValue, wp.Expire);
        Assert.Equal((uint)MessageRouterService.DefaultWaypointIcon, wp.Icon);
        Assert.Equal(0u, wp.LockedTo);
        Assert.Null(Assert.Single(_nodes.GetWaypoints()).ExpiresUtc); // int.MaxValue reads back as "never"
    }

    [Fact]
    public async Task SendWaypoint_RejectsBadInput()
    {
        await StartAsync();
        await Assert.ThrowsAsync<ArgumentException>(() => _router.SendWaypointAsync(new WaypointDraft(0, 0, 0, "x", "", 0, false, null)));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => _router.SendWaypointAsync(new WaypointDraft(0, 95, 0, "x", "", 0, false, null)));
        await Assert.ThrowsAsync<ArgumentException>(() => _router.SendWaypointAsync(new WaypointDraft(0, 45, -93, "x", "", 0, false, DateTime.UtcNow.AddMinutes(-1))));
    }

    [Fact]
    public async Task DeleteWaypoint_SendsExpireOne_AndRemovesIt()
    {
        await StartAsync();
        var sent = CapturePublishes();
        var other = Other();
        RaiseWaypoint(other, new Waypoint { Id = 42, LatitudeI = 450000000, LongitudeI = -930000000, Name = "Theirs", Expire = int.MaxValue });
        sent.Clear();

        await _router.DeleteWaypointAsync(42);

        var wp = SentWaypoint(Assert.Single(sent));
        Assert.Equal((42u, 1u, "Theirs"), (wp.Id, wp.Expire, wp.Name));
        Assert.Empty(_nodes.GetWaypoints());
    }

    [Fact]
    public async Task LockedWaypoint_OnlyItsOwnerCanChangeOrDeleteIt()
    {
        await StartAsync();
        var owner = Other();
        var stranger = Other();
        RaiseWaypoint(owner, new Waypoint { Id = 7, LatitudeI = 450000000, LongitudeI = -930000000, Name = "Owned", LockedTo = owner.NodeNum });

        // A stranger can neither rename it, unlock it, nor delete it.
        RaiseWaypoint(stranger, new Waypoint { Id = 7, LatitudeI = 450000000, LongitudeI = -930000000, Name = "Hijack", LockedTo = 0 });
        RaiseWaypoint(stranger, new Waypoint { Id = 7, LatitudeI = 450000000, LongitudeI = -930000000, Name = "Gone", Expire = 1 });
        Assert.Equal("Owned", Assert.Single(_nodes.GetWaypoints()).Name);

        // Nor can we.
        await Assert.ThrowsAsync<InvalidOperationException>(() => _router.DeleteWaypointAsync(7));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _router.SendWaypointAsync(new WaypointDraft(7, 45, -93, "Mine", "", 0, false, null)));

        // The owner can.
        RaiseWaypoint(owner, new Waypoint { Id = 7, LatitudeI = 450000000, LongitudeI = -930000000, Name = "Bye", LockedTo = owner.NodeNum, Expire = 1 });
        Assert.Empty(_nodes.GetWaypoints());
    }

    [Fact]
    public async Task Waypoint_LockedToSomeoneElse_IsIgnored()
    {
        await StartAsync();
        RaiseWaypoint(Other(), new Waypoint { Id = 8, LatitudeI = 450000000, LongitudeI = -930000000, Name = "Fake", LockedTo = Other().NodeNum });
        Assert.Empty(_nodes.GetWaypoints());
    }

    [Fact]
    public async Task OwnWaypoint_ComingBackFromTheRelay_IsShown()
    {
        var me = await StartAsync();
        RaiseWaypoint(me, new Waypoint { Id = 9, LatitudeI = 450000000, LongitudeI = -930000000, Name = "From history", Expire = int.MaxValue });
        Assert.Equal("From history", Assert.Single(_nodes.GetWaypoints()).Name);
    }

    [Fact]
    public async Task SendWaypoint_ExpiryPastTheWireLimit_IsRejected_NotWrapped()
    {
        await StartAsync();
        // 2106 would wrap to 1970 in the uint field (= a delete on every node); 2038-01-19 itself means "never".
        await Assert.ThrowsAsync<ArgumentException>(() => _router.SendWaypointAsync(new WaypointDraft(0, 45, -93, "x", "", 0, false, new DateTime(2106, 3, 1, 0, 0, 0, DateTimeKind.Utc))));
        await Assert.ThrowsAsync<ArgumentException>(() => _router.SendWaypointAsync(new WaypointDraft(0, 45, -93, "x", "", 0, false, DateTime.UnixEpoch.AddSeconds(int.MaxValue))));
        Assert.Empty(_nodes.GetWaypoints());

        await _router.SendWaypointAsync(new WaypointDraft(0, 45, -93, "x", "", 0, false, MessageRouterService.MaxWaypointExpiryUtc));
        Assert.Equal(MessageRouterService.MaxWaypointExpiryUtc, Assert.Single(_nodes.GetWaypoints()).ExpiresUtc);
    }

    [Fact]
    public async Task SendWaypoint_EditOfAWaypointDeletedMeanwhile_IsRefused()
    {
        await StartAsync();
        var other = Other();
        RaiseWaypoint(other, new Waypoint { Id = 42, LatitudeI = 450000000, LongitudeI = -930000000, Name = "Theirs", Expire = int.MaxValue });
        RaiseWaypoint(other, new Waypoint { Id = 42, LatitudeI = 450000000, LongitudeI = -930000000, Name = "Theirs", Expire = 1 });
        var sent = CapturePublishes();
        sent.Clear();

        await Assert.ThrowsAsync<InvalidOperationException>(() => _router.SendWaypointAsync(new WaypointDraft(42, 45, -93, "Back", "", 0, false, null)));
        Assert.Empty(sent);
        Assert.Empty(_nodes.GetWaypoints());
    }

    [Fact]
    public async Task OwnWaypointEcho_OfAnOlderVersion_DoesNotUndoALaterDelete()
    {
        var me = await StartAsync();
        var sent = CapturePublishes();
        sent.Clear();
        var id = await _router.SendWaypointAsync(new WaypointDraft(0, 45, -93, "Camp", "", 0, false, null));
        await _router.DeleteWaypointAsync(id);
        Assert.Equal(2, sent.Count);

        // The create reaches the relay after we deleted it (it was queued) and comes back: stale.
        Raise($"msh/US/2/e/LongFast/{me.UserId}", sent[0]);
        Assert.Empty(_nodes.GetWaypoints());
        Raise($"msh/US/2/e/LongFast/{me.UserId}", sent[1]);
        Assert.Empty(_nodes.GetWaypoints());
    }

    [Theory]
    [InlineData("Campsite", 29, "Campsite")]
    [InlineData("  padded  ", 29, "padded")]
    [InlineData("abcdefghij", 4, "abcd")]
    [InlineData("ab🏕cd", 5, "ab")]     // the 4-byte emoji does not fit after "ab" in 5 bytes: never split it
    [InlineData("ab🏕cd", 6, "ab🏕")]
    public void TrimToBytes_KeepsWholeCharacters(string text, int max, string expected)
        => Assert.Equal(expected, MessageRouterService.TrimToBytes(text, max));

    [Fact]
    public async Task SendPosition_RejectsZero_AndUpdatesOwnNode()
    {
        var me = await StartAsync();
        await Assert.ThrowsAsync<ArgumentException>(() => _router.SendPositionAsync(0, 0));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => _router.SendPositionAsync(91, 0));
        await _router.SendPositionAsync(10, 20, 5);
        Assert.Contains(_nodes.GetNodes(), n => n.Id == me.NodeNum);
    }

    [Fact]
    public async Task SentText_IsShownRightAway_AndPendingUntilHandedToTheRelay()
    {
        await StartAsync();
        var release = new TaskCompletionSource();
        _mqtt.Setup(m => m.PublishAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<CancellationToken>())).Returns(release.Task);

        await _router.SendTextAsync("hello"); // returns once queued

        var m = Assert.Single(_router.Messages);
        Assert.True(_router.IsQueued(m));
        release.SetResult();
        for (var i = 0; i < 100 && _router.IsQueued(m); i++) await Task.Delay(10);
        Assert.False(_router.IsQueued(m));
    }

    [Fact]
    public async Task OverItsSliceBudget_TheRouterYieldsBeforeHandlingMore()
    {
        await StartAsync();
        _router.InboundSlice = TimeSpan.MinValue; // always over budget: each packet waits for the browser's turn first
        var browserTurn = new TaskCompletionSource();
        _router.YieldToBrowser = () => browserTurn.Task;
        var pub = MeshPacketCodec.BuildChannelPacket("US", Other(), _chan, MeshPacketCodec.TextData("later"));

        Raise(pub.Topic, pub.Payload);
        Assert.Empty(_router.Messages); // queued, not handled inside the receive callback

        browserTurn.SetResult();
        for (var i = 0; i < 200 && _router.Messages.Count == 0; i++) await Task.Delay(10);
        Assert.Equal("later", Assert.Single(_router.Messages).Text);
    }

    [Fact]
    public async Task Resend_AFailedText_KeepsTheSameBubble_WithANewPacketId_AndQueuesItAgain()
    {
        await StartAsync();
        var reject = true;
        var sent = new List<string>();
        _mqtt.SetupGet(m => m.IsConnected).Returns(true);
        _mqtt.Setup(m => m.PublishAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<CancellationToken>()))
            .Returns<string, byte[], CancellationToken>((topic, _, _) =>
            {
                if (reject) throw new ArgumentException("rejected"); // the relay refuses it: given up at once
                lock (sent) sent.Add(topic);
                return Task.CompletedTask;
            });

        await _router.SendTextAsync("hello");
        var failed = _router.Messages.Single(m => m.IsOutgoing && m.Text == "hello");
        for (var i = 0; i < 200 && !_router.IsFailed(failed); i++) await Task.Delay(10);
        Assert.True(_router.IsFailed(failed));
        Assert.False(await _router.ResendAsync(failed with { PacketId = 12345 })); // never given up: nothing to resend

        reject = false;
        Assert.True(await _router.ResendAsync(failed));

        var again = _router.Messages.Single(m => m.IsOutgoing && m.Text == "hello");
        Assert.NotEqual(failed.PacketId, again.PacketId);
        Assert.Equal(failed.TimestampUtc, again.TimestampUtc);
        Assert.False(_router.IsFailed(again));
        for (var i = 0; i < 200 && !sent.Any(t => t.Contains("/LongFast/")); i++) await Task.Delay(10);
        Assert.Contains(sent, t => t.Contains("/LongFast/"));
        Assert.False(_router.IsQueued(again));
        Assert.False(await _router.ResendAsync(failed)); // the old id is gone
    }
}
