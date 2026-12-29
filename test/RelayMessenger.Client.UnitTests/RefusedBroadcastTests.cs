using Meshtastic.Protobufs;
using RelayMessenger.Client.Services;
using RelayMessenger.Client.Services.Approvals;
using RelayMessenger.Client.Services.Direct;
using RelayMessenger.Client.Services.Mesh;
using RelayMessenger.Shared.Services;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

/// <summary>
/// A Broadcast the relay refuses (docs/conversation-modes-plan.md §4.5): a text goes Direct instead, once and under the same id, its message
/// says what was meant and why it failed, and the user may send it on Broadcast after all. Nothing ever goes the other way by itself.
/// </summary>
public class RefusedBroadcastTests
{
    private const string Name = "LongFast";
    private static readonly MeshChannel Mesh = MeshChannel.FromBase64(Name, "AQ==");

    private readonly FakeRelay _relay = new();

    private static ConversationKey With(MeshIdentity peer) => ConversationKey.ForDirect(peer.NodeNum);
    private static Task SettledAsync(DirectPeer peer) => EverythingTheAppSends.SettledAsync(peer);

    private static SendStatus StatusOf(DirectPeer a, ChatMessage m) => SendStatusText.Of(m, a.Router.IsQueued(m), a.Router.IsFailed(m), a.Router.IsUnconfirmed(m));

    /// <summary>Two apps on a relay that asks; LongFast is approved, and both send on Broadcast there.</summary>
    private async Task<(DirectPeer A, DirectPeer B)> PairAsync()
    {
        var a = await DirectPeer.StartAsync(_relay, "Ann", needsApproval: true);
        var b = await DirectPeer.StartAsync(_relay, "Bob", needsApproval: true);
        foreach (var peer in new[] { a, b }) peer.Approvals.Set(Name, ApprovalState.Approved, 0);
        return (a, b);
    }

    private static List<(uint Id, IReadOnlyDictionary<string, string> Headers)> TextsOnAir(DirectPeer a, byte[]? peerKey = null)
    {
        lock (a.MeshSent)
            return a.MeshSent.Select(p => (Packet: MeshPacketCodec.TryDecode(p.Payload, [Mesh], a.Me, _ => peerKey)!, p.Headers))
                .Where(p => p.Packet.Data?.Portnum == PortNum.TextMessageApp).Select(p => (p.Packet.Packet.Id, p.Headers)).ToList();
    }

    // ---- In a channel ----

    [Theory]
    [InlineData(BroadcastRefusal.NotApproved, "Broadcast is no longer approved for this channel.")]
    [InlineData(BroadcastRefusal.Unchecked, "The server could not check the approval.")]
    public async Task ARefusedText_GoesDirectOnce_UnderItsId_AndItsMessageSaysWhy_AlsoAfterAReload(BroadcastRefusal reason, string why)
    {
        var (a, b) = await PairAsync();
        a.Refuses = reason;

        await a.Router.SendTextAsync("bring the long rope", Name, replyId: 42);
        var id = a.Channel().Single().PacketId;
        await DirectPeer.UntilAsync(() => b.Channel().Count == 1);
        await SettledAsync(a);

        var sent = a.Channel().Single();
        Assert.Equal((id, DeliveryMode.Direct, reason, SendStatus.FellBack), (sent.PacketId, sent.Mode, sent.Refused, StatusOf(a, sent)));
        Assert.Equal([why], SendStatusText.Lines(SendStatus.FellBack, sent));
        var received = b.Channel().Single();
        Assert.Equal((id, "bring the long rope", DeliveryMode.Direct, 42u), (received.PacketId, received.Text, received.Mode, received.ReplyId));
        Assert.Single(a.WebPublished);
        Assert.Empty(a.MeshPublished);

        await a.ReloadAsync();
        Assert.Equal(SendStatus.FellBack, StatusOf(a, a.Channel().Single()));
        Assert.Equal(reason, a.Channel().Single().Refused);
    }

