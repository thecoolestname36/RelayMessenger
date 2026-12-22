using Google.Protobuf;
using Meshtastic.Protobufs;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using RelayMessenger.Client.Interops;
using RelayMessenger.Client.Services;
using RelayMessenger.Client.Services.Mesh;
using RelayMessenger.Shared;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

/// <summary>
/// Answering position requests (docs/archive/position-plan.md C), requesting a position (D) and the waypoint channel rules (W1, W4),
/// all through the router with a mocked relay.
/// </summary>
public class PositionRequestTests
{
    private static readonly string PrivatePsk = Convert.ToBase64String(Enumerable.Repeat((byte)7, 32).ToArray());

    /// <summary>Location switched off while the relay is away: what waited to tell our position is taken back, whatever else waits goes out.</summary>
    [Fact]
    public async Task APositionThatStillWaits_IsNotSent_OnceLocationIsOff()
    {
        var rig = new Rig();
        await rig.StartAsync();
        await rig.Channels.SetBroadcastAsync(0);
        rig.Location.Set(new OwnFix(40, -75, null, rig.Now));
        rig.Offline();
        await rig.Router.SendPositionAsync(40, -75);
        rig.Raise(rig.From(MeshPacketCodecTests.NewIdentity(), rig.Private, MeshPacketCodec.PositionRequestData(DateTimeOffset.UtcNow, null, 32)));
        await rig.Router.SendTextAsync("still here");

        rig.Location.Clear();
        await rig.ReconnectAsync();

        var sent = rig.Sent.Select(s => rig.Decode(s).Data!.Portnum).ToList();
        Assert.Contains(PortNum.TextMessageApp, sent);
        Assert.DoesNotContain(PortNum.PositionApp, sent);
    }

    /// <summary>A device clock that is wrong by hours: requests are judged by the relay's clock, so they are answered all the same, and old ones are not.</summary>
    [Theory]
    [InlineData(3)]
    [InlineData(-3)]
    public async Task AWrongDeviceClock_ChangesNothingAboutWhichRequestsAreAnswered(int hoursOff)
    {
        var rig = new Rig();
        await rig.StartAsync();
        var relayNow = rig.Now;
        rig.Now = relayNow.AddHours(hoursOff);
        rig.Mqtt.SetupGet(m => m.RelayClockOffset).Returns(TimeSpan.FromHours(-hoursOff));
        rig.Location.Set(new OwnFix(40, -75, null, rig.Now));
        var request = MeshPacketCodec.PositionRequestData(DateTimeOffset.UtcNow, null, 32);

        rig.Raise(rig.From(MeshPacketCodecTests.NewIdentity(), rig.Private, request), relay: relayNow.AddMinutes(-20));
        Assert.Empty(rig.Sent);
        rig.Raise(rig.From(MeshPacketCodecTests.NewIdentity(), rig.Private, request), relay: relayNow.AddSeconds(-2));
        for (var i = 0; i < 200 && rig.Sent.Count == 0; i++) await Task.Delay(10);
        Assert.Single(rig.Sent);
    }

    /// <summary>One bad coordinate must not reach the map (it refuses to draw, and stops), nor the saved database.</summary>
    [Theory]
    [InlineData(95.5, -105.2)]
    [InlineData(40.0, 181.0)]
    [InlineData(-90.1, 0)]
    public async Task APlaceThatDoesNotExist_IsIgnored(double latitude, double longitude)
    {
        var rig = new Rig();
        await rig.StartAsync();
        var node = MeshPacketCodecTests.NewIdentity();
        rig.Raise(rig.From(node, rig.Public, new Data { Portnum = PortNum.PositionApp, Payload = new Position { LatitudeI = (int)(latitude * 1e7), LongitudeI = (int)(longitude * 1e7) }.ToByteString() }, MeshPacketCodec.BroadcastAddress));
        rig.Raise(rig.From(node, rig.Public, MeshPacketCodec.WaypointData(new Waypoint { Id = 5, LatitudeI = (int)(latitude * 1e7), LongitudeI = (int)(longitude * 1e7), Name = "Broken", Expire = int.MaxValue }), MeshPacketCodec.BroadcastAddress));

        Assert.Empty(rig.Nodes.GetNodes());
        Assert.Empty(rig.Nodes.GetWaypoints());
    }

    [Fact]
    public async Task AWaypointsTexts_AreCutToWhatARadioHolds()
    {
        var rig = new Rig();
        await rig.StartAsync();
        rig.Raise(rig.From(MeshPacketCodecTests.NewIdentity(), rig.Public, MeshPacketCodec.WaypointData(new Waypoint
        {
            Id = 5, LatitudeI = 400000000, LongitudeI = -750000000, Name = new string('n', 900), Description = new string('d', 900), Expire = int.MaxValue,
        }), MeshPacketCodec.BroadcastAddress));

        var w = Assert.Single(rig.Nodes.GetWaypoints());
        Assert.Equal((MessageRouterService.MaxWaypointNameBytes, MessageRouterService.MaxWaypointDescriptionBytes), (w.Name.Length, w.Description.Length));
    }

    private sealed class Rig
    {
        public readonly Mock<IMqttService> Mqtt = new();
        public readonly Mock<RelayMessenger.Client.Services.RelayServices.IRelayServicesClient> Services = new();
        public readonly Mock<IStorageInterop> Storage = new();
        public readonly NodeService Nodes = new(NullLogger<NodeService>.Instance);
        public readonly MeshIdentityService Identity;
        public readonly ChannelService Channels;
        public readonly OwnLocation Location = new();
        public readonly MessageRouterService Router;
        public readonly List<(string Topic, byte[] Payload)> Sent = new();
        public readonly MeshChannel Public = MeshChannel.FromBase64("LongFast", "AQ==");
        public readonly MeshChannel Private = MeshChannel.FromBase64("Private", PrivatePsk);
        public DateTime Now = DateTime.UtcNow;
        /// <summary>History's start Relay Services told; null = unknown.</summary>
        public long? Epoch;
        public MeshIdentity Me => Identity.Current!;

        public Rig(bool participating = true)
        {
            Mqtt.SetupGet(m => m.Region).Returns("US");
            Services.SetupGet(m => m.EpochMs).Returns(() => Epoch); // History's start, from Relay Services
            Connected();
            if (participating) TestChannels.AlreadyParticipating(Storage);
            else Storage.Setup(s => s.GetItemAsync("mesh_participating")).ReturnsAsync((string?)null);
            Identity = new MeshIdentityService(Storage.Object, NullLogger<MeshIdentityService>.Instance);
            Channels = TestChannels.WithLongFast(Storage.Object);
            Router = new MessageRouterService(Mqtt.Object, Nodes, Identity, Channels, NullLogger<MessageRouterService>.Instance,
                new OutboundQueue(Mqtt.Object, interval: TimeSpan.Zero), ownLocation: Location, services: Services.Object)
            {
                InboundSlice = TimeSpan.MaxValue,
                NoReplyDelay = TimeSpan.FromHours(1),
                Clock = () => Now,
            };
        }

        public void Connected()
        {
            Mqtt.SetupGet(m => m.IsConnected).Returns(true);
            Mqtt.Setup(m => m.PublishAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<CancellationToken>()))
                .Callback<string, byte[], IReadOnlyDictionary<string, string>, CancellationToken>((t, p, _, _) => Sent.Add((t, p))).Returns(Task.CompletedTask);
        }

        public void Offline()
        {
            Mqtt.SetupGet(m => m.IsConnected).Returns(false);
            Mqtt.Setup(m => m.PublishAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("offline"));
        }

        /// <summary>The relay is back: returns once everything queued has gone out and been handled.</summary>
        public async Task ReconnectAsync()
        {
            var drained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Router.OnSendQueueChanged += () => { if (Router.QueuedCount == 0) drained.TrySetResult(); };
            Connected();
            Mqtt.Raise(m => m.OnConnectionStatusChanged += null, true);
            await drained.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }

        /// <summary>Two channels: LongFast (default key, precision 13) and Private (own key, precision 11), requests as given, nobody broadcasting.</summary>
        public async Task StartAsync(bool publicRequests = true, bool privateRequests = true)
        {
            await Channels.EnsureLoadedAsync();
            await Channels.SaveAsync([
                new ChannelConfig("LongFast", "AQ==", 13, PositionRequests: publicRequests),
                new ChannelConfig("Private", PrivatePsk, 11, PositionRequests: privateRequests),
            ]);
            await Router.StartAsync();
            Sent.Clear();
        }

