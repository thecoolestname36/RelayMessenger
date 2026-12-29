using Google.Protobuf;
using Meshtastic.Protobufs;
using RelayMessenger.Client.Services;
using RelayMessenger.Client.Services.Approvals;
using RelayMessenger.Client.Services.Direct;
using RelayMessenger.Client.Services.Mesh;
using RelayMessenger.Shared.Services;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

/// <summary>
/// When this app may put anything on the air (docs/conversation-modes-plan.md §4.3, §4.4, §4.7): the user sends on Broadcast there and, on a
/// relay that asks for it, an admin has approved it. Web apps and radios on a fake relay, each app behind its own real gate.
/// </summary>
public class BroadcastApprovalTests
{
    private const string Name = "LongFast";
    private static readonly MeshChannel Mesh = MeshChannel.FromBase64(Name, "AQ==");
    private static readonly string Psk = Convert.ToBase64String(Enumerable.Repeat((byte)7, 32).ToArray());

    private readonly FakeRelay _relay = new();

    private static ConversationKey With(MeshIdentity peer) => ConversationKey.ForDirect(peer.NodeNum);

    /// <summary>An app on a relay that asks for approvals; the user sends on Broadcast in LongFast, and nobody has approved anything.</summary>
    private Task<DirectPeer> AskedAsync(string name = "Ann", bool announced = true) => DirectPeer.StartAsync(_relay, name, announced: announced, needsApproval: true);

    /// <summary>A radio the app knows and has heard in LongFast.</summary>
    private static MeshIdentity KnownRadio(DirectPeer a, string channel = Name)
    {
        var radio = MeshPacketCodecTests.NewIdentity();
        a.Nodes.UpdateUser(new MeshUser(radio.NodeNum, "Summit", "SUM", radio.PublicKey, "X", DateTime.UtcNow), channel: channel);
        return radio;
    }

    private static MeshPublish SealedText(MeshIdentity from, DirectPeer to, string text = "are you there?")
        => MeshPacketCodec.BuildPkiPacket("US", from, to.Me.NodeNum, to.Me.PublicKey, MeshPacketCodec.TextData(text), wantAck: true);

    private static void Raise(DirectPeer to, MeshPublish packet) => EverythingTheAppSends.Raise(to, packet);
    private static Task SettledAsync(DirectPeer peer) => EverythingTheAppSends.SettledAsync(peer);

    private static List<PortNum> PortsOn(DirectPeer a, string channel)
        => a.MeshPublished.Where(p => p.Topic.Split('/')[4] == channel).Select(p => MeshPacketCodec.TryDecode(p.Payload, a.Channels.Channels)!.Data!.Portnum).ToList();

    // ---- Both: the choice and the approval ----

    /// <summary>The user sends Direct in the channel and to the person: not one packet of any kind goes on the air, on a relay alone or an asking one.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NothingGoesOnMsh_WithoutTheUsersChoice(bool needsApproval)
    {
        var radio = MeshPacketCodecTests.NewIdentity();
        var chosen = await StartAsync();
        Assert.Equal(EverythingTheAppSends.OnAChannel, EverythingTheAppSends.Kinds((await EverythingTheAppSends.DoAsync(chosen, radio)).Where(p => !p.IsSealed))); // the control
        Assert.Equal(EverythingTheAppSends.Sealed, EverythingTheAppSends.Kinds((await EverythingTheAppSends.DoAsync(await StartAsync(), radio)).Where(p => p.IsSealed)));

        var a = await StartAsync();
        await a.Channels.SetModeAsync(Name, DeliveryMode.Direct);
        a.Nodes.RecordContact(radio.NodeNum, radio.PublicKey, "Summit", "SUM", 1);
        a.Nodes.NoteSeenOnWeb(radio.NodeNum, radio.PublicKey, 1);
        await a.Delivery.SetModeAsync(radio.NodeNum, DeliveryMode.Direct);

        Assert.Empty(await EverythingTheAppSends.DoAsync(a, radio));
        Assert.Empty(a.HeldBack); // nothing was even asked for

        async Task<DirectPeer> StartAsync()
        {
            var peer = await DirectPeer.StartAsync(new FakeRelay(), "Ann", needsApproval: needsApproval);
            if (!needsApproval) return peer;
            peer.Approvals.Set(Name, ApprovalState.Approved, 0);
            peer.Approvals.Set(With(radio), ApprovalState.Approved);
            return peer;
        }
    }

    /// <summary>The other half: the user has chosen Broadcast everywhere, and an admin has approved the channel, the conversation, or neither.</summary>
    [Theory]
    [InlineData(ApprovalState.None)]
    [InlineData(ApprovalState.Pending)]
    [InlineData(ApprovalState.Denied)]
    [InlineData(ApprovalState.Unknown)]
    public async Task TheChoiceIsNotEnough_WithoutAnApproval(ApprovalState notApproved)
    {
        var radio = MeshPacketCodecTests.NewIdentity();
        Task<DirectPeer> StartAsync() => DirectPeer.StartAsync(new FakeRelay(), "Ann", needsApproval: true);
        var (neither, channel, conversation) = (await StartAsync(), await StartAsync(), await StartAsync());
        foreach (var a in new[] { neither, conversation }) a.Approvals.Set(Name, notApproved);
        foreach (var a in new[] { neither, channel }) a.Approvals.Set(With(radio), notApproved);
        channel.Approvals.Set(Name, ApprovalState.Approved, 0);
        conversation.Approvals.Set(With(radio), ApprovalState.Approved);

        Assert.Empty(await EverythingTheAppSends.DoAsync(neither, radio));
        Assert.All(await EverythingTheAppSends.DoAsync(channel, radio), p => Assert.False(p.IsSealed));
        var toTheRadio = await EverythingTheAppSends.DoAsync(conversation, radio);
        Assert.NotEmpty(toTheRadio);
        Assert.All(toTheRadio, p => Assert.True(p.IsSealed)); // the approval of a conversation covers no packet on a channel
        foreach (var a in new[] { neither, channel, conversation }) Assert.Empty(a.HeldBack);

        // What the user wrote in the channel went Direct, as the mode shows.
        Assert.Equal(DeliveryMode.Direct, neither.Channel().Single(m => m.Text == "hello").Mode);
        Assert.Equal(DeliveryMode.Direct, neither.Router.SendsAs(ConversationKey.ForChannel(Name)));
    }

