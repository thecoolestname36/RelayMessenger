using Google.Protobuf;
using Meshtastic.Protobufs;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using RelayMessenger.Client.Interops;
using RelayMessenger.Client.Services;
using RelayMessenger.Client.Services.Approvals;
using RelayMessenger.Client.Services.Direct;
using RelayMessenger.Client.Services.Mesh;
using RelayMessenger.Shared;
using RelayMessenger.Shared.Services;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

/// <summary>
/// Direct and Broadcast in a channel (docs/conversation-modes-plan.md §4.2, §5): each member chooses for their own sending, a message goes
/// one way, everybody reads both, and nothing of a Direct channel reaches <c>msh/</c>. Web apps and a radio on a fake relay.
/// </summary>
public class ChannelModeTests
{
    private const string Name = "LongFast";
    private static readonly MeshChannel Mesh = MeshChannel.FromBase64(Name, "AQ==");
    private static readonly string Psk = Convert.ToBase64String(Enumerable.Repeat((byte)7, 32).ToArray());

    private readonly FakeRelay _relay = new();

    private Task<DirectPeer> PeerAsync(string name) => DirectPeer.StartAsync(_relay, name);

    private static Task SendsAsync(DirectPeer peer, DeliveryMode mode, string channel = Name) => peer.Channels.SetModeAsync(channel, mode);

    private static void Raise(DirectPeer to, MeshPublish packet) => EverythingTheAppSends.Raise(to, packet);

    private static Task SettledAsync(DirectPeer peer) => EverythingTheAppSends.SettledAsync(peer);

    // ---- One way, by the mode ----

    [Fact]
    public async Task AMessage_GoesOneWay_ByItsChannelsMode()
    {
        var (a, b) = (await PeerAsync("Ann"), await PeerAsync("Bob"));
        await SendsAsync(a, DeliveryMode.Direct);
        await a.Router.SendTextAsync("direct", Name);
        await a.Router.SendReactionAsync(a.Channel().Single(), "👍");
        await SettledAsync(a);

        Assert.Empty(a.MeshPublished);
        Assert.Equal([WebTopic.Text, WebTopic.React], a.WebPublished.Select(p => WebTopic.TryParse(p.Topic, out var t) && !t.IsMessage ? t.Kind : p.Topic));
        Assert.All(a.Channel(), m => Assert.Equal(DeliveryMode.Direct, m.Mode));

        a.WebPublished.Clear();
        await SendsAsync(a, DeliveryMode.Broadcast);
        await a.Router.SendTextAsync("broadcast", Name);
        await a.Router.SendReactionAsync(a.Channel().Last(m => !m.IsReaction), "👍");
        await SettledAsync(a);

        Assert.Empty(a.WebPublished);
        Assert.Equal(2, a.MeshPublished.Count(p => MeshPacketCodec.TryDecode(p.Payload, [Mesh])!.Data!.Portnum == PortNum.TextMessageApp));
        Assert.Equal(["direct", "broadcast"], b.Channel().Where(m => !m.IsReaction).Select(m => m.Text));
        Assert.Equal([DeliveryMode.Direct, DeliveryMode.Broadcast], b.Channel().Where(m => !m.IsReaction).Select(m => m.Mode)); // marked with the way it came
        Assert.Equal(2, b.Channel().Count(m => m.IsReaction));
    }

    [Theory]
    [InlineData(DeliveryMode.Direct)]
    [InlineData(DeliveryMode.Broadcast)]
    public async Task AMember_ReadsBothWays_WhicheverModeTheyChose(DeliveryMode mine)
    {
        var (me, web, aired) = (await PeerAsync("Me"), await PeerAsync("Web"), await PeerAsync("Aired"));
        await SendsAsync(me, mine);
        await SendsAsync(web, DeliveryMode.Direct);
        var radio = MeshPacketCodecTests.NewIdentity();

        await web.Router.SendTextAsync("from a web app, Direct", Name);
        await aired.Router.SendTextAsync("from a web app, on Broadcast", Name);
        Raise(me, MeshPacketCodec.BuildChannelPacket("US", radio, Mesh, MeshPacketCodec.TextData("from a radio")));
        await DirectPeer.UntilAsync(() => me.Channel().Count == 3);

        Assert.Equal(new Dictionary<string, DeliveryMode>
        {
            ["from a web app, Direct"] = DeliveryMode.Direct, ["from a web app, on Broadcast"] = DeliveryMode.Broadcast, ["from a radio"] = DeliveryMode.Broadcast,
        }, me.Channel().ToDictionary(m => m.Text, m => m.Mode));
    }

