using Google.Protobuf;
using Meshtastic.Protobufs;
using RelayMessenger.Client.Interops;
using RelayMessenger.Client.Services.Direct;
using RelayMessenger.Client.Services.Mesh;
using RelayMessenger.Shared;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Client.Services;

// What the user sends into a conversation: texts, reactions, location shares, and sending one again.
public sealed partial class MessageRouterService
{
    /// <summary>
    /// Shows the text in its channel and queues it (see <see cref="OutboundQueue"/>): this returns once it is queued,
    /// not when it is sent. <see cref="IsQueued"/> tells whether it is still waiting. <paramref name="replyId"/>: the id of the
    /// channel's message it answers (Meshtastic's <c>reply_id</c>), 0 for none.
    /// </summary>
    public async Task SendTextAsync(string text, string? channelName = null, uint replyId = 0, CancellationToken ct = default)
    {
        ValidateText(text);
        var me = await _identity.GetAsync(ct).ConfigureAwait(false);
        var channel = ResolveChannel(channelName);
        await EnsureParticipatingAsync(ct).ConfigureAwait(false);
        await AnnounceNamesOnAsync(channel, me).ConfigureAwait(false);

        var publish = MeshPacketCodec.BuildChannelPacket(_mqtt.Region, me, channel, MeshPacketCodec.TextData(text, replyId), signText: SigningKeyOf(channel));
        // Shown first, then queued: the bubble is marked pending until the packet is handed to the relay.
        var stamp = RelayNowUtc;
        AddMessage(new ChatMessage(publish.Packet.Id, me.NodeNum, MeshPacketCodec.BroadcastAddress, me.LongName, text,
            channel.Name, false, true, stamp, RelayMsOf(stamp), ReplyId: replyId), pending: true);
        _outbound.Enqueue(publish, OutboundKind.Text);
    }

    /// <summary>
    /// Sends a DM in the DM's mode (<see cref="DeliveryModeService.ModeOf"/>): Direct on <c>web/</c> (no NodeInfo first, nothing
    /// reaches the mesh, up to <see cref="WebMessage.MaxTextBytes"/>), else Broadcast as a PKI packet (<see cref="MaxTextBytes"/>).
    /// Throws <see cref="ArgumentException"/> for a text over the mode's limit (<see cref="TextLimit"/>). <paramref name="replyId"/>:
    /// the id of the DM's message it answers, 0 for none (in either mode, as Meshtastic's <c>reply_id</c>).
    /// </summary>
    public async Task SendDirectTextAsync(uint to, string text, uint replyId = 0, CancellationToken ct = default)
    {
        await _delivery.EnsureLoadedAsync().ConfigureAwait(false);
        // The user writing to a request makes it a DM.
        if (_delivery.IsWaiting(to)) await ApproveRequestAsync(to).ConfigureAwait(false);
        var mode = _delivery.ModeOf(to);
        ValidateText(text, mode);
        var me = await _identity.GetAsync(ct).ConfigureAwait(false);
        var key = PeerKey(to);

        if (mode == DeliveryMode.Direct)
        {
            var id = MeshCrypto.NewPacketId();
            var web = BuildWebText(me, to, key, text, id, replyId);
            var at = RelayNowUtc;
            AddMessage(new ChatMessage(id, me.NodeNum, to, me.LongName, text, null, true, true, at, RelayMsOf(at), DeliveryMode.Direct, ReplyId: replyId), pending: true, sealedPacket: web.Payload);
            _outbound.EnqueueWeb(web, OutboundKind.WebText);
            return;
        }

        await EnsureParticipatingAsync(ct).ConfigureAwait(false);
        var publish = MeshPacketCodec.BuildPkiPacket(_mqtt.Region, me, to, key, MeshPacketCodec.TextData(text, replyId), wantAck: true, text: true);
        var stamp = RelayNowUtc;
        AddMessage(new ChatMessage(publish.Packet.Id, me.NodeNum, to, me.LongName, text, null, true, true, stamp, RelayMsOf(stamp), ReplyId: replyId), pending: true, sealedPacket: publish.Payload);
        _outbound.Enqueue(publish, OutboundKind.Text);
    }