    [Fact]
    public async Task ApprovedIsNotEnough_WithoutTheChoice()
    {
        var a = await AskedAsync();
        var radio = KnownRadio(a);
        await a.Channels.SetModeAsync(Name, DeliveryMode.Direct);
        a.Approvals.Set(Name, ApprovalState.Approved, 3);
        a.Approvals.Set(With(radio), ApprovalState.Approved);

        await a.Router.SendTextAsync("hello", Name);
        Raise(a, MeshPacketCodec.BuildChannelPacket("US", radio, Mesh, MeshPacketCodec.NodeInfoData(radio, wantResponse: true)));
        await SettledAsync(a);
        Assert.Empty(a.MeshPublished);
        Assert.Equal(DeliveryMode.Direct, a.Router.SendsAs(ConversationKey.ForChannel(Name)));

        // The app's own lock says the same, whichever code asks.
        var packet = MeshPacketCodec.BuildChannelPacket("US", a.Me, Mesh, MeshPacketCodec.TextData("hi"));
        await Assert.ThrowsAsync<ArgumentException>(() => a.PublishMesh(packet.Topic, packet.Payload, packet.Headers));
        await a.Channels.SetModeAsync(Name, DeliveryMode.Broadcast);
        await a.PublishMesh(packet.Topic, packet.Payload, packet.Headers);
        a.Approvals.Set(Name, ApprovalState.Denied);
        await Assert.ThrowsAnyAsync<Exception>(() => a.PublishMesh(packet.Topic, packet.Payload, packet.Headers));
    }

    [Fact]
    public async Task OnARelayAlone_NothingAboutAnApprovalCounts_OrShows()
    {
        var a = await DirectPeer.StartAsync(_relay, "Ann");
        var radio = KnownRadio(a);
        a.Approvals.Set(Name, ApprovalState.Denied);
        a.Approvals.Set(With(radio), ApprovalState.Denied);

        await a.Router.SendTextAsync("hello", Name);
        await a.Router.SendDirectTextAsync(radio.NodeNum, "psst");
        await SettledAsync(a);

        Assert.Equal(2, a.MeshPublished.Count);
        Assert.Equal(0, a.Channels.Find(Name)!.Number); // the number is the user's own there
        Assert.Null(a.Router.BroadcastApproval(ConversationKey.ForChannel(Name)));
        Assert.Null(a.Router.BroadcastApproval(With(radio)));
        Assert.False(a.Router.CannotAskForBroadcast);
        Assert.Equal(SendBlock.None, a.Router.BlockOf(With(radio)));
    }

    // ---- A channel's number ----

    [Fact]
    public async Task AnApprovedChannel_TakesTheNumberOfItsApproval_AlsoATakenOne()
    {
        var a = await AskedAsync();
        await a.Channels.SaveAsync([new ChannelConfig(Name, "AQ==", Number: 3), new ChannelConfig("Ridge", Psk, Number: 5), new ChannelConfig("Hikers", Psk)]);
        a.Approvals.Set(Name, ApprovalState.Approved, 3);
        a.Approvals.Set("Hikers", ApprovalState.Approved, 3);

        Assert.Equal((3, 5, 3), (a.Channels.Find(Name)!.Number, a.Channels.Find("Ridge")!.Number, a.Channels.Find("Hikers")!.Number)); // nobody has said anything about Ridge
        Assert.All(a.Channels.Configs, c => Assert.Equal(DeliveryMode.Direct, c.SendsAs)); // the approval is no choice

        a.Approvals.Set("Hikers", ApprovalState.Approved, 6); // approved anew under another number
        Assert.Equal(6, a.Channels.Find("Hikers")!.Number);
    }

    [Fact]
    public async Task ATakenBackApproval_TakesTheNumberAway_AndTheChoiceHoldsAgainOnceItIsBack()
    {
        var a = await AskedAsync();
        a.Approvals.Set(Name, ApprovalState.Approved, 2);
        Assert.Equal((2, DeliveryMode.Broadcast), (a.Channels.Find(Name)!.Number, a.Router.SendsAs(ConversationKey.ForChannel(Name))));

        a.Approvals.Set(Name, ApprovalState.Denied);
        Assert.Equal((null, DeliveryMode.Direct), (a.Channels.Find(Name)!.Number, a.Router.SendsAs(ConversationKey.ForChannel(Name))));
        await a.Router.SendTextAsync("quietly", Name);
        await SettledAsync(a);
        Assert.Empty(a.MeshPublished);
        Assert.Single(a.WebPublished);

        a.Approvals.Set(Name, ApprovalState.Approved, 4);
        await a.Router.SendTextAsync("on the air", Name);
        await SettledAsync(a);
        Assert.Equal(4, a.Channels.Find(Name)!.Number);
        Assert.Single(a.WebPublished);
        Assert.Single(a.MeshPublished);
    }

