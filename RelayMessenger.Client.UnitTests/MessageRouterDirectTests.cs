using Moq;
using Google.Protobuf;
using Meshtastic.Protobufs;
using RelayMessenger.Client.Services;
using RelayMessenger.Client.Services.Direct;
using RelayMessenger.Client.Services.Mesh;
using RelayMessenger.Shared.Services;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

/// <summary>
/// Direct messages between web apps (docs/direct-delivery-plan.md, Client): routers joined by a fake relay, so each rule is seen
/// end to end, from one app's publish to what the other shows, saves and answers.
/// </summary>
public class MessageRouterDirectTests
{
    private static readonly MeshChannel Chan = MeshChannel.FromBase64("LongFast", "AQ==");

    private readonly FakeRelay _relay = new();

    private Task<DirectPeer> PeerAsync(string name, string? key = null, TimeSpan? interval = null, bool participating = true)
        => DirectPeer.StartAsync(_relay, name, key, interval, participating);

    /// <summary>Two apps that have seen each other on the web app, with their conversation open: the DM is Direct on both.</summary>
    private async Task<(DirectPeer A, DirectPeer B)> PairAsync()
    {
        var a = await PeerAsync("Ann");
        var b = await PeerAsync("Bob");
        a.Know(b); b.Know(a);
        a.OpenThread(b); b.OpenThread(a);
        return (a, b);
    }

    /// <summary>A direct text on <c>msh/</c> to <paramref name="to"/>, as a radio or an app sends it, asking to be acknowledged.</summary>
    private static MeshDelivery MeshText(MeshIdentity from, DirectPeer to, DateTime relayTime, uint? id = null, bool pki = true, bool replayed = false,
        bool webProven = false, string text = "hello")
    {
        var data = MeshPacketCodec.TextData(text);
        var pub = pki ? MeshPacketCodec.BuildPkiPacket("US", from, to.Me.NodeNum, to.Me.PublicKey, data, id)
            : MeshPacketCodec.BuildChannelPacket("US", from, Chan, data, to.Me.NodeNum, id);
        var envelope = ServiceEnvelope.Parser.ParseFrom(pub.Payload);
        envelope.Packet.WantAck = true;
        envelope.Packet.HopStart = 3;
        envelope.Packet.HopLimit = 3;
        return new MeshDelivery(pub.Topic, envelope.ToByteArray(), relayTime, replayed,
            RelaySource: webProven ? RelayProperties.SourceWebProven : RelayProperties.SourceRadio, RelayKey: webProven ? from.PublicKey : null);
    }

    private static void Raise(DirectPeer to, MeshDelivery d) => to.Mqtt.Raise(m => m.RawMessageReceived += null, d);

    private static DateTime At(long ms) => DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime;

    private static DateTime After(DirectPeer p, uint peer, long ms = 1000) => At(p.Delivery.SinceMs(peer)!.Value + ms);

    // ---- Receiving, showing, saving ----

    [Fact]
    public async Task ADirectText_ReachesTheOtherWebApp_ShownAndSavedAsDirect_AndNothingReachesTheMesh()
    {
        var (a, b) = await PairAsync();

        await a.Router.SendDirectTextAsync(b.Me.NodeNum, "hi Bob");
        await b.Archive.FlushAsync();

        var received = Assert.Single(b.Thread(a));
        Assert.Equal(("hi Bob", a.Me.NodeNum, a.Me.LongName, DeliveryMode.Direct, false), (received.Text, received.From, received.FromName, received.Mode, received.IsOutgoing));
        Assert.Equal(DeliveryMode.Direct, b.Store.Rows.Values.Single().Mode);
        var sent = Assert.Single(a.Thread(b)); // the sender's own copy comes back once and is the same message
        Assert.Equal((received.PacketId, DeliveryMode.Direct, true), (sent.PacketId, sent.Mode, sent.IsOutgoing));
        Assert.Empty(a.MeshPublished);
        Assert.Empty(b.MeshPublished);
    }

