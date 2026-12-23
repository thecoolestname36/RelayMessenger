using Meshtastic.Protobufs;
using Moq;
using RelayMessenger.Client.Interops;
using RelayMessenger.Client.Services;
using RelayMessenger.Client.Services.Direct;
using RelayMessenger.Client.Services.Mesh;
using RelayMessenger.Shared.Services;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

/// <summary>Sharing a location in a DM (docs/location-share-plan.md): what is sent in each mode, and what a position that came in a DM does.</summary>
public class MessageRouterLocationTests
{
    private static readonly MeshChannel Chan = MeshChannel.FromBase64("LongFast", "AQ==");
    private static readonly GeoPosition Fix = new(40.123456, -75.654321, null);
    private readonly FakeRelay _relay = new();

    private Task<DirectPeer> PeerAsync(string name, bool announced = true) => DirectPeer.StartAsync(_relay, name, null, null, announced);

    /// <summary>Two apps in Broadcast mode (no Direct yet), each with the other's key, the conversation open.</summary>
    private async Task<(DirectPeer A, DirectPeer B)> BroadcastPairAsync()
    {
        var a = await PeerAsync("Ann");
        var b = await PeerAsync("Bob");
        a.Know(b, seen: false); b.Know(a, seen: false);
        a.OpenThread(b); b.OpenThread(a);
        Assert.Equal(DeliveryMode.Broadcast, a.Delivery.ModeOf(b.Me.NodeNum));
        return (a, b);
    }

    private async Task<(DirectPeer A, DirectPeer B)> DirectPairAsync()
    {
        var a = await PeerAsync("Ann");
        var b = await PeerAsync("Bob");
        a.Know(b); b.Know(a);
        a.OpenThread(b); b.OpenThread(a);
        Assert.Equal(DeliveryMode.Direct, a.Delivery.ModeOf(b.Me.NodeNum));
        return (a, b);
    }

    private static DecodedMeshPacket Decode(DirectPeer from, DirectPeer to, (string Topic, byte[] Payload) p)
        => MeshPacketCodec.TryDecode(p.Payload, [Chan], to.Me, _ => from.Me.PublicKey)!;

    private static Position PositionOf(DecodedMeshPacket d) => Position.Parser.ParseFrom(d.Data!.Payload);

    private static List<(string Topic, byte[] Payload)> Published(DirectPeer p) { lock (p.MeshPublished) return p.MeshPublished.ToList(); }

    private static MeshDelivery Pki(DirectPeer from, DirectPeer to, Data data, DateTime at, bool replayed = false)
    {
        var pub = MeshPacketCodec.BuildPkiPacket("US", from.Me, to.Me.NodeNum, to.Me.PublicKey, data, wantAck: data.Portnum == PortNum.TextMessageApp);
        return new MeshDelivery(pub.Topic, pub.Payload, at, replayed);
    }

    private static List<ChannelPosition> DmPositions(DirectPeer p) => p.Nodes.GetNodesOnChannels([]);

    private static void DeliverText(DirectPeer to, DirectPeer from, WebText text, uint? id = null)
    {
        var (topic, payload, _) = to.Seal(from.Me, WebTopic.Text, ServicesJson.Serialize(text), id);
        to.DeliverWeb(topic, payload);
    }

    // ---- Sending ----

    [Fact]
    public async Task ABroadcastShare_IsExactlyTwoPkiPackets_ThePositionFirstWithNoAckAndNoResponse_ThenTheText()
    {
        var (a, b) = await BroadcastPairAsync();

        await a.Router.SendLocationAsync(b.Me.NodeNum, Fix, precise: true);
        await DirectPeer.UntilAsync(() => Published(a).Count >= 2);
        await DirectPeer.QuietAsync();

        var sent = Published(a);
        Assert.Equal(2, sent.Count);
        Assert.All(sent, p => Assert.Contains("/PKI/", p.Topic));
        var position = Decode(a, b, sent[0]);
        Assert.Equal(PortNum.PositionApp, position.Data!.Portnum);
        Assert.False(position.Packet.WantAck);
        Assert.False(position.Data.WantResponse);
        var pos = PositionOf(position);
        Assert.Equal(32u, pos.PrecisionBits);
        Assert.Equal((int)Math.Round(Fix.Latitude * 1e7), pos.LatitudeI);
        var text = Decode(a, b, sent[1]);
        Assert.Equal(PortNum.TextMessageApp, text.Data!.Portnum);
        Assert.True(text.Packet.WantAck);
        Assert.Equal(LocationShare.Text(a.Me.NodeNum), text.Data.Payload.ToStringUtf8());
        var shown = Assert.Single(a.Thread(b));
        Assert.Equal((LocationShare.Text(a.Me.NodeNum), true), (shown.Text, shown.IsOutgoing));
    }