    /// <summary>
    /// Shares our location with <paramref name="peer"/> in the DM's mode (docs/location-share-plan.md), as <see cref="SendDirectTextAsync"/>
    /// decides it (writing to a request approves it). <paramref name="precise"/>: the exact fix (32 bits), else rounded to the
    /// approximate precision (<see cref="LocationShare.ApproximateBits"/>). Broadcast: a PKI position (no ack, no response, as
    /// <see cref="OutboundKind.PositionShare"/>), then a PKI text that asks for an acknowledgment. Direct: one sealed text with the
    /// position inside. Our text shows at once, pending. The position is kept for this visit, so a resend can carry it, and
    /// recorded on our own node (a DM position), so the share's tap shows us what the other person got. Nothing on a channel, and nothing of location sharing, our own pin or the
    /// channel broadcast is touched. Throws <see cref="InvalidOperationException"/> when no key is known for the peer.
    /// </summary>
    public async Task SendLocationAsync(uint peer, GeoPosition fix, bool precise, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(fix);
        ValidatePoint(fix.Latitude, fix.Longitude);
        await _delivery.EnsureLoadedAsync().ConfigureAwait(false);
        if (_delivery.IsWaiting(peer)) await ApproveRequestAsync(peer).ConfigureAwait(false);
        var mode = _delivery.ModeOf(peer);
        var me = await _identity.GetAsync(ct).ConfigureAwait(false);
        var text = LocationShare.Text(me.NodeNum);
        ValidateText(text, mode);
        var key = PeerKey(peer);
        var bits = precise ? PositionPrecision.Precise : LocationShare.ApproximateBits(_channels.BroadcastChannel);

        // Rounded as PositionData rounds, so both modes give the same point. Kept for this visit: a resend that goes Direct carries it.
        var sentAt = DateTimeOffset.UtcNow;
        var pos = Position.Parser.ParseFrom(MeshPacketCodec.PositionData(fix.Latitude, fix.Longitude, null, null, bits).Payload);
        var shared = new WebPosition(pos.LatitudeI, pos.LongitudeI, bits, sentAt.ToUnixTimeSeconds());
        // Our own node's page shows what we shared, as theirs shows it for us: our own packets are never read back, so it is
        // recorded here. It is a DM position of our own node; the map draws our pin from the browser's fix only.
        _nodes.UpdateDmPosition(PositionNode(me.NodeNum, pos.LatitudeI, pos.LongitudeI, 0, bits, shared.Time, sentAt.UtcDateTime) with { Name = me.LongName, GatewayId = me.UserId });

        if (mode == DeliveryMode.Direct)
        {
            var id = MeshCrypto.NewPacketId();
            var web = BuildWebText(me, peer, key, text, id, 0, shared);
            lock (_gate) { _sharedPositions[(me.NodeNum, id)] = shared; }
            var at = RelayNowUtc;
            AddMessage(new ChatMessage(id, me.NodeNum, peer, me.LongName, text, null, true, true, at, RelayMsOf(at), DeliveryMode.Direct), pending: true, sealedPacket: web.Payload);
            _outbound.EnqueueWeb(web, OutboundKind.WebText);
            return;
        }

        await EnsureParticipatingAsync(ct).ConfigureAwait(false);
        var position = MeshPacketCodec.BuildPkiPacket(_mqtt.Region, me, peer, key,
            MeshPacketCodec.PositionData(fix.Latitude, fix.Longitude, null, sentAt, bits), wantAck: false);
        _outbound.Enqueue(position, OutboundKind.PositionShare, slot: peer);
        var publish = MeshPacketCodec.BuildPkiPacket(_mqtt.Region, me, peer, key, MeshPacketCodec.TextData(text), wantAck: true, text: true);
        lock (_gate) { _sharedPositions[(me.NodeNum, publish.Packet.Id)] = shared; }
        var stamp = RelayNowUtc;
        AddMessage(new ChatMessage(publish.Packet.Id, me.NodeNum, peer, me.LongName, text, null, true, true, stamp, RelayMsOf(stamp)), pending: true, sealedPacket: publish.Payload);
        _outbound.Enqueue(publish, OutboundKind.Text);
    }