    [Fact]
    public async Task ADirectText_OfTheOtherPerson_MakesThemSeenOnTheWebApp_AndTheDmDirect()
    {
        var a = await PeerAsync("Ann");
        var b = await PeerAsync("Bob");
        b.Know(a, seen: false);
        b.OpenThread(a); // the user has the conversation: no request
        Assert.Equal(DeliveryMode.Broadcast, b.Delivery.ModeOf(a.Me.NodeNum));

        var id = MeshCrypto.NewPacketId();
        var topic = WebTopic.Build(WebTopic.Text, b.Me.PublicKey, a.Me.PublicKey);
        b.DeliverWeb(topic, WebMessage.Seal(a.Me.PrivateKey, topic, id, DirectTexts.Text("first", "Ann")));

        Assert.Single(b.Thread(a));
        Assert.NotNull(b.Nodes.GetWebSinceMs(a.Me.NodeNum));
        Assert.Equal(DeliveryMode.Direct, b.Delivery.ModeOf(a.Me.NodeNum));
        Assert.Empty(b.Sent(WebTopic.Mode)); // a DM that becomes Direct by itself sends no mode for it
        Assert.Equal([[id]], b.AcksSent()); // only the text's ack
    }

    [Fact]
    public async Task ADirectText_ThatDoesNotOpen_IsDropped_AndCausesNoAnswer()
    {
        var (a, b) = await PairAsync();
        var (topic, payload, _) = b.Seal(a.Me, WebTopic.Text, DirectTexts.Text("x"));
        payload[^1] ^= 1;

        b.DeliverWeb(topic, payload);
        b.DeliverWeb(WebTopic.Build(WebTopic.Mode, b.Me.PublicKey, a.Me.PublicKey), new byte[40]);
        await DirectPeer.QuietAsync();

        Assert.Empty(b.Thread(a));
        Assert.Empty(b.WebPublished);
        Assert.Empty(b.MeshPublished);
    }

    [Fact]
    public async Task AnAckAndABadContent_AreDroppedUnopened_AndCauseNothing()
    {
        var (a, b) = await PairAsync();
        var ack = b.Seal(a.Me, WebTopic.Ack, DirectTexts.Text("receipts are shelved"));
        var empty = b.Seal(a.Me, WebTopic.Text, "{\"text\":\"\",\"sentMs\":1,\"name\":\"n\"}"u8.ToArray());
        var notJson = b.Seal(a.Me, WebTopic.Text, "not json"u8.ToArray());
        var tooManyIds = b.Seal(a.Me, WebTopic.Mode, DirectTexts.Mode(Enumerable.Range(1, 51).Select(i => (uint)i).ToArray()));

        foreach (var m in new[] { ack, empty, notJson, tooManyIds }) b.DeliverWeb(m.Topic, m.Payload);
        await DirectPeer.QuietAsync();

        Assert.Empty(b.Thread(a));
        Assert.Empty(b.WebPublished);
        Assert.Empty(b.MeshPublished);
    }

    [Fact]
    public async Task ATextForAnotherKey_IsDropped()
    {
        var (a, b) = await PairAsync();
        var c = await PeerAsync("Cat");
        var topic = WebTopic.Build(WebTopic.Text, c.Me.PublicKey, a.Me.PublicKey); // a to c, not for b
        b.DeliverWeb(topic, WebMessage.Seal(a.Me.PrivateKey, topic, 7, DirectTexts.Text("not yours")));

        Assert.Empty(b.Thread(a));
    }

    [Fact]
    public async Task ATextFromHistory_TakesTheSameHandler_AsReplayed_AndIsShownOnce()
    {
        var (a, b) = await PairAsync();
        var (topic, payload, _) = b.Seal(a.Me, WebTopic.Text, DirectTexts.Text("old news", "Ann"));
        var at = At(_relay.Now - 5000);

        await b.ReplayWebAsync(topic, payload, at);
        await b.ReplayWebAsync(topic, payload, at); // the same page again

        var m = Assert.Single(b.Thread(a));
        Assert.Equal(("old news", DeliveryMode.Direct), (m.Text, m.Mode));
        Assert.Equal(at, m.TimestampUtc);
        Assert.Single(b.WebPublished); // one ack, the second page is nothing new
        Assert.Empty(b.MeshPublished);
    }

    [Fact]
    public async Task OurOwnTextFromAnotherDevice_ShowsInTheConversation_AndMakesThemSeen()
    {
        var a = await PeerAsync("Ann");
        var b = await PeerAsync("Bob");
        var a2 = await PeerAsync("Ann2", Convert.ToBase64String(a.Me.PrivateKey));
        a.Know(b); b.Know(a); b.OpenThread(a);
        a2.Know(b, seen: false); // the second device has not seen Bob on the web app: what the first sends shows them
        Assert.Null(a2.Nodes.GetWebSinceMs(b.Me.NodeNum));

        await a.Router.SendDirectTextAsync(b.Me.NodeNum, "from my first device");

        var shown = Assert.Single(a2.Thread(b));
        Assert.Equal(("from my first device", true, DeliveryMode.Direct), (shown.Text, shown.IsOutgoing, shown.Mode));
        Assert.NotNull(a2.Nodes.GetWebSinceMs(b.Me.NodeNum));
        Assert.Empty(a2.WebPublished);
    }