    [Theory]
    [InlineData(PositionPrecision.Precise, 13)] // a precise channel never makes a share precise
    [InlineData(16, 16)] // an approximate channel gives its own bits
    public async Task ABroadcastShare_NotPrecise_GoesOutAtTheApproximateBits(int channelBits, int expected)
    {
        var (a, b) = await BroadcastPairAsync();
        var channel = a.Router.Channels.BroadcastChannel!;
        // A channel on the public key is capped at 15 bits on the wire; a private key lets a precise channel be precise.
        const string privateKey = "AAECAwQFBgcICQoLDA0ODw==";
        await a.Router.Channels.SaveAsync(a.Router.Channels.Configs.Select(c => c.Name == channel.Name ? c with { Psk = privateKey, PositionPrecision = channelBits } : c));

        await a.Router.SendLocationAsync(b.Me.NodeNum, Fix, precise: false);
        await DirectPeer.UntilAsync(() => Published(a).Count(p => p.Topic.Contains("/PKI/")) >= 2);

        var pos = PositionOf(Decode(a, b, Published(a).First(p => p.Topic.Contains("/PKI/")))); // (our NodeInfo goes first on a channel with another key)
        Assert.Equal((uint)expected, pos.PrecisionBits);
        Assert.Equal(PositionPrecision.Truncate((int)Math.Round(Fix.Longitude * 1e7), expected), pos.LongitudeI);
    }

    [Fact]
    public async Task ABroadcastShare_ToARadioThatDoesNotKnowUs_SendsOurNodeInfoFirst_ThenOnlyThePkiPair()
    {
        var a = await PeerAsync("Ann", announced: false);
        var b = await PeerAsync("Bob");
        a.Know(b, seen: false); a.OpenThread(b);

        await a.Router.SendLocationAsync(b.Me.NodeNum, Fix, precise: true);
        await DirectPeer.UntilAsync(() => Published(a).Count >= 3);
        await DirectPeer.QuietAsync();

        var sent = Published(a);
        Assert.Equal(3, sent.Count);
        Assert.Equal(PortNum.NodeinfoApp, MeshPacketCodec.TryDecode(sent[0].Payload, [Chan])!.Data!.Portnum);
        Assert.Contains("/PKI/", sent[1].Topic);
        Assert.Contains("/PKI/", sent[2].Topic);
    }

    [Fact]
    public async Task ADirectShare_IsOneSealedText_WithThePositionRoundedAndTimed_AndNothingOnTheMesh()
    {
        var (a, b) = await DirectPairAsync();
        var before = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        await a.Router.SendLocationAsync(b.Me.NodeNum, Fix, precise: false);
        await DirectPeer.UntilAsync(() => a.Sent(WebTopic.Text).Count == 1);
        await DirectPeer.QuietAsync();

        var text = WebMessage.ReadText(Assert.Single(a.Sent(WebTopic.Text)).Content)!;
        Assert.Equal(LocationShare.Text(a.Me.NodeNum), text.Text);
        var position = text.Position!;
        var bits = LocationShare.ApproximateBits(a.Router.Channels.BroadcastChannel);
        Assert.Equal(bits, position.PrecisionBits);
        Assert.Equal(Position.Parser.ParseFrom(MeshPacketCodec.PositionData(Fix.Latitude, Fix.Longitude, null, null, bits).Payload).LatitudeI, position.LatitudeI);
        Assert.InRange(position.Time, before - 5, DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 5); // a VM's clock may step a little
        Assert.Empty(a.MeshPublished);
        Assert.Empty(b.MeshPublished);
        Assert.Single(a.Thread(b));
    }