    /// <summary>
    /// Reacts to <paramref name="target"/> with <paramref name="emoji"/>, as the Meshtastic apps do (docs/reactions-plan.md): a text
    /// with the emoji flag and the target's id, on its channel, or to the DM peer in the DM's mode (Direct: a sealed <c>react</c> on
    /// <c>web/</c>; Broadcast: a PKI packet that asks for an acknowledgment). It shows at once and is queued as a text is
    /// (<see cref="IsQueued"/>, <see cref="IsFailed"/>, and after a reload "not sent" when it never went out). The same emoji again
    /// (<see cref="MessageReactions.KeyOf"/>) sends our reaction again when it was given up; otherwise false, sending nothing, as
    /// while the same one is being sent or the DM is a request that waits. Throws <see cref="ArgumentException"/> for what is not
    /// one emoji, or a target that is a reaction; <see cref="InvalidOperationException"/> when no key is known for the peer,
    /// <see cref="ArgumentException"/> when the channel was removed.
    /// </summary>
    public async Task<bool> SendReactionAsync(ChatMessage target, string emoji, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (target.IsReaction) throw new ArgumentException("A reaction cannot be reacted to.", nameof(target));
        if (!MessageReactions.IsEmoji(emoji)) throw new ArgumentException("A reaction is one emoji.", nameof(emoji));
        var me = await _identity.GetAsync(ct).ConfigureAwait(false);
        // Looked up and reserved at once: a second tap while this one still waits (storage, our names first) sends nothing.
        var reserved = (MessageTombstones.ConversationId(target), target.PacketId, MessageReactions.KeyOf(emoji));
        ChatMessage? ours;
        lock (_gate)
        {
            ours = _messages.In(reserved.Item1).FirstOrDefault(m => m.IsReaction && m.From == me.NodeNum && m.ReplyId == target.PacketId && MessageReactions.KeyOf(m.Text) == reserved.Item3);
            if (ours is not null && !IsFailed(ours)) return false;
            if (!_reacting.Add(reserved)) return false;
        }
        try
        {
            return ours is not null ? await ResendAsync(ours, ct).ConfigureAwait(false) : await ReactAsync(me, target, emoji, ct).ConfigureAwait(false);
        }
        finally
        {
            lock (_gate) { _reacting.Remove(reserved); }
        }
    }

    private async Task<bool> ReactAsync(MeshIdentity me, ChatMessage target, string emoji, CancellationToken ct)
    {
        if (!target.IsDirect)
        {
            var channel = ResolveChannel(target.Channel);
            await EnsureParticipatingAsync(ct).ConfigureAwait(false);
            await AnnounceNamesOnAsync(channel, me).ConfigureAwait(false);
            var publish = MeshPacketCodec.BuildChannelPacket(_mqtt.Region, me, channel, MeshPacketCodec.TextData(emoji, target.PacketId, emoji: true));
            var stamp = RelayNowUtc;
            AddMessage(new ChatMessage(publish.Packet.Id, me.NodeNum, MeshPacketCodec.BroadcastAddress, me.LongName, emoji, channel.Name, false, true, stamp, RelayMsOf(stamp),
                ReplyId: target.PacketId, IsReaction: true), pending: true);
            _outbound.Enqueue(publish, OutboundKind.Text);
            return true;
        }

        var peer = target.IsOutgoing ? target.To : target.From;
        await _delivery.EnsureLoadedAsync().ConfigureAwait(false);
        if (_delivery.IsWaiting(peer)) return false; // a request is answered first
        var key = PeerKey(peer);
        if (_delivery.ModeOf(peer) == DeliveryMode.Direct)
        {
            var web = BuildWebReaction(me, key, target.PacketId, emoji, MeshCrypto.NewPacketId());
            var at = RelayNowUtc;
            AddMessage(new ChatMessage(web.Id, me.NodeNum, peer, me.LongName, emoji, null, true, true, at, RelayMsOf(at), DeliveryMode.Direct,
                ReplyId: target.PacketId, IsReaction: true), pending: true, sealedPacket: web.Payload);
            _outbound.EnqueueWeb(web, OutboundKind.WebText);
            return true;
        }

        await EnsureParticipatingAsync(ct).ConfigureAwait(false);
        var pki = MeshPacketCodec.BuildPkiPacket(_mqtt.Region, me, peer, key, MeshPacketCodec.TextData(emoji, target.PacketId, emoji: true), wantAck: true);
        var sent = RelayNowUtc;
        AddMessage(new ChatMessage(pki.Packet.Id, me.NodeNum, peer, me.LongName, emoji, null, true, true, sent, RelayMsOf(sent),
            ReplyId: target.PacketId, IsReaction: true), pending: true, sealedPacket: pki.Payload);
        _outbound.Enqueue(pki, OutboundKind.Text);
        return true;
    }