    [Fact]
    public async Task AChannelWithoutANumber_OnlySendsDirect()
    {
        var a = await PeerAsync("Ann");
        await a.Channels.SetNumberAsync(Name, null);
        await SendsAsync(a, DeliveryMode.Broadcast); // the choice alone puts nothing on the air

        await a.Router.SendTextAsync("hello", Name);
        await SettledAsync(a);
        Assert.Empty(a.MeshPublished);
        Assert.Single(a.WebPublished);

        await a.Channels.SetNumberAsync(Name, 3); // it holds as soon as there is a number
        await a.Router.SendTextAsync("on the air", Name);
        await SettledAsync(a);
        Assert.Single(a.WebPublished);
        Assert.NotEmpty(a.MeshPublished);
    }

    [Fact]
    public async Task ADirectText_CarriesTheSendersNames_AndIsNoPartInTheMesh()
    {
        var a = await DirectPeer.StartAsync(_relay, "Annabel", announced: false);
        await SendsAsync(a, DeliveryMode.Direct);
        await a.Router.SendTextAsync("hello", Name, replyId: 42);
        await SettledAsync(a);

        var (topic, payload) = Assert.Single(a.WebPublished);
        Assert.True(WebTopic.TryParse(topic, out var t));
        var key = DirectChannelKeys.Derive(Name, Mesh.Key);
        Assert.Equal((key.ChannelId, Convert.ToHexStringLower(a.Me.PublicKey)), (t.Address, t.From));
        var text = WebMessage.ReadText(WebMessage.OpenForChannel(key.SealingKey, t, payload))!;
        Assert.Equal(("hello", "Annabel", "Anna", 42u), (text.Text, text.Name, text.ShortName, text.ReplyId));
        Assert.False(await a.Identity.IsParticipatingAsync());
        Assert.Empty(a.MeshPublished);
    }

    // ---- Radio safety ----

    [Fact]
    public async Task ADirectChannel_PublishesNothingOnMsh()
    {
        var radio = MeshPacketCodecTests.NewIdentity();

        // The control: on Broadcast the same run sends every kind there is, so nothing below is missing by accident.
        var aired = await DirectPeer.StartAsync(new FakeRelay(), "Aired");
        var onAir = (await EverythingTheAppSends.DoAsync(aired, radio)).Where(p => !p.IsSealed).ToList();
        Assert.Equal(EverythingTheAppSends.OnAChannel, EverythingTheAppSends.Kinds(onAir));

        // The app asks for nothing on msh/ where the user sends Direct, or chose Broadcast without a number.
        foreach (var (mode, number) in new[] { (DeliveryMode.Direct, (int?)0), (DeliveryMode.Direct, null), (DeliveryMode.Broadcast, null) })
        {
            var a = await DirectPeer.StartAsync(new FakeRelay(), "Quiet");
            await SendsAsync(a, mode);
            await a.Channels.SetNumberAsync(Name, number);
            var sent = await EverythingTheAppSends.DoAsync(a, radio);
            Assert.Equal(EverythingTheAppSends.Sealed, EverythingTheAppSends.Kinds(sent)); // what is sealed for the radio went: that conversation is on Broadcast
            Assert.All(sent, p => Assert.True(p.IsSealed));
            Assert.Empty(a.HeldBack);
        }

        // And whatever code asks: the gate in front of msh/ lets none of those packets through.
        foreach (var refusing in new[]
        {
            new ChannelConfig(Name, "AQ==", Number: 0),                              // Direct
            new ChannelConfig(Name, "AQ==").OnAir() with { Number = null },          // no number
            new ChannelConfig(Name, Psk).OnAir(),                                    // replaced by another channel of its name
            new ChannelConfig("Other", "AQ==").OnAir(),                              // removed
        })
        {
            var gate = Gate(aired.Identity, await ChannelsAsync(refusing));
            Assert.All(onAir, p => Assert.True(gate.Check(p.Topic, p.Payload, false) == MeshPass.Refused, $"{p.Kind} passed: {refusing}"));
        }
        var open = Gate(aired.Identity, await ChannelsAsync(new ChannelConfig(Name, "AQ==").OnAir()));
        Assert.All(onAir, p => Assert.True(open.Check(p.Topic, p.Payload, false) == MeshPass.Allowed, p.Kind));
    }

