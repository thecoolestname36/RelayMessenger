using Google.Protobuf;
using Meshtastic.Protobufs;
using Moq;
using RelayMessenger.Client.Services;
using RelayMessenger.Client.Services.Direct;
using RelayMessenger.Client.Services.Mesh;
using RelayMessenger.Shared.Services;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

/// <summary>
/// Reactions (docs/reactions-plan.md), as the Meshtastic apps send them: a text with the emoji flag and the id of the message,
/// on its channel, as a PKI DM, or sealed on <c>web/1/react</c> in a Direct DM. Two apps and a radio on a fake relay.
/// </summary>
public class MessageRouterReactionTests
{
    private static readonly MeshChannel Chan = MeshChannel.FromBase64("LongFast", "AQ==");
    private readonly FakeRelay _relay = new();

    private async Task<(DirectPeer A, DirectPeer B)> PairAsync()
    {
        var a = await DirectPeer.StartAsync(_relay, "Ann");
        var b = await DirectPeer.StartAsync(_relay, "Bob");
        a.Know(b); b.Know(a);
        a.OpenThread(b); b.OpenThread(a);
        return (a, b);
    }

    private static IReadOnlyList<ChatMessage> Channel(DirectPeer p) => p.Router.MessagesIn(ConversationKey.ForChannel("LongFast"));

    private static Data DataOf(byte[] envelope, MeshIdentity reader, MeshIdentity sender)
        => MeshPacketCodec.TryDecode(envelope, [Chan], reader, n => n == sender.NodeNum ? sender.PublicKey : null)!.Data!;

    private static MeshIdentity KnownRadio(DirectPeer a)
    {
        var radio = MeshPacketCodecTests.NewIdentity();
        a.Nodes.UpdateUser(new MeshUser(radio.NodeNum, "Radio", "RAD", radio.PublicKey, "X", DateTime.UtcNow));
        return radio;
    }

    private void FromRadio(DirectPeer to, MeshPublish publish)
        => to.Mqtt.Raise(m => m.RawMessageReceived += null, new MeshDelivery(publish.Topic, publish.Payload, DateTimeOffset.FromUnixTimeMilliseconds(_relay.Next()).UtcDateTime, false));

    // ---- On a channel ----

    [Fact]
    public async Task AChannelReaction_GoesAsMeshtasticSendsOne_AndShowsAsAChipUnderTheMessage()
    {
        var (a, b) = await PairAsync();
        await a.Router.SendTextAsync("summit at noon", "LongFast");
        await DirectPeer.UntilAsync(() => Channel(b).Count == 1);
        var target = Channel(b).Single();

        Assert.True(await b.Router.SendReactionAsync(target, "👍"));
        await DirectPeer.UntilAsync(() => Channel(a).Count == 2);

        var wire = DataOf(b.MeshPublished.Last().Payload, a.Me, b.Me);
        Assert.Equal((PortNum.TextMessageApp, 1u, target.PacketId, "👍"), (wire.Portnum, wire.Emoji, wire.ReplyId, wire.Payload.ToStringUtf8()));
        var chip = Assert.Single(MessageReactions.Of(Channel(a), a.Me.NodeNum).ChipsOf(Channel(a).First(m => !m.IsReaction)));
        Assert.Equal(("👍", 1, false), (chip.Emoji, chip.Count, chip.Mine));
        Assert.True(Assert.Single(MessageReactions.Of(Channel(b), b.Me.NodeNum).ChipsOf(target)).Mine); // shown at once on the sender's side too
    }

    [Fact]
    public async Task TheSameEmojiTwice_IsSentOnce()
    {
        var (a, b) = await PairAsync();
        await a.Router.SendTextAsync("hi", "LongFast");
        await DirectPeer.UntilAsync(() => Channel(b).Count == 1);
        var target = Channel(b).Single();

        Assert.True(await b.Router.SendReactionAsync(target, "😂"));
        Assert.False(await b.Router.SendReactionAsync(target, "😂"));
        Assert.True(await b.Router.SendReactionAsync(target, "❤️")); // another emoji is another reaction
        await DirectPeer.UntilAsync(() => Channel(a).Count == 3);
        await DirectPeer.QuietAsync();

        Assert.Equal(3, Channel(a).Count);
    }