    /// <summary>
    /// "Radios do not get what you write" was dismissed while the request waited. Once the channel was on the air and the approval is taken
    /// back, it is news again (docs/conversation-modes-plan.md §9).
    /// </summary>
    [Fact]
    public async Task TheRadiosLine_ThatWasDismissedWhileTheRequestWaited_IsBack_OnceTheChannelWasOnTheAir()
    {
        var a = await AskedAsync();
        a.Approvals.Set(Name, ApprovalState.Pending); // the user chose Broadcast, and the admin has not answered
        Assert.Equal((null, DeliveryMode.Direct), (a.Channels.Find(Name)!.Number, a.Router.SendsAs(ConversationKey.ForChannel(Name))));
        await a.Channels.HideRadiosNoteAsync(Name);

        a.Approvals.Set(Name, ApprovalState.Approved, 3);
        Assert.Equal(DeliveryMode.Broadcast, a.Router.SendsAs(ConversationKey.ForChannel(Name)));
        a.Approvals.Set(Name, ApprovalState.Denied);

        Assert.Equal(DeliveryMode.Direct, a.Router.SendsAs(ConversationKey.ForChannel(Name)));
        Assert.False(a.Channels.Find(Name)!.RadiosNoteHidden);
    }

    /// <summary>A number alone puts nothing on the air where the member sends Direct: the line stays dismissed.</summary>
    [Fact]
    public async Task ANumber_ForAChannelTheMemberSendsDirectIn_LeavesTheRadiosLineDismissed()
    {
        var a = await AskedAsync();
        await a.Channels.SetModeAsync(Name, DeliveryMode.Direct);
        await a.Channels.HideRadiosNoteAsync(Name);

        a.Approvals.Set(Name, ApprovalState.Approved, 3); // somebody else asked for Broadcast

        Assert.Equal(3, a.Channels.Find(Name)!.Number);
        Assert.True(a.Channels.Find(Name)!.RadiosNoteHidden);
    }

    /// <summary>A link brings its own number; what the approval says replaces it as soon as it is known.</summary>
    [Fact]
    public async Task AJoinedChannel_KeepsTheLinksNumber_OnlyUntilTheApprovalIsKnown()
    {
        var a = await AskedAsync();
        a.Approvals.Set("Known", ApprovalState.Approved, 7);
        await a.Channels.JoinAsync([new ChannelConfig("Known", Psk, Number: 1), new ChannelConfig("Asked", Psk, Number: 1)]);
        Assert.Equal((7, 1), (a.Channels.Find("Known")!.Number, a.Channels.Find("Asked")!.Number));
        a.Approvals.Set("Asked", ApprovalState.None);
        Assert.Null(a.Channels.Find("Asked")!.Number);
    }

    // ---- Choosing and asking ----

    [Fact]
    public async Task ChoosingBroadcastInAChannel_AsksWithTheNumber_AndSendsDirectUntilItIsApproved()
    {
        var a = await AskedAsync();
        var channel = ConversationKey.ForChannel("Ridge");
        await a.Channels.JoinAsync([new ChannelConfig("Ridge", Psk)]);
        a.Approvals.Set("Ridge", ApprovalState.None);

        await a.Router.ChooseBroadcastAsync(channel, 4);
        Assert.Equal([(ApprovalKinds.Broadcast, channel, (int?)4)], a.Approvals.Asked);
        Assert.Equal((null, DeliveryMode.Direct), (a.Channels.Find("Ridge")!.Number, a.Router.SendsAs(channel)));
        await a.Router.ChooseBroadcastAsync(channel, 4); // it waits already
        Assert.Single(a.Approvals.Asked);

        a.Approvals.Set("Ridge", ApprovalState.Approved, 4);
        Assert.Equal((4, DeliveryMode.Broadcast), (a.Channels.Find("Ridge")!.Number, a.Router.SendsAs(channel)));
        await a.Router.ChooseDirectAsync(channel); // back needs nobody
        await a.Router.ChooseBroadcastAsync(channel, 6); // approved for everybody: nobody is asked
        Assert.Single(a.Approvals.Asked);
        Assert.Equal((4, DeliveryMode.Broadcast), (a.Channels.Find("Ridge")!.Number, a.Router.SendsAs(channel)));
    }

    [Fact]
    public async Task AnAdminsOwnChoice_IsApprovedAtOnce()
    {
        var a = await AskedAsync();
        var b = await AskedAsync("Bob");
        a.Know(b);
        a.Approvals.AnswerTo = ApprovalState.Approved;
        await a.Channels.SetModeAsync(Name, DeliveryMode.Direct);

        await a.Router.ChooseBroadcastAsync(ConversationKey.ForChannel(Name), 2);
        await a.Router.ChooseBroadcastAsync(With(b.Me));

        Assert.Equal((2, DeliveryMode.Broadcast), (a.Channels.Find(Name)!.Number, a.Router.SendsAs(ConversationKey.ForChannel(Name))));
        Assert.Equal(DeliveryMode.Broadcast, a.Router.SendsAs(With(b.Me)));
    }

    /// <summary>Between two web apps it stays Direct until an admin has said yes, and then until the user chooses: nothing changes by itself.</summary>
    [Fact]
    public async Task ChoosingBroadcastForAPerson_AsksFirst_AndChangesTheModeOnlyOnceApproved()
    {
        var a = await AskedAsync();
        var b = await AskedAsync("Bob");
        a.Know(b);

        await a.Router.ChooseBroadcastAsync(With(b.Me));
        Assert.Equal([(ApprovalKinds.Broadcast, With(b.Me), (int?)null)], a.Approvals.Asked);
        Assert.Equal(DeliveryMode.Direct, a.Router.SendsAs(With(b.Me)));
        Assert.Equal(SendBlock.None, a.Router.BlockOf(With(b.Me)));

        a.Approvals.Set(With(b.Me), ApprovalState.Approved);
        Assert.Equal(DeliveryMode.Direct, a.Router.SendsAs(With(b.Me)));
        await a.Router.ChooseBroadcastAsync(With(b.Me));
        Assert.Equal(DeliveryMode.Broadcast, a.Router.SendsAs(With(b.Me)));
        Assert.Single(a.Approvals.Asked);
    }

