using Google.Protobuf;
using Meshtastic.Protobufs;
using RelayMessenger.Client.Services;
using RelayMessenger.Client.Services.Approvals;
using RelayMessenger.Client.Services.Direct;
using RelayMessenger.Client.Services.Mesh;
using RelayMessenger.Shared.Services;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

/// <summary>A pin sent by message is confirmed as a text is, Direct and over the mesh (docs/conversation-modes-plan.md §4.8, docs/dm-confirmation-plan.md).</summary>
public class PinReceiptTests
{
    private const string Name = "LongFast";
    private static readonly MeshChannel Mesh = MeshChannel.FromBase64(Name, "AQ==");

    private readonly FakeRelay _relay = new();

    private static ConversationKey To(MeshIdentity who) => ConversationKey.ForDirect(who.NodeNum);
    private static WaypointDraft Camp(params ConversationKey[] to) => new(0, 47, 8, "Camp", "", 0, false, null, to);
    private static PinPlace Place(DirectPeer a, uint pin, MeshIdentity who) => a.Router.Pins.Get(pin)!.In(To(who))!;
    private static Task SettledAsync(DirectPeer peer) => EverythingTheAppSends.SettledAsync(peer);

    /// <summary>Two web apps that talk to each other.</summary>
    private async Task<(DirectPeer A, DirectPeer B)> PairAsync(bool seen = true)
    {
        var (a, b) = (await DirectPeer.StartAsync(_relay, "Ann"), await DirectPeer.StartAsync(_relay, "Bob"));
        a.Know(b, seen);
        a.OpenThread(b);
        b.Know(a, seen);
        b.OpenThread(a);
        return (a, b);
    }

    /// <summary>A radio heard on LongFast whose conversation is open and on Broadcast.</summary>
    private async Task<(DirectPeer A, MeshIdentity Radio)> WithRadioAsync()
    {
        var a = await DirectPeer.StartAsync(_relay, "Ann");
        var radio = MeshPacketCodecTests.NewIdentity();
        EverythingTheAppSends.Raise(a, MeshPacketCodec.BuildChannelPacket("US", radio, Mesh, MeshPacketCodec.NodeInfoData(radio)));
        await SettledAsync(a);
        a.Router.OpenThread(radio.NodeNum);
        return (a, radio);
    }

    private static void Answer(DirectPeer a, MeshIdentity from, uint sendId, Routing.Types.Error error = Routing.Types.Error.None)
        => EverythingTheAppSends.Raise(a, MeshPacketCodec.BuildPkiPacket("US", from, a.Me.NodeNum, a.Me.PublicKey,
            new Data { Portnum = PortNum.RoutingApp, RequestId = sendId, Payload = new Routing { ErrorReason = error }.ToByteString() }));

    /// <summary>What we sent on <c>msh/</c> sealed for the radio, of one kind.</summary>
    private static List<DecodedMeshPacket> Sealed(DirectPeer a, MeshIdentity radio, PortNum kind)
        => a.MeshPublished.ToArray().Select(p => MeshPacketCodec.TryDecode(p.Payload, [Mesh], a.Me, _ => radio.PublicKey)!)
            .Where(d => d.Packet.To == radio.NodeNum && d.Data?.Portnum == kind).ToList();

    [Fact]
    public async Task APinSentDirect_EndsDeliveredAtItsSender_WithOneAck_AndNothingOnTheMesh()
    {
        var (a, b) = await PairAsync();

        var pin = await a.Router.SendWaypointAsync(Camp(To(b.Me)));
        await DirectPeer.UntilAsync(() => Place(a, pin, b.Me).Receipt == Receipt.Delivered);

        Assert.Equal("Delivered to recipient", MapPinText.Title(Place(a, pin, b.Me)));
        Assert.Equal("Delivered to recipient", Assert.Single(a.Router.PinLines(b.Me.NodeNum)).Status);
        Assert.Equal([[Place(a, pin, b.Me).SendId]], b.AcksSent());
        Assert.Empty(a.MeshPublished);
        Assert.Empty(b.MeshPublished);

        await a.ReloadAsync();
        await a.Router.LoadPinsAsync();
        Assert.Equal(Receipt.Delivered, Place(a, pin, b.Me).Receipt); // saved with the pin
    }