    /// <summary>The gate of a device with this identity and these channels, whose messages are all in the mode a radio's have: Broadcast.</summary>
    private static MeshGate Gate(MeshIdentityService identity, ChannelService channels, IApprovalStates? approvals = null, DeliveryModeService? delivery = null)
        => new(identity, channels, new BroadcastRule(channels, delivery ?? new DeliveryModeService(new NodeService(NullLogger<NodeService>.Instance), new Mock<IStorageInterop>().Object, identity), () => approvals));

    private static async Task<ChannelService> ChannelsAsync(params ChannelConfig[] configs)
    {
        var channels = TestChannels.WithLongFast(new Mock<IStorageInterop>().Object);
        await channels.SaveAsync(configs);
        return channels;
    }

    [Fact]
    public async Task TheGate_JudgesByTheEnvelope_AsARadioDoes()
    {
        var gate = Gate(MqttServiceTestKit.Identity(), await ChannelsAsync(new ChannelConfig(Name, "AQ==").OnAir(), new ChannelConfig("Quiet", Psk)));
        var (me, you) = (TestIds.Identity(1), TestIds.Identity(2));
        var aired = MeshPacketCodec.BuildChannelPacket("US", me, Mesh, MeshPacketCodec.TextData("hi"));
        var quiet = MeshPacketCodec.BuildChannelPacket("US", me, MeshChannel.FromBase64("Quiet", Psk), MeshPacketCodec.TextData("hi"));
        var dm = MeshPacketCodec.BuildPkiPacket("US", me, you.NodeNum, you.PublicKey, MeshPacketCodec.TextData("hi"));

        Assert.True(Passes(aired.Topic, aired.Payload));
        Assert.True(Passes(dm.Topic, dm.Payload)); // sealed for one person: its conversation decides, not a channel
        Assert.False(Passes(quiet.Topic, quiet.Payload));
        Assert.False(Passes(aired.Topic, quiet.Payload)); // the topic names one channel and the envelope another
        Assert.False(Passes(quiet.Topic, aired.Payload));
        Assert.False(Passes(dm.Topic, quiet.Payload));    // a channel's packet under the topic of a sealed message
        Assert.False(Passes(aired.Topic, dm.Payload));

        // An open packet, which a gateway radio would send on with the channel's key; and what is no packet at all.
        var open = new MeshPacket { From = me.NodeNum, To = MeshPacketCodec.BroadcastAddress, Id = 1, Channel = Mesh.Hash, Decoded = MeshPacketCodec.TextData("hi") };
        Assert.False(Passes(aired.Topic, new ServiceEnvelope { Packet = open, ChannelId = Name, GatewayId = "!1" }.ToByteArray()));
        Assert.False(Passes(aired.Topic, [1, 2, 3]));
        Assert.False(Passes(aired.Topic, []));
        Assert.False(Passes("msh/US/2/json/LongFast/!1", aired.Payload));

        bool Passes(string topic, byte[] payload) => gate.Check(topic, payload, false) == MeshPass.Allowed;
    }