    [Fact]
    public async Task WritingAShareToARequest_ApprovesIt_AsAnyTextDoes()
    {
        var sam = await PeerAsync("Sam");
        var mia = await PeerAsync("Mia");
        sam.Know(mia);
        await sam.Router.SendDirectTextAsync(mia.Me.NodeNum, "hello");
        await DirectPeer.UntilAsync(() => mia.Router.IsRequest(sam.Me.NodeNum));

        await mia.Router.SendLocationAsync(sam.Me.NodeNum, Fix, precise: true);

        Assert.False(mia.Router.IsRequest(sam.Me.NodeNum));
        Assert.Contains(mia.Thread(sam), m => m.IsOutgoing && m.Text == LocationShare.Text(mia.Me.NodeNum));
    }

    [Fact]
    public async Task AShare_ToAPeerWhoseKeyIsNotKnown_Throws_AsATextDoes()
    {
        var a = await PeerAsync("Ann");
        await Assert.ThrowsAsync<InvalidOperationException>(() => a.Router.SendLocationAsync(0x12345678, Fix, precise: true));
    }

    [Fact]
    public async Task ResendingAFailedBroadcastShare_SendsOnlyItsText_NeverThePositionAgain()
    {
        var (a, b) = await BroadcastPairAsync();
        a.Mqtt.Setup(m => m.PublishAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<CancellationToken>())).ThrowsAsync(new ArgumentException("rejected"));
        await a.Router.SendLocationAsync(b.Me.NodeNum, Fix, precise: true);
        var message = a.Thread(b).Single();
        await DirectPeer.UntilAsync(() => a.Router.IsFailed(message));
        Assert.Empty(a.MeshPublished);
        a.Mqtt.Setup(m => m.PublishAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .Returns((string topic, byte[] payload, IReadOnlyDictionary<string, string> _, CancellationToken _) => { lock (a.MeshPublished) a.MeshPublished.Add((topic, payload)); return Task.CompletedTask; });

        Assert.True(await a.Router.ResendAsync(message));
        await DirectPeer.UntilAsync(() => Published(a).Count >= 1);
        await DirectPeer.QuietAsync();

        var sent = Assert.Single(Published(a));
        var resent = Decode(a, b, sent);
        Assert.Equal(PortNum.TextMessageApp, resent.Data!.Portnum);
        Assert.Equal(LocationShare.Text(a.Me.NodeNum), resent.Data.Payload.ToStringUtf8());
    }

    // ---- Receiving: Broadcast ----

    [Fact]
    public async Task ABroadcastShare_ArrivesAsAPositionFromADm_OnTheMapWhateverIsChecked()
    {
        var (a, b) = await BroadcastPairAsync();

        await a.Router.SendLocationAsync(b.Me.NodeNum, Fix, precise: true);
        await DirectPeer.UntilAsync(() => DmPositions(b).Count == 1);

        var seen = Assert.Single(DmPositions(b));
        Assert.Equal((a.Me.NodeNum, null), (seen.Node.Id, seen.Channel));
        Assert.Equal(Fix.Latitude, seen.Node.Latitude, 6);
        Assert.Equal(32, seen.Node.PrecisionBits);
    }

    [Fact]
    public async Task OurOwnPositionPacket_ComingBack_IsNotRecorded()
    {
        var (a, b) = await BroadcastPairAsync();
        var pub = MeshPacketCodec.BuildPkiPacket("US", a.Me, b.Me.NodeNum, b.Me.PublicKey, MeshPacketCodec.PositionData(Fix.Latitude, Fix.Longitude));

        a.Mqtt.Raise(m => m.RawMessageReceived += null, new MeshDelivery(pub.Topic, pub.Payload, DateTime.UtcNow, false));
        await DirectPeer.QuietAsync();

        Assert.Empty(DmPositions(a));
        Assert.Empty(a.Nodes.GetNodes());
    }

    [Fact]
    public async Task APagedBroadcastShare_RecordsThePosition_AndPublishesNothingAtAll()
    {
        var (a, b) = await BroadcastPairAsync();
        var old = DateTime.UtcNow.AddHours(-2);
        var position = Pki(a, b, MeshPacketCodec.PositionData(Fix.Latitude, Fix.Longitude, null, new DateTimeOffset(old), 32), old, replayed: true);
        var text = Pki(a, b, MeshPacketCodec.TextData(LocationShare.Text(a.Me.NodeNum)), old, replayed: true);

        await b.Router.HandleReplayedAsync(position.Topic, position.Payload, old);
        await b.Router.HandleReplayedAsync(text.Topic, text.Payload, old);

        var seen = Assert.Single(DmPositions(b));
        Assert.Equal(Fix.Longitude, seen.Node.Longitude, 6);
        Assert.Single(b.Thread(a));
        Assert.Empty(b.MeshPublished);
        Assert.Empty(b.WebPublished);
    }