    [Fact]
    public async Task OnlyAReactionToOneOfOurMessages_IsUnread()
    {
        var (a, b) = await PairAsync();
        await a.Router.SendTextAsync("ours", "LongFast");
        await b.Router.SendTextAsync("theirs", "LongFast");
        await DirectPeer.UntilAsync(() => Channel(a).Count == 2 && Channel(b).Count == 2);
        a.Conversations.MarkRead(ConversationKey.ForChannel("LongFast"));

        await b.Router.SendReactionAsync(Channel(b).Single(m => m.Text == "theirs"), "👍"); // on their own message: not news for us
        await DirectPeer.UntilAsync(() => Channel(a).Count == 3);
        var summary = a.Conversations.GetConversations().Single(c => c.Key == ConversationKey.ForChannel("LongFast"));
        Assert.Equal(0, summary.UnreadCount);
        Assert.DoesNotContain("reacted", summary.Subtitle);

        await b.Router.SendReactionAsync(Channel(b).Single(m => m.Text == "ours"), "❤️");
        await DirectPeer.UntilAsync(() => Channel(a).Count == 4);
        Assert.Equal(1, a.Conversations.GetConversations().Single(c => c.Key == ConversationKey.ForChannel("LongFast")).UnreadCount);
    }

    [Fact]
    public async Task AReaction_IsSavedWithItsMessageId_AndComesBackAfterAReload()
    {
        var (a, b) = await PairAsync();
        await a.Router.SendTextAsync("hi", "LongFast");
        await DirectPeer.UntilAsync(() => Channel(b).Count == 1);
        var target = Channel(b).Single();
        await b.Router.SendReactionAsync(target, "🙏");

        await b.ReloadAsync();

        var back = Channel(b).Single(m => m.IsReaction);
        Assert.Equal((target.PacketId, "🙏"), (back.ReplyId, back.Text));
        Assert.Single(MessageReactions.Of(Channel(b), b.Me.NodeNum).ChipsOf(target));
    }

    // ---- DMs ----

    [Fact]
    public async Task ADirectReaction_IsSealedOnWebReact_NeverOnMsh_AndIsNotConfirmedWithAnAck()
    {
        var (a, b) = await PairAsync();
        await a.Router.SendDirectTextAsync(b.Me.NodeNum, "hello");
        await DirectPeer.UntilAsync(() => b.Thread(a).Count == 1);
        var target = b.Thread(a).Single();
        var meshBefore = b.MeshPublished.Count;

        Assert.True(await b.Router.SendReactionAsync(target, "👍"));
        await DirectPeer.UntilAsync(() => a.Thread(b).Count == 2);
        await DirectPeer.QuietAsync();

        var sent = Assert.Single(b.Sent(WebTopic.React));
        Assert.Equal(new WebReaction(target.PacketId, "👍", WebMessage.ReadReaction(sent.Content)!.SentMs), WebMessage.ReadReaction(sent.Content));
        Assert.Equal(meshBefore, b.MeshPublished.Count);
        var got = a.Thread(b).Single(m => m.IsReaction);
        Assert.Equal((target.PacketId, DeliveryMode.Direct, false), (got.ReplyId, got.Mode, got.IsOutgoing));
        Assert.DoesNotContain(a.AcksSent(), ids => ids.Contains(sent.Id));
        Assert.Single(MessageReactions.Of(a.Thread(b), a.Me.NodeNum).ChipsOf(a.Thread(b).Single(m => !m.IsReaction)));
    }

    [Fact]
    public async Task ABroadcastDmReaction_IsAPkiPacketThatAsksForAnAcknowledgment()
    {
        var (a, _) = await PairAsync();
        var radio = KnownRadio(a);
        a.Router.OpenThread(radio.NodeNum); // their first text is no request
        var text = MeshPacketCodec.BuildPkiPacket("US", radio, a.Me.NodeNum, a.Me.PublicKey, MeshPacketCodec.TextData("hello"));
        FromRadio(a, text);
        await DirectPeer.UntilAsync(() => a.Thread(radio).Count == 1);

        Assert.True(await a.Router.SendReactionAsync(a.Thread(radio).Single(), "😮"));
        bool IsReaction((string Topic, byte[] Payload) p) => p.Topic.Contains("/PKI/") && DataOf(p.Payload, radio, a.Me).Emoji == 1;
        await DirectPeer.UntilAsync(() => a.MeshPublished.Any(IsReaction)); // our NodeInfo may go first

        var sent = a.MeshPublished.Single(IsReaction);
        var packet = ServiceEnvelope.Parser.ParseFrom(sent.Payload).Packet;
        var wire = DataOf(sent.Payload, radio, a.Me);
        Assert.True(packet.WantAck);
        Assert.Equal((radio.NodeNum, 1u, text.Packet.Id, "😮"), (packet.To, wire.Emoji, wire.ReplyId, wire.Payload.ToStringUtf8()));
    }