    [Fact]
    public async Task ARefusedReaction_GoesDirectToo()
    {
        var (a, b) = await PairAsync();
        await b.Router.SendTextAsync("summit at noon", Name);
        await DirectPeer.UntilAsync(() => a.Channel().Count == 1);
        a.Refuses = BroadcastRefusal.Unchecked;
        Assert.True(await a.Router.SendReactionAsync(a.Channel().Single(), "👍"));
        await DirectPeer.UntilAsync(() => b.Channel().Any(m => m.IsReaction));
        Assert.Empty(a.MeshPublished);
        Assert.Equal([WebTopic.React], a.WebPublished.Where(p => WebTopic.TryParse(p.Topic, out var t) && !t.IsMessage).Select(p => { WebTopic.TryParse(p.Topic, out var t); return t.Kind; }));
    }

    /// <summary>By the user's tap: the radios get it, members do not see it twice, and it alerts nobody again.</summary>
    [Fact]
    public async Task Resend_SendsItOnBroadcastAfterAll_UnderItsId_WithoutAnAlert_AndShowsOnce()
    {
        var (a, b) = await PairAsync();
        a.Refuses = BroadcastRefusal.Unchecked;
        await a.Router.SendTextAsync("hello", Name);
        await SettledAsync(a);
        var fellBack = a.Channel().Single();

        a.Refuses = BroadcastRefusal.None; // Relay Services answers again
        await a.Router.SendTextAsync("the next one", Name); // nothing earlier goes again by itself
        await SettledAsync(a);
        Assert.DoesNotContain(TextsOnAir(a), t => t.Id == fellBack.PacketId);

        Assert.Equal(SendOffer.Resend, SendStatusText.Offer(StatusOf(a, fellBack), a.Router.SendsOnBroadcast(ConversationKey.ForChannel(Name)), a.Router.BroadcastApproval(ConversationKey.ForChannel(Name))));
        Assert.True(await a.Router.ResendAsync(fellBack));
        await SettledAsync(a); await SettledAsync(b);

        var (_, headers) = Assert.Single(TextsOnAir(a), t => t.Id == fellBack.PacketId);
        Assert.DoesNotContain(AppHeaders.Kind, headers.Keys);
        Assert.Single(a.WebPublished);
        Assert.Single(b.Channel(), m => m.Text == "hello");
        var now = a.Channel().Single(m => m.Text == "hello");
        Assert.Equal((fellBack.PacketId, fellBack.TimestampUtc, DeliveryMode.Broadcast, BroadcastRefusal.None, SendStatus.Delivered), (now.PacketId, now.TimestampUtc, now.Mode, now.Refused, StatusOf(a, now)));
        Assert.False(await a.Router.ResendAsync(now)); // done
    }

    [Fact]
    public async Task AResendThatIsRefusedAgain_SaysSoAgain_AndIsNotSentDirectASecondTime()
    {
        var (a, b) = await PairAsync();
        a.Refuses = BroadcastRefusal.Unchecked;
        await a.Router.SendTextAsync("hello", Name);
        await SettledAsync(a);
        a.Refuses = BroadcastRefusal.NotApproved;

        Assert.True(await a.Router.ResendAsync(a.Channel().Single()));
        await SettledAsync(a); await SettledAsync(b);

        var now = a.Channel().Single();
        Assert.Equal((DeliveryMode.Direct, BroadcastRefusal.NotApproved, SendStatus.FellBack), (now.Mode, now.Refused, StatusOf(a, now)));
        Assert.Single(a.WebPublished);
        Assert.Single(b.Channel());
        await a.ReloadAsync();
        Assert.Equal(SendStatus.FellBack, StatusOf(a, a.Channel().Single()));
    }