    // ---- Receiving: Direct ----

    private static WebText Shared(int latI, int lonI, long time, string text = "@!x shared their location")
        => new(text, 1, "Ann", "Ann", Position: new WebPosition(latI, lonI, 32, time));

    private static long Now => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    [Fact]
    public async Task ADirectShare_IsRecordedAsADmPosition_OnceItsTextIsShown()
    {
        var (a, b) = await DirectPairAsync();

        await a.Router.SendLocationAsync(b.Me.NodeNum, Fix, precise: true);
        await DirectPeer.UntilAsync(() => DmPositions(b).Count == 1);

        Assert.Single(b.Thread(a));
        var seen = Assert.Single(DmPositions(b));
        Assert.Equal((a.Me.NodeNum, null), (seen.Node.Id, seen.Channel));
        Assert.Equal(Fix.Latitude, seen.Node.Latitude, 6);
        Assert.Equal(Fix.Longitude, seen.Node.Longitude, 6);
    }

    [Fact]
    public async Task OurOwnDirectShare_ComingBackFromOurDevice_MarksOurTextAndRecordsNoPositionOnThePeer()
    {
        var (a, b) = await DirectPairAsync();

        await a.Router.SendLocationAsync(b.Me.NodeNum, Fix, precise: true);
        await DirectPeer.UntilAsync(() => DmPositions(b).Count == 1);
        await DirectPeer.QuietAsync();

        Assert.Single(a.Thread(b)); // the echo is the same message
        // The echo puts our position on nobody: the only one Ann holds is her own, recorded when she sent it.
        Assert.Equal(a.Me.NodeNum, Assert.Single(DmPositions(a)).Node.Id);
        Assert.Null(a.Nodes.GetPositionSource(b.Me.NodeNum));
    }

    [Fact]
    public async Task ADirectShare_WhileARequestWaits_IsNotRecorded_NorLaterOnApproval()
    {
        var sam = await PeerAsync("Sam");
        var mia = await PeerAsync("Mia");
        sam.Know(mia);

        await sam.Router.SendLocationAsync(mia.Me.NodeNum, Fix, precise: true);
        await DirectPeer.UntilAsync(() => mia.Router.IsRequest(sam.Me.NodeNum));
        await DirectPeer.QuietAsync();
        Assert.Empty(DmPositions(mia));

        await mia.Router.ApproveRequestAsync(sam.Me.NodeNum);
        await DirectPeer.QuietAsync();
        Assert.Empty(DmPositions(mia));
    }

    [Fact]
    public async Task ADirectShare_UnderAnotherKeyThanTheOneOnRecord_IsNotRecorded()
    {
        var a = await PeerAsync("Ann");
        var b = await PeerAsync("Bob");
        b.Nodes.RecordContact(a.Me.NodeNum, MeshPacketCodecTests.NewIdentity().PublicKey, "Ann", "Ann", _relay.Next());
        b.OpenThread(a);

        DeliverText(b, a, Shared(401234567, -756543210, Now));
        await DirectPeer.QuietAsync();

        Assert.Empty(b.Thread(a));
        Assert.Empty(DmPositions(b));
    }

    [Fact]
    public async Task ADirectShareAtZeroZero_IsShownButNoPositionIsRecorded()
    {
        var (a, b) = await DirectPairAsync();

        DeliverText(b, a, Shared(0, 0, Now));
        await DirectPeer.UntilAsync(() => b.Thread(a).Count == 1);
        await DirectPeer.QuietAsync();

        Assert.Empty(DmPositions(b));
    }