    [Fact]
    public async Task ARadiosReaction_ShowsUnderTheMessage_AndARadiosReplyNamesWhatItAnswers()
    {
        var (a, _) = await PairAsync();
        var radio = KnownRadio(a);
        await a.Router.SendDirectTextAsync(radio.NodeNum, "are you there");
        var ours = a.Thread(radio).Single();

        FromRadio(a, MeshPacketCodec.BuildPkiPacket("US", radio, a.Me.NodeNum, a.Me.PublicKey, MeshPacketCodec.TextData("👍", ours.PacketId, emoji: true)));
        FromRadio(a, MeshPacketCodec.BuildPkiPacket("US", radio, a.Me.NodeNum, a.Me.PublicKey, MeshPacketCodec.TextData("yes", ours.PacketId)));
        await DirectPeer.UntilAsync(() => a.Thread(radio).Count == 3);

        var rx = MessageReactions.Of(a.Thread(radio), a.Me.NodeNum);
        Assert.Equal("👍", Assert.Single(rx.ChipsOf(ours)).Emoji);
        var reply = a.Thread(radio).Single(m => m.Text == "yes");
        Assert.False(reply.IsReaction);
        Assert.Same(ours, rx.Target(reply.ReplyId));
        var summary = a.Conversations.GetConversations().Single(c => c.Key == ConversationKey.ForDirect(radio.NodeNum));
        Assert.Equal(2, summary.UnreadCount); // the reaction (on ours) and the reply
    }

    [Fact]
    public async Task AReactionThatIsNotOneEmoji_IsDropped()
    {
        var (a, _) = await PairAsync();
        var radio = KnownRadio(a);
        await a.Router.SendDirectTextAsync(radio.NodeNum, "hi");
        var ours = a.Thread(radio).Single();

        FromRadio(a, MeshPacketCodec.BuildPkiPacket("US", radio, a.Me.NodeNum, a.Me.PublicKey, MeshPacketCodec.TextData("a long text, not an emoji", ours.PacketId, emoji: true)));
        await DirectPeer.QuietAsync();

        Assert.Single(a.Thread(radio));
        await Assert.ThrowsAsync<ArgumentException>(() => a.Router.SendReactionAsync(ours, "ok"));
    }

    [Fact]
    public async Task AReaction_NeverStartsAConversation_NorARequest()
    {
        var a = await DirectPeer.StartAsync(_relay, "Ann");
        var b = await DirectPeer.StartAsync(_relay, "Bob");
        a.Know(b); b.Know(a); // keys known, but no conversation yet

        var (topic, payload, _) = b.Seal(a.Me, WebTopic.React, ServicesJson.Serialize(new WebReaction(1234, "👍", 1)));
        b.DeliverWeb(topic, payload);
        await DirectPeer.QuietAsync();

        Assert.DoesNotContain(b.Conversations.GetConversations(), c => c.Key == ConversationKey.ForDirect(a.Me.NodeNum));
        Assert.False(b.Router.IsRequest(a.Me.NodeNum));

        var text = b.Seal(a.Me, WebTopic.Text, DirectTexts.Text("hi", "Ann"));
        b.DeliverWeb(text.Topic, text.Payload);
        await DirectPeer.UntilAsync(() => b.Router.IsRequest(a.Me.NodeNum)); // their first text is still a request
    }

    [Fact]
    public async Task AReaction_FromAKeyNotOnRecord_OrWhileARequestWaits_WaitsForTheApproval_AndADenialDropsIt()
    {
        var a = await DirectPeer.StartAsync(_relay, "Ann");
        var b = await DirectPeer.StartAsync(_relay, "Bob");

        var unknown = b.Seal(a.Me, WebTopic.React, ServicesJson.Serialize(new WebReaction(1, "👍", 1)));
        b.DeliverWeb(unknown.Topic, unknown.Payload);
        var text = b.Seal(a.Me, WebTopic.Text, DirectTexts.Text("hi", "Ann"));
        b.DeliverWeb(text.Topic, text.Payload);
        await DirectPeer.UntilAsync(() => b.Router.IsRequest(a.Me.NodeNum));
        var waiting = b.Seal(a.Me, WebTopic.React, ServicesJson.Serialize(new WebReaction(text.Id, "👍", 1)));
        b.DeliverWeb(waiting.Topic, waiting.Payload);
        await DirectPeer.QuietAsync();

        Assert.DoesNotContain(b.Thread(a), m => m.IsReaction);
        Assert.False(await b.Router.SendReactionAsync(b.Thread(a).Single(), "👍")); // nor does one go out before the request is answered

        await b.Router.ApproveRequestAsync(a.Me.NodeNum);

        Assert.Equal([1u, text.Id], b.Thread(a).Where(m => m.IsReaction).Select(m => m.ReplyId).Order().ToArray());
        Assert.Single(MessageReactions.Of(b.Thread(a), b.Me.NodeNum).ChipsOf(b.Thread(a).Single(m => !m.IsReaction)));
    }