    [Fact]
    public async Task AChangedPin_IsConfirmedAnew_AndTheAnswerToTheOldVersionSaysNothingAboutTheNewOne()
    {
        var (a, b) = await PairAsync();
        var pin = await a.Router.SendWaypointAsync(Camp(To(b.Me)));
        await DirectPeer.UntilAsync(() => Place(a, pin, b.Me).Receipt == Receipt.Delivered);
        var first = Place(a, pin, b.Me).SendId;

        b.Online = false;
        await a.Router.SendWaypointAsync(new WaypointDraft(pin, 47, 8, "Moved", "", 0, false, null));
        await SettledAsync(a);
        Assert.Equal((PinSend.Sent, Receipt.None), (Place(a, pin, b.Me).State, Place(a, pin, b.Me).Receipt));

        var late = a.Seal(b.Me, WebTopic.Ack, ServicesJson.Serialize(new WebAck([first])));
        a.DeliverWeb(late.Topic, late.Payload);
        await SettledAsync(a);
        Assert.Equal("Relayed, not confirmed by recipient", MapPinText.Title(Place(a, pin, b.Me)));
    }

    [Fact]
    public async Task AChangedPin_ThatCannotGoToAPlaceAnyMore_IsNotSentThere_AndNoLongerDeliveredThere()
    {
        var a = await DirectPeer.StartAsync(_relay, "Ann", needsApproval: true);
        var radio = MeshPacketCodecTests.NewIdentity();
        a.Approvals.Set(Name, ApprovalState.Approved, 0);
        a.Approvals.Set(To(radio), ApprovalState.Approved);
        EverythingTheAppSends.Raise(a, MeshPacketCodec.BuildChannelPacket("US", radio, Mesh, MeshPacketCodec.NodeInfoData(radio)));
        await SettledAsync(a);
        a.Router.OpenThread(radio.NodeNum);
        await a.Channels.SetModeAsync(Name, DeliveryMode.Broadcast);
        var pin = await a.Router.SendWaypointAsync(Camp(ConversationKey.ForChannel(Name), To(radio)));
        await SettledAsync(a);
        Answer(a, radio, Place(a, pin, radio).SendId);
        await DirectPeer.UntilAsync(() => Place(a, pin, radio).Receipt == Receipt.Delivered);

        a.Approvals.Set(To(radio), ApprovalState.Denied); // the admin takes Broadcast back for the message
        a.MeshPublished.Clear();
        await a.Router.SendWaypointAsync(new WaypointDraft(pin, 47.5, 8.5, "Moved", "", 0, false, null));
        await SettledAsync(a);

        Assert.Empty(Sealed(a, radio, PortNum.WaypointApp)); // the radio got nothing of the change
        Assert.NotEmpty(a.MeshPublished);                    // the channel did
        var place = Place(a, pin, radio);
        Assert.Equal((PinSend.NotSent, Receipt.None), (place.State, place.Receipt)); // the radio confirmed the version before, not this one
        Assert.True(place.IsProblem);                        // so the map says it, and offers to send it again
        Assert.Equal("Not sent", MapPinText.Title(place));
    }

    [Fact]
    public async Task APinOfSomebodyWithNoConversationHere_IsNotConfirmed_SoTheyNeverLearnThatTheAppGotIt()
    {
        var a = await DirectPeer.StartAsync(_relay, "Ann");
        var stranger = MeshPacketCodecTests.NewIdentity();
        var pin = a.Seal(stranger, WebTopic.Pin, ServicesJson.Serialize(new WebPin(7, 470000000, 80000000, int.MaxValue, 0, "Theirs", "", 0, 1, "Stranger", "STR")));

        a.DeliverWeb(pin.Topic, pin.Payload);
        await SettledAsync(a);

        Assert.Empty(a.AcksSent());
        Assert.Empty(a.MeshPublished);
    }