    /// <summary>A Resend nobody confirmed goes again as any text does, still without an alert; and Direct, once the user sends that way, it is there already.</summary>
    [Fact]
    public async Task AResendThatIsNotConfirmed_StaysOneMessage_WhateverTheUserDoesNext()
    {
        var (a, b) = await PairAsync();
        a.Refuses = BroadcastRefusal.Unchecked;
        await a.Router.SendTextAsync("hello", Name);
        await SettledAsync(a);
        a.Refuses = BroadcastRefusal.None;
        a.Queue.ConnectedRetryDelay = TimeSpan.FromMilliseconds(1);
        var tries = new List<IReadOnlyDictionary<string, string>>();
        a.Mqtt.Setup(m => m.PublishAsync(Moq.It.IsAny<string>(), Moq.It.IsAny<byte[]>(), Moq.It.IsAny<IReadOnlyDictionary<string, string>>(), Moq.It.IsAny<CancellationToken>()))
            .Returns((string _, byte[] _, IReadOnlyDictionary<string, string> headers, CancellationToken _) => { lock (tries) tries.Add(headers); return Task.FromException(new PublishUnconfirmedException("silence")); });

        Assert.True(await a.Router.ResendAsync(a.Channel().Single()));
        await DirectPeer.UntilAsync(() => a.Router.IsFailed(a.Channel().Single()));
        Assert.True(await a.Router.ResendAsync(a.Channel().Single()));
        await DirectPeer.UntilAsync(() => tries.Count == 2 && a.Router.IsFailed(a.Channel().Single()));
        Assert.All(tries, h => Assert.DoesNotContain(AppHeaders.Kind, h.Keys));

        await a.Router.ChooseDirectAsync(ConversationKey.ForChannel(Name));
        Assert.True(await a.Router.ResendAsync(a.Channel().Single()));
        await SettledAsync(a); await SettledAsync(b);
        Assert.Equal((DeliveryMode.Direct, SendStatus.Delivered), (a.Channel().Single().Mode, StatusOf(a, a.Channel().Single())));
        Assert.Single(a.WebPublished);
        Assert.Single(b.Channel());
    }

    /// <summary>The Direct copy that comes back from history is no word about Broadcast: what waits for the radios still goes.</summary>
    [Fact]
    public async Task TheDirectCopyFromHistory_DoesNotEndAResend()
    {
        var (a, _) = await PairAsync();
        a.Refuses = BroadcastRefusal.Unchecked;
        await a.Router.SendTextAsync("hello", Name);
        await SettledAsync(a);
        a.Refuses = BroadcastRefusal.None;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        a.Mqtt.Setup(m => m.PublishAsync(Moq.It.IsAny<string>(), Moq.It.IsAny<byte[]>(), Moq.It.IsAny<IReadOnlyDictionary<string, string>>(), Moq.It.IsAny<CancellationToken>()))
            .Returns(async (string topic, byte[] payload, IReadOnlyDictionary<string, string> headers, CancellationToken _) => { await release.Task; await a.PublishMesh(topic, payload, headers); });
        await a.Router.SendTextAsync("ahead of it", Name);
        await a.Router.ResendAsync(a.Channel().Single(m => m.Text == "hello"));

        var (copy, payload) = a.WebPublished[0];
        await a.Router.HandleReplayedAsync(copy, payload, DateTime.UtcNow.AddMinutes(-1));
        Assert.True(a.Router.IsQueued(a.Channel().Single(m => m.Text == "hello")));
        release.SetResult();
        await SettledAsync(a);
        Assert.Contains(TextsOnAir(a), t => t.Id == a.Channel().Single(m => m.Text == "hello").PacketId);
    }

    /// <summary>The app was offline while an admin took the approval back: its own lock holds the text back, and it goes Direct as after the relay's no.</summary>
    [Fact]
    public async Task ATextThatWaitedWhileTheApprovalWent_GoesDirect()
    {
        var (a, b) = await PairAsync();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        a.Mqtt.Setup(m => m.PublishAsync(Moq.It.IsAny<string>(), Moq.It.IsAny<byte[]>(), Moq.It.IsAny<IReadOnlyDictionary<string, string>>(), Moq.It.IsAny<CancellationToken>()))
            .Returns(async (string topic, byte[] payload, IReadOnlyDictionary<string, string> headers, CancellationToken _) => { await release.Task; await a.PublishMesh(topic, payload, headers); });
        await a.Router.SendTextAsync("hello", Name);
        a.Approvals.Set(Name, ApprovalState.Denied); // the number goes with it
        release.SetResult();
        await DirectPeer.UntilAsync(() => b.Channel().Count == 1);

        Assert.Equal((DeliveryMode.Direct, BroadcastRefusal.NotApproved), (a.Channel().Single().Mode, a.Channel().Single().Refused));
        Assert.Empty(a.MeshPublished);
        Assert.Single(a.HeldBack);
    }

