using Google.Protobuf;
using Meshtastic.Protobufs;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using Moq;
using RelayMessenger.Client.Services;
using RelayMessenger.Client.Services.Approvals;
using RelayMessenger.Client.Services.Direct;
using RelayMessenger.Client.Services.Mesh;
using RelayMessenger.Client.Views;
using RelayMessenger.Shared.Services;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

/// <summary>Live positions and pins in Direct channels and in messages (docs/conversation-modes-plan.md §4.8 and §5.3).</summary>
public class LocationPinTests
{
    private const string Name = "LongFast";
    private const string Hikers = "Hikers";
    private static readonly MeshChannel Mesh = MeshChannel.FromBase64(Name, "AQ==");
    private static readonly ConversationKey LongFast = ConversationKey.ForChannel(Name);

    private readonly FakeRelay _relay = new();

    private Task<DirectPeer> PeerAsync(string name, bool needsApproval = false) => DirectPeer.StartAsync(_relay, name, needsApproval: needsApproval);

    private static Task SendsAsync(DirectPeer peer, DeliveryMode mode, string channel = Name) => peer.Channels.SetModeAsync(channel, mode);

    private static Task SettledAsync(DirectPeer peer) => EverythingTheAppSends.SettledAsync(peer);

    private static WaypointDraft Camp(params ConversationKey[] to) => new(0, 47, 8, "Camp", "By the lake", 0, false, null, to);

    private static List<(WebTopic Topic, uint Id, byte[] Content)> InChannel(DirectPeer from, string kind, string channel = Name)
    {
        var key = DirectChannelKeys.Derive(channel, from.Channels.Channels.Single(c => c.Name == channel).Key);
        var found = new List<(WebTopic, uint, byte[])>();
        foreach (var (topic, payload) in from.WebPublished)
            if (WebTopic.TryParse(topic, out var t) && !t.IsMessage && t.Kind == kind && t.Address == key.ChannelId
                && WebMessage.OpenForChannel(key.SealingKey, t, payload) is { } content && WebMessage.TryReadId(payload, out var id))
                found.Add((t, id, content));
        return found;
    }

    /// <summary>A radio the app knows, heard on LongFast, whose conversation is on Broadcast.</summary>
    private static async Task<MeshIdentity> RadioAsync(DirectPeer a)
    {
        var radio = MeshPacketCodecTests.NewIdentity();
        EverythingTheAppSends.Raise(a, MeshPacketCodec.BuildChannelPacket("US", radio, Mesh, MeshPacketCodec.NodeInfoData(radio)));
        await SettledAsync(a);
        a.Router.OpenThread(radio.NodeNum);
        return radio;
    }

