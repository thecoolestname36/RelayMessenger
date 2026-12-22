using Google.Protobuf;
using Meshtastic.Protobufs;
using Moq;
using RelayMessenger.Client.Services;
using RelayMessenger.Client.Services.Mesh;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

/// <summary>
/// DMs over the mesh (docs/dm-confirmation-plan.md, Broadcast): our texts ask for an acknowledgment, a radio's answer marks
/// the text, and the only new sends on msh/ answer live, recent packets.
/// </summary>
public class MessageRouterMeshReceiptTests
{
    private static readonly MeshChannel Chan = MeshChannel.FromBase64("LongFast", "AQ==");

    private readonly FakeRelay _relay = new();

    private static MeshIdentity NewIdentity() => MeshPacketCodecTests.NewIdentity();

    private async Task<(DirectPeer A, MeshIdentity Radio)> StartAsync()
    {
        var a = await DirectPeer.StartAsync(_relay, "Ann");
        return (a, KnownRadio(a));
    }

    private static MeshIdentity KnownRadio(DirectPeer a)
    {
        var radio = NewIdentity();
        a.Nodes.UpdateUser(new MeshUser(radio.NodeNum, "Radio", "RAD", radio.PublicKey, "X", DateTime.UtcNow));
        return radio;
    }

    private static ChatMessage Sent(DirectPeer a, string text) => a.Router.Messages.Single(m => m.IsOutgoing && m.Text == text);

    private static async Task<ChatMessage> SendAsync(DirectPeer a, MeshIdentity radio, string text = "hello")
    {
        await a.Router.SendDirectTextAsync(radio.NodeNum, text);
        return Sent(a, text);
    }

    private static MeshPacket PacketOf(byte[] payload) => ServiceEnvelope.Parser.ParseFrom(payload).Packet;

    private static Data Answer(uint requestId, Routing.Types.Error error) => new()
    {
        Portnum = PortNum.RoutingApp,
        RequestId = requestId,
        Payload = new Routing { ErrorReason = error }.ToByteString(),
    };

    /// <summary>A routing packet as a radio sends it (on the channel) or a web app does (sealed), to <paramref name="to"/>, for text <paramref name="requestId"/>.</summary>
    private static MeshDelivery AnswerFrom(MeshIdentity from, MeshIdentity to, uint requestId, Routing.Types.Error error = Routing.Types.Error.None, bool wantAck = false,
        bool pki = false, uint? id = null, uint hopLimit = 3, DateTime? relayTime = null, uint? toNode = null)
    {
        var data = Answer(requestId, error);
        var pub = pki ? MeshPacketCodec.BuildPkiPacket("US", from, to.NodeNum, to.PublicKey, data, id)
            : MeshPacketCodec.BuildChannelPacket("US", from, Chan, data, toNode ?? to.NodeNum, id);
        var envelope = ServiceEnvelope.Parser.ParseFrom(pub.Payload);
        envelope.Packet.WantAck = wantAck;
        envelope.Packet.HopLimit = hopLimit;
        return new MeshDelivery(pub.Topic, envelope.ToByteArray(), relayTime, false);
    }

    private static void Raise(DirectPeer a, MeshDelivery d) => a.Mqtt.Raise(m => m.RawMessageReceived += null, d);

    private static Task History(DirectPeer a, MeshDelivery d) => a.Router.HandleReplayedAsync(d.Topic, d.Payload, DateTime.UtcNow.AddSeconds(-5));

    /// <summary>What we sent on msh/ to <paramref name="to"/>, decoded.</summary>
    private static List<DecodedMeshPacket> SentTo(DirectPeer a, MeshIdentity to, MeshIdentity radio)
        => a.MeshPublished.ToArray()
            .Select(p => MeshPacketCodec.TryDecode(p.Payload, [Chan], a.Me, _ => radio.PublicKey)!)
            .Where(d => d.Packet.To == to.NodeNum).ToList();

    private static List<DecodedMeshPacket> AcksOfAnswers(DirectPeer a, MeshIdentity radio)
        => SentTo(a, radio, radio).Where(d => d.Data?.Portnum == PortNum.RoutingApp).ToList();

    private static List<DecodedMeshPacket> NodeInfosTo(DirectPeer a, MeshIdentity to)
        => SentTo(a, to, to).Where(d => d.Data?.Portnum == PortNum.NodeinfoApp).ToList();

    // ---- Ask ----