    [Fact]
    public async Task AFreshDevice_KeepsThePeersReaction_WhenHistoryBringsItBeforeTheirKeyAndOurOwnText()
    {
        var (a, b) = await PairAsync();
        var fresh = await DirectPeer.StartAsync(_relay, "Ann2", Convert.ToBase64String(a.Me.PrivateKey));
        var ours = MeshCrypto.NewPacketId();
        var own = WebTopic.Build(WebTopic.Text, b.Me.PublicKey, a.Me.PublicKey);
        var theirs = fresh.Seal(b.Me, WebTopic.Text, DirectTexts.Text("hey", "Bob"));
        var reaction = fresh.Seal(b.Me, WebTopic.React, ServicesJson.Serialize(new WebReaction(ours, "👍", 1)));
        var now = _relay.Next();

        // Newest first, as a history page brings them: their reaction, their text, then ours, which shows it is no request.
        fresh.Router.SetStreaming(true);
        await fresh.ReplayWebAsync(reaction.Topic, reaction.Payload, At(now));
        await fresh.ReplayWebAsync(theirs.Topic, theirs.Payload, At(now - 5_000));
        await fresh.ReplayWebAsync(own, WebMessage.Seal(a.Me.PrivateKey, own, ours, DirectTexts.Text("hello", "Ann")), At(now - 10_000));
        fresh.Router.SetStreaming(false);

        Assert.False(fresh.Router.IsRequest(b.Me.NodeNum));
        var target = fresh.Thread(b).Single(m => m.PacketId == ours);
        Assert.Equal("👍", Assert.Single(MessageReactions.Of(fresh.Thread(b), fresh.Me.NodeNum).ChipsOf(target)).Emoji);
    }

    [Fact]
    public async Task AReactionOnMsh_InADirectDm_IsIgnoredAndNotAcknowledged_AsATextWouldBe()
    {
        // Anyone with the channel key can send a packet "from" Bob to Ann: a Direct DM takes Bob's reactions on web/ only.
        var (a, b) = await PairAsync();
        await a.Router.SendDirectTextAsync(b.Me.NodeNum, "hello");
        var ours = a.Thread(b).Single();
        await DirectPeer.QuietAsync();
        var meshBefore = a.MeshPublished.Count;

        FromRadio(a, Forged(b.Me, a.Me, ours.PacketId, "💩"));
        await DirectPeer.QuietAsync();

        Assert.DoesNotContain(a.Thread(b), m => m.IsReaction);
        Assert.Equal(meshBefore, a.MeshPublished.Count); // no acknowledgment on msh/
        Assert.Equal(0, a.Conversations.GetConversations().Single(c => c.Key == ConversationKey.ForDirect(b.Me.NodeNum)).UnreadCount);

        // A Broadcast DM takes it, as it takes such a text (the radio may lack our key).
        await a.Router.SetDirectDeliveryAsync(b.Me.NodeNum, false);
        FromRadio(a, Forged(b.Me, a.Me, ours.PacketId, "👍"));
        await DirectPeer.UntilAsync(() => a.Thread(b).Any(m => m.IsReaction));
        await DirectPeer.UntilAsync(() => a.MeshPublished.Count > meshBefore);
    }

