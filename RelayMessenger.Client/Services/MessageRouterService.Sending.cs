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
    /// not when it is sent. <see cref="IsQueued"/> tells whether it is still waiting. It goes one way, the one the user has chosen
    /// there (<see cref="ChannelConfig.SendsAs"/>): Direct on <c>web/</c>, sealed for the channel's members (no NodeInfo first, and it
    /// is no part in the mesh), or on Broadcast. <paramref name="replyId"/>: the id of the channel's message it answers (Meshtastic's
    /// <c>reply_id</c>), 0 for none. No <paramref name="channelName"/>: the primary channel, else the first.
    /// </summary>
    public async Task SendTextAsync(string text, string? channelName = null, uint replyId = 0, CancellationToken ct = default)
    {
        ValidateText(text);
        var me = await _identity.GetAsync(ct).ConfigureAwait(false);
        var channel = ResolveChannel(channelName);
        if (!SendsBroadcastOn(channel.Name))
        {
            var web = BuildChannelWebText(me, channel, text, MeshCrypto.NewPacketId(), replyId);
            var at = RelayNowUtc;
            AddMessage(new ChatMessage(web.Id, me.NodeNum, MeshPacketCodec.BroadcastAddress, me.LongName, text, channel.Name, false, true, at, RelayMsOf(at),
                DeliveryMode.Direct, ReplyId: replyId), pending: true, sealedPacket: web.Payload);
            _outbound.EnqueueWeb(web, OutboundKind.WebText);
            return;
        }
        await AnnounceNamesOnAsync(channel, me).ConfigureAwait(false);

        var publish = MeshPacketCodec.BuildChannelPacket(_mqtt.Region, me, channel, MeshPacketCodec.TextData(text, replyId), signText: DirectKeyOf(channel));
        // Shown first, then queued: the bubble is marked pending until the packet is handed to the relay.
        var stamp = RelayNowUtc;
        AddMessage(new ChatMessage(publish.Packet.Id, me.NodeNum, MeshPacketCodec.BroadcastAddress, me.LongName, text,
            channel.Name, false, true, stamp, RelayMsOf(stamp), ReplyId: replyId), pending: true);
        _outbound.Enqueue(publish, OutboundKind.Text);
    }

    /// <summary>
    /// Sends a DM in the DM's mode (<see cref="DeliveryModeService.ModeOf"/>), which it keeps from its first text on: Direct on <c>web/</c>
    /// (no NodeInfo first, nothing reaches the mesh), else Broadcast as a PKI packet, with our NodeInfo first where the other radio does
    /// not know us yet (<see cref="BeforeBroadcastToAsync"/>). Throws <see cref="ArgumentException"/> for a text over
    /// <see cref="WebMessage.MaxTextBytes"/>, whichever way it goes, and <see cref="InvalidOperationException"/>, sending nothing, when
    /// nothing can be written there (<see cref="BlockOf"/>). <paramref name="replyId"/>: the id of the DM's message it answers,
    /// 0 for none (in either mode, as Meshtastic's <c>reply_id</c>).
    /// </summary>
    public async Task SendDirectTextAsync(uint to, string text, uint replyId = 0, CancellationToken ct = default)
    {
        ValidateText(text);
        var (me, key, mode) = await OpenToWriteAsync(to, ct).ConfigureAwait(false);
        if (mode == DeliveryMode.Direct)
        {
            var id = MeshCrypto.NewPacketId();
            var web = BuildWebText(me, to, key, text, id, replyId);
            var at = RelayNowUtc;
            AddMessage(new ChatMessage(id, me.NodeNum, to, me.LongName, text, null, true, true, at, RelayMsOf(at), DeliveryMode.Direct, ReplyId: replyId), pending: true, sealedPacket: web.Payload);
            _outbound.EnqueueWeb(web, OutboundKind.WebText);
            return;
        }

        var publish = MeshPacketCodec.BuildPkiPacket(_mqtt.Region, me, to, key, MeshPacketCodec.TextData(text, replyId), wantAck: true, text: true);
        var stamp = RelayNowUtc;
        AddMessage(new ChatMessage(publish.Packet.Id, me.NodeNum, to, me.LongName, text, null, true, true, stamp, RelayMsOf(stamp), ReplyId: replyId), pending: true, sealedPacket: publish.Payload);
        _outbound.Enqueue(publish, OutboundKind.Text);
    }

    /// <summary>
    /// The user writes to a person: how it goes, with their key. The user writing to a request makes it a DM, and one on Broadcast first
    /// tells their radio who we are. Throws <see cref="InvalidOperationException"/>, changing nothing, when nothing can be written there.
    /// </summary>
    private async Task<(MeshIdentity Me, byte[] Key, DeliveryMode Mode)> OpenToWriteAsync(uint peer, CancellationToken ct)
    {
        await _delivery.EnsureLoadedAsync().ConfigureAwait(false);
        var me = await _identity.GetAsync(ct).ConfigureAwait(false);
        var mode = _delivery.ModeOf(peer);
        if (mode == DeliveryMode.Broadcast) await BeforeBroadcastToAsync(peer, me).ConfigureAwait(false);
        await ApproveRequestAsync(peer).ConfigureAwait(false); // puts the key that a request made by Direct texts holds on record
        var key = PeerKey(peer);
        await _delivery.KeepModeAsync(peer, mode).ConfigureAwait(false);
        return (me, key, mode);
    }

    /// <summary>
    /// Shares our location with <paramref name="peer"/> in the DM's mode (docs/location-share-plan.md), as <see cref="SendDirectTextAsync"/>
    /// decides it (writing to a request approves it). <paramref name="precise"/>: the exact fix (32 bits), else rounded to the
    /// approximate precision (<see cref="LocationShare.ApproximateBits"/>). Broadcast: a PKI position (no ack, no response, as
    /// <see cref="OutboundKind.PositionShare"/>), then a PKI text that asks for an acknowledgment. Direct: one sealed text with the
    /// position inside. Our text shows at once, pending. The position is kept for this visit, so a resend can carry it, and
    /// recorded on our own node (a DM position), so the share's tap shows us what the other person got. Nothing on a channel, and nothing of location sharing, our own pin or the
    /// channel broadcast is touched. Throws <see cref="InvalidOperationException"/> when nothing can be written there (<see cref="BlockOf"/>).
    /// </summary>
    public async Task SendLocationAsync(uint peer, GeoPosition fix, bool precise, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(fix);
        ValidatePoint(fix.Latitude, fix.Longitude);
        var (me, key, mode) = await OpenToWriteAsync(peer, ct).ConfigureAwait(false);
        var text = LocationShare.Text(me.NodeNum);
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
    /// with the emoji flag and the target's id, on its channel or to the DM peer, the way the user sends there (Direct: a sealed
    /// <c>react</c> on <c>web/</c>; Broadcast: a channel packet, or a PKI packet that asks for an acknowledgment). It shows at once and is queued as a text is
    /// (<see cref="IsQueued"/>, <see cref="IsFailed"/>, and after a reload "not sent" when it never went out). The same emoji again
    /// (<see cref="MessageReactions.KeyOf"/>) sends our reaction again when it was given up; otherwise false, sending nothing, as
    /// while the same one is being sent or the DM is a request that waits. Throws <see cref="ArgumentException"/> for what is not
    /// one emoji, or a target that is a reaction; <see cref="InvalidOperationException"/> when nothing can be written to the peer (<see cref="BlockOf"/>),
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
        if (!target.IsMessage)
        {
            var channel = ResolveChannel(target.Channel);
            if (!SendsBroadcastOn(channel.Name))
            {
                var direct = BuildChannelWebReaction(me, channel, target.PacketId, emoji, MeshCrypto.NewPacketId());
                var now = RelayNowUtc;
                AddMessage(new ChatMessage(direct.Id, me.NodeNum, MeshPacketCodec.BroadcastAddress, me.LongName, emoji, channel.Name, false, true, now, RelayMsOf(now),
                    DeliveryMode.Direct, ReplyId: target.PacketId, IsReaction: true), pending: true, sealedPacket: direct.Payload);
                _outbound.EnqueueWeb(direct, OutboundKind.WebText);
                return true;
            }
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

        await BeforeBroadcastToAsync(peer, me).ConfigureAwait(false);
        var pki = MeshPacketCodec.BuildPkiPacket(_mqtt.Region, me, peer, key, MeshPacketCodec.TextData(emoji, target.PacketId, emoji: true), wantAck: true);
        var sent = RelayNowUtc;
        AddMessage(new ChatMessage(pki.Packet.Id, me.NodeNum, peer, me.LongName, emoji, null, true, true, sent, RelayMsOf(sent),
            ReplyId: target.PacketId, IsReaction: true), pending: true, sealedPacket: pki.Payload);
        _outbound.Enqueue(pki, OutboundKind.Text);
        return true;
    }

    /// <summary>
    /// Sends a text or a reaction of ours again, by the user's tap, as the Meshtastic app's Resend does: the same bubble (same place, same
    /// time), back in the queue, the way the user sends there now. For one that was given up (<see cref="IsFailed"/>), that the other
    /// device could not take (<see cref="ChatMessage.NotReceived"/>), or that went Direct because Broadcast was refused
    /// (<see cref="ChatMessage.FellBack"/>): this last one only once it can go on Broadcast, since the web apps have it.
    /// <para>
    /// The relay passes it on whether it had it before or not: the user asked for it, so it may go on the air twice (user, 2026-12-28). Whichever way
    /// it goes it keeps its id, by which an app or a radio that has it drops it. While it goes the same way as before it is the same packet
    /// (<see cref="Again"/>). Only one that the relay refused for good, or that a radio could not take, is a new message
    /// under a new id; in a DM the old id is tombstoned, so history cannot bring that copy back. A location share that goes Direct
    /// carries its position again (<see cref="SharedPositionOf"/>); as Broadcast it is the text alone.
    /// </para>
    /// False when there is nothing to resend. Throws <see cref="InvalidOperationException"/> when it can no longer go: nothing can be
    /// written to the DM peer (<see cref="BlockOf"/>), or its channel was removed (<see cref="ArgumentException"/>).
    /// </summary>
    public async Task<bool> ResendAsync(ChatMessage message, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        var failed = IsFailed(message);
        if (!failed && !message.NotReceived && !message.FellBack) return false;
        await _delivery.EnsureLoadedAsync().ConfigureAwait(false);
        var me = await _identity.GetAsync(ct).ConfigureAwait(false);
        var channel = message.IsMessage ? null : ResolveChannel(message.Channel); // throws when it was removed
        var mode = SendsAs(channel is null ? ConversationKey.ForDirect(message.To) : ConversationKey.ForChannel(channel.Name));
        if (!failed && message.FellBack && mode == DeliveryMode.Direct) return false;
        if (mode == DeliveryMode.Broadcast)
        {
            if (channel is null) await BeforeBroadcastToAsync(message.To, me).ConfigureAwait(false);
            else await AnnounceNamesOnAsync(channel, me).ConfigureAwait(false);
        }
        // It never left: the relay refused it, or our key was not proven. A refused Broadcast is no fault of the packet.
        var neverOut = failed && _outbound.IsFailed(message.PacketId) && _outbound.Unconfirmed(message.PacketId) is null && _outbound.UnconfirmedWeb(message.PacketId) is null;
        var refused = neverOut && message.Refused == BroadcastRefusal.None && !message.OnWeb;
        var ours = me.NodeNum == message.From;
        if (failed && !refused && mode == message.Mode && ours) return Again(message, me);
        if (mode == DeliveryMode.Direct && message.OnWeb && ours) { LeaveOnWeb(message, message.Refused); return true; } // they have it

        ValidateText(message.Text);
        var newId = refused || message.NotReceived || !ours ? MeshCrypto.NewPacketId() : message.PacketId;
        // One alert for one message: what went Direct, and may have arrived, has alerted already.
        var (publish, web) = BuildFor(me, message, mode, newId, alerts: !message.OnWeb && (neverOut || message.Mode == DeliveryMode.Broadcast));
        ChatMessage now;
        lock (_gate)
        {
            if (_messages.Find(MessageTombstones.ConversationId(message), message.From, message.PacketId) is not { } held) return false;
            now = held with
            {
                PacketId = newId, Mode = mode, Receipt = Receipt.None, Refused = BroadcastRefusal.None,
                OnWeb = mode == DeliveryMode.Broadcast && (held.OnWeb || (held.FellBack && !failed)),
            };
            _messages.Replace(held, now);
            // A share's position follows it to the new id: it may be given up, and sent again, once more.
            _sharedPositions.TryGetValue((message.From, message.PacketId), out var shared);
            ForgetLocked(held);
            if (shared is not null) _sharedPositions[(message.From, newId)] = shared;
            PendLocked(now);
        }
        if (message.IsMessage && newId != message.PacketId) _archive?.Tombstones.AddMessages([(message.From, message.PacketId)]);
        _archive?.Remove([message]);
        _archive?.Save(now, true, sealedPacket: SealedOf(publish, web, now));
        _outbound.ForgetFailed(message.PacketId);
        Queue(publish, web); // raises OnSendQueueChanged: the bubble shows queued again
        return true;
    }

    /// <summary>
    /// Queues the same packet again. A channel's Broadcast packet is built anew, byte for byte the same. What was sealed (a direct message, or
    /// anything on <c>web/</c>) goes as the bytes it was: after a reload only they still have the position of a location share. Unless they are gone,
    /// or the recipient has a new key and could not read them.
    /// </summary>
    private bool Again(ChatMessage message, MeshIdentity me)
    {
        // As it was: one that had gone Direct before said nothing to the server.
        var alerts = !message.OnWeb && (_outbound.Unconfirmed(message.PacketId) is not { } last || last.Headers.ContainsKey(AppHeaders.Kind));
        byte[]? sent;
        lock (_gate) { _unsentSealed.TryGetValue((message.From, message.PacketId), out sent); }
        sent = _outbound.UnconfirmedWeb(message.PacketId)?.Payload ?? _outbound.Unconfirmed(message.PacketId)?.Payload ?? sent;
        MeshPublish? publish = null;
        WebPublish? web = null;
        byte[]? resealed = null;
        if (sent is not null && message.Mode == DeliveryMode.Direct)
        {
            var topic = WebTopicOf(me, message);
            if (OpenWeb(me, message, topic, sent) is not null) web = new WebPublish(topic.Topic, sent, message.PacketId);
        }
        else if (sent is not null && message.IsMessage)
        {
            var key = PeerKey(message.To);
            if (MeshPacketCodec.TryDecode(sent, [], me, _ => key) is { Data: not null } readable)
                publish = new MeshPublish(MeshPacketCodec.EnvelopeTopic(_mqtt.Region, MeshPacketCodec.PkiChannelId, me.NodeNum), sent, readable.Packet,
                    MeshPacketCodec.PkiHeaders(key, text: !message.IsReaction && alerts)); // the same headers: the packet id, the sender and the recipient did not change
        }
        if (web is null && publish is null)
        {
            (publish, web) = BuildFor(me, message, message.Mode, message.PacketId, alerts);
            resealed = SealedOf(publish, web, message);
        }
        ChatMessage? held;
        lock (_gate)
        {
            held = _messages.Find(MessageTombstones.ConversationId(message), message.From, message.PacketId);
            if (held is null) return false;
            if (held is { Refused: not BroadcastRefusal.None, Mode: DeliveryMode.Broadcast }) // the reason was about the try before
            {
                var retried = held with { Refused = BroadcastRefusal.None };
                _messages.Replace(held, retried);
                held = retried;
            }
            _unsent.Remove((message.From, message.PacketId));
            _unsentSealed.Remove((message.From, message.PacketId));
            PendLocked(held);
        }
        if (resealed is not null) _archive?.Save(held, true, sealedPacket: resealed);
        _outbound.ForgetFailed(message.PacketId);
        Queue(publish, web);
        return true;
    }

    private void Queue(MeshPublish? publish, WebPublish? web)
    {
        if (web is not null) _outbound.EnqueueWeb(web, OutboundKind.WebText);
        else _outbound.Enqueue(publish!, OutboundKind.Text);
    }

    /// <summary>The bytes to keep with a message of ours that waits, since they cannot be made again; null for a channel's Broadcast packet, which can.</summary>
    private static byte[]? SealedOf(MeshPublish? publish, WebPublish? web, ChatMessage m) => web?.Payload ?? (m.IsMessage ? publish!.Payload : null);

    /// <summary>
    /// Our text or reaction <paramref name="m"/>, built for <paramref name="mode"/> as <paramref name="id"/>: one of the two is set, never
    /// both. Without <paramref name="alerts"/> a Broadcast text does not say that it is one (<c>app-kind</c>), so the server does not alert for it.
    /// </summary>
    private (MeshPublish? Publish, WebPublish? Web) BuildFor(MeshIdentity me, ChatMessage m, DeliveryMode mode, uint id, bool alerts)
    {
        if (mode == DeliveryMode.Direct) return (null, BuildWebFor(me, m, id));
        var data = MeshPacketCodec.TextData(m.Text, m.ReplyId, emoji: m.IsReaction);
        if (m.IsMessage) return (MeshPacketCodec.BuildPkiPacket(_mqtt.Region, me, m.To, PeerKey(m.To), data, id, wantAck: true, text: !m.IsReaction && alerts), null);
        // The same packet id gives the same signature; a reaction carries no header.
        var channel = ResolveChannel(m.Channel);
        return (MeshPacketCodec.BuildChannelPacket(_mqtt.Region, me, channel, data, packetId: id, signText: m.IsReaction || !alerts ? null : DirectKeyOf(channel)), null);
    }

    /// <summary>The channel's keys on <c>web/</c>, which also sign its Broadcast texts. A channel without a key has them as any other.</summary>
    private DirectChannelKey DirectKeyOf(MeshChannel channel) => _keyring.DirectKeyOf(channel.Name, channel.Key);

    private byte[] PeerKey(uint node) => _nodes.GetPublicKey(node)
        ?? throw new InvalidOperationException($"No public key known for {MeshPacketCodec.FormatNodeId(node)}; wait for its NODEINFO");

    private MeshChannel ResolveChannel(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) name = (_channels.Primary ?? _channels.Configs[0]).Name;
        return _channels.Channels.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.Ordinal))
            ?? throw new ArgumentException($"Unknown channel '{name}'.", nameof(name));
    }

    private static void ValidateText(string text)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        if (Utf8Text.ByteCount(text) > WebMessage.MaxTextBytes)
            throw new ArgumentException($"Text exceeds {WebMessage.MaxTextBytes} bytes.", nameof(text));
    }
}
