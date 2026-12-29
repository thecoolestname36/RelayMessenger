using Google.Protobuf;
using Meshtastic.Protobufs;
using RelayMessenger.Client.Services;
using RelayMessenger.Client.Services.Mesh;

namespace RelayMessenger.Client.UnitTests;

/// <summary>
/// Everything that puts a packet on <c>msh/</c>, in LongFast and in the conversation with one radio: what the user does there, and what the
/// app answers by itself to something live. For the tests that say when none of it may go out. Give each app a relay of its own, or they
/// hear each other.
/// </summary>
internal static class EverythingTheAppSends
{
    private const string Name = "LongFast";
    private static readonly MeshChannel Mesh = MeshChannel.FromBase64(Name, "AQ==");

    /// <summary>One line for each kind of packet on a channel's topic: our names first, a reply, "Announce node", a request, a missing key; and so on.</summary>
    public static readonly string[] OnAChannel =
    [
        "NodeinfoApp", "NodeinfoApp answers one node", "NodeinfoApp asks", "NodeinfoApp asks one node", "NodeinfoApp one node",
        "PositionApp", "PositionApp answers one node", "PositionApp asks one node", "RoutingApp answers one node", "TextMessageApp", "TextMessageApp emoji", "WaypointApp",
    ];

    /// <summary>The same for what is sealed for one person.</summary>
    public static readonly string[] Sealed = ["PositionApp one node", "RoutingApp answers one node", "TextMessageApp emoji one node", "TextMessageApp one node", "WaypointApp one node"];

    public sealed record Packet(string Kind, bool IsSealed, string Topic, byte[] Payload);

    /// <summary>Does all of it, and returns what went out on <c>msh/</c>.</summary>
    public static async Task<List<Packet>> DoAsync(DirectPeer a, MeshIdentity radio)
    {
        a.Location.Set(new OwnFix(47, 8, null, DateTime.UtcNow));

        // The radio is known, heard on this channel. Nothing of ours has gone out there yet under this name.
        await a.Identity.UpdateNamesAsync("A new name", "NEW");
        Raise(a, FromRadio(MeshPacketCodec.NodeInfoData(radio), MeshPacketCodec.BroadcastAddress));
        await Try(() => a.Router.SendTextAsync("hello", Name));
        await Try(() => a.Router.SendReactionAsync(a.Channel().Single(m => m is { IsOutgoing: true, Text: "hello" }), "👍"));
        await Try(() => a.Router.SendPositionAsync(47, 8));
        await SettledAsync(a);
        await Try(() => a.Router.AnnounceNodeAsync());
        await Try(() => a.Router.RequestPositionAsync(radio.NodeNum));
        await Try(() => a.Router.RequestUserInfoAsync(radio.NodeNum));
        await Try(() => a.Router.SendWaypointAsync(new WaypointDraft(0, 47, 8, "Camp", "", 0, false, null, [ConversationKey.ForChannel(Name)])));
        a.Nodes.UpdateWaypoint(new MeshWaypoint(77, radio.NodeNum, 47, 8, "Theirs", "", 0, null, DateTime.UtcNow, 0, Name));
        await Try(() => a.Router.DeleteWaypointAsync(77));
        // Live, and asking for an answer: on the channel, and sealed.
        Raise(a, FromRadio(MeshPacketCodec.NodeInfoData(radio, wantResponse: true), a.Me.NodeNum));
        Raise(a, FromRadio(MeshPacketCodec.PositionRequestData(DateTimeOffset.UtcNow), a.Me.NodeNum));
        Raise(a, FromRadio(MeshPacketCodec.TextData("to you alone"), a.Me.NodeNum, wantAck: true));
        Raise(a, MeshPacketCodec.BuildPkiPacket("US", radio, a.Me.NodeNum, a.Me.PublicKey, MeshPacketCodec.TextData("sealed"), wantAck: true));
        await SettledAsync(a);
        // To the radio alone.
        await Try(() => a.Router.SendDirectTextAsync(radio.NodeNum, "psst"));
        await Try(() => a.Router.SendReactionAsync(a.Thread(radio).First(m => !m.IsOutgoing), "👍"));
        await Try(() => a.Router.SendLocationAsync(radio.NodeNum, new RelayMessenger.Client.Interops.GeoPosition(47, 8, null), precise: true));
        await Try(() => a.Router.SendWaypointAsync(new WaypointDraft(0, 47, 8, "For you", "", 0, false, null, [ConversationKey.ForDirect(radio.NodeNum)])));
        if (a.Thread(radio).FirstOrDefault(m => m is { IsOutgoing: true, Text: "psst" }) is { } dm)
            Raise(a, FromRadio(new Data { Portnum = PortNum.RoutingApp, RequestId = dm.PacketId, Payload = new Routing { ErrorReason = Routing.Types.Error.PkiUnknownPubkey }.ToByteString() }, a.Me.NodeNum));
        // Somebody unknown writes on the channel: the app asks who it is.
        var unknown = MeshPacketCodecTests.NewIdentity();
        Raise(a, MeshPacketCodec.BuildChannelPacket("US", unknown, Mesh, MeshPacketCodec.TextData("who am I?")));
        await SettledAsync(a);

        return a.MeshPublished.Select(p =>
        {
            var d = MeshPacketCodec.TryDecode(p.Payload, [Mesh], a.Me, _ => radio.PublicKey)!;
            var kind = $"{d.Data!.Portnum}{(d.Data.Emoji != 0 ? " emoji" : "")}{(d.Data.WantResponse ? " asks" : "")}{(d.Data.RequestId != 0 ? " answers" : "")}{(d.Packet.To == MeshPacketCodec.BroadcastAddress ? "" : " one node")}";
            return new Packet(kind, d.IsPki, p.Topic, p.Payload);
        }).ToList();

        MeshPublish FromRadio(Data data, uint to, bool wantAck = false)
        {
            var p = MeshPacketCodec.BuildChannelPacket("US", radio, Mesh, data, to);
            p.Packet.WantAck = wantAck;
            return p with { Payload = new ServiceEnvelope { Packet = p.Packet, ChannelId = Name, GatewayId = MeshPacketCodec.FormatNodeId(radio.NodeNum) }.ToByteArray() };
        }

        // What must not go is refused before anything is built, with words for the user.
        static async Task Try(Func<Task> act) { try { await act(); } catch (InvalidOperationException) { } }
    }

    /// <summary>The kinds there are among <paramref name="packets"/>, each once, in order.</summary>
    public static IEnumerable<string> Kinds(IEnumerable<Packet> packets) => packets.Select(p => p.Kind).Distinct().Order(StringComparer.Ordinal);

    /// <summary>A radio's packet, live and new.</summary>
    public static void Raise(DirectPeer to, MeshPublish packet)
        => to.Mqtt.Raise(m => m.RawMessageReceived += null, new MeshDelivery(packet.Topic, packet.Payload, null, false));

    public static Task SettledAsync(DirectPeer peer) => DirectPeer.UntilAsync(() => peer.Router.InboundIdle && peer.Queue.Count == 0);
}