    [Fact]
    public async Task ADirectTextOverTheMesh_AsksForAnAcknowledgment_ButAChannelTextDoesNot()
    {
        var (a, radio) = await StartAsync();
        var dm = await SendAsync(a, radio);
        await a.Router.SendTextAsync("to all");

        var pki = a.MeshPublished.Select(p => PacketOf(p.Payload)).Single(p => p.To == radio.NodeNum);
        Assert.Equal(dm.PacketId, pki.Id);
        Assert.True(pki.WantAck);
        Assert.All(a.MeshPublished.Select(p => PacketOf(p.Payload)).Where(p => p.To != radio.NodeNum), p => Assert.False(p.WantAck));
    }

    [Fact]
    public async Task AnAcknowledgmentWeSend_AndADirectText_DoNotAsk()
    {
        var (a, radio) = await StartAsync();
        var data = MeshPacketCodec.TextData("for you");
        var dm = MeshPacketCodec.BuildPkiPacket("US", radio, a.Me.NodeNum, a.Me.PublicKey, data);
        var envelope = ServiceEnvelope.Parser.ParseFrom(dm.Payload);
        envelope.Packet.WantAck = true;
        Raise(a, new MeshDelivery(dm.Topic, envelope.ToByteArray(), null, false));
        await DirectPeer.UntilAsync(() => a.MeshPublished.Count == 1);
        Assert.False(PacketOf(a.MeshPublished[0].Payload).WantAck);

        var bob = await DirectPeer.StartAsync(_relay, "Bob");
        a.Know(bob); bob.Know(a); a.OpenThread(bob); bob.OpenThread(a);
        a.MeshPublished.Clear();
        await a.Router.SendDirectTextAsync(bob.Me.NodeNum, "Direct");
        await DirectPeer.QuietAsync();
        Assert.Empty(a.MeshPublished); // it goes on web/, where nothing asks a radio
    }