    /// <summary>
    /// Sends a text or a reaction of ours again that was given up (<see cref="IsFailed"/>) or that the other device could not take
    /// (<see cref="ChatMessage.NotReceived"/>), as the Meshtastic app's Resend does: the same bubble (same place, same time), back
    /// in the queue. While the DM is still in the message's mode and the relay may have it all the same (it was not confirmed, or
    /// the page closed first) it is the same bytes again, so the relay can drop a repeat and nobody sees it twice. Otherwise it
    /// is a new message in the DM's current mode: a new id, and the old id is tombstoned and its copy removed, so history cannot
    /// bring the dropped one back. A packet the relay refused gets a new id as well. A location share that goes Direct carries its
    /// position again (<see cref="SharedPositionOf"/>); as Broadcast it is the text alone.
    /// False when there is nothing to resend (not given up, no longer held). Throws
    /// <see cref="InvalidOperationException"/> when it can no longer be built: no key known for the DM peer, or its
    /// channel was removed (<see cref="ArgumentException"/>), or the text is too long for the DM's mode.
    /// </summary>
    public async Task<bool> ResendAsync(ChatMessage message, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        var failed = IsFailed(message);
        if (!failed && !message.NotReceived) return false;
        await _delivery.EnsureLoadedAsync().ConfigureAwait(false);
        var me = await _identity.GetAsync(ct).ConfigureAwait(false);
        var mode = message.IsDirect ? _delivery.ModeOf(message.To) : DeliveryMode.Broadcast;
        if (!message.IsDirect) await AnnounceNamesOnAsync(ResolveChannel(message.Channel), me).ConfigureAwait(false); // throws when it was removed
        var refused = failed && _outbound.IsFailed(message.PacketId) && _outbound.Unconfirmed(message.PacketId) is null && _outbound.UnconfirmedWeb(message.PacketId) is null;
        if (failed && !refused && mode == message.Mode && me.NodeNum == message.From) return Again(message, me);

        ValidateText(message.Text, mode);
        MeshPublish? publish = null;
        WebPublish? web = null;
        uint newId;
        if (message.IsDirect && mode == DeliveryMode.Direct)
        {
            newId = MeshCrypto.NewPacketId();
            web = BuildWebFor(me, message, PeerKey(message.To), newId);
        }
        else
        {
            var data = DataFor(message);
            publish = message.IsDirect
                ? MeshPacketCodec.BuildPkiPacket(_mqtt.Region, me, message.To, PeerKey(message.To), data, wantAck: true, text: !message.IsReaction)
                : BuildChannelFor(me, ResolveChannel(message.Channel), data, message.IsReaction);
            newId = publish.Packet.Id;
        }
        ChatMessage now;
        lock (_gate)
        {
            if (_messages.Find(MessageTombstones.ConversationId(message), message.From, message.PacketId) is not { } held) return false;
            now = held with { PacketId = newId, Mode = mode, Receipt = Receipt.None };
            _messages.Replace(held, now);
            // A share's position follows it to the new id: it may be given up, and sent again, once more.
            if (_sharedPositions.TryGetValue((message.From, message.PacketId), out var shared)) _sharedPositions[(message.From, newId)] = shared;
            ForgetLocked(held);
            PendLocked(now);
        }
        if (message.IsDirect) _archive?.Tombstones.AddMessages([(message.From, message.PacketId)]);
        _archive?.Remove([message]);
        _archive?.Save(now, true, sealedPacket: web?.Payload ?? (now.IsDirect ? publish!.Payload : null));
        _outbound.ForgetFailed(message.PacketId);
        if (web is not null) _outbound.EnqueueWeb(web, OutboundKind.WebText);
        else _outbound.Enqueue(publish!, OutboundKind.Text); // raises OnSendQueueChanged: the bubble shows queued again
        return true;
    }