    [Fact]
    public async Task AFreshDeviceThatSyncsTheConversation_NamesThePersonByTheirOwnTexts_NeverByOurs()
    {
        var ann = await PeerAsync("Ann");
        var bob = await PeerAsync("Bob");
        var ann2 = await PeerAsync("Ann", Convert.ToBase64String(ann.Me.PrivateKey)); // knows nobody
        var (ours, ourPayload, _) = bob.Seal(ann.Me, WebTopic.Text, DirectTexts.Text("mine, the newest", "Ann"));
        var (theirs, theirPayload, _) = ann.Seal(bob.Me, WebTopic.Text, DirectTexts.Text("theirs, older", "Bob"));

        await ann2.ReplayWebAsync(ours, ourPayload, At(_relay.Now - 1000)); // history comes newest first
        Assert.Equal(MeshPacketCodec.FormatNodeId(bob.Me.NodeNum), ann2.Nodes.DisplayName(bob.Me.NodeNum)); // no name yet, and not ours
        await ann2.ReplayWebAsync(theirs, theirPayload, At(_relay.Now - 2000));

        Assert.Equal("Bob", ann2.Nodes.DisplayName(bob.Me.NodeNum));
        Assert.Equal(2, ann2.Thread(bob).Count);
    }

    // ---- msh/ direct texts pass the same decision ----

    [Fact]
    public async Task ADirectTextOnMsh_WhileTheDmIsDirect_IsNotShownNotSavedNotAcknowledged_AndReported()
    {
        var (a, b) = await PairAsync();
        var id = MeshCrypto.NewPacketId();
        var delivery = MeshText(a.Me, b, After(b, a.Me.NodeNum), id);

        Raise(b, delivery);
        await DirectPeer.QuietAsync();
        await b.Archive.FlushAsync();

        Assert.Empty(b.Thread(a));
        Assert.Empty(b.Store.Rows);
        Assert.Empty(b.MeshPublished); // no acknowledgment for the radio's sake
        await DirectPeer.UntilAsync(() => b.ModesSent().Count == 1);
        Assert.Equal([id], Assert.Single(b.ModesSent()));
    }

    [Fact]
    public async Task ARadioThatSendsAnIgnoredTextAgain_IsStillNotAcknowledged()
    {
        var (a, b) = await PairAsync();
        b.Router.Clock = () => DateTime.UtcNow.AddSeconds(10); // the repeat comes later than the acknowledgment window
        var id = MeshCrypto.NewPacketId();
        Raise(b, MeshText(a.Me, b, After(b, a.Me.NodeNum), id));
        Raise(b, MeshText(a.Me, b, After(b, a.Me.NodeNum, 2000), id)); // straight from the sender again

        Assert.Empty(b.MeshPublished);
        Assert.Empty(b.Thread(a));
    }

    [Fact]
    public async Task ADirectTextOnMsh_AtOrBeforeTheTimeItBecameDirect_IsShownAsToday()
    {
        var (a, b) = await PairAsync();
        var since = b.Delivery.SinceMs(a.Me.NodeNum)!.Value;

        Raise(b, MeshText(a.Me, b, At(since), text: "at"));
        Raise(b, MeshText(a.Me, b, At(since - 1), text: "before"));

        Assert.Equal(["before", "at"], b.Thread(a).Select(m => m.Text).ToArray());
        Assert.All(b.Thread(a), m => Assert.Equal(DeliveryMode.Broadcast, m.Mode));
        Assert.Empty(b.WebPublished);
    }

    [Fact]
    public async Task WhileTheUserHasDirectOff_AMshTextIsShown_AndNothingIsReported()
    {
        var (a, b) = await PairAsync();
        await b.Router.SetDirectDeliveryAsync(a.Me.NodeNum, false);

        Raise(b, MeshText(a.Me, b, After(b, a.Me.NodeNum)));

        Assert.Single(b.Thread(a));
        await DirectPeer.QuietAsync();
        Assert.Empty(b.WebPublished);
    }