    [Fact]
    public async Task APinOnBroadcast_ToAWebApp_IsConfirmedOnWeb_AndNothingGoesBackOverTheMesh()
    {
        var (a, b) = await PairAsync(seen: false);

        var pin = await a.Router.SendWaypointAsync(Camp(To(b.Me)));
        await DirectPeer.UntilAsync(() => Place(a, pin, b.Me).Receipt == Receipt.Delivered);

        Assert.Equal(DeliveryMode.Broadcast, Place(a, pin, b.Me).Mode);
        Assert.Equal([[Place(a, pin, b.Me).SendId]], b.AcksSent());
        Assert.Empty(b.MeshPublished);
    }

    [Fact]
    public async Task APinToARadio_AsksForAnAcknowledgment_AndItsAnswerMarksIt_AChannelsDoesNotAsk()
    {
        var (a, radio) = await WithRadioAsync();
        await a.Channels.SetModeAsync(Name, DeliveryMode.Broadcast);

        var pin = await a.Router.SendWaypointAsync(Camp(ConversationKey.ForChannel(Name), To(radio)));
        await SettledAsync(a);

        Assert.True(Assert.Single(Sealed(a, radio, PortNum.WaypointApp)).Packet.WantAck);
        Assert.False(a.MeshPublished.ToArray().Select(p => MeshPacketCodec.TryDecode(p.Payload, [Mesh])!).Single(d => d.Data?.Portnum == PortNum.WaypointApp).Packet.WantAck);
        Assert.Equal("Relayed, not confirmed by recipient", MapPinText.Title(Place(a, pin, radio)));

        var other = MeshPacketCodecTests.NewIdentity();
        EverythingTheAppSends.Raise(a, MeshPacketCodec.BuildChannelPacket("US", other, Mesh, MeshPacketCodec.NodeInfoData(other)));
        Answer(a, other, Place(a, pin, radio).SendId); // not the one it went to
        await SettledAsync(a);
        Assert.Equal(Receipt.None, Place(a, pin, radio).Receipt);

        Answer(a, radio, Place(a, pin, radio).SendId);
        await DirectPeer.UntilAsync(() => Place(a, pin, radio).Receipt == Receipt.Delivered);
        Assert.Equal("Delivered to recipient", MapPinText.Title(Place(a, pin, radio)));
        Assert.Equal(Receipt.None, a.Router.Pins.Get(pin)!.In(ConversationKey.ForChannel(Name))!.Receipt);
    }

    [Fact]
    public async Task ARadioWithoutOurKey_GetsOurNodeInfo_ThePinSaysSo_AndAResendHasANewId()
    {
        var (a, radio) = await WithRadioAsync();
        var pin = await a.Router.SendWaypointAsync(Camp(To(radio)));
        await SettledAsync(a);
        var first = Place(a, pin, radio).SendId;
        a.MeshPublished.Clear();

        Answer(a, radio, first, Routing.Types.Error.PkiUnknownPubkey);
        await DirectPeer.UntilAsync(() => Place(a, pin, radio).Receipt == Receipt.NeedsKey);
        await SettledAsync(a);

        Assert.True(Place(a, pin, radio).IsProblem);
        Assert.Equal("Not received", MapPinText.Title(Place(a, pin, radio)));
        Assert.Equal("\"Camp\" was not received. Summit does not have your key yet.", MapPinText.Notice("Camp", "Summit", Place(a, pin, radio)));
        Assert.Contains(a.MeshPublished.ToArray().Select(p => MeshPacketCodec.TryDecode(p.Payload, [Mesh])!), d => d.Data?.Portnum == PortNum.NodeinfoApp && d.Packet.To == radio.NodeNum);

        Assert.True(await a.Router.ResendPinAsync(pin, To(radio)));
        await SettledAsync(a);
        var again = Assert.Single(Sealed(a, radio, PortNum.WaypointApp)).Packet;
        Assert.NotEqual(first, again.Id); // the radio has seen the first one and would drop it
        Assert.True(again.WantAck);
        Answer(a, radio, again.Id);
        await DirectPeer.UntilAsync(() => Place(a, pin, radio).Receipt == Receipt.Delivered);
        Assert.False(Place(a, pin, radio).IsProblem);
    }