    /// <summary>
    /// RADIO SAFETY: whichever code asks, nothing this app received goes out again. The channel is on Broadcast and approved, and so is the
    /// conversation: every one of these packets would pass if it were ours.
    /// </summary>
    [Fact]
    public async Task RadioSafety_TheGate_TakesNothingTheAppReceived_LiveOrFromHistory()
    {
        var a = await DirectPeer.StartAsync(_relay, "Ann", needsApproval: true);
        var (web, radio) = (await PeerAsync("Bob"), MeshPacketCodecTests.NewIdentity());
        a.Approvals.Set(Name, ApprovalState.Approved, 0);
        foreach (var from in new[] { radio, web.Me })
        {
            a.Approvals.Set(ConversationKey.ForDirect(from.NodeNum), ApprovalState.Approved);
            await a.Delivery.SetModeAsync(from.NodeNum, DeliveryMode.Broadcast);
        }
        var received = new List<(string Topic, byte[] Payload)>();
        a.Router.OnPacketDecoded += (topic, d, _) => received.Add((topic, d.Envelope.ToByteArray()));

        var sent = new List<MeshPublish>();
        foreach (var from in new[] { radio, web.Me })
        {
            sent.Add(MeshPacketCodec.BuildChannelPacket("US", from, Mesh, MeshPacketCodec.NodeInfoData(from)));
            sent.Add(MeshPacketCodec.BuildChannelPacket("US", from, Mesh, MeshPacketCodec.TextData("to all")));
            sent.Add(MeshPacketCodec.BuildChannelPacket("US", from, Mesh, MeshPacketCodec.PositionData(47, 8)));
            sent.Add(MeshPacketCodec.BuildPkiPacket("US", from, a.Me.NodeNum, a.Me.PublicKey, MeshPacketCodec.TextData("to you")));
        }
        foreach (var p in sent.Take(4)) Raise(a, p);
        foreach (var p in sent.Skip(4)) await a.Router.HandleReplayedAsync(p.Topic, p.Payload, DateTime.UtcNow.AddMinutes(-3), web.Me.PublicKey);
        await DirectPeer.UntilAsync(() => received.Count == sent.Count);
        await SettledAsync(a);

        a.MeshPublished.Clear();
        foreach (var (topic, payload) in received)
            await Assert.ThrowsAsync<ArgumentException>(() => a.PublishMesh(topic, payload, MeshPublish.NoHeaders));
        // Turned around: the same sealed bytes with the topic and gateway of our own make them no more ours.
        foreach (var (_, payload) in received)
        {
            var envelope = ServiceEnvelope.Parser.ParseFrom(payload);
            envelope.GatewayId = a.Me.UserId;
            await Assert.ThrowsAsync<ArgumentException>(() => a.PublishMesh(MeshPacketCodec.EnvelopeTopic("US", envelope.ChannelId, a.Me.NodeNum), envelope.ToByteArray(), MeshPublish.NoHeaders));
        }
        Assert.Empty(a.MeshPublished);
        var ours = MeshPacketCodec.BuildChannelPacket("US", a.Me, Mesh, MeshPacketCodec.TextData("ours"));
        await a.PublishMesh(ours.Topic, ours.Payload, ours.Headers); // the control
    }

    /// <summary>What a history page or a live packet brings to a Direct channel is shown, and causes nothing to be sent, on either way.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WhatArrivesInADirectChannel_IsShown_AndNothingIsSent(bool replayed)
    {
        var (a, b) = (await PeerAsync("Ann"), await PeerAsync("Bob")); // on Broadcast: even then a received message never goes on
        await SendsAsync(b, DeliveryMode.Direct);
        a.Online = false;
        await b.Router.SendTextAsync("from the store", Name);
        await SettledAsync(b);
        var (topic, payload) = Assert.Single(b.WebPublished);
        var at = DateTimeOffset.FromUnixTimeMilliseconds(_relay.Next()).UtcDateTime;

        if (replayed) await a.Router.HandleReplayedAsync(topic, payload, at);
        else a.Mqtt.Raise(m => m.WebMessageReceived += null, new WebDelivery(topic, payload, at));
        await SettledAsync(a);

        Assert.Equal("from the store", Assert.Single(a.Channel()).Text);
        Assert.Empty(a.MeshPublished);
        Assert.Empty(a.WebPublished);
    }

    // ---- Two channels ----

    [Fact]
    public async Task TwoNamesOnOneKey_AreTwoChannels()
    {
        var (a, b) = (await PeerAsync("Ann"), await PeerAsync("Bob"));
        foreach (var peer in new[] { a, b }) await peer.Channels.SaveAsync([new ChannelConfig("Hikers", Psk), new ChannelConfig("Ridge", Psk)]);

        await a.Router.SendTextAsync("up here", "Ridge");
        await SettledAsync(a);

        Assert.Equal("up here", Assert.Single(b.Channel("Ridge")).Text);
        Assert.Empty(b.Channel("Hikers"));
        Assert.True(WebTopic.TryParse(a.WebPublished[0].Topic, out var t));
        var hikers = DirectChannelKeys.Derive("Hikers", MeshCrypto.ExpandPsk(Psk));
        Assert.NotEqual(hikers.ChannelId, t.Address);
        Assert.Null(WebMessage.OpenForChannel(hikers.SealingKey, t, a.WebPublished[0].Payload)); // who has the key alone, under another name, reads nothing
    }