    [Fact]
    public async Task ADirectTextUnderAChannelKey_IsIgnoredWithoutAnAnswer_BecauseAnyoneOnTheChannelCanForgeIt()
    {
        var (a, b) = await PairAsync();

        Raise(b, MeshText(a.Me, b, After(b, a.Me.NodeNum), pki: false));
        await DirectPeer.QuietAsync();

        Assert.Empty(b.Thread(a));
        Assert.Empty(b.WebPublished);
        Assert.Empty(b.MeshPublished);
    }

    [Fact]
    public async Task ALiveMshPacket_FromTheirWebApp_MakesThemSeen_AndOnlyWhenItsKeyIsTheOneOnRecord()
    {
        var a = await PeerAsync("Ann");
        var b = await PeerAsync("Bob");
        b.Know(a, seen: false);
        var other = MeshPacketCodecTests.NewIdentity();
        var info = MeshPacketCodec.BuildChannelPacket("US", a.Me, Chan, MeshPacketCodec.NodeInfoData(a.Me));

        Raise(b, new MeshDelivery(info.Topic, info.Payload, At(_relay.Next()), false, RelaySource: RelayProperties.SourceWebProven, RelayKey: other.PublicKey));
        Assert.Null(b.Nodes.GetWebSinceMs(a.Me.NodeNum)); // a key other than the one on record proves nothing
        Raise(b, new MeshDelivery(info.Topic, info.Payload, At(_relay.Next()), true, RelaySource: RelayProperties.SourceWebProven, RelayKey: a.Me.PublicKey));
        Assert.Null(b.Nodes.GetWebSinceMs(a.Me.NodeNum)); // history never counts
        var again = MeshPacketCodec.BuildChannelPacket("US", a.Me, Chan, MeshPacketCodec.NodeInfoData(a.Me));
        Raise(b, new MeshDelivery(again.Topic, again.Payload, At(_relay.Next()), false, RelaySource: RelayProperties.SourceWebProven, RelayKey: a.Me.PublicKey));

        Assert.NotNull(b.Nodes.GetWebSinceMs(a.Me.NodeNum));
        Assert.Empty(b.WebPublished); // a position or a NodeInfo showing them sends nothing
    }

    [Fact]
    public async Task ADirectTextOnMsh_ThatShowsTheirWebApp_IsShown_AndOneEmptyModeGoesOut()
    {
        var a = await PeerAsync("Ann");
        var b = await PeerAsync("Bob");
        b.Know(a, seen: false);
        b.OpenThread(a);

        Raise(b, MeshText(a.Me, b, At(_relay.Next()), webProven: true, text: "shows me"));
        await DirectPeer.UntilAsync(() => b.ModesSent().Count == 1);

        Assert.Equal("shows me", Assert.Single(b.Thread(a)).Text);
        Assert.Empty(Assert.Single(b.ModesSent()));
        Assert.Equal(DeliveryMode.Direct, b.Delivery.ModeOf(a.Me.NodeNum));

        Raise(b, MeshText(a.Me, b, At(_relay.Next()), webProven: true, text: "second"));
        await DirectPeer.QuietAsync();
        Assert.Single(b.Thread(a)); // now Direct: the next one is ignored
    }

    // ---- What goes out by itself ----

    [Fact]
    public async Task IgnoredIds_GatherInTheModeThatWaits_AtMostFiftyEach_ThenAnotherGoes()
    {
        var (a, b) = await PairAsync();
        var c = await PeerAsync("Slow", interval: TimeSpan.FromMilliseconds(250));
        c.Know(a); a.Know(c); c.OpenThread(a);
        var ids = Enumerable.Range(0, 52).Select(_ => MeshCrypto.NewPacketId()).ToArray();
        // The first notice is held on its way out until every text was handled, so what gathers meanwhile does not depend on
        // how fast this machine is.
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sending = 0;
        c.Mqtt.Setup(m => m.PublishWebAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<CancellationToken>()))
            .Returns(async (string topic, byte[] payload, CancellationToken _) =>
            {
                if (Interlocked.Increment(ref sending) == 1) await release.Task;
                c.WebPublished.Add((topic, payload));
            });