    [Fact]
    public async Task ATextSentAgainAfterItWasGivenUp_AndAResendWithANewId_AskForAnAcknowledgmentToo()
    {
        var (a, radio) = await StartAsync();
        var tries = new List<byte[]>();
        a.Mqtt.Setup(m => m.PublishAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .Returns<string, byte[], IReadOnlyDictionary<string, string>, CancellationToken>((_, payload, _, _) =>
            {
                lock (tries) tries.Add(payload);
                return tries.Count > OutboundQueue.MaxTries ? Task.CompletedTask : Task.FromException(new PublishUnconfirmedException("silence"));
            });
        var failed = await SendAsync(a, radio);
        await DirectPeer.UntilAsync(() => a.Router.IsFailed(failed));

        Assert.True(await a.Router.ResendAsync(failed)); // the same packet again
        await DirectPeer.UntilAsync(() => tries.Count > OutboundQueue.MaxTries);
        var again = PacketOf(tries[^1]);
        Assert.Equal(failed.PacketId, again.Id);
        Assert.True(again.WantAck);

        // The recipient said that it has no key: Resend builds a new packet, with a new id.
        Raise(a, AnswerFrom(radio, a.Me, failed.PacketId, Routing.Types.Error.PkiUnknownPubkey));
        var refused = Sent(a, "hello");
        Assert.Equal(Receipt.NeedsKey, refused.Receipt);
        tries.Clear();
        Assert.True(await a.Router.ResendAsync(refused));
        await DirectPeer.UntilAsync(() => tries.Count == 1);
        var fresh = PacketOf(tries[0]);
        Assert.NotEqual(failed.PacketId, fresh.Id);
        Assert.True(fresh.WantAck);
        Assert.Equal(Receipt.None, Sent(a, "hello").Receipt);
    }

    // ---- Read the answer ----

    [Theory]
    [InlineData(Routing.Types.Error.None, Receipt.Delivered, false)]
    [InlineData(Routing.Types.Error.None, Receipt.Delivered, true)]
    [InlineData(Routing.Types.Error.PkiUnknownPubkey, Receipt.NeedsKey, false)]
    [InlineData(Routing.Types.Error.NoChannel, Receipt.Unreadable, false)]
    public async Task ARadiosAnswer_MarksTheText_AndItIsSavedWithTheMessage(Routing.Types.Error error, Receipt expected, bool sealedToUs)
    {
        var (a, radio) = await StartAsync();
        var dm = await SendAsync(a, radio);

        Raise(a, AnswerFrom(radio, a.Me, dm.PacketId, error, pki: sealedToUs));

        Assert.Equal(expected, Sent(a, "hello").Receipt);
        await a.Archive.FlushAsync();
        Assert.Equal(expected, a.Store.Rows[new MessageKey(dm.From, dm.PacketId)].Receipt);
    }

    [Theory]
    [InlineData(Routing.Types.Error.NoRoute)]
    [InlineData(Routing.Types.Error.MaxRetransmit)]
    [InlineData(Routing.Types.Error.TooLarge)]
    [InlineData(Routing.Types.Error.NoResponse)]
    [InlineData(Routing.Types.Error.PkiFailed)]
    public async Task AnyOtherError_MarksNothing(Routing.Types.Error error)
    {
        var (a, radio) = await StartAsync();
        var dm = await SendAsync(a, radio);
        Raise(a, AnswerFrom(radio, a.Me, dm.PacketId, error));
        Assert.Equal(Receipt.None, Sent(a, "hello").Receipt);
    }

    [Fact]
    public async Task AnAnswer_FromAnotherNode_ForAnUnknownId_OrToSomeoneElse_ChangesNothing()
    {
        var (a, radio) = await StartAsync();
        var stranger = KnownRadio(a);
        var dm = await SendAsync(a, radio);

        Raise(a, AnswerFrom(stranger, a.Me, dm.PacketId));                 // not the node the DM went to
        Raise(a, AnswerFrom(radio, a.Me, dm.PacketId + 1));                // not one of our texts
        Raise(a, AnswerFrom(radio, a.Me, dm.PacketId, toNode: stranger.NodeNum)); // for someone else

        Assert.Equal(Receipt.None, Sent(a, "hello").Receipt);
    }

    [Fact]
    public async Task AnAnswer_ThatNamesAChannelText_ChangesNothing()
    {
        var (a, radio) = await StartAsync();
        await a.Router.SendTextAsync("to all");
        var channelText = a.Router.Messages.Single(m => m.IsOutgoing);
        Raise(a, AnswerFrom(radio, a.Me, channelText.PacketId));
        Assert.Equal(Receipt.None, Sent(a, "to all").Receipt);
    }

    [Fact]
    public async Task Delivered_AfterARefusal_Wins_ButARefusal_AfterDelivered_DoesNot()
    {
        var (a, radio) = await StartAsync();
        var first = await SendAsync(a, radio, "first");
        var second = await SendAsync(a, radio, "second");

        Raise(a, AnswerFrom(radio, a.Me, first.PacketId, Routing.Types.Error.NoChannel));
        Raise(a, AnswerFrom(radio, a.Me, first.PacketId));
        Raise(a, AnswerFrom(radio, a.Me, second.PacketId));
        Raise(a, AnswerFrom(radio, a.Me, second.PacketId, Routing.Types.Error.PkiUnknownPubkey));

        Assert.Equal(Receipt.Delivered, Sent(a, "first").Receipt);
        Assert.Equal(Receipt.Delivered, Sent(a, "second").Receipt);
    }

    [Fact]
    public async Task AnAnswer_WhileTheTextStillWaitsForTheRelay_EndsTheWaiting_AndItIsNotSentAgain()
    {
        var (a, radio) = await StartAsync();
        var connected = false;
        var tries = new List<byte[]>();
        a.Mqtt.SetupGet(m => m.IsConnected).Returns(() => connected);
        a.Mqtt.Setup(m => m.PublishAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .Returns<string, byte[], IReadOnlyDictionary<string, string>, CancellationToken>((_, payload, _, _) =>
            {
                if (!connected) throw new InvalidOperationException("MQTT client is not connected.");
                tries.Add(payload);
                return Task.CompletedTask;
            });
        var dm = await SendAsync(a, radio);
        Assert.True(a.Router.IsQueued(dm));

        Raise(a, AnswerFrom(radio, a.Me, dm.PacketId));

        Assert.False(a.Router.IsQueued(dm));
        Assert.Equal(Receipt.Delivered, Sent(a, "hello").Receipt);
        connected = true;
        a.Mqtt.Raise(m => m.OnConnectionStatusChanged += null, true);
        await DirectPeer.QuietAsync();
        Assert.DoesNotContain(tries, t => PacketOf(t).Id == dm.PacketId);
    }

    [Fact]
    public async Task AConfirmationFromHistory_ThatComesBeforeOurOwnText_MarksItWhenItArrives()
    {
        var (a, radio) = await StartAsync();
        var dm = await SendAsync(a, radio);
        var sentBytes = a.MeshPublished.Single(p => PacketOf(p.Payload).To == radio.NodeNum);

        // The same person on a page that has not loaded the text yet: history comes newest first.
        var b = await DirectPeer.StartAsync(_relay, "Ann again", Convert.ToBase64String(a.Me.PrivateKey));
        b.Nodes.UpdateUser(new MeshUser(radio.NodeNum, "Radio", "RAD", radio.PublicKey, "X", DateTime.UtcNow));
        await History(b, AnswerFrom(radio, b.Me, dm.PacketId));
        Assert.Empty(b.Router.Messages);
        await b.Router.HandleReplayedAsync(sentBytes.Topic, sentBytes.Payload, DateTime.UtcNow.AddSeconds(-10), a.Me.PublicKey);

        Assert.Equal(Receipt.Delivered, Assert.Single(b.Router.Messages).Receipt);
    }

    // ---- Repair a missing key ----

    [Fact]
    public async Task AMissingKey_SendsOurNodeInfo_OnTheArrivalChannel_OncePerMinutePerNode()
    {
        var (a, radio) = await StartAsync();
        var other = KnownRadio(a);
        var now = DateTime.UtcNow;
        a.Router.Clock = () => now;
        var first = await SendAsync(a, radio, "one");
        var second = await SendAsync(a, radio, "two");
        var third = await SendAsync(a, other, "three");
        a.MeshPublished.Clear();

        Raise(a, AnswerFrom(radio, a.Me, first.PacketId, Routing.Types.Error.PkiUnknownPubkey));
        await DirectPeer.UntilAsync(() => NodeInfosTo(a, radio).Count == 1);
        var info = Assert.Single(NodeInfosTo(a, radio));
        Assert.Equal("LongFast", info.ChannelName);
        Assert.False(info.Data!.WantResponse);
        Assert.Equal(0u, info.Data.RequestId);
        Assert.Equal(a.Me.PublicKey, User.Parser.ParseFrom(info.Data.Payload).PublicKey.ToByteArray());

        now += TimeSpan.FromSeconds(30);
        Raise(a, AnswerFrom(radio, a.Me, second.PacketId, Routing.Types.Error.PkiUnknownPubkey));
        Raise(a, AnswerFrom(other, a.Me, third.PacketId, Routing.Types.Error.PkiUnknownPubkey)); // another node has its own minute
        await DirectPeer.UntilAsync(() => NodeInfosTo(a, other).Count == 1);
        await DirectPeer.QuietAsync();
        Assert.Single(NodeInfosTo(a, radio));
        Assert.Equal(Receipt.NeedsKey, Sent(a, "two").Receipt);

        now += TimeSpan.FromSeconds(31);
        var fourth = await SendAsync(a, radio, "four");
        Raise(a, AnswerFrom(radio, a.Me, fourth.PacketId, Routing.Types.Error.PkiUnknownPubkey));
        await DirectPeer.UntilAsync(() => NodeInfosTo(a, radio).Count == 2);
    }

    [Fact]
    public async Task TwoNodesMissingOurKey_EachGetOurNodeInfo_EvenWhileTheFirstStillWaitsInTheQueue()
    {
        var a = await DirectPeer.StartAsync(_relay, "Ann", interval: TimeSpan.FromMilliseconds(400));
        var radio = KnownRadio(a);
        var other = KnownRadio(a);
        var first = await SendAsync(a, radio, "one");
        var second = await SendAsync(a, other, "two");
        await DirectPeer.UntilAsync(() => a.MeshPublished.Count == 2);
        await SendAsync(a, radio, "three"); // goes now: what comes next waits its turn behind it

        Raise(a, AnswerFrom(radio, a.Me, first.PacketId, Routing.Types.Error.PkiUnknownPubkey));
        Raise(a, AnswerFrom(other, a.Me, second.PacketId, Routing.Types.Error.PkiUnknownPubkey));

        await DirectPeer.UntilAsync(() => NodeInfosTo(a, radio).Count == 1 && NodeInfosTo(a, other).Count == 1);
    }

    [Fact]
    public async Task AMissingKey_NeverSendsAnythingForHistory_AnOldPacket_ASealedAnswer_ADeliveredText_OrAnUnknownId()
    {
        var (a, radio) = await StartAsync();
        var dm = await SendAsync(a, radio, "one");
        var delivered = await SendAsync(a, radio, "two");
        Raise(a, AnswerFrom(radio, a.Me, delivered.PacketId));
        a.MeshPublished.Clear();

        await History(a, AnswerFrom(radio, a.Me, dm.PacketId, Routing.Types.Error.PkiUnknownPubkey));
        Raise(a, AnswerFrom(radio, a.Me, dm.PacketId, Routing.Types.Error.PkiUnknownPubkey, relayTime: DateTime.UtcNow.AddMinutes(-6)));
        Raise(a, AnswerFrom(radio, a.Me, dm.PacketId, Routing.Types.Error.PkiUnknownPubkey, pki: true)); // no channel of ours to send on
        Raise(a, AnswerFrom(radio, a.Me, delivered.PacketId, Routing.Types.Error.PkiUnknownPubkey));
        Raise(a, AnswerFrom(radio, a.Me, dm.PacketId + 7, Routing.Types.Error.PkiUnknownPubkey));
        await DirectPeer.QuietAsync();

        Assert.Empty(a.MeshPublished);
        Assert.Equal(Receipt.NeedsKey, Sent(a, "one").Receipt); // still marked: reading is allowed for history and old packets
    }

    // ---- Answer the answer ----

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnAnswerThatAsksForAnAcknowledgment_GetsOne_WithHopLimitZero_AndAgainWhenRepeatedLater(bool pki)
    {
        var (a, radio) = await StartAsync();
        var now = DateTime.UtcNow;
        a.Router.Clock = () => now;
        var dm = await SendAsync(a, radio);
        a.MeshPublished.Clear();

        var answerId = 4242u;
        Raise(a, AnswerFrom(radio, a.Me, dm.PacketId, wantAck: true, pki: pki, id: answerId));
        Raise(a, AnswerFrom(radio, a.Me, dm.PacketId, wantAck: true, pki: pki, id: answerId)); // another gateway's copy, at once
        await DirectPeer.UntilAsync(() => AcksOfAnswers(a, radio).Count == 1);
        await DirectPeer.QuietAsync();
        var ack = Assert.Single(AcksOfAnswers(a, radio));
        Assert.Equal(answerId, ack.Data!.RequestId);
        Assert.Equal(0u, ack.Packet.HopLimit);
        Assert.False(ack.Packet.WantAck);
        Assert.Equal(Routing.Types.Error.None, Routing.Parser.ParseFrom(ack.Data.Payload).ErrorReason);
        Assert.Equal(pki, ack.IsPki);

        now += TimeSpan.FromSeconds(8); // our acknowledgment got lost: the radio repeats its answer
        Raise(a, AnswerFrom(radio, a.Me, dm.PacketId, wantAck: true, pki: pki, id: answerId));
        await DirectPeer.UntilAsync(() => AcksOfAnswers(a, radio).Count == 2);
    }

    [Fact]
    public async Task AnAnswer_FromHistory_ThatRelayedOnTheWay_OrThatDoesNotAsk_IsNotAcknowledged()
    {
        var (a, radio) = await StartAsync();
        var dm = await SendAsync(a, radio);
        a.MeshPublished.Clear();

        await History(a, AnswerFrom(radio, a.Me, dm.PacketId, wantAck: true));
        Raise(a, AnswerFrom(radio, a.Me, dm.PacketId, wantAck: true, hopLimit: 2));  // came over another radio
        Raise(a, AnswerFrom(radio, a.Me, dm.PacketId, wantAck: false));
        Raise(a, AnswerFrom(radio, a.Me, dm.PacketId, wantAck: true, relayTime: DateTime.UtcNow.AddMinutes(-6))); // held up on the way
        Raise(a, AnswerFrom(radio, a.Me, dm.PacketId + 1, wantAck: true, toNode: KnownRadio(a).NodeNum)); // not to us
        await DirectPeer.QuietAsync();

        Assert.Empty(a.MeshPublished);
        Assert.Equal(Receipt.Delivered, Sent(a, "hello").Receipt); // still read
    }

    // ---- Radio safety ----

    [Theory]
    [InlineData(Routing.Types.Error.None)]
    [InlineData(Routing.Types.Error.PkiUnknownPubkey)]
    [InlineData(Routing.Types.Error.NoChannel)]
    [InlineData(Routing.Types.Error.NoResponse)]
    [InlineData(Routing.Types.Error.NoRoute)]
    public async Task PagedRoutingPacket_WithOrWithoutWantAck_PublishesNothingAtAll(Routing.Types.Error error)
    {
        var (a, radio) = await StartAsync();
        var dm = await SendAsync(a, radio);
        a.MeshPublished.Clear();
        a.Mqtt.Invocations.Clear();

        foreach (var wantAck in new[] { false, true })
            foreach (var pki in new[] { false, true })
                await History(a, AnswerFrom(radio, a.Me, dm.PacketId, error, wantAck: wantAck, pki: pki));
        await DirectPeer.QuietAsync();

        Assert.DoesNotContain(a.Mqtt.Invocations, i => i.Method.Name is nameof(IMqttService.PublishAsync) or nameof(IMqttService.PublishWebAsync));
        Assert.Empty(a.MeshPublished);
        Assert.Empty(a.WebPublished);
    }
}