    [Fact]
    public async Task TwoChannelsWithOneNumber_AreBothRead_AndSendApart()
    {
        var (a, b) = (await PeerAsync("Ann"), await PeerAsync("Bob"));
        foreach (var peer in new[] { a, b })
            await peer.Channels.SaveAsync([new ChannelConfig("Hikers", Psk).OnAir(3), new ChannelConfig("Ridge", "AQ==").OnAir(3)]);

        await a.Router.SendTextAsync("to the hikers", "Hikers");
        await a.Router.SendTextAsync("to the ridge", "Ridge");
        await SettledAsync(a);

        Assert.Equal("to the hikers", Assert.Single(b.Channel("Hikers")).Text);
        Assert.Equal("to the ridge", Assert.Single(b.Channel("Ridge")).Text);
        Assert.Equal(["Hikers", "Ridge"], a.MeshPublished.Select(p => p.Topic.Split('/')[4]).Distinct());

        await a.Channels.SetModeAsync("Hikers", DeliveryMode.Direct); // one goes Direct, the other stays on the air
        a.MeshPublished.Clear();
        await a.Router.SendTextAsync("quietly", "Hikers");
        await a.Router.SendTextAsync("loudly", "Ridge");
        await SettledAsync(a);
        Assert.Equal(["Ridge"], a.MeshPublished.Select(p => p.Topic.Split('/')[4]).Distinct());
        Assert.Equal(2, b.Channel("Hikers").Count);
    }

    // ---- Who wrote ----

    [Fact]
    public async Task AMembersKeyAndNames_AreRecorded_AndAMessageToThemIsDirectAtOnce()
    {
        var (a, b) = (await PeerAsync("Ann"), await PeerAsync("Bob"));
        await SendsAsync(a, DeliveryMode.Direct);
        await a.Router.SendReactionAsync(new ChatMessage(9, 1, 2, "", "x", Name, false, false, DateTime.UtcNow), "👍"); // the first thing Bob hears of her
        await DirectPeer.UntilAsync(() => b.Channel().Count == 1);

        Assert.Equal(a.Me.PublicKey, b.Nodes.GetPublicKey(a.Me.NodeNum));
        Assert.Equal(("Ann", "Ann"), (b.Nodes.GetUser(a.Me.NodeNum)!.LongName, b.Nodes.GetUser(a.Me.NodeNum)!.ShortName));
        Assert.Equal(DeliveryMode.Direct, b.Delivery.ModeOf(a.Me.NodeNum));

        await a.Identity.UpdateNamesAsync("Ann Newname", "NEW");
        await a.Router.SendTextAsync("I married", Name);
        await DirectPeer.UntilAsync(() => b.Channel().Count == 2);
        Assert.Equal("Ann Newname", b.Nodes.GetUser(a.Me.NodeNum)!.LongName);
        Assert.Equal("Ann Newname", b.Channel()[^1].FromName);

        // It is a request on her side all the same.
        await b.Router.SendDirectTextAsync(a.Me.NodeNum, "hi Ann");
        await DirectPeer.UntilAsync(() => a.Thread(b).Count == 1);
        Assert.Empty(b.MeshPublished);
        Assert.True(a.Router.IsRequest(b.Me.NodeNum));
    }

    [Fact]
    public async Task AMemberWhoseKeyDiffersFromTheRecord_IsNotShown_AndTheMismatchIs()
    {
        var (a, b) = (await PeerAsync("Ann"), await PeerAsync("Bob"));
        var real = MeshPacketCodecTests.NewIdentity();
        b.Nodes.UpdateUser(new MeshUser(a.Me.NodeNum, "The real one", "REAL", real.PublicKey, "X", DateTime.UtcNow), DateTimeOffset.FromUnixTimeMilliseconds(1).UtcDateTime);
        await SendsAsync(a, DeliveryMode.Direct);

        await a.Router.SendTextAsync("it is me", Name);
        await SettledAsync(a); await SettledAsync(b);

        Assert.Empty(b.Channel());
        Assert.True(b.Nodes.HasKeyMismatch(a.Me.NodeNum));
        Assert.Equal("The real one", b.Nodes.GetUser(a.Me.NodeNum)!.LongName);
    }