        Raise(c, MeshText(a.Me, c, After(c, a.Me.NodeNum), ids[0]));
        await DirectPeer.UntilAsync(() => Volatile.Read(ref sending) == 1);
        foreach (var id in ids[1..]) Raise(c, MeshText(a.Me, c, After(c, a.Me.NodeNum), id));
        await DirectPeer.UntilAsync(() => c.Router.InboundIdle, 8000); // all handled (ignored texts never reach the thread)
        release.SetResult();
        await DirectPeer.UntilAsync(() => c.ModesSent().Count == 3, 8000);

        var modes = c.ModesSent();
        Assert.Equal(ids[..1], modes[0]);
        Assert.Equal(50, modes[1].Length);
        Assert.Equal(ids[1..51], modes[1]);
        Assert.Equal(ids[51..], modes[2]);
    }

    [Fact]
    public async Task AnIdAnOwnDeviceAlreadyReported_IsNotReportedAgain()
    {
        var (a, b) = await PairAsync();
        var b2 = await PeerAsync("Bob2", Convert.ToBase64String(b.Me.PrivateKey));
        b2.Know(a); b2.OpenThread(a);
        var id = MeshCrypto.NewPacketId();
        var text = MeshText(a.Me, b, After(b, a.Me.NodeNum), id);

        Raise(b, text); // the first device reports it; the relay hands the mode to the second one too
        Raise(b2, MeshText(a.Me, b2, After(b2, a.Me.NodeNum), id));
        await DirectPeer.QuietAsync();

        Assert.Equal([id], Assert.Single(b.ModesSent()));
        Assert.Empty(b2.WebPublished);
        Assert.Empty(b2.Thread(a)); // ignored there as well
    }

    [Fact]
    public async Task AnIgnoredTextFromHistory_IsReportedOnWebOnly_UnlessOlderThanSevenDays()
    {
        var (a, b) = await PairAsync();
        b.Nodes.NoteSeenOnWeb(a.Me.NodeNum, a.Me.PublicKey, DateTimeOffset.UtcNow.AddDays(-9).ToUnixTimeMilliseconds()); // Direct for nine days
        var tooOld = MeshText(a.Me, b, DateTime.UtcNow.AddDays(-8), replayed: true);
        var young = MeshText(a.Me, b, DateTime.UtcNow.AddDays(-1), replayed: true);

        await b.Router.HandleReplayedAsync(tooOld.Topic, tooOld.Payload, tooOld.RelayTime);
        await DirectPeer.QuietAsync();
        Assert.Empty(b.WebPublished);

        await b.Router.HandleReplayedAsync(young.Topic, young.Payload, young.RelayTime);
        await DirectPeer.UntilAsync(() => b.WebPublished.Count == 1);
        Assert.Equal([ServiceEnvelope.Parser.ParseFrom(young.Payload).Packet.Id], Assert.Single(b.ModesSent()));
        Assert.Empty(b.MeshPublished);
        Assert.Empty(b.Thread(a));
    }

    [Fact]
    public async Task APacketFromHistory_PublishesNothingOnMsh_WhateverItIs()
    {
        var (a, b) = await PairAsync();
        var stranger = MeshPacketCodecTests.NewIdentity();
        b.Nodes.UpdateUser(new MeshUser(stranger.NodeNum, "Stranger", "STR", stranger.PublicKey, "X", DateTime.UtcNow));
        var webText = b.Seal(a.Me, WebTopic.Text, DirectTexts.Text("old", "Ann"));
        var webMode = b.Seal(a.Me, WebTopic.Mode, DirectTexts.Mode(5));
        var ignored = MeshText(a.Me, b, After(b, a.Me.NodeNum), replayed: true);
        var request = MeshText(stranger, b, At(_relay.Next()), replayed: true);

        await b.ReplayWebAsync(webText.Topic, webText.Payload, At(_relay.Next()));
        await b.ReplayWebAsync(webMode.Topic, webMode.Payload, At(_relay.Next()));
        await b.Router.HandleReplayedAsync(ignored.Topic, ignored.Payload, ignored.RelayTime);
        await b.Router.HandleReplayedAsync(request.Topic, request.Payload, request.RelayTime);
        await DirectPeer.QuietAsync();

        b.Mqtt.Verify(m => m.PublishAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.Empty(b.MeshPublished);
        Assert.True(b.Router.IsRequest(stranger.NodeNum)); // the request's mesh acknowledgment is for live packets only
    }

    // ---- Marking and Resend ----

    [Fact]
    public async Task ABroadcastTextTheOtherAppIgnored_IsMarkedNotReceived_NothingIsSent_AndResendSendsItDirectInTheSameBubble()
    {
        var a = await PeerAsync("Ann");
        var b = await PeerAsync("Bob");
        a.Know(b, seen: false); b.Know(a, seen: true);
        a.OpenThread(b); b.OpenThread(a);

        await a.Router.SendDirectTextAsync(b.Me.NodeNum, "hello");
        await DirectPeer.UntilAsync(() => a.Thread(b).Single().NotReceived);
        await a.Archive.FlushAsync();

        var dropped = a.Thread(b).Single();
        Assert.Equal((DeliveryMode.Broadcast, true), (dropped.Mode, dropped.NotReceived));
        Assert.Equal(Receipt.Ignored, a.Store.Rows[new MessageKey(dropped.From, dropped.PacketId)].Receipt); // saved with the message
        Assert.Empty(a.WebPublished); // nothing is published for it
        Assert.Empty(b.Thread(a));
        Assert.Equal(DeliveryMode.Direct, a.Delivery.ModeOf(b.Me.NodeNum)); // the notice showed them on the web app
        var originalPacket = Assert.Single(a.MeshPublished);

        Assert.True(await a.Router.ResendAsync(dropped));

        var resent = a.Thread(b).Single(); // the same bubble
        Assert.NotEqual(dropped.PacketId, resent.PacketId);
        Assert.Equal((DeliveryMode.Direct, false, dropped.TimestampUtc), (resent.Mode, resent.NotReceived, resent.TimestampUtc));
        await DirectPeer.UntilAsync(() => b.Thread(a).Count == 1);
        Assert.Equal("hello", b.Thread(a).Single().Text);
        Assert.True(a.Archive.Tombstones.IsHidden(dropped, replayed: false)); // the old id is gone for good
        await a.Archive.FlushAsync(); // the archive writes in batches: look at the store only after it
        Assert.DoesNotContain(new MessageKey(dropped.From, dropped.PacketId), a.Store.Rows.Keys);

        // History brings the dropped copy back as a packet: it stays gone.
        await a.Router.HandleReplayedAsync(originalPacket.Topic, originalPacket.Payload, At(_relay.Next()));
        Assert.Single(a.Thread(b));
        Assert.Single(a.MeshPublished);
    }

    [Fact]
    public async Task AModeListingATextWeSentDirect_MarksNothing()
    {
        var (a, b) = await PairAsync();
        await a.Router.SendDirectTextAsync(b.Me.NodeNum, "sent direct");
        var direct = a.Thread(b).Single();

        var listing = a.Seal(b.Me, WebTopic.Mode, DirectTexts.Mode(direct.PacketId)); // b lists it all the same
        a.DeliverWeb(listing.Topic, listing.Payload);

        Assert.False(a.Thread(b).Single().NotReceived);
    }

    [Fact]
    public async Task AModeFromAnOwnDevice_MarksNothing_ItListsTheOtherPersonsTexts()
    {
        var a = await PeerAsync("Ann");
        var b = await PeerAsync("Bob");
        a.Know(b, seen: false); b.Know(a, seen: false); a.OpenThread(b); b.OpenThread(a); // neither is Direct: b reports nothing itself
        await a.Router.SendDirectTextAsync(b.Me.NodeNum, "sent as broadcast");
        await DirectPeer.QuietAsync();
        var broadcast = a.Thread(b).Single();

        var fromOwnDevice = b.Seal(a.Me, WebTopic.Mode, DirectTexts.Mode(broadcast.PacketId)); // a topic from our own key
        a.DeliverWeb(fromOwnDevice.Topic, fromOwnDevice.Payload);

        Assert.False(a.Thread(b).Single().NotReceived);
    }

    [Fact]
    public async Task ResendOfAFailedDirectText_WhileTheModeIsTheSame_SendsTheSameBytesAgain()
    {
        var (a, b) = await PairAsync();
        var attempts = new List<byte[]>();
        var fail = true;
        a.Mqtt.Setup(m => m.PublishWebAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<CancellationToken>()))
            .Returns((string topic, byte[] payload, CancellationToken _) =>
            {
                attempts.Add(payload);
                if (fail) throw new PublishUnconfirmedException("link died");
                _relay.RouteWeb(topic, payload);
                return Task.CompletedTask;
            });

        await a.Router.SendDirectTextAsync(b.Me.NodeNum, "again please");
        await DirectPeer.UntilAsync(() => a.Router.IsFailed(a.Thread(b).Single()), 10_000);
        var failed = a.Thread(b).Single();
        var first = attempts[0];
        fail = false;

        Assert.True(await a.Router.ResendAsync(failed));
        await DirectPeer.UntilAsync(() => b.Thread(a).Count == 1);

        Assert.Equal(failed.PacketId, a.Thread(b).Single().PacketId); // the same message
        Assert.Equal(first, attempts[^1]); // the same sealed bytes: the relay may have them already and drops the repeat
    }

    // ---- Sending ----

    [Fact]
    public async Task ADirectSend_NeedsNoNodeInfoFirst_AndChangesNoParticipation()
    {
        var a = await PeerAsync("Ann", participating: false);
        var b = await PeerAsync("Bob");
        a.Know(b); b.Know(a); b.OpenThread(a);

        await a.Router.SendDirectTextAsync(b.Me.NodeNum, "quietly");

        Assert.Empty(a.MeshPublished);
        Assert.False(await a.Identity.IsParticipatingAsync());
        Assert.Single(b.Thread(a));
    }

    [Fact]
    public async Task ADirectText_MayHaveTwoThousandBytes_ABroadcastOneOnlyTwoHundred()
    {
        var (a, b) = await PairAsync();
        await a.Router.SendDirectTextAsync(b.Me.NodeNum, new string('x', 2000));
        await Assert.ThrowsAsync<ArgumentException>(() => a.Router.SendDirectTextAsync(b.Me.NodeNum, new string('x', 2001)));

        var c = await PeerAsync("Cat");
        a.Know(c, seen: false);
        await a.Router.SendDirectTextAsync(c.Me.NodeNum, new string('y', 200));
        await Assert.ThrowsAsync<ArgumentException>(() => a.Router.SendDirectTextAsync(c.Me.NodeNum, new string('y', 201)));

        Assert.Equal(2000, MessageRouterService.TextLimit(DeliveryMode.Direct));
        Assert.Equal(200, MessageRouterService.TextLimit(DeliveryMode.Broadcast));
    }

    [Fact]
    public async Task ADirectSend_WithoutAProvenKey_FailsAndPublishesNothing_WithNoFallbackToBroadcast()
    {
        var (a, b) = await PairAsync();
        a.WebDm = WebDmStatus.Unproven;

        await a.Router.SendDirectTextAsync(b.Me.NodeNum, "no way out");
        await DirectPeer.UntilAsync(() => a.Router.IsFailed(a.Thread(b).Single()));

        a.Mqtt.Verify(m => m.PublishWebAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.Empty(a.MeshPublished);
        Assert.Empty(b.Thread(a));
    }

    [Fact]
    public async Task AWebTextWaitingInTheQueue_GoesOutBeforeAWaitingMode()
    {
        var (a, b) = await PairAsync();
        var slow = await PeerAsync("Slow", interval: TimeSpan.FromMilliseconds(300));
        slow.Know(a); a.Know(slow); slow.OpenThread(a); a.OpenThread(slow);
        Raise(slow, MeshText(a.Me, slow, After(slow, a.Me.NodeNum))); // its mode goes at once: the lane is idle
        await DirectPeer.UntilAsync(() => slow.WebPublished.Count == 1);
        Raise(slow, MeshText(a.Me, slow, After(slow, a.Me.NodeNum, 2000))); // this one's mode has to wait for the budget
        await slow.Router.SendDirectTextAsync(a.Me.NodeNum, "mine");

        await DirectPeer.UntilAsync(() => slow.WebPublished.Count == 3, 5000);

        Assert.Equal([WebTopic.Mode, WebTopic.Text, WebTopic.Mode], slow.WebPublished.Select(p => { WebTopic.TryParse(p.Topic, out var t); return t.Kind; }).ToArray());
    }

    // ---- The switch ----

    [Fact]
    public async Task TurningDirectOff_PublishesNothing_AndOnSendsOneEmptyMode()
    {
        var (a, b) = await PairAsync();

        await a.Router.SetDirectDeliveryAsync(b.Me.NodeNum, false);
        await DirectPeer.QuietAsync();
        Assert.Empty(a.WebPublished);
        Assert.Empty(a.MeshPublished);
        Assert.Equal(DeliveryMode.Broadcast, a.Delivery.ModeOf(b.Me.NodeNum));

        await a.Router.SetDirectDeliveryAsync(b.Me.NodeNum, true);
        await a.Router.SetDirectDeliveryAsync(b.Me.NodeNum, true); // already on: nothing more
        await DirectPeer.UntilAsync(() => a.WebPublished.Count == 1);
        await DirectPeer.QuietAsync();

        Assert.Empty(Assert.Single(a.ModesSent()));
        Assert.Equal(DeliveryMode.Direct, a.Delivery.ModeOf(b.Me.NodeNum));
    }

    [Fact]
    public async Task TheSwitchIsLocked_ForSomeoneNeverSeenOnTheWebApp()
    {
        var a = await PeerAsync("Ann");
        var radio = MeshPacketCodecTests.NewIdentity();
        a.Nodes.RecordContact(radio.NodeNum, radio.PublicKey, "Radio", "RAD", _relay.Next());

        await a.Router.SetDirectDeliveryAsync(radio.NodeNum, true);
        await DirectPeer.QuietAsync();

        Assert.True(a.Delivery.IsLocked(radio.NodeNum));
        Assert.Empty(a.WebPublished);
    }

    [Fact]
    public async Task DirectTurnedOffBeforeAnyMessage_HoldsWhenTheOtherSideWritesDirect()
    {
        var a = await PeerAsync("Ann");
        var b = await PeerAsync("Bob");
        a.Know(b, seen: false); b.Know(a);
        a.OpenThread(b); b.OpenThread(a);
        await a.Router.SetDirectDeliveryAsync(b.Me.NodeNum, false);

        await b.Router.SendDirectTextAsync(a.Me.NodeNum, "direct from Bob");

        Assert.Equal("direct from Bob", Assert.Single(a.Thread(b)).Text); // a conversation turned off still shows what comes Direct
        Assert.True(a.Delivery.IsOff(b.Me.NodeNum));
        Assert.Equal(DeliveryMode.Broadcast, a.Delivery.ModeOf(b.Me.NodeNum));
    }

    [Fact]
    public async Task ASecondDevice_HasItsOwnSwitch()
    {
        var (a, b) = await PairAsync();
        var a2 = await PeerAsync("Ann2", Convert.ToBase64String(a.Me.PrivateKey));
        a2.Know(b); a2.OpenThread(b);

        await a.Router.SetDirectDeliveryAsync(b.Me.NodeNum, false);

        Assert.Equal(DeliveryMode.Direct, a2.Delivery.ModeOf(b.Me.NodeNum));
    }

    [Fact]
    public async Task AModeFromSomeoneWeHaveNoConversationWith_CausesNothing()
    {
        var a = await PeerAsync("Ann");
        var b = await PeerAsync("Bob");
        b.Know(a, seen: false);
        var mode = b.Seal(a.Me, WebTopic.Mode, DirectTexts.Mode());

        b.DeliverWeb(mode.Topic, mode.Payload);
        await DirectPeer.QuietAsync();

        Assert.Null(b.Nodes.GetWebSinceMs(a.Me.NodeNum));
        Assert.Empty(b.WebPublished);
    }

    [Fact]
    public async Task AModeInAConversation_ShowsTheOtherAppAsSeen_AndMakesTheDmDirect()
    {
        var a = await PeerAsync("Ann");
        var b = await PeerAsync("Bob");
        b.Know(a, seen: false); b.OpenThread(a);
        var mode = b.Seal(a.Me, WebTopic.Mode, DirectTexts.Mode());

        b.DeliverWeb(mode.Topic, mode.Payload);

        Assert.Equal(DeliveryMode.Direct, b.Delivery.ModeOf(a.Me.NodeNum));
        Assert.Empty(b.WebPublished);
    }

    [Fact]
    public async Task AKeyOtherThanTheOneOnRecord_IsAMismatch_AndTheTextIsDropped()
    {
        var (a, b) = await PairAsync();
        var bogus = MeshPacketCodecTests.NewIdentity().PublicKey;
        b.Nodes.RemoveNode(a.Me.NodeNum);
        b.Nodes.RecordContact(a.Me.NodeNum, bogus, "Ann", "AN", _relay.Next()); // a second key under the same number
        var (topic, payload, _) = b.Seal(a.Me, WebTopic.Text, DirectTexts.Text("who are you"));

        b.DeliverWeb(topic, payload);

        Assert.Empty(b.Thread(a));
        Assert.True(b.Nodes.HasKeyMismatch(a.Me.NodeNum));
        Assert.Equal(a.Me.PublicKey, b.Nodes.GetOfferedKey(a.Me.NodeNum));
    }
}
