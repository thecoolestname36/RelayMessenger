using Moq;
using RelayMessenger.Client.Services;
using RelayMessenger.Client.Services.Direct;
using RelayMessenger.Client.Services.Mesh;
using RelayMessenger.Shared.Services;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

/// <summary>
/// The Direct half of delivery confirmation (docs/dm-confirmation-plan.md): the app sends an <c>ack</c> for the Direct texts it
/// shows, and an <c>ack</c> marks our texts "delivered". Two apps joined by a fake relay.
/// </summary>
public class MessageRouterWebReceiptTests
{
    private readonly FakeRelay _relay = new();

    private Task<DirectPeer> PeerAsync(string name, string? key = null, TimeSpan? interval = null)
        => DirectPeer.StartAsync(_relay, name, key, interval);

    private async Task<(DirectPeer A, DirectPeer B)> PairAsync()
    {
        var a = await PeerAsync("Ann");
        var b = await PeerAsync("Bob");
        a.Know(b); b.Know(a);
        a.OpenThread(b); b.OpenThread(a);
        return (a, b);
    }

    private static DateTime At(long ms) => DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime;

    private (WebTopic Topic, byte[] Payload, uint Id) Text(DirectPeer to, DirectPeer from, string text = "hi")
        => to.Seal(from.Me, WebTopic.Text, DirectTexts.Text(text, from.Me.LongName ?? "Sender"));

    // ---- Sending ----

    [Fact]
    public async Task ALiveDirectText_EndsDeliveredAtItsSender_AndSavedWithTheMessage()
    {
        var (a, b) = await PairAsync();

        await a.Router.SendDirectTextAsync(b.Me.NodeNum, "hi Bob");
        await DirectPeer.UntilAsync(() => a.Thread(b).Single().Receipt == Receipt.Delivered);
        await a.Archive.FlushAsync();

        var sent = a.Thread(b).Single();
        Assert.Equal(Receipt.Delivered, a.Store.Rows[new MessageKey(sent.From, sent.PacketId)].Receipt);
        Assert.Equal([[sent.PacketId]], b.AcksSent());
        Assert.Empty(b.MeshPublished);
    }

    [Fact]
    public async Task TextsInARun_ShareAcks_AndFiftyOneIdsNeedTwo()
    {
        var (a, _) = await PairAsync();
        var slow = await PeerAsync("Slow", interval: TimeSpan.FromMilliseconds(250));
        slow.Know(a); slow.OpenThread(a);
        // The first ack is held on its way out until every text was handled: the rest wait as one ack, however slow the machine.
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var held = 0;
        slow.Mqtt.Setup(m => m.PublishWebAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<CancellationToken>()))
            .Returns(async (string topic, byte[] payload, CancellationToken _) =>
            {
                if (Interlocked.Exchange(ref held, 1) == 0) await release.Task;
                slow.WebPublished.Add((topic, payload));
            });
        var ids = new List<uint>();
        for (var i = 0; i < 51; i++)
        {
            var (topic, payload, id) = Text(slow, a, $"t{i}");
            ids.Add(id);
            slow.DeliverWeb(topic, payload);
        }
        await DirectPeer.UntilAsync(() => slow.Router.InboundIdle && slow.Thread(a).Count == 51, 8000);
        release.SetResult();

        await DirectPeer.UntilAsync(() => slow.AcksSent().Sum(x => x.Length) >= 51, 8000);