    [Fact]
    public async Task TheOtherDeviceOfAUser_ShowsWhatTheyWroteDirect_AsTheirOwn()
    {
        var phone = await PeerAsync("Ann");
        var laptop = await DirectPeer.StartAsync(_relay, "Ann", Convert.ToBase64String(phone.Me.PrivateKey));
        await SendsAsync(phone, DeliveryMode.Direct);

        await phone.Router.SendTextAsync("from my phone", Name);
        await DirectPeer.UntilAsync(() => laptop.Channel().Count == 1);

        Assert.True(laptop.Channel()[0].IsOutgoing);
        Assert.False(laptop.Router.IsQueued(laptop.Channel()[0]));
    }

    [Fact]
    public async Task ARepeat_AlsoOfWhatCameTheOtherWay_ShowsOnce()
    {
        var (a, b) = (await PeerAsync("Ann"), await PeerAsync("Bob"));
        await SendsAsync(a, DeliveryMode.Direct);
        await a.Router.SendTextAsync("once", Name);
        await SettledAsync(a);
        var (topic, payload) = a.WebPublished[0];
        await b.Router.HandleReplayedAsync(topic, payload, DateTime.UtcNow);
        Raise(b, MeshPacketCodec.BuildChannelPacket("US", a.Me, Mesh, MeshPacketCodec.TextData("once"), packetId: a.Channel()[0].PacketId));
        await SettledAsync(b);

        Assert.Single(b.Channel());
    }

    /// <summary>The kinds of later parts of the app, and one sealed with another channel's key: nothing is shown as a text.</summary>
    [Theory]
    [InlineData(WebTopic.Position)]
    [InlineData(WebTopic.Pin)]
    [InlineData(WebTopic.NodeInfo)]
    public async Task AKindTheAppDoesNotRead_IsNoText(string kind)
    {
        var a = await PeerAsync("Ann");
        var (sam, key) = (TestIds.Identity(5), DirectChannelKeys.Derive(Name, Mesh.Key));
        var topic = WebTopic.ForChannel(kind, key.ChannelId, sam.PublicKey);
        a.DeliverWeb(topic, WebMessage.SealForChannel(key.SealingKey, topic, 5, DirectTexts.Text("a text all the same")));
        var text = WebTopic.ForChannel(WebTopic.Text, key.ChannelId, sam.PublicKey);
        a.DeliverWeb(text, WebMessage.SealForChannel(DirectChannelKeys.Derive("Other", Mesh.Key).SealingKey, text, 6, DirectTexts.Text("sealed with another key")));
        if (kind != WebTopic.Position)
        {
            var dm = a.Seal(sam, kind, DirectTexts.Text("nor in a message"));
            a.DeliverWeb(dm.Topic, dm.Payload);
        }
        await SettledAsync(a);

        Assert.Empty(a.Router.Messages);
    }

    // ---- Sent again ----

    [Fact]
    public async Task ADirectTextThatWasNotConfirmed_GoesAgainAsTheSameBytes_AlsoAfterAReload()
    {
        var a = await PeerAsync("Ann");
        await SendsAsync(a, DeliveryMode.Direct);
        FailWeb(a);
        await a.Router.SendTextAsync("hello", Name);
        await DirectPeer.UntilAsync(() => a.Router.IsFailed(a.Channel()[0]));
        var first = a.WebPublished[0];
        await a.ReloadAsync();
        Assert.True(a.Router.IsFailed(Assert.Single(a.Channel())));
        a.WebPublished.Clear();

        Assert.True(await a.Router.ResendAsync(a.Channel()[0]));
        await SettledAsync(a);

        Assert.Equal((first.Topic, Convert.ToHexString(first.Payload)), (a.WebPublished[0].Topic, Convert.ToHexString(a.WebPublished[0].Payload)));
        Assert.Empty(a.MeshPublished);
    }

    [Theory]
    [InlineData(DeliveryMode.Direct)]
    [InlineData(DeliveryMode.Broadcast)]
    public async Task ATextSentAgainAfterTheUserSwitched_GoesTheOtherWay_UnderItsId_SoNobodySeesItTwice(DeliveryMode first)
    {
        var (a, b) = (await PeerAsync("Ann"), await PeerAsync("Bob"));
        await SendsAsync(a, first);
        if (first == DeliveryMode.Direct) FailWeb(a, arrives: true); else FailMesh(a);
        await a.Router.SendTextAsync("hello", Name);
        await DirectPeer.UntilAsync(() => a.Router.IsFailed(a.Channel()[0]));
        var id = a.Channel()[0].PacketId;

        var other = first == DeliveryMode.Direct ? DeliveryMode.Broadcast : DeliveryMode.Direct;
        await SendsAsync(a, other);
        Assert.True(await a.Router.ResendAsync(a.Channel()[0]));
        await SettledAsync(a); await SettledAsync(b);

        var sent = Assert.Single(a.Channel());
        Assert.Equal((id, other), (sent.PacketId, sent.Mode));
        Assert.False(a.Router.IsFailed(sent));
        Assert.Equal("hello", Assert.Single(b.Channel()).Text);
        // It has alerted when it went Direct, so on Broadcast it says nothing to the server.
        if (other == DeliveryMode.Broadcast) lock (a.MeshSent) Assert.All(a.MeshSent, p => Assert.Empty(p.Headers));
    }