    [Fact]
    public async Task ADirectShareTimedInTheFuture_IsClampedToNow()
    {
        var (a, b) = await DirectPairAsync();

        DeliverText(b, a, Shared(401234567, -756543210, Now + 86400));
        await DirectPeer.UntilAsync(() => DmPositions(b).Count == 1);

        Assert.True(Assert.Single(DmPositions(b)).Node.Timestamp < DateTime.UtcNow.AddMinutes(1)); // not the day ahead (a VM's clock may step back a little)
    }

    [Fact]
    public async Task APagedDirectShare_RecordsThePosition_AndPublishesNothingAtAll()
    {
        var (a, b) = await DirectPairAsync();
        var old = DateTime.UtcNow.AddDays(-60);
        var (topic, payload, _) = b.Seal(a.Me, WebTopic.Text, ServicesJson.Serialize(Shared(401234567, -756543210, new DateTimeOffset(old).ToUnixTimeSeconds())));

        await b.ReplayWebAsync(topic, payload, old);

        Assert.Single(DmPositions(b));
        Assert.Single(b.Thread(a));
        Assert.Empty(b.MeshPublished);
        Assert.Empty(b.WebPublished);
    }

    // ---- A Direct share sent again keeps its position ----

    private static WebPosition RoundedFix(int bits)
    {
        var p = Position.Parser.ParseFrom(MeshPacketCodec.PositionData(Fix.Latitude, Fix.Longitude, null, null, bits).Payload);
        return new WebPosition(p.LatitudeI, p.LongitudeI, bits, 0);
    }

    [Fact]
    public async Task ResendingADirectShareTheRelayNeverTook_CarriesItsPosition_UnderTheNewId()
    {
        var (a, b) = await DirectPairAsync();
        a.WebDm = WebDmStatus.Unproven; // the relay takes no web/ message of this connection: given up without a try
        var before = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        await a.Router.SendLocationAsync(b.Me.NodeNum, Fix, precise: true);
        var failed = a.Thread(b).Single();
        await DirectPeer.UntilAsync(() => a.Router.IsFailed(failed));
        Assert.Empty(a.WebPublished);
        a.WebDm = WebDmStatus.Ready;

        Assert.True(await a.Router.ResendAsync(failed));
        await DirectPeer.UntilAsync(() => DmPositions(b).Count == 1);

        var resent = a.Thread(b).Single();
        Assert.NotEqual(failed.PacketId, resent.PacketId); // refused: a new message
        var sent = Assert.Single(a.Sent(WebTopic.Text));
        Assert.Equal(resent.PacketId, sent.Id);
        var text = WebMessage.ReadText(sent.Content)!;
        Assert.Equal(LocationShare.Text(a.Me.NodeNum), text.Text);
        Assert.Equal(RoundedFix(32) with { Time = text.Position!.Time }, text.Position);
        Assert.InRange(text.Position.Time, before - 5, DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 5); // the time of the share (a VM's clock may step a little)
        // Bob has what the words say: the share, and where.
        Assert.True(ConversationService.IsShare(b.Thread(a).Single()));
        Assert.Equal(Fix.Latitude, DmPositions(b).Single().Node.Latitude, 6);
    }

    [Fact]
    public async Task ADirectShareGivenUpTwice_StillCarriesItsPosition()
    {
        var (a, b) = await DirectPairAsync();
        a.WebDm = WebDmStatus.Unproven;
        await a.Router.SendLocationAsync(b.Me.NodeNum, Fix, precise: false);
        await DirectPeer.UntilAsync(() => a.Router.IsFailed(a.Thread(b).Single()));
        Assert.True(await a.Router.ResendAsync(a.Thread(b).Single())); // refused again, under a new id
        await DirectPeer.UntilAsync(() => a.Router.IsFailed(a.Thread(b).Single()));
        a.WebDm = WebDmStatus.Ready;

        Assert.True(await a.Router.ResendAsync(a.Thread(b).Single()));
        await DirectPeer.UntilAsync(() => DmPositions(b).Count == 1);

        var bits = LocationShare.ApproximateBits(a.Router.Channels.BroadcastChannel);
        var position = WebMessage.ReadText(Assert.Single(a.Sent(WebTopic.Text)).Content)!.Position!;
        Assert.Equal(RoundedFix(bits) with { Time = position.Time }, position);
    }