    [Fact]
    public async Task WhenItCannotBeAsked_NothingChanges_AndTheUserIsTold()
    {
        var a = await AskedAsync();
        var channel = ConversationKey.ForChannel(Name);
        await a.Channels.SetModeAsync(Name, DeliveryMode.Direct);
        a.Approvals.Fails = new InvalidOperationException("The server is not reachable.");
        Assert.Equal("The server is not reachable.", (await Assert.ThrowsAsync<InvalidOperationException>(() => a.Router.ChooseBroadcastAsync(channel, 1))).Message);
        Assert.Equal(DeliveryMode.Direct, a.Channels.Find(Name)!.Mode);
    }

    /// <summary>The relay asks, and this app was built without an address of Relay Services.</summary>
    [Fact]
    public async Task AnAppWithoutRelayServices_OnARelayThatAsks_CannotAsk_AndSaysSo()
    {
        var a = await DirectPeer.StartAsync(_relay, "Ann"); // its Relay Services are not set up
        Assert.False(a.Router.CannotAskForBroadcast);
        a.NeedsApproval = true;
        Assert.True(a.Router.CannotAskForBroadcast);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => a.Router.AskForBroadcastAsync(ConversationKey.ForChannel(Name), 1));
        Assert.Equal(SendBlockText.CannotAsk, ex.Message);
        Assert.Empty(a.Approvals.Asked);
    }

    /// <summary>
    /// Before the first connection the app does not know whether this relay asks. A choice made then would ask no admin where one is
    /// needed, and the conversation would be closed for writing once the app connects.
    /// </summary>
    [Fact]
    public async Task BeforeTheFirstConnection_BroadcastCannotBeChosen_AndNothingChanges()
    {
        var a = await DirectPeer.StartAsync(_relay, "Ann");
        a.Mqtt.SetupGet(m => m.RelayUnknown).Returns(true);
        var b = await DirectPeer.StartAsync(_relay, "Bob");
        a.Know(b);
        a.OpenThread(b);
        await a.Channels.SetModeAsync(Name, DeliveryMode.Direct);
        var (message, channel) = (With(b.Me), ConversationKey.ForChannel(Name));

        foreach (var conversation in new[] { message, channel })
            Assert.Equal(SendBlockText.RelayUnknown, (await Assert.ThrowsAsync<InvalidOperationException>(() => a.Router.ChooseBroadcastAsync(conversation, 1))).Message);
        Assert.Empty(a.Approvals.Asked);
        Assert.Equal((DeliveryMode.Direct, DeliveryMode.Direct), (a.Delivery.ModeOf(b.Me.NodeNum), a.Channels.Find(Name)!.Mode));

        a.Mqtt.SetupGet(m => m.RelayUnknown).Returns(false); // connected, to a relay alone: the choice is the user's own
        await a.Router.ChooseBroadcastAsync(channel, 1);
        await a.Router.ChooseBroadcastAsync(message);
        Assert.Equal((DeliveryMode.Broadcast, DeliveryMode.Broadcast), (a.Delivery.ModeOf(b.Me.NodeNum), a.Channels.Find(Name)!.Mode));
        Assert.Empty(a.Approvals.Asked);
    }

    // ---- With a radio ----

    [Fact]
    public async Task ARadiosMessage_IsShown_AndNotAcknowledged_BeforeAnApproval()
    {
        var a = await AskedAsync();
        a.Approvals.Set(Name, ApprovalState.Approved, 0); // the channel is, the conversation is not
        var radio = KnownRadio(a);

        Raise(a, SealedText(radio, a));
        await SettledAsync(a);
        Assert.Equal("are you there?", Assert.Single(a.Thread(radio)).Text);
        Assert.True(a.Router.IsRequest(radio.NodeNum)); // as any stranger's
        await a.Conversations.ApproveRequestAsync(radio.NodeNum); // the user takes it in, which is no admin's approval
        Assert.Equal(SendBlock.NotApproved, a.Router.BlockOf(With(radio)));
        var closed = await Assert.ThrowsAsync<InvalidOperationException>(() => a.Router.SendDirectTextAsync(radio.NodeNum, "yes"));
        Assert.Equal("Messages to Summit go over the mesh. An admin has to approve that.", closed.Message);
        await SettledAsync(a);
        Assert.Empty(a.MeshPublished);
        Assert.Empty(a.HeldBack);
        Assert.Single(a.Thread(radio));

        a.Approvals.Set(With(radio), ApprovalState.Approved);
        Assert.Equal(SendBlock.None, a.Router.BlockOf(With(radio)));
        Raise(a, SealedText(radio, a, "still there?"));
        await a.Router.SendDirectTextAsync(radio.NodeNum, "yes");
        await SettledAsync(a);
        var sent = a.MeshPublished.Select(p => MeshPacketCodec.TryDecode(p.Payload, [], a.Me, _ => radio.PublicKey)!).ToList();
        Assert.Equal([PortNum.RoutingApp, PortNum.TextMessageApp], sent.Select(d => d.Data!.Portnum)); // the acknowledgment, and the answer
        Assert.All(sent, d => Assert.True(d.IsPki));
    }

    /// <summary>A message to us under a channel's key is acknowledged on that channel: the channel's approval is not enough, the conversation needs its own.</summary>
    [Fact]
    public async Task AMessageUnderAChannelsKey_IsNotAcknowledged_BeforeItsConversationIsApproved()
    {
        var a = await AskedAsync();
        a.Approvals.Set(Name, ApprovalState.Approved, 0);
        var radio = KnownRadio(a);
        MeshPublish Message(string text)
        {
            var p = MeshPacketCodec.BuildChannelPacket("US", radio, Mesh, MeshPacketCodec.TextData(text), a.Me.NodeNum);
            var envelope = ServiceEnvelope.Parser.ParseFrom(p.Payload);
            envelope.Packet.WantAck = true;
            return p with { Payload = envelope.ToByteArray() };
        }

        Raise(a, Message("one"));
        await SettledAsync(a);
        Assert.Single(a.Thread(radio));
        Assert.Empty(a.MeshPublished);
        Assert.Empty(a.HeldBack);

        a.Approvals.Set(With(radio), ApprovalState.Approved);
        Raise(a, Message("two"));
        await SettledAsync(a);
        Assert.Equal([PortNum.RoutingApp], PortsOn(a, Name));

        a.Approvals.Set(Name, ApprovalState.Denied); // it goes back on the channel, so that has to be approved as well
        Raise(a, Message("three"));
        await SettledAsync(a);
        Assert.Equal(3, a.Thread(radio).Count);
        Assert.Single(a.MeshPublished);
        Assert.Empty(a.HeldBack);
    }

    /// <summary>A radio's sealed answer to our message may ask to be acknowledged itself: not once the approval is gone. It still says that our message arrived.</summary>
    [Fact]
    public async Task ARadiosSealedAnswer_IsNotAcknowledged_OnceTheApprovalIsTakenBack()
    {
        var a = await AskedAsync();
        a.Approvals.Set(Name, ApprovalState.Approved, 0);
        var radio = KnownRadio(a);
        a.Approvals.Set(With(radio), ApprovalState.Approved);
        async Task SendAsync(string text)
        {
            await a.Router.SendDirectTextAsync(radio.NodeNum, text);
            await SettledAsync(a);
        }
        void Answer(string text) // straight from the radio, or it is never acknowledged
        {
            var p = MeshPacketCodec.BuildPkiPacket("US", radio, a.Me.NodeNum, a.Me.PublicKey, MeshPacketCodec.AckData(a.Thread(radio).Single(m => m.Text == text).PacketId), wantAck: true);
            var envelope = ServiceEnvelope.Parser.ParseFrom(p.Payload);
            envelope.Packet.HopStart = envelope.Packet.HopLimit = 3;
            Raise(a, p with { Payload = envelope.ToByteArray() });
        }

        await SendAsync("one");
        await SendAsync("two");
        var before = a.MeshPublished.Count;
        Answer("one");
        await SettledAsync(a);
        Assert.Equal(before + 1, a.MeshPublished.Count);

        a.Approvals.Set(With(radio), ApprovalState.Denied);
        Answer("two");
        await SettledAsync(a);
        Assert.All(a.Thread(radio), m => Assert.Equal(Receipt.Delivered, m.Receipt));
        Assert.Equal(before + 1, a.MeshPublished.Count);
        Assert.Empty(a.HeldBack);
    }

    /// <summary>The approval of the conversation covers no packet on a channel, so the radio must have our key from an approved one it is on.</summary>
    [Fact]
    public async Task AFirstMessageToARadio_NeedsAChannelToTellItWhoWeAre()
    {
        var a = await AskedAsync(announced: false);
        await a.Channels.JoinAsync([new ChannelConfig("Ridge", Psk)]);
        var radio = KnownRadio(a);
        a.Approvals.Set(With(radio), ApprovalState.Approved);
        a.Approvals.Set("Ridge", ApprovalState.Approved, 1);
        await a.Channels.SetModeAsync("Ridge", DeliveryMode.Broadcast); // approved and on Broadcast, but the radio is not on it

        Assert.Equal(SendBlock.DoesNotKnowUs, a.Router.BlockOf(With(radio)));
        var closed = await Assert.ThrowsAsync<InvalidOperationException>(() => a.Router.SendDirectTextAsync(radio.NodeNum, "hello"));
        Assert.StartsWith("Summit does not know you yet.", closed.Message);
        await SettledAsync(a);
        Assert.Empty(a.MeshPublished);
        Assert.Empty(a.Thread(radio));

        a.Approvals.Set(Name, ApprovalState.Approved, 0); // and there the user sends on Broadcast
        await a.Router.SendDirectTextAsync(radio.NodeNum, "hello");
        await a.Router.SendDirectTextAsync(radio.NodeNum, "again");
        await SettledAsync(a);
        Assert.Equal([Name, "PKI", "PKI"], a.MeshPublished.Select(p => p.Topic.Split('/')[4]));
        Assert.Equal([PortNum.NodeinfoApp], PortsOn(a, Name));

        // It has our key now, whatever becomes of the channel.
        a.Approvals.Set(Name, ApprovalState.Denied);
        Assert.Equal(SendBlock.None, a.Router.BlockOf(With(radio)));
        await a.Identity.RegenerateAsync(); // nobody has a new one
        a.Approvals.Set(With(radio), ApprovalState.Approved);
        Assert.Equal(SendBlock.DoesNotKnowUs, a.Router.BlockOf(With(radio)));
    }

    /// <summary>It sealed its message with our key, so an answer needs no channel, only the conversation's approval; until it says it has lost the key.</summary>
    [Fact]
    public async Task ARadioThatWroteToUs_KnowsUs()
    {
        var a = await AskedAsync(announced: false);
        await a.Channels.SetModeAsync(Name, DeliveryMode.Direct);
        var radio = KnownRadio(a);
        a.Approvals.Set(With(radio), ApprovalState.Approved);
        Assert.Equal(SendBlock.DoesNotKnowUs, a.Router.BlockOf(With(radio)));

        Raise(a, SealedText(radio, a));
        await SettledAsync(a);
        await a.Router.SendDirectTextAsync(radio.NodeNum, "yes");
        await SettledAsync(a);
        Assert.All(a.MeshPublished, p => Assert.Contains("/PKI/", p.Topic));

        var sent = a.Thread(radio).Single(m => m.IsOutgoing);
        Raise(a, MeshPacketCodec.BuildChannelPacket("US", radio, Mesh, new Data { Portnum = PortNum.RoutingApp, RequestId = sent.PacketId,
            Payload = new Routing { ErrorReason = Routing.Types.Error.PkiUnknownPubkey }.ToByteString() }, a.Me.NodeNum));
        await SettledAsync(a);
        Assert.Equal(Receipt.NeedsKey, a.Thread(radio).Single(m => m.IsOutgoing).Receipt);
        Assert.Equal(SendBlock.DoesNotKnowUs, a.Router.BlockOf(With(radio)));
        Assert.All(a.MeshPublished, p => Assert.Contains("/PKI/", p.Topic)); // and no NodeInfo went where the user sends Direct
    }

    /// <summary>A NodeInfo to one radio is a packet on a channel: a request, a reply, a repair of its missing key. None goes on one without a number.</summary>
    [Fact]
    public async Task ANodeInfoToOneRadio_NeverGoesOnAChannelWithoutANumber()
    {
        var a = await AskedAsync();
        a.Approvals.Set(Name, ApprovalState.Approved, 0);
        var radio = KnownRadio(a);
        a.Approvals.Set(With(radio), ApprovalState.Approved);
        await a.Router.SendDirectTextAsync(radio.NodeNum, "one");
        await SettledAsync(a);

        async Task AllThreeAsync(string text)
        {
            var dm = a.Thread(radio).Last(m => m.IsOutgoing);
            try { await a.Router.RequestUserInfoAsync(radio.NodeNum); } catch (InvalidOperationException) { }
            Raise(a, MeshPacketCodec.BuildChannelPacket("US", radio, Mesh, MeshPacketCodec.NodeInfoData(radio, wantResponse: true), a.Me.NodeNum));
            Raise(a, MeshPacketCodec.BuildChannelPacket("US", radio, Mesh, new Data { Portnum = PortNum.RoutingApp, RequestId = dm.PacketId,
                Payload = new Routing { ErrorReason = Routing.Types.Error.PkiUnknownPubkey }.ToByteString() }, a.Me.NodeNum));
            await SettledAsync(a);
        }

        a.MeshPublished.Clear();
        a.Approvals.Set(Name, ApprovalState.Denied); // no number any more; the conversation is approved as before
        Assert.Null(a.Channels.Find(Name)!.Number);
        await AllThreeAsync("without");
        Assert.Empty(a.MeshPublished);
        Assert.Empty(a.HeldBack);

        a.Approvals.Set(Name, ApprovalState.Approved, 0);
        await AllThreeAsync("with");
        Assert.Equal(3, PortsOn(a, Name).Count(p => p == PortNum.NodeinfoApp));
    }

    // ---- "Announce node" ----

    [Fact]
    public async Task AnnounceNode_GoesToEveryChannel_ByItsMode()
    {
        var a = await AskedAsync(announced: false);
        var b = await AskedAsync("Bob");
        ChannelConfig[] channels = [new ChannelConfig(Name, "AQ==").OnAir(0), new ChannelConfig("Ridge", Psk).OnAir(1), new ChannelConfig("Hikers", Psk), new ChannelConfig("Asked", Psk).OnAir(2)];
        foreach (var peer in new[] { a, b }) await peer.Channels.SaveAsync(channels);
        a.Approvals.Set(Name, ApprovalState.Approved, 0);
        a.Approvals.Set("Ridge", ApprovalState.Approved, 1);
        a.Approvals.Set("Asked", ApprovalState.Pending); // chosen, not approved: the user sends Direct there
        await a.Identity.UpdateNamesAsync("Ann of the hills", "ANN");

        await a.Router.AnnounceNodeAsync();
        await SettledAsync(a); await SettledAsync(b);

        Assert.Equal([Name, "Ridge"], a.MeshPublished.Select(p => p.Topic.Split('/')[4]));
        Assert.Equal([PortNum.NodeinfoApp], PortsOn(a, "Ridge"));
        var direct = a.WebPublished.Select(p => { Assert.True(WebTopic.TryParse(p.Topic, out var t)); return (Topic: t, p.Payload); }).ToList();
        Assert.Equal(["Asked", "Hikers"], direct.Select(p => channels.Single(c => DirectChannelKeys.Derive(c.Name, MeshCrypto.ExpandPsk(c.Psk)).ChannelId == p.Topic.Address).Name).Order());
        Assert.All(direct, p => Assert.Equal(WebTopic.NodeInfo, p.Topic.Kind));
        // Meshtastic's own message, byte for byte, inside the seal.
        var key = DirectChannelKeys.Derive("Hikers", MeshCrypto.ExpandPsk(Psk));
        var hikers = direct.Single(p => p.Topic.Address == key.ChannelId);
        Assert.Equal(MeshPacketCodec.NodeInfoData(a.Me).Payload.ToByteArray(), WebMessage.OpenForChannel(key.SealingKey, hikers.Topic, hikers.Payload));

        Assert.Equal([(Name, DeliveryMode.Broadcast), ("Ridge", DeliveryMode.Broadcast), ("Asked", DeliveryMode.Direct), ("Hikers", DeliveryMode.Direct)],
            a.Router.LastAnnounce.Select(l => (l.Channel, l.Mode)));
        Assert.All(a.Router.LastAnnounce, l => Assert.Equal(AnnounceState.Sent, l.State));
        Assert.Equal("Ann of the hills", b.Nodes.GetUser(a.Me.NodeNum)!.LongName);
    }

    [Fact]
    public async Task AnAnnounceOnWeb_TeachesTheOthersKeyAndNames_AndOneUnderAnotherKeyIsDropped()
    {
        var a = await DirectPeer.StartAsync(_relay, "Annabel");
        var b = await DirectPeer.StartAsync(_relay, "Bob");
        await a.Channels.SetModeAsync(Name, DeliveryMode.Direct);
        await a.Router.AnnounceNodeAsync();
        await SettledAsync(a); await SettledAsync(b);
        Assert.Equal(a.Me.PublicKey, b.Nodes.GetPublicKey(a.Me.NodeNum));
        Assert.Equal(("Annabel", "Anna"), (b.Nodes.GetUser(a.Me.NodeNum)!.LongName, b.Nodes.GetUser(a.Me.NodeNum)!.ShortName));
        Assert.True(b.Delivery.IsSeenOnWeb(a.Me.NodeNum));
        Assert.Empty(b.Channel()); // no text
        Assert.Empty(b.WebPublished); // and no answer

        // Sam's topic with somebody else's node info in it, with none, and with rubbish.
        var (sam, key) = (TestIds.Identity(5), DirectChannelKeys.Derive(Name, Mesh.Key));
        foreach (var content in new[] { MeshPacketCodec.NodeInfoData(TestIds.Identity(6)).Payload.ToByteArray(), [], [1, 2, 3] })
        {
            var topic = WebTopic.ForChannel(WebTopic.NodeInfo, key.ChannelId, sam.PublicKey);
            b.DeliverWeb(topic, WebMessage.SealForChannel(key.SealingKey, topic, MeshCrypto.NewPacketId(), content));
        }
        await SettledAsync(b);
        Assert.Null(b.Nodes.GetUser(sam.NodeNum));
        Assert.Null(b.Nodes.GetUser(TestIds.Identity(6).NodeNum));
        Assert.Empty(b.WebPublished);
    }

    [Theory]
    [InlineData(BroadcastRefusal.NotApproved)]
    [InlineData(BroadcastRefusal.Unchecked)]
    public async Task AnAnnounceTheRelayRefuses_GoesDirectInstead_AndSaysWhy_AndTheAppsOwnNodeInfoIsSilent(BroadcastRefusal reason)
    {
        var a = await AskedAsync(announced: false);
        a.Approvals.Set(Name, ApprovalState.Approved, 0);
        a.Refuses = reason;

        await a.Router.AnnounceNodeAsync();
        await SettledAsync(a);
        Assert.Equal([new AnnounceLine(Name, DeliveryMode.Direct, AnnounceState.Sent, reason)], a.Router.LastAnnounce);
        Assert.Single(a.WebPublished);
        Assert.False(await a.Identity.IsParticipatingAsync()); // the mesh knows nothing of us

        // The one that goes ahead of a text goes nowhere else, and is tried again with the next text.
        a.WebPublished.Clear();
        await a.Router.SendTextAsync("hello", Name);
        await SettledAsync(a);
        Assert.Equal([WebTopic.Text], a.WebPublished.Select(p => WebTopic.TryParse(p.Topic, out var t) ? t.Kind : ""));
        a.Refuses = BroadcastRefusal.None;
        await a.Router.SendTextAsync("again", Name);
        await SettledAsync(a);
        Assert.Equal([PortNum.NodeinfoApp, PortNum.TextMessageApp], PortsOn(a, Name));
        Assert.True(await a.Identity.IsParticipatingAsync());
    }

    // ---- Who is writing ----

    [Fact]
    public async Task AnUnknownWebSender_IsAskedOnWeb_ARadioOnMsh()
    {
        var a = await DirectPeer.StartAsync(_relay, "Ann");
        var b = await DirectPeer.StartAsync(_relay, "Bob"); // has announced on the mesh before Ann was there
        var text = MeshPacketCodec.BuildChannelPacket("US", b.Me, Mesh, MeshPacketCodec.TextData("hello from Bob"));
        a.Mqtt.Raise(m => m.RawMessageReceived += null, new MeshDelivery(text.Topic, text.Payload, null, false, b.Me.PublicKey));
        await DirectPeer.UntilAsync(() => a.Nodes.GetUser(b.Me.NodeNum) is { LongName: "Bob" });

        Assert.Empty(a.MeshPublished);
        Assert.Equal([(b.Me.PublicKey, 0)], a.Sent(WebTopic.NodeInfo).Select(q => (q.Topic.AddressKey, q.Content.Length))); // Bob alone, an empty question
        Assert.Equal([a.Me.PublicKey], b.Sent(WebTopic.NodeInfo).Select(q => q.Topic.AddressKey)); // and his answer to her alone
        Assert.Equal(b.Me.PublicKey, a.Nodes.GetPublicKey(b.Me.NodeNum));

        a.WebPublished.Clear();
        var radio = MeshPacketCodecTests.NewIdentity();
        Raise(a, MeshPacketCodec.BuildChannelPacket("US", radio, Mesh, MeshPacketCodec.TextData("hello from a radio")));
        Raise(a, MeshPacketCodec.BuildChannelPacket("US", radio, Mesh, MeshPacketCodec.TextData("and again")));
        await SettledAsync(a);
        Assert.Empty(a.WebPublished);
        var asked = MeshPacketCodec.TryDecode(Assert.Single(a.MeshPublished).Payload, [Mesh])!; // once, however much it writes
        Assert.Equal((radio.NodeNum, PortNum.NodeinfoApp, true), (asked.Packet.To, asked.Data!.Portnum, asked.Data.WantResponse));
    }

    /// <summary>The request carries the asker's name and key: a user on Direct, or without an approval, sends it to no radio. A web user is asked all the same.</summary>
    [Theory]
    [InlineData(DeliveryMode.Direct, ApprovalState.Approved)]
    [InlineData(DeliveryMode.Broadcast, ApprovalState.None)]
    public async Task WhereNothingMayGoOnTheAir_OnlyWebUsersAreAsked(DeliveryMode mode, ApprovalState approval)
    {
        var a = await AskedAsync();
        await a.Channels.SetModeAsync(Name, mode);
        a.Approvals.Set(Name, approval, 0);
        var (radio, web) = (MeshPacketCodecTests.NewIdentity(), MeshPacketCodecTests.NewIdentity());
        Raise(a, MeshPacketCodec.BuildChannelPacket("US", radio, Mesh, MeshPacketCodec.TextData("hello from a radio")));
        var text = MeshPacketCodec.BuildChannelPacket("US", web, Mesh, MeshPacketCodec.TextData("hello from the web"));
        a.Mqtt.Raise(m => m.RawMessageReceived += null, new MeshDelivery(text.Topic, text.Payload, null, false, web.PublicKey));
        await SettledAsync(a);

        Assert.Empty(a.MeshPublished);
        Assert.Empty(a.HeldBack);
        Assert.Equal([web.PublicKey], a.Sent(WebTopic.NodeInfo).Select(q => q.Topic.AddressKey));
    }

    [Fact]
    public async Task ARadioIsAskedAfterAWhile_AndNotWhenItsNodeInfoHasComeMeanwhile()
    {
        var a = await DirectPeer.StartAsync(_relay, "Ann");
        var (quick, slow) = (MeshPacketCodecTests.NewIdentity(), MeshPacketCodecTests.NewIdentity());
        Assert.InRange(new MessageRouterService(a.Mqtt.Object, a.Nodes, a.Identity, a.Channels, Microsoft.Extensions.Logging.Abstractions.NullLogger<MessageRouterService>.Instance).AskRadioDelay(),
            TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(10)); // what the app itself waits
        a.Router.AskRadioDelay = () => TimeSpan.FromMilliseconds(200);
        foreach (var radio in new[] { quick, slow }) Raise(a, MeshPacketCodec.BuildChannelPacket("US", radio, Mesh, MeshPacketCodec.TextData("hello")));
        Raise(a, MeshPacketCodec.BuildChannelPacket("US", quick, Mesh, MeshPacketCodec.NodeInfoData(quick)));
        Assert.Empty(a.MeshPublished);

        await DirectPeer.UntilAsync(() => a.MeshPublished.Count > 0);
        await DirectPeer.QuietAsync();
        Assert.Equal(slow.NodeNum, MeshPacketCodec.TryDecode(Assert.Single(a.MeshPublished).Payload, [Mesh])!.Packet.To);
    }

    [Fact]
    public async Task AQuestionOnWeb_IsAnsweredOnlyOnceOurNodeInfoWentOutOnTheMesh_AndNotAgainAtOnce_NorFromHistory()
    {
        var a = await DirectPeer.StartAsync(_relay, "Ann", announced: false);
        var asker = MeshPacketCodecTests.NewIdentity();
        Task AskAsync(bool replayed = false)
        {
            var (topic, payload, _) = a.Seal(asker, WebTopic.NodeInfo, []);
            if (replayed) return a.ReplayWebAsync(topic, payload, DateTime.UtcNow);
            a.DeliverWeb(topic, payload);
            return SettledAsync(a);
        }

        await AskAsync();
        Assert.Empty(a.WebPublished); // it would tell more than the mesh knows
        await a.Router.SendTextAsync("hello", Name);
        await SettledAsync(a);
        await AskAsync(replayed: true);
        await SettledAsync(a);
        Assert.Empty(a.WebPublished);

        await AskAsync();
        await AskAsync();
        var (answer, _, content) = Assert.Single(a.Sent(WebTopic.NodeInfo));
        Assert.Equal(asker.PublicKey, answer.AddressKey);
        Assert.Equal(MeshPacketCodec.NodeInfoData(a.Me).Payload.ToByteArray(), content);
        Assert.Null(a.Nodes.GetUser(asker.NodeNum)); // a question says nothing about who asks
    }

    /// <summary>Anybody can send one: only who was asked, or is known, changes the node list.</summary>
    [Fact]
    public async Task ANodeInfoOnWeb_ThatNobodyAskedFor_IsDropped()
    {
        var a = await DirectPeer.StartAsync(_relay, "Ann");
        var stranger = MeshPacketCodecTests.NewIdentity();
        var (topic, payload, _) = a.Seal(stranger, WebTopic.NodeInfo, MeshPacketCodec.NodeInfoData(stranger).Payload.ToByteArray());
        a.DeliverWeb(topic, payload);
        await SettledAsync(a);
        Assert.Null(a.Nodes.GetUser(stranger.NodeNum));
    }

    /// <summary>
    /// A radio that was asked over the air answers there. A key can be made for its node number, and who sends a NodeInfo here under it is not the
    /// radio: taken, the user's next message to the radio would go to them.
    /// </summary>
    [Fact]
    public async Task ARadioThatWasAsked_IsNotAnsweredForOnWeb()
    {
        var a = await DirectPeer.StartAsync(_relay, "Ann");
        var radio = MeshPacketCodecTests.NewIdentity();
        Raise(a, MeshPacketCodec.BuildChannelPacket("US", radio, Mesh, MeshPacketCodec.TextData("hello from a radio")));
        await SettledAsync(a);
        Assert.Single(a.MeshPublished); // asked

        var (topic, payload, _) = a.Seal(radio, WebTopic.NodeInfo, MeshPacketCodec.NodeInfoData(radio).Payload.ToByteArray());
        a.DeliverWeb(topic, payload);
        await SettledAsync(a);

        Assert.Null(a.Nodes.GetPublicKey(radio.NodeNum));
        Assert.False(a.Delivery.IsSeenOnWeb(radio.NodeNum));
    }

    /// <summary>A sealed Broadcast message from a web user whose key we lack: they are asked on <c>web/</c>, also after a reload, and it opens.</summary>
    [Fact]
    public async Task AMessageThatWaitsForAWebUsersKey_AsksThemOnWeb_AndOpens()
    {
        var a = await AskedAsync(); // nothing is approved: a radio could not be asked
        var b = await DirectPeer.StartAsync(_relay, "Bob");
        b.Know(a, seen: false);
        b.Online = false;
        await b.Router.SendDirectTextAsync(a.Me.NodeNum, "it is me");
        await SettledAsync(a);
        Assert.True(a.Router.IsWaitingForNodeInfo(b.Me.NodeNum));
        Assert.Single(a.Sent(WebTopic.NodeInfo));

        b.Online = true;
        var question = a.WebPublished.Single();
        Assert.True(WebTopic.TryParse(question.Topic, out var t));
        b.DeliverWeb(t, question.Payload);
        await DirectPeer.UntilAsync(() => a.Thread(b).Count == 1);
        Assert.Equal("it is me", a.Thread(b).Single().Text);
        Assert.Empty(a.MeshPublished);
    }
}