        public void Raise(MeshPublish p, DateTime? relay = null, bool replayed = false)
            => Mqtt.Raise(m => m.RawMessageReceived += null, new MeshDelivery(p.Topic, p.Payload, relay!, replayed));

        /// <summary>A packet from <paramref name="from"/> on <paramref name="channel"/>, addressed to us unless <paramref name="to"/> says otherwise.</summary>
        public MeshPublish From(MeshIdentity from, MeshChannel channel, Data data, uint? to = null)
            => MeshPacketCodec.BuildChannelPacket("US", from, channel, data, to ?? Me.NodeNum);

        public DecodedMeshPacket Decode((string Topic, byte[] Payload) sent)
            => MeshPacketCodec.TryDecode(sent.Payload, Channels.Channels, Me, Nodes.GetSenderKey)!;

        public List<DecodedMeshPacket> Decoded() => Sent.Select(Decode).ToList();

        public void Fix(double lat = 47.6062, double lon = -122.3321, double? alt = 56.4)
            => Location.Set(new OwnFix(lat, lon, alt, DateTime.UtcNow));
    }

    private static MeshIdentity Other() => MeshPacketCodecTests.NewIdentity();

    private static Data PositionRequest(double? lat = null, double? lon = null)
        => MeshPacketCodec.PositionRequestData(DateTimeOffset.UtcNow, lat is { } la && lon is { } lo ? (la, lo, null) : null);

    private static Position PositionOf(DecodedMeshPacket d) => Position.Parser.ParseFrom(d.Data!.Payload);

    // ---- C: answering ----

    [Fact]
    public async Task ARequest_IsAnswered_ToTheAsker_OnTheArrivalChannel_AtItsPrecision_WithTheRequestId()
    {
        var rig = new Rig();
        await rig.StartAsync();
        rig.Fix();
        var asker = Other();
        var request = rig.From(asker, rig.Private, PositionRequest());

        rig.Raise(request);

        var sent = Assert.Single(rig.Sent);
        Assert.StartsWith("msh/US/2/e/Private/", sent.Topic); // the arrival channel, not the primary
        var reply = rig.Decode(sent);
        Assert.False(reply.IsPki);
        Assert.Equal("Private", reply.ChannelName);
        Assert.Equal(asker.NodeNum, reply.Packet.To);
        Assert.Equal(rig.Me.NodeNum, reply.Packet.From);
        Assert.Equal(request.Packet.Id, reply.Data!.RequestId);
        Assert.False(reply.Data.WantResponse);
        var pos = PositionOf(reply);
        Assert.Equal(11u, pos.PrecisionBits); // that channel's precision, not the other's 13
        Assert.Equal(PositionPrecision.Truncate((int)Math.Round(47.6062 * 1e7), 11), pos.LatitudeI);
        Assert.Equal(PositionPrecision.Truncate((int)Math.Round(-122.3321 * 1e7), 11), pos.LongitudeI);
    }

    [Fact]
    public async Task TheReplyUsesTheDefaultKeyChannelsCap_WhenThatIsWhereTheRequestCameIn()
    {
        var rig = new Rig();
        await rig.StartAsync();
        rig.Fix();

        rig.Raise(rig.From(Other(), rig.Public, PositionRequest()));

        var reply = rig.Decode(Assert.Single(rig.Sent));
        Assert.Equal("LongFast", reply.ChannelName);
        Assert.Equal(13u, PositionOf(reply).PrecisionBits);
    }

    [Fact]
    public async Task ARequestCarryingOnlyATime_IsStillAnswered()
    {
        var rig = new Rig();
        await rig.StartAsync();
        rig.Fix();
        var asker = Other();

        rig.Raise(rig.From(asker, rig.Private, PositionRequest())); // no lat/lon at all

        Assert.Single(rig.Sent);
        Assert.Empty(rig.Nodes.GetNodes()); // and it taught us no position
    }

    [Fact]
    public async Task ARequestCarryingAPosition_IsAnswered_AndRecordsTheAskersPosition()
    {
        var rig = new Rig();
        await rig.StartAsync();
        rig.Fix();
        var asker = Other();

        rig.Raise(rig.From(asker, rig.Private, PositionRequest(40.0, -75.0)));

        Assert.Single(rig.Sent);
        var node = Assert.Single(rig.Nodes.GetNodes());
        Assert.Equal((asker.NodeNum, 40.0), (node.Id, Math.Round(node.Latitude, 3)));
        Assert.Single(rig.Nodes.GetNodesOnChannels(["Private"]).Select(p => p.Node));
    }

    [Fact]
    public async Task ARequest_OnAChannelWithRequestsOff_IsNotAnswered_AndNoErrorIsSent()
    {
        var rig = new Rig();
        await rig.StartAsync(privateRequests: false);
        rig.Fix();

        rig.Raise(rig.From(Other(), rig.Private, PositionRequest()));

        Assert.Empty(rig.Sent); // not even a routing "no response"
    }

    [Fact]
    public async Task ARequest_WithoutAFix_IsNotAnswered()
    {
        var rig = new Rig();
        await rig.StartAsync();

        rig.Raise(rig.From(Other(), rig.Private, PositionRequest()));
        Assert.Empty(rig.Sent);

        rig.Fix();
        rig.Location.Clear(); // location off again
        rig.Raise(rig.From(Other(), rig.Private, PositionRequest()));
        Assert.Empty(rig.Sent);
    }

    [Fact]
    public async Task ADirectMessageRequest_IsNotAnswered()
    {
        var rig = new Rig();
        await rig.StartAsync();
        rig.Fix();
        var asker = Other();
        rig.Nodes.UpdateUser(new MeshUser(asker.NodeNum, "Asker", "ASK", asker.PublicKey, "", DateTime.UtcNow));
        var data = PositionRequest();
        var pki = MeshPacketCodec.BuildPkiPacket("US", asker, rig.Me.NodeNum, rig.Me.PublicKey, data);

        rig.Raise(pki);

        Assert.Empty(rig.Sent);
    }

    [Fact]
    public async Task ABroadcastRequest_IsNotAnswered()
    {
        var rig = new Rig();
        await rig.StartAsync();
        rig.Fix();

        rig.Raise(rig.From(Other(), rig.Private, PositionRequest(), to: MeshPacketCodec.BroadcastAddress));
        rig.Raise(rig.From(Other(), rig.Private, PositionRequest(), to: 0x1234)); // meant for another node

        Assert.Empty(rig.Sent);
    }

    [Fact]
    public async Task ARequestThatIsRelayHistory_IsNeverAnswered()
    {
        var rig = new Rig();
        await rig.StartAsync();
        rig.Fix();

        rig.Raise(rig.From(Other(), rig.Private, PositionRequest()), relay: DateTime.UtcNow, replayed: true);

        Assert.Empty(rig.Sent); // old packets must never go back out
    }

    [Fact]
    public async Task ARequestOlderThanFiveMinutes_IsNotAnswered()
    {
        var rig = new Rig();
        await rig.StartAsync();
        rig.Fix();

        rig.Raise(rig.From(Other(), rig.Private, PositionRequest()), relay: DateTime.UtcNow.AddMinutes(-6));
        Assert.Empty(rig.Sent);

        rig.Raise(rig.From(Other(), rig.Private, PositionRequest()), relay: DateTime.UtcNow.AddMinutes(-4));
        Assert.Single(rig.Sent);
    }

    [Fact]
    public async Task AtMostOneReplyEveryThreeMinutes_OverAll_ExtraRequestsAreIgnoredSilently()
    {
        var rig = new Rig();
        await rig.StartAsync();
        rig.Fix();

        rig.Raise(rig.From(Other(), rig.Private, PositionRequest()));
        Assert.Single(rig.Sent);

        rig.Now = rig.Now.AddMinutes(2.9);
        rig.Raise(rig.From(Other(), rig.Private, PositionRequest())); // another asker, still inside the window
        Assert.Single(rig.Sent);

        rig.Now = rig.Now.AddMinutes(0.2); // 3.1 minutes after the first reply
        rig.Raise(rig.From(Other(), rig.Private, PositionRequest()));
        Assert.Equal(2, rig.Sent.Count);
    }

    [Fact]
    public async Task AQueuedReply_AndAQueuedBroadcast_BothGoOut_NeitherReplacesTheOther()
    {
        var rig = new Rig();
        await rig.StartAsync();
        await rig.Channels.SaveAsync([
            new ChannelConfig("LongFast", "AQ==", 13, BroadcastPosition: true, PositionRequests: true),
            new ChannelConfig("Private", PrivatePsk, 11, PositionRequests: true),
        ]);
        rig.Fix();
        // Hold the first publish open, so everything queued after it waits in line.
        var gate = new TaskCompletionSource();
        rig.Mqtt.Setup(m => m.PublishAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .Callback<string, byte[], IReadOnlyDictionary<string, string>, CancellationToken>((t, p, _, _) => rig.Sent.Add((t, p))).Returns(() => gate.Task);

        await rig.Router.SendTextAsync("hold the line", "LongFast"); // in flight
        var asker = Other();
        rig.Raise(rig.From(asker, rig.Private, PositionRequest()));   // reply waits
        await rig.Router.SendPositionAsync(47.6, -122.3);              // broadcast waits
        rig.Raise(rig.From(Other(), rig.Private, PositionRequest())); // ignored: a reply is already waiting
        Assert.Equal(3, rig.Router.QueuedCount); // the text, the reply, the broadcast
        gate.SetResult();
        for (var i = 0; i < 200 && rig.Router.QueuedCount > 0; i++) await Task.Delay(10);

        var positions = rig.Decoded().Where(d => d.Data!.Portnum == PortNum.PositionApp).ToList();
        Assert.Equal(2, positions.Count);
        Assert.Contains(positions, p => p.Packet.To == asker.NodeNum && p.ChannelName == "Private");
        Assert.Contains(positions, p => p.Packet.To == MeshPacketCodec.BroadcastAddress && p.ChannelName == "LongFast");
    }

    [Fact]
    public async Task ARefusedRequest_DoesNotUseUpTheThrottle()
    {
        var rig = new Rig();
        await rig.StartAsync(privateRequests: false);
        rig.Fix();

        rig.Raise(rig.From(Other(), rig.Private, PositionRequest())); // refused: requests off there
        rig.Raise(rig.From(Other(), rig.Public, PositionRequest()));  // answered at once

        Assert.Single(rig.Sent);
    }

    [Fact]
    public async Task AReply_CountsAsTakingPart_SoOurNodeInfoGoesFirst()
    {
        var rig = new Rig(participating: false);
        await rig.StartAsync();
        rig.Fix();

        rig.Raise(rig.From(Other(), rig.Private, PositionRequest()));

        var sent = rig.Decoded();
        Assert.Equal(2, sent.Count);
        Assert.Equal(PortNum.NodeinfoApp, sent[0].Data!.Portnum);
        Assert.Equal(PortNum.PositionApp, sent[1].Data!.Portnum);
    }

    // ---- Our names on the channels we write on ----

    /// <summary>What went out, as "channel:<names>" for a NodeInfo, "channel:text" for a text, "channel:pos" and "channel:wp".</summary>
    private static List<string> Log(Rig rig) => rig.Sent.Select(s =>
    {
        var d = MeshPacketCodec.TryDecode(s.Payload, [rig.Public, rig.Private])!;
        return d.ChannelName + ":" + d.Data!.Portnum switch
        {
            PortNum.NodeinfoApp => "<" + User.Parser.ParseFrom(d.Data.Payload).LongName + ">",
            PortNum.PositionApp => "pos",
            PortNum.WaypointApp => "wp",
            _ => d.Data.Payload.ToStringUtf8(),
        };
    }).ToList();

    /// <summary>A page load over the browser storage in <paramref name="saved"/>, connected to a relay started at <paramref name="epoch"/>.</summary>
    private static Rig Open(Dictionary<string, string?> saved, long epoch)
    {
        var rig = new Rig { Epoch = epoch };
        rig.Storage.Setup(s => s.SetItemAsync(It.IsAny<string>(), It.IsAny<string>())).Callback<string, string>((k, v) => saved[k] = v).Returns(Task.CompletedTask);
        rig.Storage.Setup(s => s.GetItemAsync(It.IsAny<string>())).ReturnsAsync((string k) => saved.GetValueOrDefault(k) ?? (k == "mesh_participating" ? "1" : null));
        return rig;
    }

    [Fact]
    public async Task AfterANameChange_TheFirstTextOnEachChannel_IsPrecededByOurNamesThere_Once()
    {
        var rig = new Rig();
        await rig.StartAsync(); // announced on the primary channel only
        await rig.Identity.UpdateNamesAsync("Old", "OLD");
        await rig.Router.SendNodeInfoAsync();
        await rig.Router.SendTextAsync("a", "Private");
        await rig.Identity.UpdateNamesAsync("New", "NEW");
        await rig.Router.SendNodeInfoAsync(); // Settings → User → Save
        await rig.Router.SendTextAsync("b", "Private");
        await rig.Router.SendTextAsync("c", "Private");
        await rig.Router.SendTextAsync("d", "LongFast");

        Assert.Equal(["LongFast:<Old>", "Private:<Old>", "Private:a", "LongFast:<New>", "Private:<New>", "Private:b", "Private:c", "LongFast:d"], Log(rig));
        Assert.All(rig.Sent, s => Assert.Equal(MeshPacketCodec.BroadcastAddress, MeshPacketCodec.TryDecode(s.Payload, [rig.Public, rig.Private])!.Packet.To));
    }

    [Fact]
    public async Task TheNamesAChannelHas_AreRememberedAcrossAReload()
    {
        var saved = new Dictionary<string, string?>();
        Rig Open()
        {
            var r = new Rig();
            r.Storage.Setup(s => s.SetItemAsync(It.IsAny<string>(), It.IsAny<string>())).Callback<string, string>((k, v) => saved[k] = v).Returns(Task.CompletedTask);
            r.Storage.Setup(s => s.GetItemAsync(It.IsAny<string>())).ReturnsAsync((string k) => saved.GetValueOrDefault(k) ?? (k == "mesh_participating" ? "1" : null));
            return r;
        }
        var first = Open();
        await first.StartAsync();
        await first.Router.SendTextAsync("a", "Private");
        Assert.Equal(2, first.Sent.Count);
        Assert.DoesNotContain(PrivatePsk, saved["mesh_channel_names"]);

        var second = Open();
        await second.StartAsync();
        await second.Router.SendTextAsync("b", "Private");
        Assert.Equal(["Private:b"], Log(second));
    }

    [Fact]
    public async Task NamesThatDidNotGetOut_AreNotSavedAsKnown()
    {
        var rig = new Rig();
        await rig.StartAsync();
        rig.Storage.Invocations.Clear();
        rig.Mqtt.SetupGet(m => m.IsConnected).Returns(false);
        rig.Mqtt.Setup(m => m.PublishAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("offline"));
        await rig.Router.SendTextAsync("a", "Private");
        await rig.Router.SendTextAsync("b", "Private");

        Assert.Equal(3, rig.Router.QueuedCount); // the names once, then both texts
        rig.Storage.Verify(s => s.SetItemAsync("mesh_channel_names", It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task ADirectMessage_SendsNoNamesOnAnyChannel()
    {
        var rig = new Rig();
        await rig.StartAsync();
        var peer = MeshPacketCodecTests.NewIdentity();
        rig.Raise(MeshPacketCodec.BuildChannelPacket("US", peer, rig.Private, MeshPacketCodec.NodeInfoData(peer)));
        await rig.Identity.UpdateNamesAsync("New", "NEW");
        await rig.Router.SendDirectTextAsync(peer.NodeNum, "hi");
        Assert.Single(rig.Sent);
    }

    [Fact]
    public async Task AfterARelayRestart_TheNextTextOnAChannel_IsPrecededByOurNamesAgain()
    {
        var rig = new Rig { Epoch = 1 };
        await rig.StartAsync();
        await rig.Identity.UpdateNamesAsync("Me", "ME");
        await rig.Router.SendTextAsync("a", "Private");
        await rig.Router.SendTextAsync("b", "Private");
        rig.Epoch = 2;
        await rig.Router.SendTextAsync("c", "Private");

        Assert.Equal(["Private:<Me>", "Private:a", "Private:b", "Private:<Me>", "Private:c"], Log(rig));
    }

    [Theory]
    [InlineData(2, true)]
    [InlineData(1, false)]
    public async Task AfterARelayRestart_ASavedConfirmation_FromTheOldRelay_IsResent(long epochAfterReload, bool resent)
    {
        var saved = new Dictionary<string, string?>();
        var first = Open(saved, 1);
        await first.StartAsync();
        await first.Router.SendTextAsync("a", "Private");
        Assert.Equal(2, first.Sent.Count);

        var second = Open(saved, epochAfterReload);
        await second.StartAsync();
        await second.Router.SendTextAsync("b", "Private");

        string[] expected = resent ? [$"Private:<{second.Me.LongName}>", "Private:b"] : ["Private:b"];
        Assert.Equal(expected, Log(second));
    }

    [Fact]
    public async Task WithTheSameRelayStart_NamesAreNotSentAgain()
    {
        var rig = new Rig { Epoch = 1 };
        await rig.StartAsync();
        await rig.Identity.UpdateNamesAsync("Me", "ME");
        await rig.Router.SendTextAsync("a", "Private");
        await rig.Router.SendTextAsync("b", "Private");
        await rig.Router.SendTextAsync("c", "Private");

        Assert.Equal(["Private:<Me>", "Private:a", "Private:b", "Private:c"], Log(rig));
    }

    [Fact]
    public async Task WithNoRelayStartKnown_OnlyANameChangeResends()
    {
        var rig = new Rig();
        await rig.StartAsync();
        await rig.Identity.UpdateNamesAsync("Old", "OLD");
        await rig.Router.SendTextAsync("a", "Private");
        await rig.Router.SendTextAsync("b", "Private");
        await rig.Identity.UpdateNamesAsync("New", "NEW");
        await rig.Router.SendTextAsync("c", "Private");
        await rig.Router.SendTextAsync("d", "Private");

        Assert.Equal(["Private:<Old>", "Private:a", "Private:b", "Private:<New>", "Private:c", "Private:d"], Log(rig));
    }

    [Fact]
    public async Task TheFirstPositionAfterARelayRestart_IsPrecededByOurNames_TheNextIsNot()
    {
        var rig = new Rig { Epoch = 1 };
        await rig.StartAsync();
        await rig.Channels.SetBroadcastAsync(1); // Private
        await rig.Identity.UpdateNamesAsync("Me", "ME");
        await rig.Router.SendPositionAsync(47.6, -122.3);
        await rig.Router.SendPositionAsync(47.7, -122.3);
        rig.Epoch = 2;
        await rig.Router.SendPositionAsync(47.8, -122.3);

        Assert.Equal(["Private:<Me>", "Private:pos", "Private:pos", "Private:<Me>", "Private:pos"], Log(rig));
    }

    [Fact]
    public async Task AWaypoint_IsPrecededByOurNames_OncePerRelayStart()
    {
        var rig = new Rig { Epoch = 1 };
        await rig.StartAsync();
        await rig.Identity.UpdateNamesAsync("Me", "ME");
        var draft = new WaypointDraft(0, 45, -93, "Camp", "", 0, false, null, "Private");
        await rig.Router.SendWaypointAsync(draft);
        await rig.Router.SendWaypointAsync(draft);
        rig.Epoch = 2;
        await rig.Router.SendWaypointAsync(draft);

        Assert.Equal(["Private:<Me>", "Private:wp", "Private:wp", "Private:<Me>", "Private:wp"], Log(rig));
    }

    [Fact]
    public async Task AReplacedNamesPacket_DoesNotBlockTheChannel()
    {
        var rig = new Rig { Epoch = 1 };
        await rig.StartAsync();
        await rig.Identity.UpdateNamesAsync("A", "A");
        rig.Offline();
        await rig.Router.SendTextAsync("a", "Private");
        await rig.Identity.UpdateNamesAsync("B", "B");
        await rig.Router.SendTextAsync("b", "Private"); // the waiting names packet is replaced: the first one is never confirmed
        await rig.ReconnectAsync();

        rig.Epoch = 2;
        await rig.Router.SendTextAsync("c", "Private");
        await rig.Identity.UpdateNamesAsync("A", "A"); // the names of the replaced packet
        await rig.Router.SendTextAsync("d", "Private");

        Assert.Equal(["Private:<B>", "Private:a", "Private:b", "Private:<B>", "Private:c", "Private:<A>", "Private:d"], Log(rig));
    }

    [Fact]
    public async Task NamesChangedAndChangedBack_WhileOffline_GoOutAsTheLatest_Once()
    {
        var rig = new Rig { Epoch = 1 };
        await rig.StartAsync();
        await rig.Identity.UpdateNamesAsync("A", "A");
        rig.Offline();
        await rig.Router.SendTextAsync("a", "Private");
        await rig.Identity.UpdateNamesAsync("B", "B");
        await rig.Router.SendTextAsync("b", "Private"); // replaces the waiting names packet
        await rig.Identity.UpdateNamesAsync("A", "A");
        await rig.Router.SendTextAsync("c", "Private"); // replaces it again, back to A
        await rig.ReconnectAsync();
        await rig.Router.SendTextAsync("d", "Private");

        Assert.Equal(["Private:<A>", "Private:a", "Private:b", "Private:c", "Private:d"], Log(rig));
    }

    [Fact]
    public async Task NamesChangedAndChangedBack_WhileTheirPacketIsInFlight_EndWithTheLatestOnTheRelay()
    {
        var rig = new Rig { Epoch = 1 };
        await rig.StartAsync();
        await rig.Identity.UpdateNamesAsync("A", "A");
        // Hold publishes open, so the first names packet stays in flight while the others queue behind it.
        var gate = new TaskCompletionSource();
        rig.Mqtt.Setup(m => m.PublishAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .Callback<string, byte[], IReadOnlyDictionary<string, string>, CancellationToken>((t, p, _, _) => rig.Sent.Add((t, p))).Returns(() => gate.Task);
        await rig.Router.SendTextAsync("a", "Private"); // <A> in flight
        await rig.Identity.UpdateNamesAsync("B", "B");
        await rig.Router.SendTextAsync("b", "Private"); // <B> waits behind it
        await rig.Identity.UpdateNamesAsync("A", "A");
        await rig.Router.SendTextAsync("c", "Private"); // back to A: the waiting <B> must not be the last word
        gate.SetResult();
        for (var i = 0; i < 200 && rig.Router.QueuedCount > 0; i++) await Task.Delay(10);
        await rig.Router.SendTextAsync("d", "Private");
        for (var i = 0; i < 200 && rig.Router.QueuedCount > 0; i++) await Task.Delay(10);

        // <B> was replaced in line; the first <A> was already on its way, so A goes twice, and is what the relay has last.
        Assert.Equal(["Private:<A>", "Private:a", "Private:<A>", "Private:b", "Private:c", "Private:d"], Log(rig));
    }

    [Fact]
    public async Task OldSavedNamesFormat_IsReadAsEmpty()
    {
        var rig = new Rig { Epoch = 1 };
        var me = await rig.Identity.GetAsync();
        // What the old format held for this channel and these names: channel id to names.
        var id = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData([.. "Private"u8, 0, .. rig.Private.Key]).AsSpan(0, 8));
        var old = new Dictionary<string, string> { [id] = $"{MeshPacketCodec.FormatNodeId(me.NodeNum)}|{me.ShortName}|{me.LongName}" };
        rig.Storage.Setup(s => s.GetItemAsync("mesh_channel_names")).ReturnsAsync(System.Text.Json.JsonSerializer.Serialize(old));

        Assert.Empty(await rig.Identity.GetChannelNamesAsync());
        await rig.StartAsync();
        await rig.Router.SendTextAsync("a", "Private");

        Assert.Equal([$"Private:<{me.LongName}>", "Private:a"], Log(rig));
    }

    // ---- C10: NodeInfo requests ----

    private static Data NodeInfoRequest(MeshIdentity from) => MeshPacketCodec.NodeInfoData(from, wantResponse: true);

    [Fact]
    public async Task ANodeInfoRequestToUs_IsAnsweredToTheAsker_OnTheChannelItCameIn()
    {
        var rig = new Rig();
        await rig.StartAsync();
        var asker = Other();
        var request = rig.From(asker, rig.Private, NodeInfoRequest(asker));

        rig.Raise(request);

        var sent = Assert.Single(rig.Sent);
        Assert.StartsWith("msh/US/2/e/Private/", sent.Topic); // not the primary
        var reply = rig.Decode(sent);
        Assert.Equal(PortNum.NodeinfoApp, reply.Data!.Portnum);
        Assert.Equal(asker.NodeNum, reply.Packet.To);
        Assert.Equal(request.Packet.Id, reply.Data.RequestId);
        Assert.False(reply.Data.WantResponse);
        Assert.Equal(rig.Me.PublicKey, User.Parser.ParseFrom(reply.Data.Payload).PublicKey.ToByteArray());
    }

    [Fact]
    public async Task ABroadcastNodeInfoRequest_IsAnsweredLikeOneToUs_ToTheAskerOnTheArrivalChannel()
    {
        var rig = new Rig();
        await rig.StartAsync();
        var asker = Other();
        var request = rig.From(asker, rig.Private, NodeInfoRequest(asker), to: MeshPacketCodec.BroadcastAddress);

        rig.Raise(request);

        var sent = Assert.Single(rig.Sent);
        Assert.StartsWith("msh/US/2/e/Private/", sent.Topic);
        var reply = rig.Decode(sent);
        Assert.Equal(asker.NodeNum, reply.Packet.To);
        Assert.Equal(request.Packet.Id, reply.Data!.RequestId);
    }

    [Fact]
    public async Task ANodeInfoRequest_IsNotAnswered_BeforeWeTakePart_OrAsHistory_OrWhenOld_OrTooOften()
    {
        var rig = new Rig();
        await rig.StartAsync();
        var b = Other();
        rig.Raise(rig.From(b, rig.Private, NodeInfoRequest(b)), relay: DateTime.UtcNow, replayed: true);
        rig.Raise(rig.From(b, rig.Private, NodeInfoRequest(b)), relay: DateTime.UtcNow.AddMinutes(-6));
        Assert.Empty(rig.Sent);

        rig.Raise(rig.From(b, rig.Private, NodeInfoRequest(b)));
        rig.Now = rig.Now.AddMinutes(4);
        rig.Raise(rig.From(b, rig.Private, NodeInfoRequest(b))); // the same node again: the per-node throttle
        Assert.Single(rig.Sent);
    }

    [Fact]
    public async Task ASecondAsker_IsNotAnsweredWithin30Minutes_ButIsAfterwards()
    {
        var rig = new Rig();
        await rig.StartAsync();
        var a = Other();
        var b = Other();
        rig.Raise(rig.From(a, rig.Private, NodeInfoRequest(a)));
        rig.Now = rig.Now.AddMinutes(10);
        rig.Raise(rig.From(b, rig.Public, NodeInfoRequest(b)));
        Assert.Single(rig.Sent);

        rig.Now = rig.Now.AddMinutes(21);
        rig.Raise(rig.From(b, rig.Public, NodeInfoRequest(b)));
        Assert.Equal(2, rig.Sent.Count);
        Assert.StartsWith("msh/US/2/e/LongFast/", rig.Sent[1].Topic);
        Assert.Equal(b.NodeNum, rig.Decode(rig.Sent[1]).Packet.To);
    }

    [Fact]
    public async Task AnAnnounce_DoesNotBlockAReply()
    {
        var rig = new Rig();
        await rig.StartAsync();
        await rig.Router.SendNodeInfoAsync();
        var a = Other();
        rig.Raise(rig.From(a, rig.Private, NodeInfoRequest(a)));
        Assert.Equal(2, rig.Sent.Count);
    }

    [Fact]
    public async Task ARequestBeforeWeTakePart_ConsumesNoThrottle()
    {
        var rig = new Rig(participating: false);
        await rig.StartAsync();
        var a = Other();
        rig.Raise(rig.From(a, rig.Private, NodeInfoRequest(a)));
        Assert.Empty(rig.Sent);

        await rig.Router.SendNodeInfoAsync(); // takes part
        rig.Sent.Clear();
        rig.Raise(rig.From(a, rig.Private, NodeInfoRequest(a)));
        var sent = Assert.Single(rig.Sent);
        Assert.Equal(a.NodeNum, rig.Decode(sent).Packet.To);
    }

    [Fact]
    public async Task OurNodeInfo_IsAnnouncedAgainAfterTheInterval_WhileTakingPartAndConnected()
    {
        var rig = new Rig();
        rig.Router.NodeInfoCheckInterval = TimeSpan.FromMilliseconds(10);
        await rig.StartAsync();
        await Task.Delay(100);
        Assert.Empty(rig.Sent); // not due yet

        rig.Now = rig.Now.AddHours(3).AddSeconds(1);
        await WaitUntil(() => rig.Sent.Count > 0);
        var sent = rig.Sent.ToArray()[0];
        Assert.StartsWith("msh/US/2/e/LongFast/", sent.Topic);
        Assert.Equal(MeshPacketCodec.BroadcastAddress, rig.Decode(sent).Packet.To);
    }

    [Fact]
    public async Task OurNodeInfo_IsNotAnnouncedPeriodically_BeforeWeTakePart()
    {
        var rig = new Rig(participating: false);
        rig.Router.NodeInfoCheckInterval = TimeSpan.FromMilliseconds(10);
        await rig.StartAsync();
        rig.Now = rig.Now.AddHours(4);
        await Task.Delay(150);
        Assert.Empty(rig.Sent);
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        for (var i = 0; i < 200 && !condition(); i++) await Task.Delay(10);
    }

    // ---- D6: recorded channel ----

    [Fact]
    public async Task TheChannelWeHeardANodeOn_IsRecorded_UntilItsNodeInfoSaysBetter()
    {
        var rig = new Rig();
        await rig.StartAsync();
        var node = Other();

        rig.Raise(MeshPacketCodec.BuildChannelPacket("US", node, rig.Public, MeshPacketCodec.TextData("hi")));
        Assert.Equal("LongFast", rig.Nodes.GetRecordedChannel(node.NodeNum));

        rig.Raise(MeshPacketCodec.BuildChannelPacket("US", node, rig.Private, MeshPacketCodec.NodeInfoData(node)));
        Assert.Equal("Private", rig.Nodes.GetRecordedChannel(node.NodeNum));

        // Later traffic on another channel does not move it: the NODEINFO's channel wins, as on a radio.
        rig.Raise(MeshPacketCodec.BuildChannelPacket("US", node, rig.Public, MeshPacketCodec.TextData("again")));
        Assert.Equal("Private", rig.Nodes.GetRecordedChannel(node.NodeNum));
    }

    [Fact]
    public async Task ADirectMessage_RecordsNoChannel()
    {
        var rig = new Rig();
        await rig.StartAsync();
        var node = Other();
        rig.Nodes.UpdateUser(new MeshUser(node.NodeNum, "N", "N", node.PublicKey, "", DateTime.UtcNow));

        rig.Raise(MeshPacketCodec.BuildPkiPacket("US", node, rig.Me.NodeNum, rig.Me.PublicKey, MeshPacketCodec.TextData("dm")));

        Assert.Null(rig.Nodes.GetRecordedChannel(node.NodeNum));
    }

    [Fact]
    public void TheNewestNodeInfoOrdersTheRecordedChannel_NotArrivalOrder()
    {
        var nodes = new NodeService(NullLogger<NodeService>.Instance);
        var t = DateTime.UtcNow;
        MeshUser User(DateTime at) => new(5, "N", "N", null, "", at);

        nodes.UpdateUser(User(t), null, "B");
        nodes.UpdateUser(User(t.AddMinutes(-5)), null, "A"); // history arriving late
        Assert.Equal("B", nodes.GetRecordedChannel(5));

        nodes.UpdateUser(User(t.AddMinutes(1)), null, "C");
        Assert.Equal("C", nodes.GetRecordedChannel(5));
    }

    [Fact]
    public void HeardOn_IsTheFallback_NewestPacketWins_AndNodeInfoOutranksIt()
    {
        var nodes = new NodeService(NullLogger<NodeService>.Instance);
        var t = DateTime.UtcNow;
        nodes.NoteHeardOn(5, "A", t);
        nodes.NoteHeardOn(5, "B", t.AddMinutes(-3)); // older: ignored
        Assert.Equal("A", nodes.GetRecordedChannel(5));
        nodes.NoteHeardOn(5, "B", t.AddMinutes(1));
        Assert.Equal("B", nodes.GetRecordedChannel(5));

        nodes.UpdateUser(new MeshUser(5, "N", "N", null, "", t.AddHours(-1)), null, "C"); // even an old NODEINFO outranks it
        Assert.Equal("C", nodes.GetRecordedChannel(5));
        nodes.NoteHeardOn(5, "D", t.AddHours(1));
        Assert.Equal("C", nodes.GetRecordedChannel(5));
    }

    private sealed class MemoryStorage : IStorageInterop
    {
        public readonly Dictionary<string, string> Items = new();
        public Task<string?> GetItemAsync(string key) => Task.FromResult(Items.TryGetValue(key, out var v) ? v : null);
        public Task SetItemAsync(string key, string value) { Items[key] = value; return Task.CompletedTask; }
    }

    [Fact]
    public async Task TheRecordedChannels_SurviveAReload()
    {
        var storage = new MemoryStorage();
        var a = new NodeService(NullLogger<NodeService>.Instance, storage);
        var t = new DateTime(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);
        a.UpdateUser(new MeshUser(5, "Five", "F", null, "", t), t, "Private"); // named: a saved record
        a.NoteHeardOn(6, "LongFast", t);
        a.UpdateUser(new MeshUser(6, "Six", "S", null, "", t.AddMinutes(-1)), t, null); // no NODEINFO channel: only heard-on
        await a.SaveNowAsync();

        var b = new NodeService(NullLogger<NodeService>.Instance, storage);
        await b.LoadAsync();

        Assert.Equal("Private", b.GetRecordedChannel(5));
        Assert.Equal("LongFast", b.GetRecordedChannel(6));
        // And a newer NODEINFO still replaces the loaded one.
        b.UpdateUser(new MeshUser(5, "Five", "F", null, "", t.AddMinutes(1)), t, "Other");
        Assert.Equal("Other", b.GetRecordedChannel(5));
    }

    [Fact]
    public void RemovingANode_ForgetsItsRecordedChannel()
    {
        var nodes = new NodeService(NullLogger<NodeService>.Instance);
        nodes.NoteHeardOn(5, "A", DateTime.UtcNow);
        nodes.UpdateUser(new MeshUser(5, "N", "N", null, "", DateTime.UtcNow), null, "A");
        nodes.RemoveNode(5);
        Assert.Null(nodes.GetRecordedChannel(5));
    }

    [Fact]
    public async Task ARenamedChannel_CarriesTheRecordedChannels_ThePositions_AndTheWaypoints()
    {
        var rig = new Rig();
        await rig.StartAsync();
        var node = Other();
        rig.Raise(MeshPacketCodec.BuildChannelPacket("US", node, rig.Private, MeshPacketCodec.NodeInfoData(node)));
        rig.Raise(MeshPacketCodec.BuildChannelPacket("US", node, rig.Private, MeshPacketCodec.PositionData(40.0, -75.0)));
        var wp = new Waypoint { Id = 9, LatitudeI = 450000000, LongitudeI = -930000000, Name = "Camp", Expire = int.MaxValue };
        rig.Raise(MeshPacketCodec.BuildChannelPacket("US", node, rig.Private, MeshPacketCodec.WaypointData(wp)));
        rig.Nodes.NoteHeardOn(77, "Private", DateTime.UtcNow);
        Assert.Equal("Private", rig.Nodes.GetPinChannel(node.NodeNum, ["Private"]));

        await rig.Channels.SaveAsync([
            new ChannelConfig("LongFast", "AQ==", 13, PositionRequests: true),
            new ChannelConfig("Secret", PrivatePsk, 11, PositionRequests: true),
        ], ("Private", "Secret"));

        Assert.Equal("Secret", rig.Nodes.GetRecordedChannel(node.NodeNum));
        Assert.Equal("Secret", rig.Nodes.GetRecordedChannel(77));
        Assert.Single(rig.Nodes.GetNodesOnChannels(["Secret"]).Select(p => p.Node));
        Assert.Empty(rig.Nodes.GetNodesOnChannels(["Private"]).Select(p => p.Node));
        Assert.Equal("Secret", rig.Nodes.GetPinChannel(node.NodeNum, ["Secret"]));
        Assert.Equal("Secret", rig.Nodes.GetWaypoint(9)!.Channel);
    }

    [Fact]
    public void ThePositionChannel_IsTheOneOfTheNewestReport()
    {
        var nodes = new NodeService(NullLogger<NodeService>.Instance);
        var t = DateTime.UtcNow;
        NodeStateModel At(DateTime when) => new() { Id = 5, Latitude = 1, Longitude = 1, LastSeen = when, Timestamp = when };
        Assert.Null(nodes.GetPinChannel(5, ["A", "B", "C"]));

        nodes.UpdateLocalNodeList(At(t), "A");
        nodes.UpdateLocalNodeList(At(t.AddMinutes(1)), "B");
        nodes.UpdateLocalNodeList(At(t.AddMinutes(-1)), "C");

        Assert.Equal("B", nodes.GetPinChannel(5, ["A", "B", "C"]));
    }

    // ---- D: requesting ----

    private static async Task<(Rig Rig, MeshIdentity Node)> RigWithNodeOnPrivateAsync(bool participating = true)
    {
        var rig = new Rig(participating);
        await rig.StartAsync();
        var node = Other();
        rig.Nodes.NoteHeardOn(node.NodeNum, "Private", DateTime.UtcNow);
        return (rig, node);
    }

    [Fact]
    public async Task RequestPosition_GoesToTheNode_OnItsRecordedChannel_WithOurPositionAtThatPrecision()
    {
        var (rig, node) = await RigWithNodeOnPrivateAsync();
        rig.Fix();

        var status = await rig.Router.RequestPositionAsync(node.NodeNum);

        Assert.Equal(PositionRequestState.Requested, status.State);
        var sent = Assert.Single(rig.Sent);
        Assert.StartsWith("msh/US/2/e/Private/", sent.Topic);
        var d = rig.Decode(sent);
        Assert.Equal(node.NodeNum, d.Packet.To);
        Assert.Equal(PortNum.PositionApp, d.Data!.Portnum);
        Assert.True(d.Data.WantResponse);
        Assert.Equal(0u, d.Data.RequestId);
        var pos = PositionOf(d);
        Assert.Equal(11u, pos.PrecisionBits);
        Assert.Equal(PositionPrecision.Truncate((int)Math.Round(47.6062 * 1e7), 11), pos.LatitudeI);
        Assert.NotEqual(0u, pos.Time);
        Assert.Equal(PositionRequestState.Requested, rig.Router.GetPositionRequestStatus(node.NodeNum).State);
    }

    [Fact]
    public async Task RequestPosition_WithoutAFix_SendsOnlyTheTime()
    {
        var (rig, node) = await RigWithNodeOnPrivateAsync();

        await rig.Router.RequestPositionAsync(node.NodeNum);

        var pos = PositionOf(rig.Decode(Assert.Single(rig.Sent)));
        Assert.False(pos.HasLatitudeI);
        Assert.False(pos.HasLongitudeI);
        Assert.NotEqual(0u, pos.Time);
    }

    [Fact]
    public async Task RequestPosition_OnAChannelWithBothSwitchesOff_SendsOnlyTheTime()
    {
        var (rig, node) = await RigWithNodeOnPrivateAsync();
        await rig.Channels.SaveAsync([
            new ChannelConfig("LongFast", "AQ==", 13, PositionRequests: true),
            new ChannelConfig("Private", PrivatePsk, 11),
        ]);
        rig.Fix();

        await rig.Router.RequestPositionAsync(node.NodeNum);

        var pos = PositionOf(rig.Decode(Assert.Single(rig.Sent)));
        Assert.False(pos.HasLatitudeI);
    }

    [Fact]
    public async Task RequestPosition_OnABroadcastingChannel_SendsOurPosition()
    {
        var (rig, node) = await RigWithNodeOnPrivateAsync();
        await rig.Channels.SaveAsync([
            new ChannelConfig("LongFast", "AQ==", 13),
            new ChannelConfig("Private", PrivatePsk, 32, BroadcastPosition: true),
        ]);
        rig.Fix();

        await rig.Router.RequestPositionAsync(node.NodeNum);

        var pos = PositionOf(rig.Decode(Assert.Single(rig.Sent)));
        Assert.Equal(32u, pos.PrecisionBits);
        Assert.Equal((int)Math.Round(47.6062 * 1e7), pos.LatitudeI);
    }

    [Fact]
    public async Task RequestPosition_WithNoRecordedChannel_SendsNothing_AndSaysSo()
    {
        var rig = new Rig();
        await rig.StartAsync();

        var status = await rig.Router.RequestPositionAsync(0x4242);

        Assert.Equal(PositionRequestState.NotHeardOnChannel, status.State);
        Assert.Equal("Not heard on a channel yet", PositionRequestText.Message(rig.Router.GetPositionRequestStatus(0x4242)));
        Assert.Empty(rig.Sent);
    }

    [Fact]
    public async Task RequestPosition_OnARemovedChannel_SendsNothing_AndNamesIt_NoFallback()
    {
        var (rig, node) = await RigWithNodeOnPrivateAsync();
        await rig.Channels.SaveAsync([new ChannelConfig("LongFast", "AQ==", 13, PositionRequests: true)]);

        var status = await rig.Router.RequestPositionAsync(node.NodeNum);

        Assert.Equal(new PositionRequestStatus(PositionRequestState.ChannelRemoved, "Private"), status);
        Assert.Equal("Last heard on Private, which you've removed", PositionRequestText.Message(status));
        Assert.Empty(rig.Sent); // not the primary either
    }

    [Fact]
    public async Task RequestPosition_WhileNotConnected_QueuesNothing()
    {
        var (rig, node) = await RigWithNodeOnPrivateAsync();
        rig.Mqtt.SetupGet(m => m.IsConnected).Returns(false);

        var status = await rig.Router.RequestPositionAsync(node.NodeNum);

        Assert.Equal(PositionRequestState.NotConnected, status.State);
        Assert.Empty(rig.Sent);
        Assert.Equal(0, rig.Router.QueuedCount);
    }

    [Fact]
    public async Task RequestPosition_RefusesOurOwnNodeAndBroadcast()
    {
        var (rig, _) = await RigWithNodeOnPrivateAsync();
        await Assert.ThrowsAsync<ArgumentException>(() => rig.Router.RequestPositionAsync(rig.Me.NodeNum));
        await Assert.ThrowsAsync<ArgumentException>(() => rig.Router.RequestPositionAsync(MeshPacketCodec.BroadcastAddress));
    }

    [Fact]
    public async Task RequestPosition_AnnouncesUsFirst_WhenWeHaveNotTakenPartYet()
    {
        var (rig, node) = await RigWithNodeOnPrivateAsync(participating: false);

        await rig.Router.RequestPositionAsync(node.NodeNum);

        var sent = rig.Decoded();
        Assert.Equal(2, sent.Count);
        Assert.Equal(PortNum.NodeinfoApp, sent[0].Data!.Portnum);
        Assert.Equal(PortNum.PositionApp, sent[1].Data!.Portnum);
        Assert.True(sent[1].Data!.WantResponse);
    }

    [Fact]
    public async Task AFailedRequest_DoesNotAnnounceUs()
    {
        var rig = new Rig(participating: false);
        await rig.StartAsync();
        await rig.Router.RequestPositionAsync(0x4242); // no channel known
        Assert.Empty(rig.Sent);
    }

    [Fact]
    public async Task ARequestWithoutAReply_ReadsNoReplyYet_AfterTheDelay()
    {
        var (rig, node) = await RigWithNodeOnPrivateAsync();
        rig.Router.NoReplyDelay = TimeSpan.FromMilliseconds(30);
        var changes = 0;
        rig.Router.OnPositionRequestChanged += () => changes++;

        await rig.Router.RequestPositionAsync(node.NodeNum);
        Assert.Equal(PositionRequestState.Requested, rig.Router.GetPositionRequestStatus(node.NodeNum).State);

        await WaitUntil(() => rig.Router.GetPositionRequestStatus(node.NodeNum).State == PositionRequestState.NoReplyYet);
        Assert.Equal(2, changes);
        Assert.Equal("No reply yet", PositionRequestText.Message(rig.Router.GetPositionRequestStatus(node.NodeNum)));
    }

    [Fact]
    public async Task ASecondRequest_RestartsTheWait_ItsFirstTimerDoesNotExpireIt()
    {
        var (rig, node) = await RigWithNodeOnPrivateAsync();
        rig.Router.NoReplyDelay = TimeSpan.FromMilliseconds(200);
        await rig.Router.RequestPositionAsync(node.NodeNum);
        await Task.Delay(120);
        await rig.Router.RequestPositionAsync(node.NodeNum);
        await Task.Delay(130); // the first timer is over; the second one is not

        Assert.Equal(PositionRequestState.Requested, rig.Router.GetPositionRequestStatus(node.NodeNum).State);
        await WaitUntil(() => rig.Router.GetPositionRequestStatus(node.NodeNum).State == PositionRequestState.NoReplyYet);
    }

    private static MeshPublish NoResponse(Rig rig, MeshIdentity from, MeshChannel channel, uint requestId)
        => rig.From(from, channel, new Data
        {
            Portnum = PortNum.RoutingApp,
            RequestId = requestId,
            Payload = new Routing { ErrorReason = Routing.Types.Error.NoResponse }.ToByteString(),
        });

    private static uint RequestIdOf(Rig rig) => rig.Decode(rig.Sent[^1]).Packet.Id;

    [Fact]
    public async Task ANoResponseError_ForOurRequest_ReadsNoPositionReturned()
    {
        var (rig, node) = await RigWithNodeOnPrivateAsync();
        await rig.Router.RequestPositionAsync(node.NodeNum);
        var changed = 0;
        rig.Router.OnPositionRequestChanged += () => changed++;

        rig.Raise(NoResponse(rig, node, rig.Private, RequestIdOf(rig)));

        Assert.Equal("No position returned", PositionRequestText.Message(rig.Router.GetPositionRequestStatus(node.NodeNum)));
        Assert.Equal(1, changed);
    }

    [Fact]
    public async Task ANoResponseError_ForAnotherRequest_OrFromAnotherNode_ChangesNothing()
    {
        var (rig, node) = await RigWithNodeOnPrivateAsync();
        await rig.Router.RequestPositionAsync(node.NodeNum);
        var id = RequestIdOf(rig);

        rig.Raise(NoResponse(rig, node, rig.Private, id + 1));          // not our request
        rig.Raise(NoResponse(rig, Other(), rig.Private, id));            // someone else's answer
        rig.Raise(rig.From(node, rig.Private, new Data { Portnum = PortNum.RoutingApp, RequestId = id, Payload = new Routing { ErrorReason = Routing.Types.Error.None }.ToByteString() }));

        Assert.Equal(PositionRequestState.Requested, rig.Router.GetPositionRequestStatus(node.NodeNum).State);
    }

    [Fact]
    public async Task ANoResponse_ReachingUsOnAnotherChannel_StillMatchesByRequestId()
    {
        var (rig, node) = await RigWithNodeOnPrivateAsync();
        await rig.Router.RequestPositionAsync(node.NodeNum);

        rig.Raise(NoResponse(rig, node, rig.Public, RequestIdOf(rig)));

        Assert.Equal(PositionRequestState.NoPositionReturned, rig.Router.GetPositionRequestStatus(node.NodeNum).State);
    }

    [Fact]
    public async Task AReplyWithTheRequestId_OnAnyChannel_UpdatesTheNode_AndClearsTheMessage()
    {
        var (rig, node) = await RigWithNodeOnPrivateAsync();
        await rig.Router.RequestPositionAsync(node.NodeNum);
        var id = RequestIdOf(rig);

        // Answered on another channel than we asked on.
        rig.Raise(rig.From(node, rig.Public, MeshPacketCodec.PositionData(40.0, -75.0, null, DateTimeOffset.UtcNow, 13, requestId: id)));

        Assert.Equal(PositionRequestState.None, rig.Router.GetPositionRequestStatus(node.NodeNum).State);
        Assert.Null(PositionRequestText.Message(rig.Router.GetPositionRequestStatus(node.NodeNum)));
        Assert.Equal(40.0, Assert.Single(rig.Nodes.GetNodes()).Latitude, 0); // rounded to 13 bits
    }

    [Fact]
    public async Task AReplyAfterNoReplyYet_OrNoPositionReturned_ClearsTheMessageToo()
    {
        var (rig, node) = await RigWithNodeOnPrivateAsync();
        rig.Router.NoReplyDelay = TimeSpan.FromMilliseconds(20);
        await rig.Router.RequestPositionAsync(node.NodeNum);
        var id = RequestIdOf(rig);
        await WaitUntil(() => rig.Router.GetPositionRequestStatus(node.NodeNum).State == PositionRequestState.NoReplyYet);

        rig.Raise(rig.From(node, rig.Private, MeshPacketCodec.PositionData(40.0, -75.0, null, DateTimeOffset.UtcNow, 11, requestId: id)));
        Assert.Equal(PositionRequestState.None, rig.Router.GetPositionRequestStatus(node.NodeNum).State);

        await rig.Router.RequestPositionAsync(node.NodeNum);
        rig.Raise(NoResponse(rig, node, rig.Private, RequestIdOf(rig)));
        Assert.Equal(PositionRequestState.NoPositionReturned, rig.Router.GetPositionRequestStatus(node.NodeNum).State);
        rig.Raise(rig.From(node, rig.Private, MeshPacketCodec.PositionData(41.0, -75.0, null, DateTimeOffset.UtcNow, 11, requestId: RequestIdOf(rig))));
        Assert.Equal(PositionRequestState.None, rig.Router.GetPositionRequestStatus(node.NodeNum).State);
    }

    [Fact]
    public async Task ANewerPositionFromTheNode_ClearsTheMessage_AnOlderOneDoesNot()
    {
        var (rig, node) = await RigWithNodeOnPrivateAsync();
        await rig.Router.RequestPositionAsync(node.NodeNum);

        // History from before the request (stored by the relay earlier): not an answer.
        rig.Raise(rig.From(node, rig.Private, MeshPacketCodec.PositionData(40.0, -75.0, null, DateTimeOffset.UtcNow.AddMinutes(-3), 11)),
            relay: DateTime.UtcNow.AddMinutes(-3), replayed: true);
        Assert.Equal(PositionRequestState.Requested, rig.Router.GetPositionRequestStatus(node.NodeNum).State);

        // The node's own periodic position, after the request, without our request id.
        rig.Now += TimeSpan.FromSeconds(6);
        rig.Raise(rig.From(node, rig.Private, MeshPacketCodec.PositionData(40.1, -75.0, null, DateTimeOffset.UtcNow.AddSeconds(5), 11),
            to: MeshPacketCodec.BroadcastAddress), relay: DateTime.UtcNow.AddSeconds(5));
        Assert.Equal(PositionRequestState.None, rig.Router.GetPositionRequestStatus(node.NodeNum).State);
    }

    [Fact]
    public async Task ARequestRepeatedWhileQueued_StillMatchesAReplyToTheEarlierOne()
    {
        var (rig, node) = await RigWithNodeOnPrivateAsync();
        await rig.Router.RequestPositionAsync(node.NodeNum);
        var first = RequestIdOf(rig);
        await rig.Router.RequestPositionAsync(node.NodeNum);
        Assert.NotEqual(first, RequestIdOf(rig));

        rig.Raise(rig.From(node, rig.Private, MeshPacketCodec.PositionData(40.0, -75.0, null, DateTimeOffset.UtcNow, 11, requestId: first)));

        Assert.Equal(PositionRequestState.None, rig.Router.GetPositionRequestStatus(node.NodeNum).State);
    }

    [Fact]
    public void TheRequestMessages_AreTheAgreedWords()
    {
        Assert.Null(PositionRequestText.Message(PositionRequestStatus.None));
        Assert.Equal("Requested", PositionRequestText.Message(new(PositionRequestState.Requested)));
        Assert.Equal("Not heard on a channel yet", PositionRequestText.Message(new(PositionRequestState.NotHeardOnChannel)));
        Assert.Equal("Last heard on Hikers, which you've removed", PositionRequestText.Message(new(PositionRequestState.ChannelRemoved, "Hikers")));
        Assert.Equal("Not connected", PositionRequestText.Message(new(PositionRequestState.NotConnected)));
        Assert.Equal("No position returned", PositionRequestText.Message(new(PositionRequestState.NoPositionReturned)));
        Assert.Equal("No reply yet", PositionRequestText.Message(new(PositionRequestState.NoReplyYet)));

        Assert.False(PositionRequestText.IsProblem(new(PositionRequestState.Requested)));
        Assert.True(PositionRequestText.IsProblem(new(PositionRequestState.NoReplyYet)));
    }

    // ---- D7: user info ----

    [Fact]
    public async Task RequestUserInfo_GoesOnTheRecordedChannel_NotThePrimary()
    {
        var (rig, node) = await RigWithNodeOnPrivateAsync();

        await rig.Router.RequestUserInfoAsync(node.NodeNum);

        var sent = Assert.Single(rig.Sent);
        Assert.StartsWith("msh/US/2/e/Private/", sent.Topic);
        Assert.Equal(node.NodeNum, rig.Decode(sent).Packet.To);
    }

    [Fact]
    public async Task RequestUserInfo_FailsLikeARequestPosition_AndSendsNothing()
    {
        var (rig, node) = await RigWithNodeOnPrivateAsync();

        var none = await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Router.RequestUserInfoAsync(0x4242));
        Assert.Equal("Not heard on a channel yet", none.Message);

        rig.Mqtt.SetupGet(m => m.IsConnected).Returns(false);
        var offline = await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Router.RequestUserInfoAsync(node.NodeNum));
        Assert.Equal("Not connected", offline.Message);

        rig.Mqtt.SetupGet(m => m.IsConnected).Returns(true);
        await rig.Channels.SaveAsync([new ChannelConfig("LongFast", "AQ==", 13)]);
        var removed = await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Router.RequestUserInfoAsync(node.NodeNum));
        Assert.Equal("Last heard on Private, which you've removed", removed.Message);

        Assert.Empty(rig.Sent);
    }

    // ---- W1, W4: waypoint channels ----

    private static Waypoint SentWaypoint(Rig rig, int index = -1)
    {
        var d = rig.Decode(index < 0 ? rig.Sent[^1] : rig.Sent[index]);
        Assert.Equal(PortNum.WaypointApp, d.Data!.Portnum);
        return Waypoint.Parser.ParseFrom(d.Data.Payload);
    }

    [Fact]
    public async Task ANewWaypoint_GoesOnTheChosenChannel_AndRecordsIt()
    {
        var rig = new Rig();
        await rig.StartAsync();

        var id = await rig.Router.SendWaypointAsync(new WaypointDraft(0, 45, -93, "Camp", "", 0, false, null, "Private"));

        Assert.Equal([$"Private:<{rig.Me.LongName}>", "Private:wp"], Log(rig));
        Assert.Equal("Private", rig.Nodes.GetWaypoint(id)!.Channel);
    }

    [Fact]
    public async Task ANewWaypoint_WithNoChannel_GoesOnThePrimary_AnUnknownOneIsRefused()
    {
        var rig = new Rig();
        await rig.StartAsync();

        var id = await rig.Router.SendWaypointAsync(new WaypointDraft(0, 45, -93, "Camp", "", 0, false, null));
        Assert.StartsWith("msh/US/2/e/LongFast/", Assert.Single(rig.Sent).Topic);
        Assert.Equal("LongFast", rig.Nodes.GetWaypoint(id)!.Channel);

        await Assert.ThrowsAsync<ArgumentException>(() => rig.Router.SendWaypointAsync(new WaypointDraft(0, 45, -93, "X", "", 0, false, null, "Nowhere")));
        Assert.Single(rig.Sent);
    }

    [Fact]
    public async Task AnEditAndADelete_GoOnTheChannelTheWaypointWasMadeOn_WhateverTheDraftSays()
    {
        var rig = new Rig();
        await rig.StartAsync();
        var id = await rig.Router.SendWaypointAsync(new WaypointDraft(0, 45, -93, "Camp", "", 0, false, null, "Private"));
        rig.Sent.Clear();

        await rig.Router.SendWaypointAsync(new WaypointDraft(id, 45.5, -93, "Camp 2", "", 0, false, null, "LongFast"));
        Assert.StartsWith("msh/US/2/e/Private/", Assert.Single(rig.Sent).Topic);
        Assert.Equal("Private", rig.Nodes.GetWaypoint(id)!.Channel);

        rig.Sent.Clear();
        await rig.Router.DeleteWaypointAsync(id);
        Assert.StartsWith("msh/US/2/e/Private/", Assert.Single(rig.Sent).Topic);
        Assert.Equal(1u, SentWaypoint(rig).Expire);
    }

    [Fact]
    public async Task AWaypointWithNoRecordedChannel_IsEditedAndDeletedOnThePrimary()
    {
        var rig = new Rig();
        await rig.StartAsync();
        rig.Nodes.UpdateWaypoint(new MeshWaypoint(5, rig.Me.NodeNum, 45, -93, "Old", "", 0x1F4CD, null, DateTime.UtcNow.AddMinutes(-1)));

        await rig.Router.SendWaypointAsync(new WaypointDraft(5, 45, -93, "Edited", "", 0, false, null));
        Assert.StartsWith("msh/US/2/e/LongFast/", Assert.Single(rig.Sent).Topic);

        rig.Sent.Clear();
        await rig.Router.DeleteWaypointAsync(5);
        Assert.StartsWith("msh/US/2/e/LongFast/", Assert.Single(rig.Sent).Topic);
    }

    [Fact]
    public async Task AWaypointOnARemovedChannel_CannotBeEditedOrDeleted()
    {
        var rig = new Rig();
        await rig.StartAsync();
        var id = await rig.Router.SendWaypointAsync(new WaypointDraft(0, 45, -93, "Camp", "", 0, false, null, "Private"));
        await rig.Channels.SaveAsync([new ChannelConfig("LongFast", "AQ==", 13)]);
        rig.Sent.Clear();

        await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Router.SendWaypointAsync(new WaypointDraft(id, 45, -93, "Camp", "", 0, false, null)));
        await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Router.DeleteWaypointAsync(id));
        Assert.Empty(rig.Sent);
    }
}