    // ---- What does not fall back ----

    /// <summary>The relay may have it: it says that it is unconfirmed, and nothing goes again or another way by itself.</summary>
    [Fact]
    public async Task ATextTheRelayNeverConfirmed_IsUnconfirmed_AndNeverGoesDirectByItself()
    {
        var (a, _) = await PairAsync();
        a.Queue.ConnectedRetryDelay = TimeSpan.FromMilliseconds(1);
        var tries = 0;
        a.Mqtt.Setup(m => m.PublishAsync(Moq.It.IsAny<string>(), Moq.It.IsAny<byte[]>(), Moq.It.IsAny<IReadOnlyDictionary<string, string>>(), Moq.It.IsAny<CancellationToken>()))
            .Returns(() => { Interlocked.Increment(ref tries); return Task.FromException(new PublishUnconfirmedException("silence")); });
        await a.Router.SendTextAsync("hello", Name);
        await DirectPeer.UntilAsync(() => a.Router.IsFailed(a.Channel().Single()));
        var text = a.Channel().Single();
        Assert.Equal((1, DeliveryMode.Broadcast, BroadcastRefusal.None, SendStatus.Unconfirmed), (tries, text.Mode, text.Refused, StatusOf(a, text)));
        Assert.Empty(a.WebPublished);
        await a.ReloadAsync();
        Assert.Equal(SendStatus.Unconfirmed, StatusOf(a, a.Channel().Single())); // the app started again: still nobody knows
        Assert.Equal(1, tries);
    }

    /// <summary>One of today's refusals (too large, a bad topic) carries no reason: given up, as before.</summary>
    [Fact]
    public async Task ATextRefusedForAnotherReason_DoesNotGoDirect()
    {
        var (a, _) = await PairAsync();
        a.Mqtt.Setup(m => m.PublishAsync(Moq.It.IsAny<string>(), Moq.It.IsAny<byte[]>(), Moq.It.IsAny<IReadOnlyDictionary<string, string>>(), Moq.It.IsAny<CancellationToken>()))
            .Returns(() => Task.FromException(new ArgumentException("The relay refused the packet: NotAuthorized.")));
        await a.Router.SendTextAsync("hello", Name);
        await DirectPeer.UntilAsync(() => a.Router.IsFailed(a.Channel().Single()));
        await SettledAsync(a);
        Assert.Equal((DeliveryMode.Broadcast, SendStatus.Failed), (a.Channel().Single().Mode, StatusOf(a, a.Channel().Single())));
        Assert.Empty(a.WebPublished);
    }

    // ---- To a person ----

    [Fact]
    public async Task ARefusedMessage_ToSomebodyOnTheWebApp_GoesDirect_AndTheConversationStaysOnBroadcast()
    {
        var (a, b) = await PairAsync();
        a.Know(b); b.Know(a); a.OpenThread(b); b.OpenThread(a);
        a.Approvals.Set(With(b.Me), ApprovalState.Approved);
        await a.Router.ChooseBroadcastAsync(With(b.Me));
        a.Refuses = BroadcastRefusal.Unchecked;

        await a.Router.SendLocationAsync(b.Me.NodeNum, new RelayMessenger.Client.Interops.GeoPosition(47, 8, null), precise: true); // two packets, one message
        await DirectPeer.UntilAsync(() => b.Thread(a).Count == 1);
        await DirectPeer.UntilAsync(() => a.Thread(b).Single().Receipt == Receipt.Delivered);

        var sent = a.Thread(b).Single();
        Assert.Equal((DeliveryMode.Direct, BroadcastRefusal.Unchecked, SendStatus.Confirmed), (sent.Mode, sent.Refused, StatusOf(a, sent)));
        Assert.Equal(sent.PacketId, b.Thread(a).Single().PacketId);
        Assert.NotNull(WebMessage.ReadText(Assert.Single(a.Sent(WebTopic.Text)).Content)!.Position); // the place is in it
        Assert.Empty(a.MeshPublished);
        Assert.Equal(DeliveryMode.Broadcast, a.Router.SendsAs(With(b.Me)));
    }

