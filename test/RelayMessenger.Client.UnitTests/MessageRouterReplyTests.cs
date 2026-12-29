using Meshtastic.Protobufs;
using Moq;
using RelayMessenger.Client.Services;
using RelayMessenger.Client.Services.Direct;
using RelayMessenger.Client.Services.Mesh;
using RelayMessenger.Shared.Services;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

/// <summary>
/// Replies (docs/reactions-plan.md), as the Meshtastic apps send them: an ordinary text with the <c>reply_id</c> of the message it
/// answers and no emoji flag, on its channel, as a PKI DM, or inside the seal of a Direct DM (<see cref="WebText.ReplyId"/>).
/// </summary>
public class MessageRouterReplyTests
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

    [Fact]
    public async Task AChannelReply_IsATextWithTheIdItAnswers_AndTheOtherAppQuotesThatMessage()
    {
        var (a, b) = await PairAsync();
        await a.Router.SendTextAsync("summit at noon", "LongFast");
        await DirectPeer.UntilAsync(() => Channel(b).Count == 1);
        var target = Channel(b).Single();

        await b.Router.SendTextAsync("on my way", "LongFast", target.PacketId);
        await DirectPeer.UntilAsync(() => Channel(a).Count == 2);

        var wire = DataOf(b.MeshPublished.Last().Payload, a.Me, b.Me);
        Assert.Equal((PortNum.TextMessageApp, 0u, target.PacketId, "on my way"), (wire.Portnum, wire.Emoji, wire.ReplyId, wire.Payload.ToStringUtf8()));
        Assert.False(MeshPacketCodec.IsReaction(wire));
        var got = Channel(a).Single(m => m.Text == "on my way");
        Assert.False(got.IsReaction);
        Assert.Equal("summit at noon", MessageReactions.Of(Channel(a), a.Me.NodeNum).Target(got.ReplyId)?.Text);
        Assert.Equal(target.PacketId, Channel(b).Single(m => m.IsOutgoing).ReplyId); // the sender's own bubble quotes it at once
    }

    [Fact]
    public async Task ADirectReply_CarriesTheIdInsideTheSeal_AndIsAnOrdinaryTextThere()
    {
        var (a, b) = await PairAsync();
        await a.Router.SendDirectTextAsync(b.Me.NodeNum, "hello");
        await DirectPeer.UntilAsync(() => b.Thread(a).Count == 1);
        var target = b.Thread(a).Single();
        var meshBefore = b.MeshPublished.Count;

        await b.Router.SendDirectTextAsync(a.Me.NodeNum, "hi back", target.PacketId);
        await DirectPeer.UntilAsync(() => a.Thread(b).Count == 2);

        var sent = b.Sent(WebTopic.Text).Last();
        Assert.Equal(target.PacketId, WebMessage.ReadText(sent.Content)!.ReplyId);
        Assert.Equal(meshBefore, b.MeshPublished.Count);
        var got = a.Thread(b).Single(m => m.Text == "hi back");
        Assert.Equal((target.PacketId, false, DeliveryMode.Direct), (got.ReplyId, got.IsReaction, got.Mode));
        Assert.Equal("hello", MessageReactions.Of(a.Thread(b), a.Me.NodeNum).Target(got.ReplyId)?.Text);
    }

    [Fact]
    public async Task ABroadcastDmReply_ToARadio_IsAPkiTextWithTheIdAndNoEmojiFlag()
    {
        var (a, _) = await PairAsync();
        var radio = MeshPacketCodecTests.NewIdentity();
        a.Nodes.UpdateUser(new MeshUser(radio.NodeNum, "Radio", "RAD", radio.PublicKey, "X", DateTime.UtcNow));
        a.Router.OpenThread(radio.NodeNum);
        var text = MeshPacketCodec.BuildPkiPacket("US", radio, a.Me.NodeNum, a.Me.PublicKey, MeshPacketCodec.TextData("where are you"));
        a.Mqtt.Raise(m => m.RawMessageReceived += null, new MeshDelivery(text.Topic, text.Payload, DateTimeOffset.FromUnixTimeMilliseconds(_relay.Next()).UtcDateTime, false));
        await DirectPeer.UntilAsync(() => a.Thread(radio).Count == 1);

        await a.Router.SendDirectTextAsync(radio.NodeNum, "at camp", text.Packet.Id);
        bool IsReply((string Topic, byte[] Payload) p) => p.Topic.Contains("/PKI/") && DataOf(p.Payload, radio, a.Me).Payload.ToStringUtf8() == "at camp";
        await DirectPeer.UntilAsync(() => a.MeshPublished.Any(IsReply)); // our NodeInfo may go first

        var wire = DataOf(a.MeshPublished.Single(IsReply).Payload, radio, a.Me);
        Assert.Equal((text.Packet.Id, 0u), (wire.ReplyId, wire.Emoji));
    }

    [Fact]
    public async Task AReply_IsSavedWithTheIdItAnswers_AndStillQuotesItAfterAReload()
    {
        var (a, b) = await PairAsync();
        await a.Router.SendTextAsync("hi", "LongFast");
        await DirectPeer.UntilAsync(() => Channel(b).Count == 1);
        var target = Channel(b).Single();
        await b.Router.SendTextAsync("hey", "LongFast", target.PacketId);

        await b.ReloadAsync();

        var back = Channel(b).Single(m => m.Text == "hey");
        Assert.Equal(target.PacketId, back.ReplyId);
        Assert.Equal("hi", MessageReactions.Of(Channel(b), b.Me.NodeNum).Target(back.ReplyId)?.Text);
    }

    [Fact]
    public async Task AReplyTheRelayRefused_IsResentWithANewId_ButStillAnswersTheSameMessage()
    {
        var (a, b) = await PairAsync();
        await a.Router.SendTextAsync("hi", "LongFast");
        await DirectPeer.UntilAsync(() => Channel(b).Count == 1);
        var target = Channel(b).Single();
        var reject = true;
        var published = new List<byte[]>();
        b.Mqtt.Setup(m => m.PublishAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .Returns((string topic, byte[] payload, IReadOnlyDictionary<string, string> _, CancellationToken _) =>
            {
                if (reject) throw new ArgumentException("rejected"); // the relay refuses it: given up at once, a new id on resend
                lock (published) published.Add(payload);
                return Task.CompletedTask;
            });

        await b.Router.SendTextAsync("hey", "LongFast", target.PacketId);
        var failed = Channel(b).Single(m => m.IsOutgoing);
        await DirectPeer.UntilAsync(() => b.Router.IsFailed(failed));
        reject = false;
        Assert.True(await b.Router.ResendAsync(failed));
        await DirectPeer.UntilAsync(() => published.Count > 0);

        var again = Channel(b).Single(m => m.IsOutgoing);
        Assert.NotEqual(failed.PacketId, again.PacketId);
        Assert.Equal(target.PacketId, again.ReplyId);
        Assert.Equal(target.PacketId, DataOf(published.Last(), a.Me, b.Me).ReplyId);
    }
}
