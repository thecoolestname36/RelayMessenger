using System.Globalization;
using Meshtastic.Protobufs;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RelayMessenger.Server.Services.Common.Options;
using RelayMessenger.Server.Services.Common.Relay;
using RelayMessenger.Server.Services.Common.History;
using RelayMessenger.Server.Services.Common.Trust;
using RelayMessenger.Server.Services.Push.Storage;
using RelayMessenger.Shared;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.Push.Services;

/// <summary>
/// Which packets alert whom (docs/relay-services-plan.md §2 Push, "Alerts"). Only <c>encrypted</c> packets count: a channel
/// text is decrypted with a leased key of a chat History keeps; a PKI direct message is judged from its outer packet
/// (sender source proven, DM kept, recipient subscribed with <c>AllDirects</c>). Nothing here reads or sends text.
/// </summary>
public sealed class Alerts(IOptions<ServicesOptions> services, IPushLeaseRepository leases, ISubscriptionRepository subscriptions,
    IKeptConversations kept, ITrustedUsers trust, PushQueue queue, TimeProvider time, ILogger<Alerts> log)
{
    private readonly SeenPackets _seen = new(time);
    private readonly string _prefix = $"msh/{services.Value.Region}/2/e/";

    public async Task OnPacketAsync(RelayPacket packet, CancellationToken ct)
    {
        // Nothing is offered or alerted while History is off; leases and keys stay.
        if (!kept.IsEnabled) return;
        if (packet.Topic.StartsWith(WebTopic.Prefix, StringComparison.Ordinal)) { await WebDirectAsync(packet, ct); return; }
        if (!packet.Topic.StartsWith(_prefix, StringComparison.Ordinal)) return;
        var rest = packet.Topic[_prefix.Length..];
        var slash = rest.IndexOf('/');
        var topicChannel = slash < 0 ? rest : rest[..slash];

        // A plaintext (decoded) packet is never read: anyone who can publish to the topic could have made it (§0).
        if (!MeshEnvelope.TryReadHeader(packet.Topic, packet.Payload.Span, out var header) || !header.Encrypted) return;
        if (header.Conversation.IsDirect)
        {
            if (topicChannel == "PKI") await DirectAsync(packet, header, ct);
        }
        else if (topicChannel == header.Conversation.ChannelName) await ChannelAsync(packet, header, ct);
    }

    private async Task ChannelAsync(RelayPacket relayPacket, MeshEnvelopeHeader header, CancellationToken ct)
    {
        var name = header.Conversation.ChannelName!;
        var candidates = new List<(KeyedConversationId Conversation, MeshChannelKey Key)>();
        foreach (var entry in await leases.GetKeysByNameAsync(name, ct))
            if (KeyedConversationId.TryParse(entry.Conversation, out var id) && id.ChannelHash == header.Conversation.ChannelHash &&
                MeshChannelKey.FromExpanded(name, entry.Key) is { } key && key.Hash == header.Conversation.ChannelHash)
                candidates.Add((id, key));
        if (candidates.Count == 0) return;

        var packet = ParsePacket(relayPacket.Payload.Span);
        if (packet is null) return;
        // A packet without an id cannot be told apart from another, so it is never taken for a repeat.
        if (packet.Id != 0 && _seen.Contains(packet.From, packet.Id)) return;

        KeyedConversationId? conversation = null;
        MeshChannelKey? matched = null;
        Data? data = null;
        foreach (var (id, key) in candidates)
        {
            data = Read(key, packet);
            if (data is null) continue;
            (conversation, matched) = (id, key);
            break;
        }
        if (conversation is null || matched is null || data is null) return; // not remembered: a later copy may be readable
        if (!await kept.IsKeptAsync(conversation, ct)) return;
        if (packet.Id != 0) _seen.Add(packet.From, packet.Id);
        if (data.Portnum != PortNum.TextMessageApp) return;
        // A reaction (Meshtastic's: TEXT_MESSAGE_APP with emoji and reply_id) never alerts (docs/reactions-plan.md).
        if (data.Emoji != 0 && data.ReplyId != 0) return;

        var everyone = packet.To is MeshNodeNumber.Broadcast or 0;
        var trustedOnly = MeshChannelKey.IsDefaultDerived(matched.Key);
        // A text for one node is a direct message sent through the channel (a radio with no key for the recipient): the app
        // shows it in the sender's thread, so the alert names the sender and the tap opens that thread.
        var alert = everyone
            ? new PushAlert(1, PushKinds.Text, Channel: name)
            : new PushAlert(1, PushKinds.Direct, From: "!" + packet.From.ToString("x8", CultureInfo.InvariantCulture));
        var count = 0;
        foreach (var subscription in await subscriptions.GetForChannelAsync(conversation.ToString(), ct))
        {
            var node = subscription.Node();
            if (node == packet.From || (!everyone && node != packet.To)) continue;
            if (!everyone && Array.IndexOf(subscription.MutedDirects, packet.From) >= 0) continue; // muted, as any direct message of theirs
            if (trustedOnly && await trust.GetTrustAsync(subscription.Key, ct) < TrustLevel.Approved) continue;
            if (!await IsBoundToAsync(subscription, ct)) continue;
            if (queue.Writer.TryWrite(new PushJob(subscription, alert))) count++;
        }
        if (count > 0) log.LogInformation("Alert for {Count} subscription(s) on a channel", count);
    }

    private async Task DirectAsync(RelayPacket packet, MeshEnvelopeHeader header, CancellationToken ct)
    {
        // An unproven web session could forge a sender, so only a radio or a proven web session can cause an alert.
        if (packet.Source is not (RelayProperties.SourceRadio or RelayProperties.SourceWebProven)) return;
        var (from, to) = (header.From, header.To);
        if (to is MeshNodeNumber.Broadcast or 0) return;
        var conversation = KeyedConversationId.Direct(from, to);
        if (!await kept.IsKeptAsync(conversation, ct)) return;

        // A trusted node's DMs alert only from its bound key (a web session) or from a radio (RF proves nothing, as before).
        var bound = await trust.GetBoundKeyAsync(from, ct);
        if (bound is not null && packet.Source != RelayProperties.SourceRadio && packet.Key != bound) return;

        if (header.Id != 0 && _seen.Contains(from, header.Id)) return;
        if (header.Id != 0) _seen.Add(from, header.Id);

        var alert = new PushAlert(1, PushKinds.Direct, From: "!" + from.ToString("x8", CultureInfo.InvariantCulture));
        var count = 0;
        foreach (var subscription in await subscriptions.GetForDirectsAsync(to, ct))
        {
            if (Array.IndexOf(subscription.MutedDirects, from) >= 0) continue;
            if (!await IsBoundToAsync(subscription, ct)) continue;
            if (queue.Writer.TryWrite(new PushJob(subscription, alert))) count++;
        }
        if (count > 0) log.LogInformation("Direct-message alert for {Count} subscription(s)", count);
    }

    /// <summary>
    /// A Direct text: judged from its topic alone (Push knows neither the mode nor requests). Only a proven session sending under
    /// its own key counts, and only the subscription of the topic's <c>to</c> key is alerted, not one that merely has the same
    /// node number. Every other rule is a DM's.
    /// </summary>
    private async Task WebDirectAsync(RelayPacket packet, CancellationToken ct)
    {
        if (!WebTopic.TryParse(packet.Topic, out var topic) || topic.Kind != WebTopic.Text || !WebMessage.TryReadId(packet.Payload.Span, out var id)) return;
        if (packet.Source != RelayProperties.SourceWebProven || packet.Key != Convert.ToBase64String(topic.FromKey)) return;
        var (from, to) = (topic.FromNode, topic.ToNode);
        if (from == to || !MeshNodeNumber.IsUsable(from) || !MeshNodeNumber.IsUsable(to)) return;
        if (!await kept.IsKeptAsync(KeyedConversationId.Direct(from, to), ct)) return;

        // A trusted node's number alerts only from its bound key: a second key with the same number is not that node.
        if (await trust.GetBoundKeyAsync(from, ct) is { } bound && bound != packet.Key) return;

        if (id != 0 && _seen.Contains(from, id)) return;
        if (id != 0) _seen.Add(from, id);

        var alert = new PushAlert(1, PushKinds.Direct, From: "!" + from.ToString("x8", CultureInfo.InvariantCulture));
        var recipient = Convert.ToBase64String(topic.ToKey);
        var count = 0;
        foreach (var subscription in await subscriptions.GetForDirectsAsync(to, ct))
        {
            if (subscription.Key != recipient || Array.IndexOf(subscription.MutedDirects, from) >= 0) continue;
            if (!await IsBoundToAsync(subscription, ct)) continue;
            if (queue.Writer.TryWrite(new PushJob(subscription, alert))) count++;
        }
        if (count > 0) log.LogInformation("Direct-message alert for {Count} subscription(s)", count);
    }

    /// <summary>Node binding at send time: when the subscriber's node belongs to a trusted key, it must be this key.</summary>
    private async Task<bool> IsBoundToAsync(Subscription subscription, CancellationToken ct)
        => await trust.GetBoundKeyAsync(subscription.Node(), ct) is not { } bound || bound == subscription.Key;

    private static MeshPacket? ParsePacket(ReadOnlySpan<byte> payload)
    {
        try { return ServiceEnvelope.Parser.ParseFrom(payload).Packet; }
        catch (Google.Protobuf.InvalidProtocolBufferException) { return null; }
    }

    /// <summary>The packet's Data, decrypted with the channel's key; null if it cannot be.</summary>
    private static Data? Read(MeshChannelKey key, MeshPacket packet)
    {
        if (packet.PayloadVariantCase != MeshPacket.PayloadVariantOneofCase.Encrypted || packet.Channel != key.Hash) return null;
        Data? data;
        try { data = Data.Parser.ParseFrom(key.Transform(packet.Encrypted.ToByteArray(), packet.From, packet.Id)); }
        catch (Google.Protobuf.InvalidProtocolBufferException) { return null; }
        if (data.Portnum == PortNum.UnknownApp) return null;
        // AES-CTR has no check of its own, and two random bytes can parse as a text with nothing in it.
        return data.Portnum == PortNum.TextMessageApp && data.Payload.IsEmpty ? null : data;
    }
}