    [Fact]
    public async Task ARadiosPin_ThatAsks_IsAcknowledgedOnce_WhenItWasTaken_AndNeverFromHistory()
    {
        var a = await DirectPeer.StartAsync(_relay, "Ann");
        var radio = MeshPacketCodecTests.NewIdentity();
        EverythingTheAppSends.Raise(a, MeshPacketCodec.BuildChannelPacket("US", radio, Mesh, MeshPacketCodec.NodeInfoData(radio)));
        MeshPublish Pin(uint id) => MeshPacketCodec.BuildPkiPacket("US", radio, a.Me.NodeNum, a.Me.PublicKey,
            MeshPacketCodec.WaypointData(new Waypoint { Id = id, LatitudeI = 470000000, LongitudeI = 80000000, Name = "Theirs" }), wantAck: true);

        EverythingTheAppSends.Raise(a, Pin(7)); // no conversation with it
        await SettledAsync(a);
        Assert.Empty(a.MeshPublished);

        a.Router.OpenThread(radio.NodeNum);
        var stored = Pin(8);
        await a.Router.HandleReplayedAsync(stored.Topic, stored.Payload, DateTime.UtcNow.AddSeconds(-5));
        await SettledAsync(a);
        Assert.Equal(8u, Assert.Single(a.Router.PinLines(radio.NodeNum)).PinId); // taken
        Assert.Empty(a.MeshPublished);

        var live = Pin(9);
        EverythingTheAppSends.Raise(a, live);
        await SettledAsync(a);
        Assert.Equal(live.Packet.Id, Assert.Single(Sealed(a, radio, PortNum.RoutingApp)).Data!.RequestId);
    }
    /// <summary>A pin locked to somebody else is not taken in and not acknowledged; the sender's radio repeats it, and nothing changes. One that was taken is answered again.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARepeatedPin_IsAcknowledgedOnlyWhenTheFirstWas(bool taken)
    {
        var a = await DirectPeer.StartAsync(_relay, "Ann");
        var radio = MeshPacketCodecTests.NewIdentity();
        EverythingTheAppSends.Raise(a, MeshPacketCodec.BuildChannelPacket("US", radio, Mesh, MeshPacketCodec.NodeInfoData(radio)));
        await SettledAsync(a);
        a.Router.OpenThread(radio.NodeNum);
        var pin = new Waypoint { Id = 9, LatitudeI = 470000000, LongitudeI = 80000000, Name = "Theirs", LockedTo = taken ? radio.NodeNum : radio.NodeNum + 1 };
        var sent = MeshPacketCodec.BuildPkiPacket("US", radio, a.Me.NodeNum, a.Me.PublicKey, MeshPacketCodec.WaypointData(pin), wantAck: true);
        var envelope = ServiceEnvelope.Parser.ParseFrom(sent.Payload);
        envelope.Packet.HopStart = envelope.Packet.HopLimit = 3; // straight from the sender
        void Hear() => a.Mqtt.Raise(m => m.RawMessageReceived += null, new MeshDelivery(sent.Topic, envelope.ToByteArray(), DateTime.UtcNow, false));

        Hear();
        await SettledAsync(a);
        Assert.Equal(taken ? 1 : 0, Sealed(a, radio, PortNum.RoutingApp).Count);
        a.Router.Clock = () => DateTime.UtcNow.AddMinutes(1); // the sender's radio waited for an answer
        Hear();
        await SettledAsync(a);
        Assert.Equal(taken ? 2 : 0, Sealed(a, radio, PortNum.RoutingApp).Count);
    }
}