    /// <summary>A Direct text the relay never took cannot have alerted: sent again on Broadcast it does.</summary>
    [Fact]
    public async Task ADirectTextThatNeverWentOut_AlertsWhenItGoesOnBroadcast()
    {
        var a = await PeerAsync("Ann");
        await SendsAsync(a, DeliveryMode.Direct);
        a.WebDm = WebDmStatus.Unproven;
        await a.Router.SendTextAsync("hello", Name);
        await DirectPeer.UntilAsync(() => a.Router.IsFailed(a.Channel()[0]));

        await SendsAsync(a, DeliveryMode.Broadcast);
        await a.Router.ResendAsync(a.Channel()[0]);
        await SettledAsync(a);

        lock (a.MeshSent) Assert.Single(a.MeshSent, p => p.Headers.GetValueOrDefault(AppHeaders.Kind) == AppHeaders.KindText);
    }

    /// <summary>web/ never confirms; with <paramref name="arrives"/> the others get what was sent all the same.</summary>
    private void FailWeb(DirectPeer a, bool arrives = false)
    {
        a.Queue.ConnectedRetryDelay = TimeSpan.FromMilliseconds(1);
        a.Mqtt.Setup(m => m.PublishWebAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<CancellationToken>()))
            .Returns((string topic, byte[] payload, CancellationToken _) =>
            {
                a.WebPublished.Add((topic, payload));
                if (arrives) _relay.RouteWeb(a, topic, payload);
                return Task.FromException(new PublishUnconfirmedException("silence"));
            });
    }

    /// <summary>The relay passes a text on and never confirms it.</summary>
    private void FailMesh(DirectPeer a)
    {
        a.Queue.ConnectedRetryDelay = TimeSpan.FromMilliseconds(1);
        a.Mqtt.Setup(m => m.PublishAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .Returns((string topic, byte[] payload, IReadOnlyDictionary<string, string> _, CancellationToken _) =>
            {
                _relay.RouteMesh(a, topic, payload);
                if (MeshPacketCodec.TryDecode(payload, [Mesh])!.Data!.Portnum != PortNum.TextMessageApp) return Task.CompletedTask;
                return Task.FromException(new PublishUnconfirmedException("silence"));
            });
    }

    // ---- What the user is told ----

    [Fact]
    public async Task WhereTheUserSendsDirect_ARequestSaysSo_AndAPositionAndAPinGoToTheWebApps()
    {
        var a = await PeerAsync("Ann");
        var radio = MeshPacketCodecTests.NewIdentity();
        Raise(a, MeshPacketCodec.BuildChannelPacket("US", radio, Mesh, MeshPacketCodec.NodeInfoData(radio)));
        await SendsAsync(a, DeliveryMode.Direct);

        var status = await a.Router.RequestPositionAsync(radio.NodeNum);
        Assert.Equal(new PositionRequestStatus(PositionRequestState.SendsDirect, Name), status);
        Assert.Equal("Last heard on LongFast, where you send Direct. Asking needs Broadcast there", PositionRequestText.Message(status));
        Assert.True(PositionRequestText.IsProblem(status));
        await a.Router.SendWaypointAsync(new WaypointDraft(0, 47, 8, "Camp", "", 0, false, null, [ConversationKey.ForChannel(Name)]));
        Assert.True(await a.Router.SendPositionAsync(47, 8));
        await SettledAsync(a);
        Assert.Empty(a.MeshPublished);
        Assert.Empty(a.HeldBack);
        Assert.Equal([WebTopic.Pin, WebTopic.Position], a.WebPublished.Select(p => WebTopic.TryParse(p.Topic, out var t) ? t.Kind : "").Order());
    }
}