    /// <summary>A live reaction under the channel key, from <paramref name="from"/> to <paramref name="to"/>, that asks for an acknowledgment.</summary>
    private static MeshPublish Forged(MeshIdentity from, MeshIdentity to, uint target, string emoji)
    {
        var publish = MeshPacketCodec.BuildChannelPacket("US", from, Chan, MeshPacketCodec.TextData(emoji, target, emoji: true), to.NodeNum);
        var envelope = ServiceEnvelope.Parser.ParseFrom(publish.Payload);
        envelope.Packet.WantAck = true;
        envelope.Packet.RxTime = (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds(); // live: one that is not old would be acknowledged
        return publish with { Payload = envelope.ToByteArray(), Packet = envelope.Packet };
    }

    private static DateTime At(long ms) => DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime;

    // ---- Our reaction that did not go out ----

    [Fact]
    public async Task AReactionTheRelayRefused_ShowsAsNotSent_AndTheSameEmojiSendsItAgain()
    {
        var (a, b) = await PairAsync();
        await a.Router.SendTextAsync("hi", "LongFast");
        await DirectPeer.UntilAsync(() => Channel(b).Count == 1);
        var target = Channel(b).Single();
        var reject = true;
        b.Mqtt.Setup(m => m.PublishAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .Returns((string topic, byte[] payload, IReadOnlyDictionary<string, string> _, CancellationToken _) =>
            {
                if (reject) throw new ArgumentException("rejected"); // given up at once
                b.MeshPublished.Add((topic, payload));
                _relay.RouteMesh(b, topic, payload);
                return Task.CompletedTask;
            });

        Assert.True(await b.Router.SendReactionAsync(target, "👍"));
        var mine = Channel(b).Single(m => m.IsReaction);
        await DirectPeer.UntilAsync(() => b.Router.IsFailed(mine));
        var chip = Assert.Single(MessageReactions.Of(Channel(b), b.Me.NodeNum).ChipsOf(target));
        Assert.Equal(mine, chip.Ours);

        reject = false;
        Assert.True(await b.Router.SendReactionAsync(target, "👍"));
        await DirectPeer.UntilAsync(() => Channel(a).Any(m => m.IsReaction));

        var again = Channel(b).Single(m => m.IsReaction);
        Assert.False(b.Router.IsFailed(again));
        Assert.Equal((target.PacketId, "👍"), (again.ReplyId, again.Text));
        var wire = DataOf(b.MeshPublished.Last().Payload, a.Me, b.Me);
        Assert.Equal((1u, target.PacketId), (wire.Emoji, wire.ReplyId)); // a reaction again, not a text
    }

    [Fact]
    public async Task ADirectReactionStillQueuedAtClose_ComesBackAsNotSent_AndGoesWhenGivenAgain()
    {
        var (a, b) = await PairAsync();
        await a.Router.SendDirectTextAsync(b.Me.NodeNum, "hello");
        await DirectPeer.UntilAsync(() => b.Thread(a).Count == 1);
        var target = b.Thread(a).Single();
        b.Mqtt.Setup(m => m.PublishWebAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("offline"));

        Assert.True(await b.Router.SendReactionAsync(target, "❤️"));
        Assert.True(b.Router.IsQueued(b.Thread(a).Single(m => m.IsReaction)));
        await b.ReloadAsync();

        var back = b.Thread(a).Single(m => m.IsReaction);
        Assert.True(b.Router.IsFailed(back));
        Assert.True(await b.Router.SendReactionAsync(b.Thread(a).Single(m => !m.IsReaction), "❤")); // the same emoji, without the selector
        await DirectPeer.UntilAsync(() => a.Thread(b).Any(m => m.IsReaction));

        var got = a.Thread(b).Single(m => m.IsReaction);
        Assert.Equal((back.PacketId, "❤️", target.PacketId), (got.PacketId, got.Text, got.ReplyId)); // the same bytes again
        Assert.Single(b.Sent(WebTopic.React));
        Assert.DoesNotContain(b.Sent(WebTopic.Text), t => t.Id == back.PacketId);
    }

    [Fact]
    public async Task TwoTapsAtOnce_OnTheFirstSendAfterALoad_SendOneReaction()
    {
        var (a, b) = await PairAsync();
        await a.Router.SendTextAsync("hi", "LongFast");
        await DirectPeer.UntilAsync(() => Channel(b).Count == 1);
        var target = Channel(b).Single();
        b.YieldingStorage = true; // the first channel send reads what names the channel has: that read waits a turn

        var sent = await Task.WhenAll(b.Router.SendReactionAsync(target, "🙏"), b.Router.SendReactionAsync(target, "🙏"));
        await DirectPeer.UntilAsync(() => Channel(a).Any(m => m.IsReaction));
        await DirectPeer.QuietAsync();

        Assert.Equal(1, sent.Count(s => s));
        Assert.Single(Channel(b), m => m.IsReaction);
        Assert.Single(Channel(a), m => m.IsReaction);
    }
}