    /// <summary>
    /// Queues the same packet again. A channel packet is built anew, byte for byte the same. Sealing a direct message is random, so
    /// its own bytes are used, unless they are gone or the recipient has a new key and could not read them.
    /// </summary>
    private bool Again(ChatMessage message, MeshIdentity me)
    {
        MeshPublish? publish = null;
        WebPublish? web = null;
        byte[]? resealed = null;
        if (message.IsDirect)
        {
            var key = PeerKey(message.To);
            byte[]? sent;
            lock (_gate) { _unsentSealed.TryGetValue((message.From, message.PacketId), out sent); }
            if (message.Mode == DeliveryMode.Direct)
            {
                var topic = WebTopic.Build(message.IsReaction ? WebTopic.React : WebTopic.Text, key, me.PublicKey);
                sent = _outbound.UnconfirmedWeb(message.PacketId)?.Payload ?? sent;
                if (sent is not null && WebMessage.Open(me.PrivateKey, topic, sent) is not null) web = new WebPublish(topic.Topic, sent, message.PacketId);
                else resealed = (web = BuildWebFor(me, message, key, message.PacketId)).Payload;
            }
            else
            {
                var data = DataFor(message);
                sent = _outbound.Unconfirmed(message.PacketId)?.Payload ?? sent;
                if (sent is not null && MeshPacketCodec.TryDecode(sent, [], me, _ => key) is { Data: not null } readable)
                    publish = new MeshPublish(MeshPacketCodec.EnvelopeTopic(_mqtt.Region, MeshPacketCodec.PkiChannelId, me.NodeNum), sent, readable.Packet,
                        MeshPacketCodec.PkiHeaders(key, text: !message.IsReaction)); // the same headers: the packet id, the sender and the recipient did not change
                else
                    resealed = (publish = MeshPacketCodec.BuildPkiPacket(_mqtt.Region, me, message.To, key, data, message.PacketId, wantAck: true, text: !message.IsReaction)).Payload;
            }
        }
        else publish = BuildChannelFor(me, ResolveChannel(message.Channel), DataFor(message), message.IsReaction, message.PacketId);
        ChatMessage? held;
        lock (_gate)
        {
            held = _messages.Find(MessageTombstones.ConversationId(message), message.From, message.PacketId);
            if (held is null) return false;
            _unsent.Remove((message.From, message.PacketId));
            _unsentSealed.Remove((message.From, message.PacketId));
            PendLocked(held);
        }
        if (resealed is not null) _archive?.Save(held, true, sealedPacket: resealed);
        _outbound.ForgetFailed(message.PacketId);
        if (web is not null) _outbound.EnqueueWeb(web, OutboundKind.WebText);
        else _outbound.Enqueue(publish!, OutboundKind.Text);
        return true;
    }

    /// <summary>The channel's signing key, or null for a keyless channel: its texts carry no header.</summary>
    private ChannelSigningKey? SigningKeyOf(MeshChannel channel) => _keyring.KeyOf(channel.Name, channel.Key);

    // A text of ours that is sent again (the same packet id, so the same signature) or built anew; a reaction carries no header.
    private MeshPublish BuildChannelFor(MeshIdentity me, MeshChannel channel, Data data, bool reaction, uint? packetId = null)
        => MeshPacketCodec.BuildChannelPacket(_mqtt.Region, me, channel, data, packetId: packetId, signText: reaction ? null : SigningKeyOf(channel));

    private byte[] PeerKey(uint node) => _nodes.GetPublicKey(node)
        ?? throw new InvalidOperationException($"No public key known for {MeshPacketCodec.FormatNodeId(node)}; wait for its NODEINFO");

    private MeshChannel ResolveChannel(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return _channels.Primary ?? throw new InvalidOperationException("No channel configured.");
        return _channels.Channels.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.Ordinal))
            ?? throw new ArgumentException($"Unknown channel '{name}'.", nameof(name));
    }

    /// <summary>The longest text, in UTF-8 bytes, that goes out in <paramref name="mode"/>: 200 as Broadcast (a radio may carry it), 2,000 as Direct.</summary>
    public static int TextLimit(DeliveryMode mode) => mode == DeliveryMode.Direct ? WebMessage.MaxTextBytes : MaxTextBytes;

    private static void ValidateText(string text, DeliveryMode mode = DeliveryMode.Broadcast)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        if (Utf8Text.ByteCount(text) > TextLimit(mode))
            throw new ArgumentException($"Text exceeds {TextLimit(mode)} bytes.", nameof(text));
    }
}