        var acks = slow.AcksSent();
        Assert.Equal(2, acks.Count);
        Assert.All(acks, x => Assert.InRange(x.Length, 1, WebMessage.MaxAckIds));
        Assert.Equal(ids.Order(), acks.SelectMany(x => x).Order());
    }

    [Fact]
    public async Task ATextWhileTheLastAckIsOnItsWay_GetsAnAckOfItsOwn_NoIdTwice()
    {
        var (a, _) = await PairAsync();
        var slow = await PeerAsync("Slow");
        slow.Know(a); slow.OpenThread(a);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sending = 0;
        slow.Mqtt.Setup(m => m.PublishWebAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<CancellationToken>()))
            .Returns(async (string topic, byte[] payload, CancellationToken _) =>
            {
                if (Interlocked.Increment(ref sending) == 1) await release.Task; // the first ack is out, not yet confirmed
                slow.WebPublished.Add((topic, payload));
            });

        var (t1, p1, id1) = Text(slow, a, "one");
        slow.DeliverWeb(t1, p1);
        await DirectPeer.UntilAsync(() => Volatile.Read(ref sending) == 1);
        var (t2, p2, id2) = Text(slow, a, "two");
        slow.DeliverWeb(t2, p2);
        await DirectPeer.UntilAsync(() => slow.Router.InboundIdle && slow.Thread(a).Count == 2);
        release.SetResult();

        await DirectPeer.UntilAsync(() => slow.AcksSent().Count == 2);
        Assert.Equal([[id1], [id2]], slow.AcksSent()); // the second is not the first one's ids again
    }

    [Fact]
    public async Task AReplayedText_PublishesAnAckOnWeb_AndNothingOnMsh()
    {
        var (a, b) = await PairAsync();
        var (topic, payload, id) = Text(b, a);

        await b.ReplayWebAsync(topic, payload, At(_relay.Next()));
        await DirectPeer.UntilAsync(() => b.AcksSent().Count == 1);

        Assert.Equal([[id]], b.AcksSent());
        Assert.Empty(b.MeshPublished);
        b.Mqtt.Verify(m => m.PublishAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ATextOverSevenDaysOld_IsNotConfirmed_ButAYoungerOneIs()
    {
        var (a, b) = await PairAsync();
        var old = Text(b, a, "old");
        var young = Text(b, a, "young");

        await b.ReplayWebAsync(old.Topic, old.Payload, DateTime.UtcNow.AddDays(-8));
        await b.ReplayWebAsync(young.Topic, young.Payload, DateTime.UtcNow.AddDays(-6));
        await DirectPeer.UntilAsync(() => b.AcksSent().Count == 1);
        await DirectPeer.QuietAsync();

        Assert.Equal([[young.Id]], b.AcksSent());
        Assert.Equal(2, b.Thread(a).Count); // the old one is shown all the same
    }

    [Fact]
    public async Task ATextAnOwnDeviceConfirmedFirst_IsNotConfirmedAgain()
    {
        var (a, b) = await PairAsync();
        var b2 = await PeerAsync("Bob2", Convert.ToBase64String(b.Me.PrivateKey));
        b2.Know(a); b2.OpenThread(a);
        var (topic, payload, id) = Text(b2, a);

        b2.DeliverWeb(topic, payload); // only the second device has it, and confirms it: the relay hands that ack to this one too
        await DirectPeer.UntilAsync(() => b2.AcksSent().Count == 1);
        await DirectPeer.QuietAsync();
        b.DeliverWeb(topic, payload);
        await DirectPeer.QuietAsync();

        Assert.Single(b.Thread(a), m => m.PacketId == id); // shown here too
        Assert.Empty(b.AcksSent()); // but the ack of the other device was enough
    }

    [Fact]
    public async Task ATextThisDeviceAlreadyHad_IsNotConfirmedAgain()
    {
        var (a, b) = await PairAsync();
        var (topic, payload, _) = Text(b, a);
        b.DeliverWeb(topic, payload);
        await DirectPeer.UntilAsync(() => b.AcksSent().Count == 1);
        await b.ReloadAsync(); // the page is loaded again: the text is on the device

        await b.ReplayWebAsync(topic, payload, At(_relay.Next()));
        await DirectPeer.QuietAsync();

        Assert.Single(b.AcksSent());
        Assert.Single(b.Thread(a));
    }

    // ---- Requests ----

    private async Task<(DirectPeer Sam, DirectPeer Mia)> StrangerAsync()
    {
        var sam = await PeerAsync("Sam");
        var mia = await PeerAsync("Mia");
        sam.Know(mia);
        return (sam, mia);
    }

    [Fact]
    public async Task WhileARequestWaits_NothingIsConfirmed_OnApproveAllHeldTextsAre_AndTheSenderSeesThemDelivered()
    {
        var (sam, mia) = await StrangerAsync();
        await sam.Router.SendDirectTextAsync(mia.Me.NodeNum, "one");
        await sam.Router.SendDirectTextAsync(mia.Me.NodeNum, "two");
        await DirectPeer.UntilAsync(() => mia.Thread(sam).Count == 2);
        await DirectPeer.QuietAsync();
        Assert.True(mia.Router.IsRequest(sam.Me.NodeNum));
        Assert.Empty(mia.WebPublished);
        Assert.All(sam.Thread(mia), m => Assert.Equal(Receipt.None, m.Receipt));

        await mia.Conversations.ApproveRequestAsync(sam.Me.NodeNum);
        await DirectPeer.UntilAsync(() => mia.AcksSent().Sum(x => x.Length) == 2);

        Assert.Equal(mia.Thread(sam).Select(m => m.PacketId).Order(), mia.AcksSent().SelectMany(x => x).Order());
        await DirectPeer.UntilAsync(() => sam.Thread(mia).All(m => m.Receipt == Receipt.Delivered));
    }

    [Fact]
    public async Task OpeningTheirLink_ApprovesTheRequest_AndConfirmsItsText()
    {
        var (sam, mia) = await StrangerAsync();
        await sam.Router.SendDirectTextAsync(mia.Me.NodeNum, "hello");
        await DirectPeer.UntilAsync(() => mia.Router.IsRequest(sam.Me.NodeNum));
        var link = $"{ContactLink.Param}={ContactLink.Encode(sam.Me)}";

        await mia.Router.OpenContactLinkAsync(link);

        await DirectPeer.UntilAsync(() => mia.AcksSent().Count == 1);
    }

    [Fact]
    public async Task DenyingARequest_ConfirmsNothing_SoAStrangerNeverLearnsTheAppGotTheText()
    {
        var (sam, mia) = await StrangerAsync();
        await sam.Router.SendDirectTextAsync(mia.Me.NodeNum, "hello");
        await DirectPeer.UntilAsync(() => mia.Router.IsRequest(sam.Me.NodeNum));

        await mia.Conversations.DenyRequestAsync(sam.Me.NodeNum);
        await DirectPeer.QuietAsync();

        Assert.Empty(mia.WebPublished);
        Assert.Equal(Receipt.None, sam.Thread(mia).Single().Receipt);
    }

    // ---- Reading ----

    /// <summary>Ann sent a text to Bob while Bob's app was away: nothing confirmed it yet.</summary>
    private async Task<(DirectPeer A, DirectPeer B, ChatMessage Sent)> UnconfirmedAsync()
    {
        var (a, b) = await PairAsync();
        b.Online = false;
        await a.Router.SendDirectTextAsync(b.Me.NodeNum, "hello");
        return (a, b, a.Thread(b).Single());
    }

    [Fact]
    public async Task AnAckThatDoesNotOpen_MarksNothing()
    {
        var (a, b, sent) = await UnconfirmedAsync();
        var (topic, payload, _) = a.Seal(b.Me, WebTopic.Ack, DirectTexts.Ack(sent.PacketId));
        payload[^1] ^= 1;

        a.DeliverWeb(topic, payload);
        await DirectPeer.QuietAsync();

        Assert.Equal(Receipt.None, a.Thread(b).Single().Receipt);
    }

    [Fact]
    public async Task AnAckFromAnotherKeyThanTheOneOnRecord_MarksNothing()
    {
        var (a, b, sent) = await UnconfirmedAsync();
        a.Nodes.RemoveNode(b.Me.NodeNum);
        a.Nodes.RecordContact(b.Me.NodeNum, MeshPacketCodecTests.NewIdentity().PublicKey, "Bob", "BO", _relay.Next()); // a second key under the same number
        var (topic, payload, _) = a.Seal(b.Me, WebTopic.Ack, DirectTexts.Ack(sent.PacketId));

        a.DeliverWeb(topic, payload);
        await DirectPeer.QuietAsync();

        Assert.Equal(Receipt.None, a.Thread(b).Single().Receipt);
        Assert.Equal(b.Me.PublicKey, a.Nodes.GetOfferedKey(b.Me.NodeNum));
    }

    [Fact]
    public async Task AnAckFromAnOwnDevice_MarksNothing_AndTheIdsAreNotConfirmedByThisDeviceAgain()
    {
        var (a, b, sent) = await UnconfirmedAsync();
        var own = WebTopic.ForMessage(WebTopic.Ack, b.Me.PublicKey, a.Me.PublicKey); // from our other device to Bob, about Bob's texts
        a.DeliverWeb(own, WebMessage.Seal(a.Me.PrivateKey, own, MeshCrypto.NewPacketId(), DirectTexts.Ack(sent.PacketId)));
        await DirectPeer.QuietAsync();
        Assert.Equal(Receipt.None, a.Thread(b).Single().Receipt);

        // Bob's text reaches us after an own device confirmed it (the ids of an ack are Bob's texts: here one of his has the id)
        var theirs = MeshCrypto.NewPacketId();
        var theirsAck = WebTopic.ForMessage(WebTopic.Ack, b.Me.PublicKey, a.Me.PublicKey);
        a.DeliverWeb(theirsAck, WebMessage.Seal(a.Me.PrivateKey, theirsAck, MeshCrypto.NewPacketId(), DirectTexts.Ack(theirs)));
        var text = a.Seal(b.Me, WebTopic.Text, DirectTexts.Text("x", "Bob"), theirs);
        a.DeliverWeb(text.Topic, text.Payload);
        await DirectPeer.QuietAsync();

        Assert.Single(a.Thread(b), m => m.PacketId == theirs);
        Assert.Empty(a.AcksSent());
    }

    /// <summary>A web app confirms on <c>web/</c> whatever it got, so a Broadcast message to a person costs no airtime for its confirmation.</summary>
    [Fact]
    public async Task ABroadcastText_ToAWebApp_IsConfirmedOnWeb_AndNothingGoesBackOverTheMesh()
    {
        var a = await PeerAsync("Ann");
        var b = await PeerAsync("Bob");
        a.Know(b, seen: false); a.OpenThread(b);
        b.Know(a, seen: false); b.OpenThread(a);

        await a.Router.SendDirectTextAsync(b.Me.NodeNum, "on the air");
        await DirectPeer.UntilAsync(() => a.Thread(b).Single().Receipt == Receipt.Delivered);

        Assert.Equal(DeliveryMode.Broadcast, a.Thread(b).Single().Mode);
        Assert.Equal([[a.Thread(b).Single().PacketId]], b.AcksSent());
        Assert.Empty(b.MeshPublished);
        Assert.Empty(b.HeldBack);
    }

    /// <summary>The same on a relay that asks: a confirmation on <c>web/</c> is no broadcast, so it needs no approval.</summary>
    [Fact]
    public async Task ThatConfirmation_NeedsNoApproval()
    {
        var (a, b) = await PairAsync();
        b.NeedsApproval = true;
        await a.Router.ChooseBroadcastAsync(ConversationKey.ForDirect(b.Me.NodeNum));

        await a.Router.SendDirectTextAsync(b.Me.NodeNum, "on the air");
        await DirectPeer.UntilAsync(() => a.Thread(b).Single().Receipt == Receipt.Delivered);

        Assert.Empty(b.MeshPublished);
    }

    [Fact]
    public async Task AFreshDevice_ThatGetsTheAckFromHistoryBeforeItsOwnText_ShowsItDelivered()
    {
        var (a, b) = await PairAsync();
        var fresh = await PeerAsync("Ann2", Convert.ToBase64String(a.Me.PrivateKey));
        var id = MeshCrypto.NewPacketId();
        var ack = fresh.Seal(b.Me, WebTopic.Ack, DirectTexts.Ack(id));
        var own = WebTopic.ForMessage(WebTopic.Text, b.Me.PublicKey, a.Me.PublicKey);

        await fresh.ReplayWebAsync(ack.Topic, ack.Payload, At(_relay.Next())); // newest first: the ack comes before its text
        await fresh.ReplayWebAsync(own, WebMessage.Seal(a.Me.PrivateKey, own, id, DirectTexts.Text("hello", "Ann")), At(_relay.Next() - 10_000));

        var shown = Assert.Single(fresh.Thread(b));
        Assert.Equal((id, Receipt.Delivered), (shown.PacketId, shown.Receipt));
        Assert.Empty(fresh.WebPublished);
    }

    [Fact]
    public async Task AFreshDevice_DoesNotShowATextDelivered_WhenTheAckCameFromAnotherKeyWithThatNodeNumber()
    {
        // Two keys with one node number (the relay's tests pin the same ones).
        var bob = await PeerAsync("Bob", Convert.ToBase64String(Convert.FromHexString("780a41c347baaec0561cd66f317f20e2a7c66d5b5bf19dc8b853048594e91575")));
        var forger = await PeerAsync("Bob?", Convert.ToBase64String(Convert.FromHexString("98879972d26e005c16d28548f9452bd25bdb57f60e3a3969c4c78969620c6570")));
        Assert.Equal(bob.Me.NodeNum, forger.Me.NodeNum);
        var fresh = await PeerAsync("Ann");
        var id = MeshCrypto.NewPacketId();
        var forged = fresh.Seal(forger.Me, WebTopic.Ack, DirectTexts.Ack(id));
        var own = WebTopic.ForMessage(WebTopic.Text, bob.Me.PublicKey, fresh.Me.PublicKey);

        await fresh.ReplayWebAsync(forged.Topic, forged.Payload, At(_relay.Next())); // no key on record yet, so it cannot be checked on arrival
        await fresh.ReplayWebAsync(own, WebMessage.Seal(fresh.Me.PrivateKey, own, id, DirectTexts.Text("hello", "Ann")), At(_relay.Next() - 10_000));

        Assert.Equal(Receipt.None, Assert.Single(fresh.Thread(bob)).Receipt);
    }
}