    [Fact]
    public async Task ARefusedMessage_ToARadio_IsNotSent_AndGoesUnderTheSameIdOnceItMay()
    {
        var a = await DirectPeer.StartAsync(_relay, "Ann", needsApproval: true);
        a.Approvals.Set(Name, ApprovalState.Approved, 0);
        var radio = MeshPacketCodecTests.NewIdentity();
        a.Nodes.UpdateUser(new MeshUser(radio.NodeNum, "Base camp", "BASE", radio.PublicKey, "X", DateTime.UtcNow), channel: Name);
        a.Approvals.Set(With(radio), ApprovalState.Approved);
        a.Refuses = BroadcastRefusal.Unchecked;

        await a.Router.SendDirectTextAsync(radio.NodeNum, "hello");
        await SettledAsync(a);
        var text = a.Thread(radio).Single();
        Assert.Equal((DeliveryMode.Broadcast, BroadcastRefusal.Unchecked, SendStatus.NotSent), (text.Mode, text.Refused, StatusOf(a, text)));
        Assert.Empty(a.WebPublished);
        Assert.Equal(SendOffer.TryAgain, SendStatusText.Offer(SendStatus.NotSent, a.Router.SendsOnBroadcast(With(radio)), a.Router.BroadcastApproval(With(radio))));
        await a.ReloadAsync();
        a.Approvals.Set(Name, ApprovalState.Approved, 0);
        Assert.Equal(SendStatus.NotSent, StatusOf(a, a.Thread(radio).Single()));

        a.Approvals.Set(With(radio), ApprovalState.Denied);
        await Assert.ThrowsAsync<InvalidOperationException>(() => a.Router.ResendAsync(a.Thread(radio).Single()));
        Assert.Equal(SendOffer.AskAdmin, SendStatusText.Offer(SendStatus.NotSent, a.Router.SendsOnBroadcast(With(radio)), a.Router.BroadcastApproval(With(radio))));

        a.Approvals.Set(With(radio), ApprovalState.Approved);
        a.Refuses = BroadcastRefusal.None;
        Assert.True(await a.Router.ResendAsync(a.Thread(radio).Single()));
        await SettledAsync(a);
        var (id, headers) = Assert.Single(TextsOnAir(a, radio.PublicKey));
        Assert.Equal(text.PacketId, id);
        Assert.Contains(AppHeaders.Kind, headers.Keys); // nobody was alerted before
        Assert.Equal((BroadcastRefusal.None, SendStatus.Delivered), (a.Thread(radio).Single().Refused, StatusOf(a, a.Thread(radio).Single())));
    }

    /// <summary>Nothing says a word about what the app sent by itself.</summary>
    [Fact]
    public async Task ARefusedAcknowledgment_IsSilent()
    {
        var a = await DirectPeer.StartAsync(_relay, "Ann", needsApproval: true);
        var radio = MeshPacketCodecTests.NewIdentity();
        a.Nodes.UpdateUser(new MeshUser(radio.NodeNum, "Base camp", "BASE", radio.PublicKey, "X", DateTime.UtcNow), channel: Name);
        a.Approvals.Set(With(radio), ApprovalState.Approved);
        a.Refuses = BroadcastRefusal.NotApproved;
        EverythingTheAppSends.Raise(a, MeshPacketCodec.BuildPkiPacket("US", radio, a.Me.NodeNum, a.Me.PublicKey, MeshPacketCodec.TextData("ping"), wantAck: true));
        await SettledAsync(a);
        Assert.Single(a.Thread(radio));
        Assert.Empty(a.MeshPublished);
        Assert.Empty(a.WebPublished);
    }
}