    [Fact]
    public async Task ABroadcastShare_ResentOnceTheUserSendsDirect_GoesAsOneSealedTextWithItsPosition()
    {
        var (a, b) = await BroadcastPairAsync();
        a.Mqtt.Setup(m => m.PublishAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<CancellationToken>())).ThrowsAsync(new ArgumentException("rejected"));
        await a.Router.SendLocationAsync(b.Me.NodeNum, Fix, precise: true);
        var failed = a.Thread(b).Single();
        await DirectPeer.UntilAsync(() => a.Router.IsFailed(failed));
        a.Know(b); b.Know(a); // both are seen on the web app, which changes nothing by itself
        Assert.Equal(DeliveryMode.Broadcast, a.Delivery.ModeOf(b.Me.NodeNum));
        Assert.True(await a.Router.ChooseDirectAsync(ConversationKey.ForDirect(b.Me.NodeNum)));

        Assert.True(await a.Router.ResendAsync(failed));
        await DirectPeer.UntilAsync(() => DmPositions(b).Count == 1);

        Assert.Empty(a.MeshPublished); // nothing on the mesh
        var position = WebMessage.ReadText(Assert.Single(a.Sent(WebTopic.Text)).Content)!.Position!;
        Assert.Equal(RoundedFix(32) with { Time = position.Time }, position);
        Assert.Equal(DeliveryMode.Direct, a.Thread(b).Single().Mode);
    }

    [Fact]
    public async Task ResendingAnOrdinaryDirectText_CarriesNoPosition()
    {
        var (a, b) = await DirectPairAsync();
        a.WebDm = WebDmStatus.Unproven;
        await a.Router.SendLocationAsync(b.Me.NodeNum, Fix, precise: true);
        await a.Router.SendDirectTextAsync(b.Me.NodeNum, "just words");
        var words = a.Thread(b).Single(m => m.Text == "just words");
        await DirectPeer.UntilAsync(() => a.Router.IsFailed(words));
        a.WebDm = WebDmStatus.Ready;

        Assert.True(await a.Router.ResendAsync(words));
        await DirectPeer.UntilAsync(() => b.Thread(a).Count == 1);

        Assert.Null(WebMessage.ReadText(Assert.Single(a.Sent(WebTopic.Text)).Content)!.Position);
        Assert.Empty(DmPositions(b));
    }

    // ---- Who may put a pin on the map: only a conversation the user takes part in ----

    /// <summary>Mia holds Sam's key (she heard his NodeInfo) but has no conversation with him.</summary>
    private async Task<(DirectPeer Sam, DirectPeer Mia)> StrangerAsync()
    {
        var sam = await PeerAsync("Sam");
        var mia = await PeerAsync("Mia");
        sam.Know(mia, seen: false); mia.Know(sam, seen: false);
        sam.OpenThread(mia);
        return (sam, mia);
    }

    [Fact]
    public async Task APkiPosition_FromSomeoneWithNoConversation_IsDropped_NoPinNoPositionNoConversation()
    {
        var (sam, mia) = await StrangerAsync();
        var position = Pki(sam, mia, MeshPacketCodec.PositionData(Fix.Latitude, Fix.Longitude, null, DateTimeOffset.UtcNow, 32), DateTime.UtcNow);

        mia.Mqtt.Raise(m => m.RawMessageReceived += null, position);
        await DirectPeer.QuietAsync();

        Assert.Empty(DmPositions(mia));
        Assert.Empty(mia.Nodes.GetNodes());                    // not on the node's page either
        Assert.Null(mia.Nodes.GetPositionSource(sam.Me.NodeNum));
        Assert.Empty(mia.Thread(sam));
        Assert.False(mia.Router.IsRequest(sam.Me.NodeNum));
        Assert.Empty(mia.MeshPublished);
    }

    [Fact]
    public async Task ABroadcastShare_FromAStranger_IsARequestWithoutAPin_AlsoAfterApproval()
    {
        var (sam, mia) = await StrangerAsync();

        await sam.Router.SendLocationAsync(mia.Me.NodeNum, Fix, precise: true);
        await DirectPeer.UntilAsync(() => mia.Router.IsRequest(sam.Me.NodeNum));
        await DirectPeer.QuietAsync();
        Assert.Empty(DmPositions(mia));
        Assert.Empty(mia.Nodes.GetNodes());

        // While the request waits, a position of theirs still makes no pin.
        mia.Mqtt.Raise(m => m.RawMessageReceived += null, Pki(sam, mia, MeshPacketCodec.PositionData(41, -76, null, DateTimeOffset.UtcNow, 32), DateTime.UtcNow));
        await DirectPeer.QuietAsync();
        Assert.Empty(DmPositions(mia));

        await mia.Router.ApproveRequestAsync(sam.Me.NodeNum);
        await DirectPeer.QuietAsync();
        Assert.Empty(DmPositions(mia)); // what came while it waited is not brought back

        // Approved: the next share is kept.
        await sam.Router.SendLocationAsync(mia.Me.NodeNum, Fix, precise: true);
        await DirectPeer.UntilAsync(() => DmPositions(mia).Count == 1);
    }

    [Fact]
    public async Task APkiPosition_FromSomeoneWhoseContactLinkTheUserOpened_IsKept()
    {
        var (sam, mia) = await StrangerAsync();
        await mia.Delivery.MarkLinkOpenedAsync(sam.Me.NodeNum, null); // a link the user opened is a conversation they started

        mia.Mqtt.Raise(m => m.RawMessageReceived += null, Pki(sam, mia, MeshPacketCodec.PositionData(Fix.Latitude, Fix.Longitude, null, DateTimeOffset.UtcNow, 32), DateTime.UtcNow));
        await DirectPeer.UntilAsync(() => DmPositions(mia).Count == 1);
    }

    [Fact]
    public async Task AChannelPosition_FromAStranger_IsStillRecorded()
    {
        var (sam, mia) = await StrangerAsync();
        var pub = MeshPacketCodec.BuildChannelPacket("US", sam.Me, Chan, MeshPacketCodec.PositionData(Fix.Latitude, Fix.Longitude, null, DateTimeOffset.UtcNow, 13));

        mia.Mqtt.Raise(m => m.RawMessageReceived += null, new MeshDelivery(pub.Topic, pub.Payload, DateTime.UtcNow, false));
        await DirectPeer.UntilAsync(() => mia.Nodes.GetNodes().Count == 1);

        Assert.Equal("LongFast", mia.Nodes.GetPositionSource(sam.Me.NodeNum)!.Value.Channel); // the gate is for DMs only
    }

    // ---- No pin outlives its conversation ----

    [Fact]
    public async Task DeletingTheDm_TakesTheSharedPinAway_AndAReloadDoesNotBringItBack()
    {
        var (a, b) = await DirectPairAsync();
        await a.Router.SendLocationAsync(b.Me.NodeNum, Fix, precise: true);
        await DirectPeer.UntilAsync(() => DmPositions(b).Count == 1);

        b.Conversations.DeleteConversations([ConversationKey.ForDirect(a.Me.NodeNum)]);

        Assert.Empty(DmPositions(b));
        Assert.Null(b.Nodes.GetPositionSource(a.Me.NodeNum));
        Assert.Empty(b.Nodes.GetNodes());
        await b.ReloadAsync();
        Assert.Empty(DmPositions(b));
    }

    [Fact]
    public async Task DeletingTheDm_KeepsTheNodesChannelPosition()
    {
        var (a, b) = await BroadcastPairAsync();
        var earlier = DateTimeOffset.FromUnixTimeMilliseconds(_relay.Next()).AddMinutes(-5); // on the relay's clock, before the share
        var onChannel = MeshPacketCodec.BuildChannelPacket("US", a.Me, Chan, MeshPacketCodec.PositionData(41, -76, null, earlier, 13));
        b.Mqtt.Raise(m => m.RawMessageReceived += null, new MeshDelivery(onChannel.Topic, onChannel.Payload, earlier.UtcDateTime, false));
        await a.Router.SendLocationAsync(b.Me.NodeNum, Fix, precise: true);
        await DirectPeer.UntilAsync(() => DmPositions(b).Count == 1);
        Assert.True(b.Nodes.GetPositionSource(a.Me.NodeNum)!.Value.InDm);

        b.Conversations.DeleteConversations([ConversationKey.ForDirect(a.Me.NodeNum)]);

        Assert.Empty(DmPositions(b));
        Assert.Equal("LongFast", b.Nodes.GetPositionSource(a.Me.NodeNum)!.Value.Channel);
        Assert.Single(b.Nodes.GetNodesOnChannels(["LongFast"]));
    }

    [Fact]
    public async Task AfterTheDmWasDeleted_APagedCopyOfTheShare_PutsNoPinBack()
    {
        var (a, b) = await BroadcastPairAsync();
        var old = DateTime.UtcNow.AddMinutes(-10);
        var position = Pki(a, b, MeshPacketCodec.PositionData(Fix.Latitude, Fix.Longitude, null, new DateTimeOffset(old), 32), old, replayed: true);
        await b.Router.HandleReplayedAsync(position.Topic, position.Payload, old);
        Assert.Single(DmPositions(b));

        b.Conversations.DeleteConversations([ConversationKey.ForDirect(a.Me.NodeNum)]);
        await b.Router.HandleReplayedAsync(position.Topic, position.Payload, old); // history brings the packet again

        Assert.Empty(DmPositions(b));
    }

    [Fact]
    public async Task DeletingEverything_TakesEverySharedPinAway()
    {
        var (a, b) = await DirectPairAsync();
        await a.Router.SendLocationAsync(b.Me.NodeNum, Fix, precise: true);
        await DirectPeer.UntilAsync(() => DmPositions(b).Count == 1);

        await b.Conversations.DeleteAllAsync();

        Assert.Empty(DmPositions(b));
    }

    // ---- A mention of our own node ----

    [Fact]
    public async Task AMentionOfOurOwnNode_ShowsOurName_AsAMentionOfAnyoneElseShowsTheirs()
    {
        var (a, b) = await DirectPairAsync();
        Assert.Null(a.Nodes.GetUser(a.Me.NodeNum)); // our own node is not in the directory: our packets never enter it

        Assert.Equal("Ann", a.Conversations.MentionName(a.Me.NodeNum));
        Assert.Equal("Ann", b.Conversations.MentionName(a.Me.NodeNum));
        Assert.Null(a.Conversations.MentionName(0xdeadbeef));
        var text = $"@{MeshPacketCodec.FormatNodeId(a.Me.NodeNum)} are you there?";
        Assert.Equal("@Ann are you there?", Mentions.Replace(text, a.Conversations.MentionName));
    }

    // ---- Our own node shows what we shared ----

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AShare_IsRecordedOnOurOwnNode_AsADmPosition_SoItsTapShowsWhatTheOtherPersonGot(bool direct)
    {
        var (a, b) = direct ? await DirectPairAsync() : await BroadcastPairAsync();

        await a.Router.SendLocationAsync(b.Me.NodeNum, Fix, precise: false);
        await DirectPeer.UntilAsync(() => DmPositions(b).Count == 1);

        var own = a.Nodes.GetNodes().Single(n => n.Id == a.Me.NodeNum);
        var theirs = DmPositions(b).Single().Node;
        Assert.Equal((theirs.Latitude, theirs.Longitude, theirs.PrecisionBits), (own.Latitude, own.Longitude, own.PrecisionBits)); // the rounded point, not the fix
        Assert.NotEqual(Fix.Latitude, own.Latitude);
        Assert.True(a.Nodes.GetPositionSource(a.Me.NodeNum)!.Value.InDm);
        Assert.Equal("Ann", own.Name);
        // The map leaves our own node out: its pin is the browser's fix, or none.
        Assert.Empty(MapPins.Others(a.Nodes.GetNodesOnChannels([]), a.Me.NodeNum));
    }

    [Fact]
    public async Task OurOwnSharedPosition_StaysWhenThatDmIsDeleted_AndGoesWhenEverythingIs()
    {
        var (a, b) = await DirectPairAsync();
        await a.Router.SendLocationAsync(b.Me.NodeNum, Fix, precise: true);
        await DirectPeer.UntilAsync(() => DmPositions(b).Count == 1);

        a.Conversations.DeleteConversations([ConversationKey.ForDirect(b.Me.NodeNum)]);
        Assert.Single(a.Nodes.GetNodes(), n => n.Id == a.Me.NodeNum); // it is ours, not the peer's

        await a.Conversations.DeleteAllAsync();
        Assert.Empty(a.Nodes.GetNodes());
    }

    [Fact]
    public void TheSourceRow_OnOurOwnNode_SaysWeSharedIt()
        => Assert.Equal("You shared this in a message", PositionSourceText.SharedByYou);
}