    private static async Task<string> RenderEditorAsync(DirectPeer a, WaypointDraft draft)
    {
        await using var services = new ServiceCollection().AddSingleton(a.Router).AddSingleton(a.Channels).AddSingleton(new Mock<IJSRuntime>().Object).BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, NullLoggerFactory.Instance);
        return await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var root = await renderer.RenderComponentAsync<WaypointEditor>(ParameterView.FromDictionary(new Dictionary<string, object?> { ["Draft"] = draft, ["IsNew"] = true }));
            await root.QuiescenceTask;
            return System.Net.WebUtility.HtmlDecode(root.ToHtmlString());
        });
    }

    /// <summary>The tag that carries <paramref name="attribute"/>.</summary>
    private static string Tag(string html, string attribute)
    {
        var at = html.IndexOf(attribute, StringComparison.Ordinal);
        Assert.True(at >= 0, attribute);
        var start = html.LastIndexOf('<', at);
        return html[start..html.IndexOf('>', at)];
    }

    [Fact]
    public async Task TheEditor_ListsThePlacesToTick_ClosesOneWithoutApproval_AndLocksAPinForSeveral()
    {
        var a = await PeerAsync("Ann", needsApproval: true);
        var radio = await RadioAsync(a);
        var toRadio = ConversationKey.ForDirect(radio.NodeNum);
        var draft = new WaypointDraft(0, 47, 8, "Camp", "", 0, false, null);

        var one = await RenderEditorAsync(a, draft);
        Assert.Contains("checked", Tag(one, $"data-place=\"{Name}\""));
        Assert.Contains("disabled", Tag(one, $"data-place=\"{MeshPacketCodec.FormatNodeId(radio.NodeNum)}\""));
        Assert.Contains("Needs the admin's approval", one);
        Assert.DoesNotContain("disabled", Tag(one, "data-testid=\"waypoint-locked\""));

        a.Approvals.Set(toRadio, ApprovalState.Approved);
        var two = await RenderEditorAsync(a, draft with { To = [LongFast, toRadio] });
        var locked = Tag(two, "data-testid=\"waypoint-locked\"");
        Assert.Contains("checked", locked);
        Assert.Contains("disabled", locked);
        Assert.Contains("It goes to more than one place", two);
    }

    [Theory]
    [InlineData(false)] // the user sends Direct
    [InlineData(true)]  // chose Broadcast, and nobody has approved it
    public async Task APositionInADirectChannel_NeverGoesOnMsh(bool unapproved)
    {
        var (a, b) = (await PeerAsync("Ann", needsApproval: unapproved), await PeerAsync("Bob"));
        await SendsAsync(a, unapproved ? DeliveryMode.Broadcast : DeliveryMode.Direct);

        Assert.True(await a.Router.SendPositionAsync(47.123456, 8.654321, 400, byHand: true));
        await SettledAsync(a);
        await DirectPeer.UntilAsync(() => b.Nodes.GetNodesOnChannels([Name]).Count == 1);

        Assert.Empty(a.MeshPublished);
        Assert.Empty(a.HeldBack);
        var sent = WebMessage.ReadLocation(Assert.Single(InChannel(a, WebTopic.Position)).Content)!;
        // Rounded to the channel's precision before it is sealed, as on msh/.
        var bits = PositionPrecision.WireBits(a.Channels.Find(Name)!);
        Assert.Equal((PositionPrecision.Truncate(471234560, bits), PositionPrecision.Truncate(86543210, bits), bits),
            (sent.Position.LatitudeI, sent.Position.LongitudeI, sent.Position.PrecisionBits));
        var shown = Assert.Single(b.Nodes.GetNodesOnChannels([Name]));
        Assert.Equal((a.Me.NodeNum, sent.Position.LatitudeI / 1e7), (shown.Node.Id, shown.Node.Latitude));
        // Nobody answers what arrives on web/.
        Assert.Empty(b.MeshPublished);
        Assert.Empty(b.HeldBack);
        Assert.Empty(b.WebPublished);
    }

    [Fact]
    public async Task AStoredPositionAndPin_AreRecorded_AndNothingIsSentForThem()
    {
        var (a, b) = (await PeerAsync("Ann"), await PeerAsync("Bob"));
        await SendsAsync(a, DeliveryMode.Direct);
        b.Online = false;
        await a.Router.SendPositionAsync(47, 8);
        await a.Router.SendWaypointAsync(Camp(LongFast));
        await SettledAsync(a);

        b.Online = true;
        foreach (var (topic, payload) in a.WebPublished.ToArray())
        {
            Assert.True(WebTopic.TryParse(topic, out var t));
            await b.ReplayWebAsync(t, payload, DateTime.UtcNow.AddMinutes(-5));
        }

        Assert.Single(b.Nodes.GetNodesOnChannels([Name]));
        Assert.Equal("Camp", Assert.Single(b.Nodes.GetWaypoints()).Name);
        Assert.Empty(b.MeshPublished);
        Assert.Empty(b.HeldBack);
        Assert.Empty(b.WebPublished);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARefusedPosition_GoesToTheWebApps_AndOnlyOneSentByHandSaysSo(bool byHand)
    {
        var a = await PeerAsync("Ann");
        await SendsAsync(a, DeliveryMode.Broadcast);
        a.Refuses = BroadcastRefusal.Unchecked;
        var said = new List<string>();
        a.Router.OnPositionNotSent += said.Add;

        await a.Router.SendPositionAsync(47, 8, byHand: byHand);
        await DirectPeer.UntilAsync(() => InChannel(a, WebTopic.Position).Count == 1);
        await SettledAsync(a);

        Assert.Equal(byHand ? ["Radios did not get your position, the web apps did. The server could not check the approval."] : [], said);
        Assert.Empty(a.MeshPublished);
    }

    [Fact]
    public async Task APin_GoesToEveryTickedPlace_ByItsOwnRule_UnderOneId()
    {
        var (a, b) = (await PeerAsync("Ann"), await PeerAsync("Bob"));
        foreach (var peer in new[] { a, b })
            await peer.Channels.SaveAsync([.. peer.Channels.Configs, new ChannelConfig(Hikers, "Aw==")]);
        await SendsAsync(a, DeliveryMode.Broadcast);
        var radio = await RadioAsync(a);
        a.Know(b);
        a.OpenThread(b);
        b.Know(a);
        b.OpenThread(a);
        var (toBob, toRadio) = (ConversationKey.ForDirect(b.Me.NodeNum), ConversationKey.ForDirect(radio.NodeNum));

        var id = await a.Router.SendWaypointAsync(Camp(LongFast, ConversationKey.ForChannel(Hikers), toBob, toRadio));
        await SettledAsync(a);

        AssertSent(expire: int.MaxValue);
        Assert.Equal(a.Me.NodeNum, a.Nodes.GetWaypoint(id)!.LockedTo); // more than one place
        await DirectPeer.UntilAsync(() => b.Router.PinLines(a.Me.NodeNum).Count == 1);
        Assert.Equal((id, "Camp", false), (b.Router.PinLines(a.Me.NodeNum)[0].PinId, b.Router.PinLines(a.Me.NodeNum)[0].Title, b.Router.PinLines(a.Me.NodeNum)[0].IsOurs));
        Assert.Single(b.Nodes.GetWaypoints()); // once, though it came three ways
        Assert.All(a.Router.Pins.Get(id)!.Places, p => Assert.Equal(PinSend.Sent, p.State));

        // A change and a delete go to every place it went to, also after a reload.
        await a.ReloadAsync();
        a.WebPublished.Clear();
        a.MeshPublished.Clear();
        await a.Router.DeleteWaypointAsync(id);
        await SettledAsync(a);

        AssertSent(expire: 1);
        await DirectPeer.UntilAsync(() => b.Nodes.GetWaypoints().Count == 0);
        Assert.Empty(b.Router.PinLines(a.Me.NodeNum));

        void AssertSent(uint expire)
        {
            // Broadcast: LongFast's topic and, sealed, the radio's.
            var mesh = a.MeshPublished.Select(p => MeshPacketCodec.TryDecode(p.Payload, [Mesh], a.Me, _ => radio.PublicKey)!)
                .Where(d => d.Data!.Portnum == PortNum.WaypointApp).ToList();
            Assert.Equal([MeshPacketCodec.BroadcastAddress, radio.NodeNum], mesh.Select(d => d.Packet.To).OrderByDescending(to => to == MeshPacketCodec.BroadcastAddress));
            Assert.All(mesh, d =>
            {
                var w = Waypoint.Parser.ParseFrom(d.Data!.Payload);
                Assert.Equal((id, expire), (w.Id, w.Expire));
            });
            // Direct: the other channel and the person on the web app, and nothing of them on msh/.
            var channel = WebMessage.ReadPin(Assert.Single(InChannel(a, WebTopic.Pin, Hikers)).Content)!;
            var person = WebMessage.ReadPin(Assert.Single(a.Sent(WebTopic.Pin)).Content)!;
            Assert.Empty(InChannel(a, WebTopic.Pin));
            Assert.All([channel, person], p => Assert.Equal((id, expire), (p.PinId, p.Expire)));
        }
    }

    [Fact]
    public async Task AConversationWithARadioThatIsNotApproved_CannotBeTicked()
    {
        var a = await PeerAsync("Ann", needsApproval: true);
        var radio = await RadioAsync(a);
        var toRadio = ConversationKey.ForDirect(radio.NodeNum);
        await a.Router.LoadPinsAsync();

        var choice = a.Router.PinChoices().Single(c => c.Conversation == toRadio);
        Assert.Equal((DeliveryMode.Broadcast, "Needs the admin's approval"), (choice.Mode, choice.Why));
        // A channel always takes it: without an approval it goes Direct.
        Assert.Null(a.Router.PinChoices().Single(c => c.Conversation == LongFast).Why);

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => a.Router.SendWaypointAsync(Camp(LongFast, toRadio)));
        Assert.EndsWith("Needs the admin's approval", refused.Message);
        await SettledAsync(a);
        Assert.Empty(a.WebPublished); // nothing to any place
        Assert.Empty(a.MeshPublished);
        Assert.Empty(a.Nodes.GetWaypoints());

        a.Approvals.Set(toRadio, ApprovalState.Approved);
        a.Approvals.Set(Name, ApprovalState.Approved, 0);
        await SendsAsync(a, DeliveryMode.Broadcast);
        Assert.Null(a.Router.PinChoices().Single(c => c.Conversation == toRadio).Why);
    }

    [Fact]
    public async Task ARefusedPin_GoesDirect_AndResendPutsItOnTheAirUnderTheSameId()
    {
        var (a, b) = (await PeerAsync("Ann"), await PeerAsync("Bob"));
        await SendsAsync(a, DeliveryMode.Broadcast);
        a.Refuses = BroadcastRefusal.NotApproved;

        var id = await a.Router.SendWaypointAsync(Camp(LongFast));
        await DirectPeer.UntilAsync(() => a.Router.Pins.Get(id)!.Places[0].State == PinSend.FellBack);

        var place = a.Router.Pins.Get(id)!.Places[0];
        Assert.Equal((DeliveryMode.Direct, BroadcastRefusal.NotApproved), (place.Mode, place.Refused));
        Assert.Equal(place.SendId, Assert.Single(InChannel(a, WebTopic.Pin)).Id);
        Assert.Equal("Broadcast failed, sent Direct", MapPinText.Title(place));
        Assert.Equal("\"Camp\" did not reach the radios in LongFast, the web apps have it. Broadcast is no longer approved for this channel.",
            MapPinText.Notice("Camp", Name, place));
        await DirectPeer.UntilAsync(() => b.Nodes.GetWaypoints().Count == 1);

        // Refused once more: the web apps have it already, so nothing goes there twice.
        a.WebPublished.Clear();
        Assert.True(await a.Router.ResendPinAsync(id, LongFast));
        await DirectPeer.UntilAsync(() => a.Router.Pins.Get(id)!.Places[0].State == PinSend.FellBack);
        await SettledAsync(a);
        Assert.Empty(a.WebPublished);

        a.Refuses = BroadcastRefusal.None;
        Assert.True(await a.Router.ResendPinAsync(id, LongFast));
        await SettledAsync(a);

        var aired = a.MeshPublished.Select(p => MeshPacketCodec.TryDecode(p.Payload, [Mesh])!).Single(d => d.Data!.Portnum == PortNum.WaypointApp);
        Assert.Equal(place.SendId, aired.Packet.Id);
        Assert.Empty(a.WebPublished);
        Assert.Equal((PinSend.Sent, BroadcastRefusal.None), (a.Router.Pins.Get(id)!.Places[0].State, a.Router.Pins.Get(id)!.Places[0].Refused));
        Assert.False(await a.Router.ResendPinAsync(id, LongFast)); // nothing left to send
    }

    /// <summary>A link that can break, as the real one does: nothing can be handed over then. Notes the positions that get through.</summary>
    private sealed class Link
    {
        private readonly DirectPeer _peer;
        private bool _up = true;
        public int Positions;

        public Link(DirectPeer peer)
        {
            _peer = peer;
            peer.Mqtt.SetupGet(m => m.IsConnected).Returns(() => _up);
            peer.Mqtt.SetupGet(m => m.WebDm).Returns(() => _up ? WebDmStatus.Ready : WebDmStatus.NotConnected);
            peer.Mqtt.Setup(m => m.PublishWebAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<CancellationToken>()))
                .Returns((string topic, byte[] _, CancellationToken _) => Hand(WebTopic.TryParse(topic, out var t) && t.Kind == WebTopic.Position));
            peer.Mqtt.Setup(m => m.PublishAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<CancellationToken>()))
                .Returns((string _, byte[] payload, IReadOnlyDictionary<string, string> _, CancellationToken _) => Hand(MeshPacketCodec.TryDecode(payload, [Mesh])!.Data!.Portnum == PortNum.PositionApp));
        }

        private Task Hand(bool position)
        {
            if (!_up) return Task.FromException(new InvalidOperationException("MQTT client is not connected."));
            if (position) Interlocked.Increment(ref Positions);
            return Task.CompletedTask;
        }

        public void Break() => _up = false;

        public void Mend()
        {
            _up = true;
            _peer.Mqtt.Raise(m => m.OnConnectionStatusChanged += null, true);
        }
    }

    [Theory]
    [InlineData(DeliveryMode.Direct)]
    [InlineData(DeliveryMode.Broadcast)]
    public async Task APositionThatWaitsForTheConnection_IsTakenBack_WhenLocationGoesOff_OrTheChannelSharesItNoMore(DeliveryMode mode)
    {
        foreach (var (why, goes) in new[] { ("nothing", true), ("location off", false), ("not shared here any more", false) })
        {
            var a = await PeerAsync("Ann");
            await SendsAsync(a, mode);
            a.Location.Set(new OwnFix(47, 8, null, DateTime.UtcNow));
            var link = new Link(a);
            link.Break();
            await a.Router.SendPositionAsync(47, 8);

            if (why == "location off") a.Location.Clear();
            else if (!goes) await a.Channels.SetBroadcastAsync(null);
            link.Mend();
            await SettledAsync(a);

            Assert.True(link.Positions == (goes ? 1 : 0), $"{mode}, {why}: {link.Positions}"); // the first is the control
        }
    }

    [Fact]
    public async Task DeletingAConversation_TakesItsPinsOffTheMap_AndNoLaterChangeGoesThere()
    {
        var (a, b) = (await PeerAsync("Ann"), await PeerAsync("Bob"));
        await SendsAsync(a, DeliveryMode.Direct);
        a.Know(b);
        var bob = ConversationKey.ForDirect(b.Me.NodeNum);
        var onlyThere = await a.Router.SendWaypointAsync(Camp(bob));
        var both = await a.Router.SendWaypointAsync(Camp(bob, LongFast));
        await SettledAsync(a);
        var sent = a.WebPublished.Count;

        a.Conversations.DeleteConversations([bob]);
        await DirectPeer.UntilAsync(() => a.Nodes.GetWaypoint(onlyThere) is null);
        Assert.NotNull(a.Nodes.GetWaypoint(both)); // it stands in the channel as well
        Assert.Empty(a.Router.PinLines(b.Me.NodeNum));
        await SettledAsync(a);
        Assert.Equal(sent, a.WebPublished.Count); // nobody is told

        await a.Router.DeleteWaypointAsync(both);
        await SettledAsync(a);
        Assert.Equal(sent + 1, a.WebPublished.Count);
        Assert.True(WebTopic.TryParse(a.WebPublished.Last().Topic, out var last) && !last.IsMessage); // to the channel alone
    }

    [Fact]
    public async Task APin_InAMessage_FromSomebodyWithNoConversationHere_IsNotTaken()
    {
        var a = await PeerAsync("Ann");
        var stranger = MeshPacketCodecTests.NewIdentity();
        var pin = ServicesJson.Serialize(new WebPin(7, 470000000, 80000000, int.MaxValue, 0, "Theirs", "", 0, 1, "Stranger", "STR"));
        var sealedPin = a.Seal(stranger, WebTopic.Pin, pin);

        a.DeliverWeb(sealedPin.Topic, sealedPin.Payload);
        await SettledAsync(a);
        Assert.Empty(a.Nodes.GetWaypoints());

        a.Router.OpenThread(stranger.NodeNum); // the control: in a conversation of the user's it is taken
        a.DeliverWeb(sealedPin.Topic, sealedPin.Payload);
        await SettledAsync(a);
        Assert.Single(a.Nodes.GetWaypoints());
    }

    [Fact]
    public async Task ARadiosPin_SealedToUs_FromSomebodyWithNoConversationHere_IsNotTaken()
    {
        var a = await PeerAsync("Ann");
        var radio = MeshPacketCodecTests.NewIdentity();
        EverythingTheAppSends.Raise(a, MeshPacketCodec.BuildChannelPacket("US", radio, Mesh, MeshPacketCodec.NodeInfoData(radio)));
        MeshPublish Pin(uint id) => MeshPacketCodec.BuildPkiPacket("US", radio, a.Me.NodeNum, a.Me.PublicKey,
            MeshPacketCodec.WaypointData(new Waypoint { Id = id, LatitudeI = 470000000, LongitudeI = 80000000, Name = "Theirs" }));

        EverythingTheAppSends.Raise(a, Pin(7));
        await SettledAsync(a);
        Assert.Empty(a.Nodes.GetWaypoints());

        a.Router.OpenThread(radio.NodeNum);
        EverythingTheAppSends.Raise(a, Pin(8));
        await SettledAsync(a);
        Assert.Equal(8u, Assert.Single(a.Router.PinLines(radio.NodeNum)).PinId);
    }

    [Fact]
    public async Task AChannel_ThatGetsAPinOfAMessage_IsNotOneOfItsPlaces()
    {
        var (a, b) = (await PeerAsync("Ann"), await PeerAsync("Bob"));
        var eve = await PeerAsync("Eve");
        a.Know(b);
        a.OpenThread(b);
        var id = await a.Router.SendWaypointAsync(Camp(ConversationKey.ForDirect(b.Me.NodeNum)));
        await SettledAsync(a);

        // Somebody reuses the id in a channel: a change of ours must not go there with the message's words.
        await eve.Router.SendPositionAsync(47, 8);
        var key = DirectChannelKeys.Derive(Name, Mesh.Key);
        var topic = WebTopic.ForChannel(WebTopic.Pin, key.ChannelId, eve.Me.PublicKey);
        var copy = WebMessage.SealForChannel(key.SealingKey, topic, 99, ServicesJson.Serialize(new WebPin(id, 470000000, 80000000, int.MaxValue, 0, "Mine now", "", 0, 1, "Eve", "EVE")));
        a.DeliverWeb(topic, copy);
        await SettledAsync(a);
        a.WebPublished.Clear();

        await a.Router.SendWaypointAsync(new WaypointDraft(id, 47, 8, "Moved", "", 0, false, null));
        await SettledAsync(a);

        Assert.Empty(InChannel(a, WebTopic.Pin));
        Assert.Single(a.Sent(WebTopic.Pin));
    }

    [Fact]
    public void APin_InAMessage_ShowsWhicheverChannelsAreChecked_AChannelsOnlyWithIts()
    {
        var waypoint = new MeshWaypoint(1, 2, 47, 8, "Camp", "", 0, null, DateTime.UtcNow);
        var message = new PinEntry(1, 2, [new PinPlace(null, null, 2, 2, 0)]);
        var channel = new PinEntry(1, 2, [new PinPlace(Name, "x", null, 2, 0), new PinPlace(Hikers, "y", null, 2, 0)]);

        Assert.True(MapOverlayBuilder.Shows(waypoint, message, []));
        Assert.False(MapOverlayBuilder.Shows(waypoint, channel, []));
        Assert.True(MapOverlayBuilder.Shows(waypoint, channel, [Hikers]));
    }
}
