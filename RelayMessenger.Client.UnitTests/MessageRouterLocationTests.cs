using Google.Protobuf;
using Meshtastic.Protobufs;
using Moq;
using RelayMessenger.Client.Interops;
using RelayMessenger.Client.Services;
using RelayMessenger.Client.Services.Direct;
using RelayMessenger.Client.Services.Mesh;
using RelayMessenger.Shared;
using RelayMessenger.Shared.Services;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

/// <summary>Sharing a location in a DM (docs/location-share-plan.md): what is sent in each mode, and what a position that came in a DM does.</summary>
public class MessageRouterLocationTests
{
    private static readonly MeshChannel Chan = MeshChannel.FromBase64("LongFast", "AQ==");
    private static readonly GeoPosition Fix = new(40.123456, -75.654321, null, 10);
    private readonly FakeRelay _relay = new();

    private Task<DirectPeer> PeerAsync(string name, bool participating = true) => DirectPeer.StartAsync(_relay, name, null, null, participating);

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
        return new MeshDelivery(pub.Topic, pub.Payload, at, replayed, RelaySource: RelayProperties.SourceRadio);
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
        await DirectPeer.UntilAsync(() => Published(a).Count >= 2);

        var pos = PositionOf(Decode(a, b, Published(a)[0]));
        Assert.Equal((uint)expected, pos.PrecisionBits);
        Assert.Equal(PositionPrecision.Truncate((int)Math.Round(Fix.Longitude * 1e7), expected), pos.LongitudeI);
    }

    [Fact]
    public async Task ABroadcastShare_WhenNotYetParticipating_SendsOurNodeInfoFirst_ThenOnlyThePkiPair()
    {
        var a = await PeerAsync("Ann", participating: false);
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
        Assert.InRange(position.Time, before, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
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
        a.Mqtt.Setup(m => m.PublishAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<CancellationToken>())).ThrowsAsync(new ArgumentException("rejected"));
        await a.Router.SendLocationAsync(b.Me.NodeNum, Fix, precise: true);
        var message = a.Thread(b).Single();
        await DirectPeer.UntilAsync(() => a.Router.IsFailed(message));
        Assert.Empty(a.MeshPublished);
        a.Mqtt.Setup(m => m.PublishAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<CancellationToken>()))
            .Returns((string topic, byte[] payload, CancellationToken _) => { lock (a.MeshPublished) a.MeshPublished.Add((topic, payload)); return Task.CompletedTask; });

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
        => new(text, 1, "Ann", Position: new WebPosition(latI, lonI, 32, time));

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
    public async Task OurOwnDirectShare_ComingBackFromOurDevice_MarksOurTextAndRecordsNoPosition()
    {
        var (a, b) = await DirectPairAsync();

        await a.Router.SendLocationAsync(b.Me.NodeNum, Fix, precise: true);
        await DirectPeer.UntilAsync(() => DmPositions(b).Count == 1);
        await DirectPeer.QuietAsync();

        Assert.Single(a.Thread(b)); // the echo is the same message
        Assert.Empty(DmPositions(a));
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

        Assert.True(Assert.Single(DmPositions(b)).Node.Timestamp <= DateTime.UtcNow);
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
}
