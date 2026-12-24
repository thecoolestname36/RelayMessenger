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

    private Task<DirectPeer> PeerAsync(string name, string? key = null, TimeSpan? interval = null, bool announced = true)
        => DirectPeer.StartAsync(_relay, name, key, interval, announced);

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
            webProven ? from.PublicKey : null);
    }

    private static void Raise(DirectPeer to, MeshDelivery d) => to.Mqtt.Raise(m => m.RawMessageReceived += null, d);

    private static DateTime At(long ms) => DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime;

    private static DateTime After(DirectPeer p, uint peer, long ms = 1000) => At(p.Nodes.GetWebSinceMs(peer)!.Value + ms);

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
        var topic = WebTopic.ForMessage(WebTopic.Text, b.Me.PublicKey, a.Me.PublicKey);
        b.DeliverWeb(topic, WebMessage.Seal(a.Me.PrivateKey, topic, id, DirectTexts.Text("first", "Ann")));

        Assert.Single(b.Thread(a));
        Assert.NotNull(b.Nodes.GetWebSinceMs(a.Me.NodeNum));
        Assert.Equal(DeliveryMode.Direct, b.Delivery.ModeOf(a.Me.NodeNum));
        Assert.Equal([[id]], b.AcksSent());
        Assert.Single(b.WebPublished); // the text's ack and nothing else
    }

    [Fact]
    public async Task ADirectText_ThatDoesNotOpen_IsDropped_AndCausesNoAnswer()
    {
        var (a, b) = await PairAsync();
        var (topic, payload, _) = b.Seal(a.Me, WebTopic.Text, DirectTexts.Text("x"));
        payload[^1] ^= 1;

        b.DeliverWeb(topic, payload);
        b.DeliverWeb(WebTopic.ForMessage(WebTopic.Ack, b.Me.PublicKey, a.Me.PublicKey), new byte[40]);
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
        var tooManyIds = b.Seal(a.Me, WebTopic.Ack, DirectTexts.Ack(Enumerable.Range(1, 51).Select(i => (uint)i).ToArray()));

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
        var topic = WebTopic.ForMessage(WebTopic.Text, c.Me.PublicKey, a.Me.PublicKey); // a to c, not for b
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

    /// <summary>The same identity on a phone and a laptop: what the phone writes or confirms says nothing about when the other person was there.</summary>
    [Fact]
    public async Task WhatWeWriteOrConfirmOnAnotherDevice_DoesNotSayThatTheyWereJustHeard_OnlyWhatTheySendDoes()
    {
        var phone = await PeerAsync("Ann");
        var laptop = await PeerAsync("Ann", Convert.ToBase64String(phone.Me.PrivateKey));
        var bob = await PeerAsync("Bob");
        bob.Online = false; // away: nothing of his arrives, and he confirms nothing
        foreach (var mine in new[] { phone, laptop })
        {
            mine.Nodes.RecordContact(bob.Me.NodeNum, bob.Me.PublicKey, "Bob", "Bob", _relay.Next());
            mine.Nodes.NoteSeenOnWeb(bob.Me.NodeNum, bob.Me.PublicKey, _relay.Next());
            mine.OpenThread(bob);
        }
        Assert.Null(laptop.Nodes.GetLastHeard(bob.Me.NodeNum));

        await phone.Router.SendDirectTextAsync(bob.Me.NodeNum, "are you there?");
        await DirectPeer.UntilAsync(() => laptop.Thread(bob).Count == 1); // the laptop gets its copy
        var confirmed = WebTopic.ForMessage(WebTopic.Ack, bob.Me.PublicKey, phone.Me.PublicKey); // and what the phone confirms to Bob
        laptop.DeliverWeb(confirmed, WebMessage.Seal(phone.Me.PrivateKey, confirmed, MeshCrypto.NewPacketId(), DirectTexts.Ack(MeshCrypto.NewPacketId())));
        await DirectPeer.QuietAsync();

        Assert.Empty(bob.WebPublished);
        Assert.Null(laptop.Nodes.GetLastHeard(bob.Me.NodeNum));
        Assert.NotNull(laptop.Nodes.GetWebSinceMs(bob.Me.NodeNum)); // he still has the web app

        var theirs = laptop.Seal(bob.Me, WebTopic.Text, DirectTexts.Text("here", "Bob"));
        laptop.DeliverWeb(theirs.Topic, theirs.Payload);
        await DirectPeer.UntilAsync(() => laptop.Nodes.GetLastHeard(bob.Me.NodeNum) is not null);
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

    // ---- The mode is for sending: what comes on msh/ is shown too ----

    /// <summary>The user sends Direct and the other person on Broadcast: both are in the one thread, marked with the way they came.</summary>
    [Fact]
    public async Task ABroadcastText_WhileTheUserSendsDirect_IsShownAndSaved_AndConfirmedOnWebOnly()
    {
        var (a, b) = await PairAsync();
        await a.Router.ChooseBroadcastAsync(ConversationKey.ForDirect(b.Me.NodeNum));

        await a.Router.SendDirectTextAsync(b.Me.NodeNum, "on the air");
        await b.Router.SendDirectTextAsync(a.Me.NodeNum, "and back Direct");
        await DirectPeer.UntilAsync(() => a.Thread(b).Count == 2 && a.Thread(b).All(m => !m.IsOutgoing || m.Receipt == Receipt.Delivered));
        await b.Archive.FlushAsync();

        foreach (var thread in new[] { a.Thread(b), b.Thread(a) })
            Assert.Equal([("on the air", DeliveryMode.Broadcast), ("and back Direct", DeliveryMode.Direct)], thread.OrderBy(m => m.Mode).Select(m => (m.Text, m.Mode)));
        Assert.Equal(2, b.Store.Rows.Count);
        Assert.Equal([[b.Thread(a).Single(m => !m.IsOutgoing).PacketId]], b.AcksSent()); // a web app's message is confirmed on web/, whichever way it came
        Assert.Empty(b.MeshPublished);
        Assert.Equal((DeliveryMode.Broadcast, DeliveryMode.Direct), (a.Delivery.ModeOf(b.Me.NodeNum), b.Delivery.ModeOf(a.Me.NodeNum))); // each side has its own
    }

    /// <summary>The user sends Direct there, so nothing goes on the air by itself, not even an acknowledgment.</summary>
    [Fact]
    public async Task ARadiosText_WhileTheUserSendsDirect_IsShown_AndNotAcknowledged_AlsoWhenItRepeats()
    {
        var (a, b) = await PairAsync();
        await b.Delivery.SetModeAsync(a.Me.NodeNum, DeliveryMode.Direct);
        b.Router.Clock = () => DateTime.UtcNow.AddSeconds(10); // the repeat comes later than the acknowledgment window
        var id = MeshCrypto.NewPacketId();

        Raise(b, MeshText(a.Me, b, After(b, a.Me.NodeNum), id));
        Raise(b, MeshText(a.Me, b, After(b, a.Me.NodeNum, 2000), id)); // straight from the sender again
        await DirectPeer.QuietAsync();

        Assert.Equal(DeliveryMode.Broadcast, Assert.Single(b.Thread(a)).Mode);
        Assert.Empty(b.MeshPublished);
        Assert.Empty(b.HeldBack);
        Assert.Empty(b.WebPublished); // a radio reads nothing there
    }

    [Fact]
    public async Task ABroadcastTextFromHistory_IsConfirmedOnWebOnly_UnlessOlderThanSevenDays()
    {
        var (a, b) = await PairAsync();
        var tooOld = MeshText(a.Me, b, DateTime.UtcNow.AddDays(-8), replayed: true, text: "old");
        var young = MeshText(a.Me, b, DateTime.UtcNow.AddDays(-1), replayed: true, text: "young");

        await b.Router.HandleReplayedAsync(tooOld.Topic, tooOld.Payload, tooOld.RelayTime, a.Me.PublicKey);
        await b.Router.HandleReplayedAsync(young.Topic, young.Payload, young.RelayTime, a.Me.PublicKey);
        await DirectPeer.UntilAsync(() => b.WebPublished.Count == 1);
        await DirectPeer.QuietAsync();

        Assert.Equal([[ServiceEnvelope.Parser.ParseFrom(young.Payload).Packet.Id]], b.AcksSent());
        Assert.Equal(["old", "young"], b.Thread(a).Select(m => m.Text));
        Assert.Empty(b.MeshPublished);
    }

    // ---- The mode is kept with the conversation ----

    [Fact]
    public async Task ARadioThatWritesFirst_PutsTheConversationOnBroadcast_AndItStays_WhenTheyShowUpOnTheWebApp()
    {
        var a = await PeerAsync("Ann");
        var b = await PeerAsync("Bob");
        b.Know(a, seen: true); // seen in a channel, say: a radio wrote all the same
        b.OpenThread(a);
        Assert.Equal(DeliveryMode.Direct, b.Delivery.ModeOf(a.Me.NodeNum));

        Raise(b, MeshText(a.Me, b, DateTime.UtcNow));
        await DirectPeer.UntilAsync(() => b.MeshPublished.Count == 1); // on Broadcast now, so its acknowledgment goes too
        Assert.Equal(DeliveryMode.Broadcast, b.Delivery.ModeOf(a.Me.NodeNum));

        await a.Delivery.SetModeAsync(b.Me.NodeNum, DeliveryMode.Direct);
        a.Know(b);
        await a.Router.SendDirectTextAsync(b.Me.NodeNum, "now on the web app");
        await DirectPeer.UntilAsync(() => b.Thread(a).Count == 2);
        await b.ReloadAsync();
        Assert.Equal(DeliveryMode.Broadcast, b.Delivery.ModeOf(a.Me.NodeNum)); // nobody knows whether they are still on the radio
        await b.Router.SendDirectTextAsync(a.Me.NodeNum, "on the air");
        Assert.Contains(b.MeshPublished, p => p.Topic.Contains("/PKI/"));

        Assert.True(await b.Router.ChooseDirectAsync(ConversationKey.ForDirect(a.Me.NodeNum))); // the user switches by hand
        await b.Router.SendDirectTextAsync(a.Me.NodeNum, "Direct");
        await DirectPeer.UntilAsync(() => a.Thread(b).Any(m => m is { Text: "Direct", Mode: DeliveryMode.Direct }));
    }

    [Fact]
    public async Task AWebAppThatWritesFirstOnBroadcast_IsAnsweredDirect()
    {
        var a = await PeerAsync("Ann");
        var b = await PeerAsync("Bob");
        b.Know(a, seen: false);
        b.OpenThread(a);

        Raise(b, MeshText(a.Me, b, At(_relay.Next()), webProven: true, text: "shows me"));
        Raise(b, MeshText(a.Me, b, At(_relay.Next()), webProven: true, text: "second"));
        await DirectPeer.UntilAsync(() => b.AcksSent().Sum(i => i.Length) == 2);

        Assert.Equal(["shows me", "second"], b.Thread(a).Select(m => m.Text));
        Assert.Equal(DeliveryMode.Direct, b.Delivery.ModeOf(a.Me.NodeNum)); // only a radio on the other side makes it Broadcast
        Assert.Empty(b.MeshPublished);
    }

    /// <summary>
    /// A web app's message is new, asks to be acknowledged, and the user sends on Broadcast there: its confirmation still goes on <c>web/</c>
    /// alone, also when it comes twice. The same from a radio is acknowledged on the air.
    /// </summary>
    [Fact]
    public async Task AWebAppsBroadcastText_IsNeverAcknowledgedOnTheAir_AlsoWhereTheUserSendsOnBroadcast()
    {
        var (a, b) = await PairAsync();
        await b.Router.ChooseBroadcastAsync(ConversationKey.ForDirect(a.Me.NodeNum));
        var id = MeshCrypto.NewPacketId();

        Raise(b, MeshText(a.Me, b, DateTime.UtcNow, id, webProven: true));
        Raise(b, MeshText(a.Me, b, DateTime.UtcNow, id, webProven: true));
        await DirectPeer.UntilAsync(() => b.AcksSent().Count == 1);
        await DirectPeer.QuietAsync();
        Assert.Equal([[id]], b.AcksSent());
        Assert.Empty(b.MeshPublished);
        Assert.Empty(b.HeldBack);

        Raise(b, MeshText(a.Me, b, DateTime.UtcNow, text: "from the radio"));
        await DirectPeer.UntilAsync(() => b.MeshPublished.Count == 1);
    }

    /// <summary>Anybody who has the channel's key can write such a text in another's name, so it is shown, and does not put the conversation on the air.</summary>
    [Fact]
    public async Task ATextUnderAChannelsKey_IsShown_AndDoesNotPutTheConversationOnBroadcast()
    {
        var (a, b) = await PairAsync();

        Raise(b, MeshText(a.Me, b, DateTime.UtcNow, pki: false));
        await DirectPeer.UntilAsync(() => b.Thread(a).Count == 1);
        await DirectPeer.QuietAsync();

        Assert.Equal(DeliveryMode.Direct, b.Delivery.ModeOf(a.Me.NodeNum));
        Assert.Empty(b.MeshPublished);
        Assert.Empty(b.HeldBack);
    }

    [Fact]
    public async Task ALiveMshPacket_FromTheirWebApp_MakesThemSeen_AndOnlyWhenItsKeyIsTheOneOnRecord()
    {
        var a = await PeerAsync("Ann");
        var b = await PeerAsync("Bob");
        b.Know(a, seen: false);
        await b.Delivery.KeepModeAsync(a.Me.NodeNum, DeliveryMode.Broadcast); // a conversation from before
        var other = MeshPacketCodecTests.NewIdentity();
        var info = MeshPacketCodec.BuildChannelPacket("US", a.Me, Chan, MeshPacketCodec.NodeInfoData(a.Me));

        Raise(b, new MeshDelivery(info.Topic, info.Payload, At(_relay.Next()), false, other.PublicKey));
        Assert.Null(b.Nodes.GetWebSinceMs(a.Me.NodeNum)); // a key other than the one on record proves nothing
        Raise(b, new MeshDelivery(info.Topic, info.Payload, At(_relay.Next()), true, a.Me.PublicKey));
        Assert.Null(b.Nodes.GetWebSinceMs(a.Me.NodeNum)); // history never counts
        var again = MeshPacketCodec.BuildChannelPacket("US", a.Me, Chan, MeshPacketCodec.NodeInfoData(a.Me));
        Raise(b, new MeshDelivery(again.Topic, again.Payload, At(_relay.Next()), false, a.Me.PublicKey));

        Assert.NotNull(b.Nodes.GetWebSinceMs(a.Me.NodeNum));
        Assert.Equal(DeliveryMode.Broadcast, b.Delivery.ModeOf(a.Me.NodeNum)); // and changes no conversation
        Assert.Empty(b.WebPublished); // a position or a NodeInfo showing them sends nothing
    }

    // ---- Radio safety ----

    [Fact]
    public async Task APacketFromHistory_PublishesNothingOnMsh_WhateverItIs()
    {
        var (a, b) = await PairAsync();
        var stranger = MeshPacketCodecTests.NewIdentity();
        b.Nodes.UpdateUser(new MeshUser(stranger.NodeNum, "Stranger", "STR", stranger.PublicKey, "X", DateTime.UtcNow));
        var webText = b.Seal(a.Me, WebTopic.Text, DirectTexts.Text("old", "Ann"));
        var asked = b.Seal(a.Me, WebTopic.NodeInfo, []); // who are you?
        var aired = MeshText(a.Me, b, After(b, a.Me.NodeNum), replayed: true);
        var request = MeshText(stranger, b, At(_relay.Next()), replayed: true);

        await b.ReplayWebAsync(webText.Topic, webText.Payload, At(_relay.Next()));
        await b.ReplayWebAsync(asked.Topic, asked.Payload, At(_relay.Next()));
        await b.Router.HandleReplayedAsync(aired.Topic, aired.Payload, aired.RelayTime);
        await b.Router.HandleReplayedAsync(request.Topic, request.Payload, request.RelayTime);
        await DirectPeer.QuietAsync();

        b.Mqtt.Verify(m => m.PublishAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.Empty(b.MeshPublished);
        Assert.All(b.WebPublished, p => Assert.True(WebTopic.TryParse(p.Topic, out var t) && t.Kind == WebTopic.Ack)); // an old question is not answered at all
        Assert.True(b.Router.IsRequest(stranger.NodeNum)); // the request's mesh acknowledgment is for live packets only
    }

    // ---- Resend ----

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
                _relay.RouteWeb(a, topic, payload);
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
        var a = await PeerAsync("Ann", announced: false);
        var b = await PeerAsync("Bob");
        a.Know(b); b.Know(a); b.OpenThread(a);

        await a.Router.SendDirectTextAsync(b.Me.NodeNum, "quietly");

        Assert.Empty(a.MeshPublished);
        Assert.False(await a.Identity.IsParticipatingAsync());
        Assert.Single(b.Thread(a));
    }

    [Fact]
    public async Task ATextHasOneLimit_WhicheverWayItGoes()
    {
        var (a, b) = await PairAsync(); // Direct
        var c = await PeerAsync("Cat");
        a.Know(c, seen: false);         // Broadcast
        foreach (var to in new[] { b, c })
        {
            await a.Router.SendDirectTextAsync(to.Me.NodeNum, new string('é', 100)); // 200 bytes: the limit counts bytes, not characters
            await Assert.ThrowsAsync<ArgumentException>(() => a.Router.SendDirectTextAsync(to.Me.NodeNum, new string('x', 201)));
        }
        await a.Router.SendTextAsync(new string('x', 200));
        await Assert.ThrowsAsync<ArgumentException>(() => a.Router.SendTextAsync(new string('x', 201)));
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
    public async Task AWebTextWaitingInTheQueue_GoesOutBeforeAWaitingAck()
    {
        var (a, b) = await PairAsync();
        var slow = await PeerAsync("Slow", interval: TimeSpan.FromMilliseconds(300));
        slow.Know(a); a.Know(slow); slow.OpenThread(a); a.OpenThread(slow);
        var (first, second) = (slow.Seal(a.Me, WebTopic.Text, DirectTexts.Text("one")), slow.Seal(a.Me, WebTopic.Text, DirectTexts.Text("two")));
        slow.DeliverWeb(first.Topic, first.Payload); // its ack goes at once: the lane is idle
        await DirectPeer.UntilAsync(() => slow.WebPublished.Count == 1);
        slow.DeliverWeb(second.Topic, second.Payload); // this one's ack has to wait for the budget
        await slow.Router.SendDirectTextAsync(a.Me.NodeNum, "mine");

        await DirectPeer.UntilAsync(() => slow.WebPublished.Count == 3, 5000);

        Assert.Equal([WebTopic.Ack, WebTopic.Text, WebTopic.Ack], slow.WebPublished.Select(p => { WebTopic.TryParse(p.Topic, out var t); return t.Kind; }).ToArray());
    }

    // ---- The switch ----

    [Fact]
    public async Task TheSwitch_PublishesNothing_EitherWay()
    {
        var (a, b) = await PairAsync();
        var conversation = ConversationKey.ForDirect(b.Me.NodeNum);

        await a.Router.ChooseBroadcastAsync(conversation);
        Assert.Equal(DeliveryMode.Broadcast, a.Router.SendsAs(conversation));
        Assert.True(await a.Router.ChooseDirectAsync(conversation));
        Assert.Equal(DeliveryMode.Direct, a.Router.SendsAs(conversation));
        await DirectPeer.QuietAsync();

        Assert.Empty(a.WebPublished);
        Assert.Empty(a.MeshPublished);
    }

    [Fact]
    public async Task Direct_CannotBeChosen_ForSomeoneNeverSeenOnTheWebApp()
    {
        var a = await PeerAsync("Ann");
        var radio = MeshPacketCodecTests.NewIdentity();
        a.Nodes.RecordContact(radio.NodeNum, radio.PublicKey, "Radio", "RAD", _relay.Next());

        Assert.False(await a.Router.ChooseDirectAsync(ConversationKey.ForDirect(radio.NodeNum)));

        Assert.Equal(DeliveryMode.Broadcast, a.Delivery.ModeOf(radio.NodeNum));
        Assert.Empty(a.WebPublished);
    }

    [Fact]
    public async Task ASecondDevice_HasItsOwnSwitch()
    {
        var (a, b) = await PairAsync();
        var a2 = await PeerAsync("Ann2", Convert.ToBase64String(a.Me.PrivateKey));
        a2.Know(b); a2.OpenThread(b);

        await a.Router.ChooseBroadcastAsync(ConversationKey.ForDirect(b.Me.NodeNum));
        await a.Router.SendDirectTextAsync(b.Me.NodeNum, "on the air");
        await DirectPeer.UntilAsync(() => a2.Thread(b).Count == 1); // a copy of what the first device sent

        Assert.Equal(DeliveryMode.Direct, a2.Delivery.ModeOf(b.Me.NodeNum));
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
