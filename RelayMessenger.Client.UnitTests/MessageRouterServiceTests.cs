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
    private void Raise(string topic, byte[] payload) => _mqtt.Raise(m => m.RawMessageReceived += null, new MeshDelivery(topic, payload, null!, false)); // no relay time, live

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
            }

    private static string Ms(DateTime utc) => new DateTimeOffset(utc, TimeSpan.Zero).ToUnixTimeMilliseconds().ToString();

    [Fact]
    public async Task Start_WithinFiveMinutesOfTheLastSavedAnnounce_StaysQuiet()
    {
        var now = DateTime.UtcNow;
        _router.Clock = () => now;
        _storage.Setup(s => s.GetItemAsync("mesh_last_announce")).ReturnsAsync(Ms(now.AddMinutes(-4)));
        await StartAsync(); // a reload, not a boot
        Assert.Equal(0, Published());
    }

    [Fact]
    public async Task Start_FiveMinutesAfterTheLastSavedAnnounce_Announces()
    {
        var now = DateTime.UtcNow;
        _router.Clock = () => now;
        _storage.Setup(s => s.GetItemAsync("mesh_last_announce")).ReturnsAsync(Ms(now.AddMinutes(-5)));
        await StartAsync();
        Assert.Equal(1, Published());
    }

    [Fact]
    public async Task Start_WithALastAnnounceInTheFuture_IgnoresItAndAnnounces()
    {
        var now = DateTime.UtcNow;
        _router.Clock = () => now;
        _storage.Setup(s => s.GetItemAsync("mesh_last_announce")).ReturnsAsync(Ms(now.AddHours(2))); // a wrong clock once
        await StartAsync();
        Assert.Equal(1, Published());
    }

    [Fact]
    public async Task Announcing_SavesWhenItHappened()
    {
        var now = DateTime.UtcNow;
        _router.Clock = () => now;
        await StartAsync();
        _storage.Verify(s => s.SetItemAsync("mesh_last_announce", Ms(now)), Times.Once);
    }

    [Fact]
    public async Task Reconnect_AfterTheAnnounceOnStart_SendsNoNodeInfoAgain()
    {
        await StartAsync(); // participating: announced once on start
        var announced = Published();
        Assert.Equal(1, announced);
        var later = DateTime.UtcNow.AddMinutes(10); // well past the old 60 s throttle
        _router.Clock = () => later;
        _mqtt.Raise(m => m.OnConnectionStatusChanged += null, false);
        _mqtt.Raise(m => m.OnConnectionStatusChanged += null, true); // a real node does not announce when its MQTT link comes back
        await Task.Delay(100);
        Assert.Equal(announced, Published());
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
        await _channels.SetBroadcastAsync(null);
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
        _mqtt.Verify(m => m.PublishAsync(It.Is<string>(t => t.StartsWith("msh/US/2/e/LongFast/")), It.IsAny<byte[]>(), It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<CancellationToken>()), Times.Once);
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
        _mqtt.Raise(m => m.RawMessageReceived += null, new MeshDelivery(stored.Topic, stored.Payload, null!, true));

        Assert.Equal([false, true], seen);
    }

    [Fact]
    public async Task APacketHeardBeforeItsChannelIsJoined_ShowsWhenHistoryStreamsItAfterJoining()
    {
        // We hear the whole region, so a channel's text reaches us live before we have its key. Joining streams it again.
        await StartAsync();
        var config = new ChannelConfig("Joined", Convert.ToBase64String(Enumerable.Range(1, 32).Select(i => (byte)i).ToArray()));
        var pub = MeshPacketCodec.BuildChannelPacket("US", Other(), MeshChannel.FromBase64(config.Name, config.Psk), MeshPacketCodec.TextData("before the join"));
        Raise(pub.Topic, pub.Payload);
        Assert.DoesNotContain(_router.Messages, m => m.Text == "before the join");

        await _channels.SaveAsync([.. _channels.Configs, config]);
        _mqtt.Raise(m => m.RawMessageReceived += null, new MeshDelivery(pub.Topic, pub.Payload, DateTime.UtcNow, true));
        Assert.Single(_router.Messages, m => m.Text == "before the join");

        _mqtt.Raise(m => m.RawMessageReceived += null, new MeshDelivery(pub.Topic, pub.Payload, DateTime.UtcNow, true));
        Assert.Single(_router.Messages, m => m.Text == "before the join"); // once readable, a repeat is a duplicate again
    }

    [Fact]
    public async Task MessagesIn_IsOneConversation_AndOnlyRebuiltWhenThatOneChanges()
    {
        await StartAsync();
        var quiet = new ChannelConfig("Quiet", Convert.ToBase64String(Enumerable.Range(1, 32).Select(i => (byte)i).ToArray()));
        await _channels.SaveAsync([.. _channels.Configs, quiet]);
        void Say(MeshChannel chan, string text) { var p = MeshPacketCodec.BuildChannelPacket("US", Other(), chan, MeshPacketCodec.TextData(text)); Raise(p.Topic, p.Payload); }
        Say(MeshChannel.FromBase64(quiet.Name, quiet.Psk), "quiet 1");
        Say(_chan, "busy 1");

        var before = _router.MessagesIn(ConversationKey.ForChannel("Quiet"));
        Assert.Equal(["quiet 1"], before.Select(m => m.Text));
        var busy = _router.MessagesIn(ConversationKey.ForChannel("LongFast"));
        Say(_chan, "busy 2");
        Assert.Same(before, _router.MessagesIn(ConversationKey.ForChannel("Quiet"))); // a busy channel costs the others nothing
        Assert.Single(busy); // a list handed out never changes
        Assert.Equal(2, _router.MessagesIn(ConversationKey.ForChannel("LongFast")).Count);

        Assert.Equal(1, _router.RemoveChannelMessages("Quiet"));
        Assert.Empty(_router.MessagesIn(ConversationKey.ForChannel("Quiet")));
        Assert.Empty(_router.DirectPeers());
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

        Assert.Single(_nodes.GetNodesOnChannels(["LongFast"]).Select(p => p.Node));
        Assert.Empty(_nodes.GetNodesOnChannels(["Elsewhere"]).Select(p => p.Node));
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
        // Wait until it is handled (under heavy test load the inbound pump can lag). Then real reports, until one is a whole
        // second later: they carry whole seconds, and the clock of a virtual machine may step back a little.
        for (var i = 0; i < 200 && !_nodes.GetNodes().Any(n => n.Id == other.NodeNum); i++) await Task.Delay(10);
        for (var i = 0; i < 100 && !_nodes.GetNodes().Any(n => n.Id == other.NodeNum && n.Latitude == 46); i++)
        {
            RaisePosition(other, 46, -94, DateTimeOffset.UtcNow);
            await Task.Delay(100);
        }

        var node = Assert.Single(_nodes.GetNodes(), n => n.Id == other.NodeNum);
        Assert.Equal((46.0, -94.0), (node.Latitude, node.Longitude));
        Assert.True(node.Timestamp < DateTime.UtcNow.AddMinutes(1)); // not the 4 years ahead (a VM's clock may step back a little meanwhile)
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
        _mqtt.Raise(m => m.RawMessageReceived += null, new MeshDelivery(pub.Topic, pub.Payload, (DateTime?)null!, replayed));

        _mqtt.Verify(m => m.PublishAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<CancellationToken>()), Times.Exactly(expectedPublishes));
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
        _mqtt.Verify(m => m.PublishAsync(It.Is<string>(t => t.StartsWith("msh/US/2/e/PKI/")), It.IsAny<byte[]>(), It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<CancellationToken>()), Times.Once);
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
    public async Task ForgedPlaintext_ShowsNothing_AndDoesNotHideTheEncryptedCopy()
    {
        var me = await StartAsync();
        var other = Other();
        var data = MeshPacketCodec.TextData("forged");
        foreach (var to in new[] { MeshPacketCodec.BroadcastAddress, me.NodeNum })
        {
            var forged = MeshPacketCodecTests.Plaintext(other.NodeNum, _chan, data, to);
            Raise(forged.Topic, forged.Payload);
        }
        Assert.Empty(_router.Messages);

        var real = MeshPacketCodec.BuildChannelPacket("US", other, _chan, MeshPacketCodec.TextData("real"), packetId: 77);
        Raise(real.Topic, real.Payload);
        Assert.Equal("real", Assert.Single(_router.Messages).Text);
    }

    // ---- Acknowledging direct messages, as a radio does ----

    private List<MeshPacket> AcksTo(MeshIdentity sender, MeshIdentity me)
        => _mqtt.Invocations.Where(i => i.Method.Name == nameof(IMqttService.PublishAsync))
            .Select(i => MeshPacketCodec.TryDecode((byte[])i.Arguments[1], [_chan], sender, _ => me.PublicKey)!)
            .Where(d => d.Data?.Portnum == PortNum.RoutingApp)
            .Select(d => { var p = d.Packet.Clone(); p.Decoded = d.Data; return p; }).ToList();

    /// <summary>A direct message as a radio sends it: PKI, or on the channel; asking for an acknowledgment or not.</summary>
    private MeshPacket RaiseDm(MeshIdentity from, MeshIdentity me, bool wantAck = true, bool pki = true, DateTime? relayTime = null, bool replayed = false, uint? id = null, uint hopLimit = 3)
    {
        var data = MeshPacketCodec.TextData("for you");
        var pub = pki ? MeshPacketCodec.BuildPkiPacket("US", from, me.NodeNum, me.PublicKey, data, id)
            : MeshPacketCodec.BuildChannelPacket("US", from, _chan, data, me.NodeNum, id);
        var envelope = ServiceEnvelope.Parser.ParseFrom(pub.Payload);
        envelope.Packet.WantAck = wantAck;
        envelope.Packet.HopLimit = hopLimit;
        _mqtt.Raise(m => m.RawMessageReceived += null, new MeshDelivery(pub.Topic, envelope.ToByteArray(), relayTime, replayed));
        return envelope.Packet;
    }

    private MeshIdentity KnownRadio()
    {
        var radio = Other();
        _nodes.UpdateUser(new MeshUser(radio.NodeNum, "Radio", "RAD", radio.PublicKey, "X", DateTime.UtcNow));
        return radio;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ALiveDirectMessageThatAsksForIt_IsAcknowledgedOnce_TheWayItCame(bool pki)
    {
        var me = await StartAsync();
        var radio = KnownRadio();
        var dm = RaiseDm(radio, me, pki: pki);
        RaiseDm(radio, me, pki: pki, id: dm.Id); // another gateway's copy

        var ack = Assert.Single(AcksTo(radio, me));
        Assert.Equal(radio.NodeNum, ack.To);
        Assert.Equal(dm.Id, ack.Decoded.RequestId);
        Assert.Equal(Routing.Types.Error.None, Routing.Parser.ParseFrom(ack.Decoded.Payload).ErrorReason);
        Assert.Equal(Routing.VariantOneofCase.ErrorReason, Routing.Parser.ParseFrom(ack.Decoded.Payload).VariantCase);
        Assert.Equal(pki, Published("/PKI/") == 1);
        Assert.False(ack.WantAck);
    }

    [Fact]
    public async Task ADirectMessageTheRadioSendsAgain_IsAcknowledgedAgain_ARelayedCopyIsNot()
    {
        var now = DateTime.UtcNow;
        _router.Clock = () => now;
        var me = await StartAsync();
        var radio = KnownRadio();
        var dm = RaiseDm(radio, me);
        now += TimeSpan.FromSeconds(8); // our acknowledgment got lost: the radio tries again
        RaiseDm(radio, me, id: dm.Id);
        Assert.Equal(2, AcksTo(radio, me).Count);

        now += TimeSpan.FromSeconds(8);
        RaiseDm(radio, me, id: dm.Id, hopLimit: 2);      // came over another radio
        RaiseDm(radio, me, id: dm.Id, replayed: true);   // history
        Assert.Equal(2, AcksTo(radio, me).Count);
        Assert.Single(_router.Messages);
    }

    [Fact]
    public async Task HistoryAndOldDirectMessages_AreNeverAcknowledged()
    {
        var me = await StartAsync();
        var radio = KnownRadio();
        RaiseDm(radio, me, relayTime: DateTime.UtcNow, replayed: true);
        RaiseDm(radio, me, relayTime: DateTime.UtcNow.AddMinutes(-6)); // live, but held up on the way
        Assert.Equal(2, _router.Messages.Count);
        Assert.Empty(AcksTo(radio, me));
    }

    [Fact]
    public async Task ADirectMessageThatDoesNotAsk_AndAChannelText_AreNotAcknowledged()
    {
        var me = await StartAsync();
        var radio = KnownRadio();
        RaiseDm(radio, me, wantAck: false);
        var text = MeshPacketCodec.BuildChannelPacket("US", radio, _chan, MeshPacketCodec.TextData("to all"));
        var envelope = ServiceEnvelope.Parser.ParseFrom(text.Payload);
        envelope.Packet.WantAck = true;
        Raise(text.Topic, envelope.ToByteArray());
        Assert.Equal(2, _router.Messages.Count);
        Assert.Empty(AcksTo(radio, me));
    }

    [Fact]
    public async Task ABurstOfDirectMessages_CannotFillTheSendQueueWithAcknowledgments()
    {
        var me = await StartAsync();
        var radio = KnownRadio();
        _router.OpenThread(radio.NodeNum); // a conversation of the user's: a stranger's texts would be a request, which keeps 20
        _mqtt.Setup(m => m.PublishAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<CancellationToken>())).Returns(new TaskCompletionSource().Task);
        for (var i = 0; i < 50; i++) RaiseDm(radio, me);
        Assert.Equal(50, _router.Messages.Count);
        Assert.Equal(10, _router.QueuedCount);
    }

    [Theory]
    [InlineData(3, 3, 2)] // heard directly: one hop, and one to spare
    [InlineData(3, 2, 3)]
    [InlineData(3, 0, 3)]
    [InlineData(7, 2, 5)] // it took five hops to get here
    [InlineData(0, 0, 3)] // not known
    [InlineData(2, 3, 3)] // makes no sense
    public void ResponseHopLimit_IsWhatTheWayBackNeeds(uint start, uint limit, uint expected)
        => Assert.Equal(expected, MeshPacketCodec.ResponseHopLimit(new MeshPacket { HopStart = start, HopLimit = limit }));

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
        _mqtt.Raise(m => m.RawMessageReceived += null, new MeshDelivery(pub.Topic, pub.Payload, (DateTime?)stored, false));

        var m = Assert.Single(_router.Messages);
        Assert.Equal(stored, m.TimestampUtc, TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task Chat_IsKeptForThePageLoad_EvenWhenOld()
    {
        await StartAsync();
        var other = Other();
        var old = MeshPacketCodec.BuildChannelPacket("US", other, _chan, MeshPacketCodec.TextData("old"));
        _mqtt.Raise(m => m.RawMessageReceived += null, new MeshDelivery(old.Topic, old.Payload, (DateTime?)DateTime.UtcNow.AddDays(-3), true));
        var recent = MeshPacketCodec.BuildChannelPacket("US", other, _chan, MeshPacketCodec.TextData("recent"));
        _mqtt.Raise(m => m.RawMessageReceived += null, new MeshDelivery(recent.Topic, recent.Payload, (DateTime?)DateTime.UtcNow.AddHours(-1), false));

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
        _mqtt.Setup(m => m.PublishAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .Callback<string, byte[], IReadOnlyDictionary<string, string>, CancellationToken>((t, _, _, _) => topic = t).Returns(Task.CompletedTask);

        await _router.SendTextAsync("hello");

        Assert.Equal($"msh/US/2/e/LongFast/{me.UserId}", topic);
        var m = Assert.Single(_router.Messages);
        Assert.True(m.IsOutgoing);
        await Assert.ThrowsAsync<ArgumentException>(() => _router.SendTextAsync(new string('a', 201)));
    }

    private List<byte[]> CapturePublishes()
    {
        var sent = new List<byte[]>();
        _mqtt.Setup(m => m.PublishAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .Callback<string, byte[], IReadOnlyDictionary<string, string>, CancellationToken>((_, p, _, _) => sent.Add(p)).Returns(Task.CompletedTask);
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
        _mqtt.Setup(m => m.PublishAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<CancellationToken>())).Returns(release.Task);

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
        _mqtt.Setup(m => m.PublishAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .Returns<string, byte[], IReadOnlyDictionary<string, string>, CancellationToken>((topic, _, _, _) =>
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

    /// <summary>A text (channel or direct) that the relay never confirmed, three times over; then the relay answers again.</summary>
    private async Task<(ChatMessage Failed, List<(string Topic, byte[] Payload)> Tries)> UnconfirmedAsync(bool direct, MeshIdentity peer)
    {
        await StartAsync();
        _nodes.UpdateUser(new MeshUser(peer.NodeNum, "Peer", "PEER", peer.PublicKey, "X", DateTime.UtcNow));
        var tries = new List<(string, byte[])>();
        _mqtt.SetupGet(m => m.IsConnected).Returns(true);
        _mqtt.Setup(m => m.PublishAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .Returns<string, byte[], IReadOnlyDictionary<string, string>, CancellationToken>((topic, payload, _, _) =>
            {
                lock (tries) tries.Add((topic, payload));
                return tries.Count > OutboundQueue.MaxTries ? Task.CompletedTask : Task.FromException(new PublishUnconfirmedException("silence"));
            });
        if (direct) await _router.SendDirectTextAsync(peer.NodeNum, "hello"); else await _router.SendTextAsync("hello");
        var failed = _router.Messages.Single(m => m.IsOutgoing);
        for (var i = 0; i < 500 && !_router.IsFailed(failed); i++) await Task.Delay(10);
        Assert.True(_router.IsFailed(failed));
        return (failed, tries);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Resend_AnUnconfirmedText_SendsTheVerySamePacket_SoTheRelayCanDropIt(bool direct)
    {
        var (failed, tries) = await UnconfirmedAsync(direct, Other());

        Assert.True(await _router.ResendAsync(failed));
        for (var i = 0; i < 200 && _router.IsQueued(failed); i++) await Task.Delay(10);

        Assert.Equal(OutboundQueue.MaxTries + 1, tries.Count);
        Assert.All(tries, t => { Assert.Equal(tries[0].Topic, t.Topic); Assert.Equal(tries[0].Payload, t.Payload); });
        Assert.False(_router.IsFailed(failed));
        Assert.Equal(failed.PacketId, Assert.Single(_router.Messages, m => m.IsOutgoing).PacketId);
    }

    [Fact]
    public async Task Resend_ADirectMessage_WhoseRecipientHasANewKey_IsSealedWithThatKey()
    {
        var peer = Other();
        var (failed, tries) = await UnconfirmedAsync(direct: true, peer);
        var reset = Other(); // the same node with a new key
        _nodes.RemoveNode(peer.NodeNum);
        _nodes.UpdateUser(new MeshUser(peer.NodeNum, "Peer", "PEER", reset.PublicKey, "X", DateTime.UtcNow), DateTime.UtcNow.AddMinutes(1)); // heard after the removal
        Assert.Equal(reset.PublicKey, _nodes.GetPublicKey(peer.NodeNum));

        Assert.True(await _router.ResendAsync(failed));
        for (var i = 0; i < 200 && _router.IsQueued(failed); i++) await Task.Delay(10);

        var packet = ServiceEnvelope.Parser.ParseFrom(tries[^1].Payload).Packet;
        Assert.Equal(failed.PacketId, packet.Id);
        Assert.NotNull(MeshCrypto.DecryptPki(reset.PrivateKey, _identity.Current!.PublicKey, packet.Encrypted.ToByteArray(), packet.Id, packet.From));
    }

    [Fact]
    public async Task ATextStillWaitingForItsConfirmation_IsDeliveredOnceItsCopyComesBack_AndNotSentAgain()
    {
        await StartAsync();
        var connected = true;
        var tries = new List<(string Topic, byte[] Payload)>();
        _mqtt.SetupGet(m => m.IsConnected).Returns(() => connected);
        _mqtt.Setup(m => m.PublishAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .Returns<string, byte[], IReadOnlyDictionary<string, string>, CancellationToken>((topic, payload, _, _) =>
            {
                if (!connected) throw new InvalidOperationException("MQTT client is not connected.");
                tries.Add((topic, payload));
                connected = false; // the relay has it, its confirmation is lost with the link
                return Task.FromException(new PublishUnconfirmedException("silence"));
            });
        await _router.SendTextAsync("hello");
        var msg = _router.Messages.Single(m => m.IsOutgoing);
        Assert.True(_router.IsQueued(msg));

        _mqtt.Raise(m => m.RawMessageReceived += null, new MeshDelivery(tries[0].Topic, tries[0].Payload, DateTime.UtcNow, true));
        Assert.False(_router.IsQueued(msg));
        Assert.False(_router.IsFailed(msg));
        connected = true;
        _mqtt.Raise(m => m.OnConnectionStatusChanged += null, true);
        await Task.Delay(100);
        Assert.Single(tries);
    }

    [Fact]
    public async Task AnAnnounce_IsSavedAsDone_OnlyOnceTheRelayHasIt()
    {
        _mqtt.Setup(m => m.PublishAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("MQTT client is not connected."));
        await StartAsync();
        await _router.SendTextAsync("first");
        _storage.Verify(s => s.SetItemAsync("mesh_last_announce", It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task AFailedText_ThatTheRelayHadAllTheSame_IsDeliveredOnceItsCopyComesBack()
    {
        var (failed, tries) = await UnconfirmedAsync(direct: false, Other());
        var changed = 0;
        _router.OnSendQueueChanged += () => changed++;

        _mqtt.Raise(m => m.RawMessageReceived += null, new MeshDelivery(tries[0].Topic, tries[0].Payload, DateTime.UtcNow, true)); // history

        Assert.False(_router.IsFailed(failed));
        Assert.Equal(1, changed);
        Assert.False(await _router.ResendAsync(failed)); // nothing to resend
        Assert.Single(_router.Messages, m => m.IsOutgoing);
    }

    // ---- History streams: per-conversation lists, held DMs, acknowledgments, RelayMs ----

    private static long UnixMs(DateTime utc) => new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc)).ToUnixTimeMilliseconds();

    private MeshDelivery TextDelivery(MeshIdentity from, MeshChannel chan, string text, DateTime? relayTime, bool replayed = true, Func<ValueTask>? handled = null)
    {
        var pub = MeshPacketCodec.BuildChannelPacket("US", from, chan, MeshPacketCodec.TextData(text));
        return new MeshDelivery(pub.Topic, pub.Payload, relayTime, replayed, null, handled);
    }

    private void Deliver(MeshDelivery d) => _mqtt.Raise(m => m.RawMessageReceived += null, d);

    private async Task<MeshChannel> AddOtherChannelAsync()
    {
        await _channels.SaveAsync([.. _channels.Configs, new ChannelConfig("Other", "AQ==")]);
        return MeshChannel.FromBase64("Other", "AQ==");
    }

    [Fact]
    public async Task OutOfOrderInserts_AcrossConversations_StayInTimeOrder_AndFast()
    {
        await StartAsync();
        var other = await AddOtherChannelAsync();
        var sender = Other();
        var baseTime = DateTime.UtcNow.AddDays(-2);
        var rng = new Random(7);
        var order = Enumerable.Range(0, 5000).OrderBy(_ => rng.Next()).ToList(); // newest first, oldest first and everything between
        var ids = new HashSet<uint>();
        var deliveries = new List<MeshDelivery>();
        foreach (var n in order)
        {
            MeshDelivery d;
            do d = TextDelivery(sender, n % 2 == 0 ? _chan : other, $"m{n}", baseTime.AddSeconds(n));
            while (!ids.Add(MeshPacketCodec.TryDecode(d.Payload, [_chan, other])!.Packet.Id));
            deliveries.Add(d);
        }

        var watch = System.Diagnostics.Stopwatch.StartNew();
        foreach (var d in deliveries) Deliver(d);
        watch.Stop();

        var all = _router.Messages;
        Assert.Equal(5000, all.Count);
        Assert.Equal(Enumerable.Range(0, 5000).Select(n => $"m{n}"), all.Select(m => m.Text));
        foreach (var conversation in all.GroupBy(m => m.Channel))
            Assert.Equal(conversation.OrderBy(m => m.TimestampUtc).Select(m => m.Text), conversation.Select(m => m.Text));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(1), $"took {watch.Elapsed}");
    }

    [Fact]
    public async Task EqualTimes_KeepArrivalOrder_AcrossConversations()
    {
        await StartAsync();
        var other = await AddOtherChannelAsync();
        var sender = Other();
        var t = DateTime.UtcNow.AddHours(-1);
        Deliver(TextDelivery(sender, _chan, "a", t));
        Deliver(TextDelivery(sender, other, "b", t));
        Deliver(TextDelivery(sender, _chan, "c", t));
        Deliver(TextDelivery(sender, other, "d", t.AddSeconds(-1)));

        Assert.Equal(["d", "a", "b", "c"], _router.Messages.Select(m => m.Text));
    }

    [Fact]
    public async Task TextsOfOneSecond_StreamedNewestFirst_ComeOutInRelayOrder_AboveTheNewerOnes()
    {
        await StartAsync();
        var sender = Other();
        // A radio stamps whole seconds; the relay received these 10 ms apart within the same one.
        var second = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 3600).UtcDateTime;
        for (var i = 19; i >= 0; i--)
        {
            var pub = MeshPacketCodec.BuildChannelPacket("US", sender, _chan, MeshPacketCodec.TextData($"m{i:00}"));
            var envelope = ServiceEnvelope.Parser.ParseFrom(pub.Payload);
            envelope.Packet.RxTime = (uint)new DateTimeOffset(second).ToUnixTimeSeconds();
            Deliver(new MeshDelivery(pub.Topic, envelope.ToByteArray(), second.AddMilliseconds(300 + 10 * i), true));
        }

        Assert.All(_router.Messages, m => Assert.Equal(second, m.TimestampUtc));
        Assert.Equal(Enumerable.Range(0, 20).Select(i => $"m{i:00}"), _router.Messages.Select(m => m.Text));
    }

    [Fact]
    public async Task MoreThanFiveHundredTexts_InOneConversation_AreKeptInMemory()
    {
        await StartAsync();
        var sender = Other();
        var t = DateTime.UtcNow.AddHours(-5);
        for (var i = 0; i < 600; i++) Deliver(TextDelivery(sender, _chan, $"m{i}", t.AddSeconds(600 - i))); // newest first, as a stream brings them

        Assert.Equal(600, _router.Messages.Count);
        Assert.Equal("m599", _router.Messages[0].Text); // the oldest of them is still there
    }

    [Fact]
    public async Task InMemoryCap_TrimsTheOldest_PerConversation()
    {
        await StartAsync();
        var other = await AddOtherChannelAsync();
        _router.InMemoryCap = 10;
        var sender = Other();
        var t = DateTime.UtcNow.AddHours(-5);
        for (var i = 0; i < 15; i++) Deliver(TextDelivery(sender, _chan, $"a{i}", t.AddSeconds(i)));
        for (var i = 0; i < 3; i++) Deliver(TextDelivery(sender, other, $"b{i}", t.AddSeconds(i)));
        Deliver(TextDelivery(sender, _chan, "ancient", t.AddDays(-1))); // older than everything kept: dropped at once

        var texts = _router.Messages.Select(m => m.Text).ToList();
        Assert.Equal(13, texts.Count);
        Assert.Equal(Enumerable.Range(5, 10).Select(i => $"a{i}"), texts.Where(x => x.StartsWith('a') && x != "ancient"));
        Assert.DoesNotContain("ancient", texts);
        Assert.Equal(["b0", "b1", "b2"], texts.Where(x => x.StartsWith('b')));
    }

    [Fact]
    public async Task RemoveChannelMessages_StillRemovesOnlyThatChannel()
    {
        await StartAsync();
        var other = await AddOtherChannelAsync();
        var sender = Other();
        var t = DateTime.UtcNow.AddHours(-1);
        Deliver(TextDelivery(sender, _chan, "keep", t));
        Deliver(TextDelivery(sender, other, "gone1", t.AddSeconds(1)));
        Deliver(TextDelivery(sender, other, "gone2", t.AddSeconds(2)));

        Assert.Equal(2, _router.RemoveChannelMessages("Other"));
        Assert.Equal("keep", Assert.Single(_router.Messages).Text);
    }

    private (MeshIdentity Friend, List<MeshDelivery> Dms) HeldDms(MeshIdentity me, int count, string prefix)
    {
        var friend = Other();
        _router.OpenThread(friend.NodeNum); // a conversation of the user's: a stranger's texts would be a request, which keeps 20
        var dms = new List<MeshDelivery>();
        for (var i = 0; i < count; i++)
        {
            var pub = MeshPacketCodec.BuildPkiPacket("US", friend, me.NodeNum, me.PublicKey, MeshPacketCodec.TextData($"{prefix}{i}"));
            dms.Add(new MeshDelivery(pub.Topic, pub.Payload, DateTime.UtcNow.AddMinutes(-10 + i * 0.01), true));
        }
        return (friend, dms);
    }

    [Fact]
    public async Task WhileStreaming_MoreThanSixtyFourHeldDms_AreAllReleasedWhenTheirKeysArrive()
    {
        var me = await StartAsync();
        _router.SetStreaming(true);
        var senders = new[] { HeldDms(me, 30, "a"), HeldDms(me, 30, "b"), HeldDms(me, 30, "c") };
        foreach (var (_, dms) in senders) foreach (var d in dms) Deliver(d);
        Assert.Empty(_router.Messages); // all held, none shown

        foreach (var (friend, _) in senders) RaiseNodeInfo(friend);

        Assert.Equal(90, _router.Messages.Count);
    }

    [Fact]
    public async Task HeldDms_SurviveAReload_AndAreShownWhenTheirKeyArrives()
    {
        string? saved = null;
        _storage.Setup(s => s.SetItemAsync(MessageRouterService.HeldKey, It.IsAny<string>())).Returns((string _, string v) => { saved = v; return Task.CompletedTask; });
        _storage.Setup(s => s.GetItemAsync(MessageRouterService.HeldKey)).ReturnsAsync(() => saved);
        MessageRouterService NewRouter(Mock<IMqttService> mqtt) => new(mqtt.Object, _nodes, _identity, _channels, NullLogger<MessageRouterService>.Instance,
            new OutboundQueue(mqtt.Object, interval: TimeSpan.Zero), storage: _storage.Object) { InboundSlice = TimeSpan.MaxValue };
        Mock<IMqttService> NewMqtt() { var m = new Mock<IMqttService>(); m.SetupGet(x => x.Region).Returns("US"); return m; }

        var before = NewMqtt();
        var router = NewRouter(before);
        await router.StartAsync();
        var (friend, dms) = HeldDms(_identity.Current!, 70, "x"); // more than the cap: their hole is still open
        router.SetStreaming(true);
        foreach (var d in dms) before.Raise(m => m.RawMessageReceived += null, d);
        before.Raise(m => m.RawMessageReceived += null, dms[0]); // another gateway's copy is not held twice
        await router.SaveHeldAsync();
        using (var json = System.Text.Json.JsonDocument.Parse(saved!))
        {
            Assert.Equal(70, json.RootElement.GetArrayLength());
            Assert.Equal(dms[0].Payload, json.RootElement[0].GetProperty("Payload").GetBytesFromBase64()); // as received: still encrypted
        }

        var after = NewMqtt();
        var reloaded = NewRouter(after);
        await reloaded.StartAsync();
        Assert.Empty(reloaded.Messages);
        var info = MeshPacketCodec.BuildChannelPacket("US", friend, _chan, MeshPacketCodec.NodeInfoData(friend));
        after.Raise(m => m.RawMessageReceived += null, new MeshDelivery(info.Topic, info.Payload, null, true));
        Assert.Equal(70, reloaded.Messages.Count);

        await reloaded.SaveHeldAsync();
        Assert.Equal("[]", saved); // shown and kept by the archive now
    }

    [Fact]
    public async Task WithoutStreaming_HeldDms_AreCappedAtSixtyFour_DroppingTheOldest()
    {
        var me = await StartAsync();
        var senders = new[] { HeldDms(me, 30, "a"), HeldDms(me, 30, "b"), HeldDms(me, 30, "c") };
        foreach (var (_, dms) in senders) foreach (var d in dms) Deliver(d);

        foreach (var (friend, _) in senders) RaiseNodeInfo(friend);

        var texts = _router.Messages.Select(m => m.Text).ToList();
        Assert.Equal(64, texts.Count);
        Assert.Equal(4, texts.Count(x => x.StartsWith('a'))); // the 26 oldest held ones were the first sender's
        Assert.Equal(30, texts.Count(x => x.StartsWith('b')));
        Assert.Equal(30, texts.Count(x => x.StartsWith('c')));
    }

    [Fact]
    public async Task WhenStreamingEnds_TheCapAppliesAgain_AndTheOldestHeldDmsAreDropped()
    {
        var me = await StartAsync();
        _router.SetStreaming(true);
        var senders = new[] { HeldDms(me, 30, "a"), HeldDms(me, 30, "b"), HeldDms(me, 30, "c") };
        foreach (var (_, dms) in senders) foreach (var d in dms) Deliver(d);

        _router.SetStreaming(false);
        foreach (var (friend, _) in senders) RaiseNodeInfo(friend);

        var texts = _router.Messages.Select(m => m.Text).ToList();
        Assert.Equal(64, texts.Count);
        Assert.Equal(4, texts.Count(x => x.StartsWith('a')));
    }

    [Fact]
    public async Task Handled_IsCalledOncePerDelivery_NormalDuplicateGarbageAndUnreadable()
    {
        await StartAsync();
        var sender = Other();
        var calls = new List<string>();
        Func<ValueTask> Mark(string name) => () => { lock (calls) calls.Add(name); return ValueTask.CompletedTask; };
        var pub = MeshPacketCodec.BuildChannelPacket("US", sender, _chan, MeshPacketCodec.TextData("hello"));
        var unknownChannel = MeshPacketCodec.BuildChannelPacket("US", sender, MeshChannel.FromBase64("Nobody", "Ag=="), MeshPacketCodec.TextData("x"));

        Deliver(new MeshDelivery(pub.Topic, pub.Payload, null, true, null, Mark("normal")));
        Deliver(new MeshDelivery(pub.Topic, pub.Payload, null, true, null, Mark("duplicate")));
        Deliver(new MeshDelivery(pub.Topic, [1, 2, 3], null, true, null, Mark("garbage")));
        Deliver(new MeshDelivery("other/topic", pub.Payload, null, true, null, Mark("foreign topic")));
        Deliver(new MeshDelivery(unknownChannel.Topic, unknownChannel.Payload, null, true, null, Mark("unreadable")));

        Assert.Single(_router.Messages);
        Assert.Equal(["normal", "duplicate", "garbage", "foreign topic", "unreadable"], calls);
    }

    [Fact]
    public async Task Handled_IsCalledOnce_AlsoWhenHandlingThrows_AndTheNextPacketIsStillHandled()
    {
        await StartAsync();
        var sender = Other();
        var calls = 0;
        Func<ValueTask> mark = () => { calls++; return ValueTask.CompletedTask; };
        var boom = true;
        _router.OnChatMessage += _ => { if (boom) throw new InvalidOperationException("subscriber failed"); };

        Deliver(TextDelivery(sender, _chan, "first", null, true, mark));
        Assert.Equal(1, calls);

        boom = false;
        Deliver(TextDelivery(sender, _chan, "second", null, true, mark));
        Assert.Equal(2, calls);
        Assert.Contains(_router.Messages, m => m.Text == "second");
    }

    [Fact]
    public async Task Handled_ThatFailsOrNeverFinishes_NeitherBlocksNorBreaksTheRouter()
    {
        await StartAsync();
        var sender = Other();
        var never = new TaskCompletionSource();

        Deliver(TextDelivery(sender, _chan, "slow ack", null, true, () => new ValueTask(never.Task)));
        Deliver(TextDelivery(sender, _chan, "failing ack", null, true, () => throw new InvalidOperationException("ack failed")));
        Deliver(TextDelivery(sender, _chan, "async failing ack", null, true, async () => { await Task.Yield(); throw new InvalidOperationException("ack failed"); }));
        Deliver(TextDelivery(sender, _chan, "after", null, true));

        Assert.Equal(4, _router.Messages.Count);
    }

    [Fact]
    public async Task Handled_IsCalledAfterTheMessageIsHandled_NotBefore()
    {
        await StartAsync();
        var sender = Other();
        var shownWhenAcknowledged = false;
        Deliver(TextDelivery(sender, _chan, "hello", null, true, () =>
        {
            shownWhenAcknowledged = _router.Messages.Any(m => m.Text == "hello");
            return ValueTask.CompletedTask;
        }));
        Assert.True(shownWhenAcknowledged);
    }

    [Fact]
    public async Task HeldDm_IsAcknowledgedWhenHeld()
    {
        var me = await StartAsync();
        var (_, dms) = HeldDms(me, 1, "x");
        var calls = 0;
        Deliver(dms[0] with { Handled = () => { calls++; return ValueTask.CompletedTask; } });
        Assert.Equal(1, calls);
        Assert.Empty(_router.Messages);
    }

    [Fact]
    public async Task ReceivedMessages_CarryTheRelayTime_AsRelayMs()
    {
        await StartAsync();
        var sender = Other();
        var stored = new DateTime(2026, 12, 8, 10, 30, 15, 250, DateTimeKind.Utc);
        Deliver(TextDelivery(sender, _chan, "old", stored));
        Deliver(TextDelivery(sender, _chan, "live", null, replayed: false));

        Assert.Equal(UnixMs(stored), _router.Messages.Single(m => m.Text == "old").RelayMs);
        Assert.Null(_router.Messages.Single(m => m.Text == "live").RelayMs);
    }

    [Fact]
    public async Task OurOwnMessages_CarryTheRelayClockStamp_AsRelayMs()
    {
        await StartAsync();
        var now = new DateTime(2026, 12, 9, 12, 0, 0, DateTimeKind.Utc);
        _router.Clock = () => now;
        _mqtt.SetupGet(m => m.RelayClockOffset).Returns(TimeSpan.FromSeconds(42));

        await _router.SendTextAsync("hello");

        var m = Assert.Single(_router.Messages);
        Assert.Equal(now.AddSeconds(42), m.TimestampUtc);
        Assert.Equal(UnixMs(now.AddSeconds(42)), m.RelayMs);
    }
}
