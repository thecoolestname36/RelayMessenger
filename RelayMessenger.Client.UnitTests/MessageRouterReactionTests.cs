using Google.Protobuf;
using Meshtastic.Protobufs;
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
    public async Task AReaction_FromAKeyNotOnRecord_OrWhileARequestWaits_IsDropped()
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
    }
}
