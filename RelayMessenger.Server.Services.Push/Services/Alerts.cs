using System.Globalization;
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
/// Which packets alert whom (docs/no-server-keys-plan.md §2.9). Nothing is read but the plain headers: a packet alerts only when the relay
/// proved a web session sent it and the app headers say what it is (a text), with a signature of the channel's key for a
/// channel text. A radio's packet never alerts. Nothing here reads or sends text.
/// </summary>
public sealed class Alerts(IOptions<ServicesOptions> services, ISubscriptionRepository subscriptions, IKeptConversations kept,
    ITrustedUsers trust, PushQueue queue, TimeProvider time, ILogger<Alerts> log)
{
    private readonly SeenPackets _seen = new(time);
    private readonly string _prefix = $"msh/{services.Value.Region}/2/e/";

    public async Task OnPacketAsync(RelayPacket packet, CancellationToken ct)
    {
        // Nothing is offered or alerted while History is off.
        if (!kept.IsEnabled) return;
        // One test first, for every packet: only a proven web session can cause an alert.
        if (packet.Source != RelayProperties.SourceWebProven || !TryReadKey(packet.Key, out var senderKey)) return;
        if (packet.Topic.StartsWith(WebTopic.Prefix, StringComparison.Ordinal)) { await WebDirectAsync(packet, senderKey, ct); return; }
        if (!packet.Topic.StartsWith(_prefix, StringComparison.Ordinal)) return;
        var rest = packet.Topic[_prefix.Length..];
        var slash = rest.IndexOf('/');
        var topicChannel = slash < 0 ? rest : rest[..slash];

        if (packet.Properties.GetValueOrDefault(AppHeaders.Kind) != AppHeaders.KindText) return;
        if (!MeshEnvelope.TryReadHeader(packet.Topic, packet.Payload.Span, out var header)) return;
        if (topicChannel == "PKI")
        {
            if (header.Conversation.IsDirect) await DirectAsync(packet, header, senderKey, ct);
        }
        else if (!header.Conversation.IsDirect && topicChannel == header.Conversation.ChannelName) await ChannelAsync(packet, header, senderKey, ct);
    }

    private async Task ChannelAsync(RelayPacket packet, MeshEnvelopeHeader header, byte[] senderKey, CancellationToken ct)
    {
        var channelKeyId = packet.Properties.GetValueOrDefault(AppHeaders.Channel);
        if (channelKeyId is null || !ChannelKeyId.TryGetPublicKey(channelKeyId, out var channelKey)) return;
        if (!ChannelSignature.TryDecode(packet.Properties.GetValueOrDefault(AppHeaders.Signature), out var signature)) return;
        if (header.To is not (MeshNodeNumber.Broadcast or 0) || header.Id == 0) return;

        var name = header.Conversation.ChannelName!;
        var conversation = KeyedConversationId.Channel(name, header.Conversation.ChannelHash, channelKeyId);
        if (!await kept.IsKeptAsync(conversation, ct)) return;
        if (!ChannelSignature.VerifyText(channelKey, senderKey, header.Id, name, signature)) return;
        var sender = Convert.ToBase64String(senderKey);
        if (PublicChannelKeys.Contains(channelKey) && await trust.GetTrustAsync(sender, ct) < TrustLevel.Approved) return;
        if (_seen.Contains(header.From, header.Id)) return;
        _seen.Add(header.From, header.Id);

        var alert = new PushAlert(1, PushKinds.Text, Channel: name);
        var trustedOnly = PublicChannelKeys.Contains(channelKey);
        var count = 0;
        foreach (var subscription in await subscriptions.GetForChannelAsync(conversation.ToString(), ct))
        {
            if (subscription.Key == sender) continue;
            if (trustedOnly && await trust.GetTrustAsync(subscription.Key, ct) < TrustLevel.Approved) continue;
            if (!await IsBoundToAsync(subscription, ct)) continue;
            if (queue.Writer.TryWrite(new PushJob(subscription, alert))) count++;
        }
        if (count > 0) log.LogInformation("Alert for {Count} subscription(s) on a channel", count);
    }

    private async Task DirectAsync(RelayPacket packet, MeshEnvelopeHeader header, byte[] senderKey, CancellationToken ct)
    {
        if (!TryReadKey(packet.Properties.GetValueOrDefault(AppHeaders.To), out var recipientKey, hex: true)) return;
        if (MeshNodeNumber.FromPublicKey(recipientKey) != header.To || header.Id == 0) return;
        if (!TryDirect(senderKey, recipientKey, out var conversation) || !await kept.IsKeptAsync(conversation, ct)) return;
        if (_seen.Contains(header.From, header.Id)) return;
        _seen.Add(header.From, header.Id);
        await AlertDirectAsync(senderKey, recipientKey, header.From, ct);
    }

    /// <summary>
    /// A Direct text: judged from its topic alone (Push knows neither the mode nor requests). Only a session proven under the
    /// topic's own <c>from</c> key counts; every other rule is a DM's.
    /// </summary>
    private async Task WebDirectAsync(RelayPacket packet, byte[] senderKey, CancellationToken ct)
    {
        if (!WebTopic.TryParse(packet.Topic, out var topic) || topic.Kind != WebTopic.Text || !WebMessage.TryReadId(packet.Payload.Span, out var id) || id == 0) return;
        if (!senderKey.AsSpan().SequenceEqual(topic.FromKey)) return;
        if (!TryDirect(senderKey, topic.ToKey, out var conversation) || !await kept.IsKeptAsync(conversation, ct)) return;
        if (_seen.Contains(topic.FromNode, id)) return;
        _seen.Add(topic.FromNode, id);
        await AlertDirectAsync(senderKey, topic.ToKey, topic.FromNode, ct);
    }

    /// <summary>A <c>dm</c> alert to the subscriptions of the recipient's key that take every DM and did not mute the sender's key.</summary>
    private async Task AlertDirectAsync(byte[] senderKey, byte[] recipientKey, uint fromNode, CancellationToken ct)
    {
        var alert = new PushAlert(1, PushKinds.Direct, From: "!" + fromNode.ToString("x8", CultureInfo.InvariantCulture));
        var sender = Convert.ToHexStringLower(senderKey);
        var count = 0;
        foreach (var subscription in await subscriptions.GetByKeyAsync(Convert.ToBase64String(recipientKey), ct))
        {
            if (!subscription.AllDirects || Array.IndexOf(subscription.MutedDirects, sender) >= 0) continue;
            if (!await IsBoundToAsync(subscription, ct)) continue;
            if (queue.Writer.TryWrite(new PushJob(subscription, alert))) count++;
        }
        if (count > 0) log.LogInformation("Direct-message alert for {Count} subscription(s)", count);
    }

    /// <summary>Two keys with one node number, or an unusable one, name no DM: such a packet is dropped.</summary>
    private static bool TryDirect(byte[] keyA, byte[] keyB, out KeyedConversationId conversation)
    {
        try { conversation = KeyedConversationId.Direct(keyA, keyB); return true; }
        catch (ArgumentException) { conversation = null!; return false; }
    }

    private static bool TryReadKey(string? text, out byte[] key, bool hex = false)
    {
        key = [];
        if (text is null) return false;
        if (hex)
        {
            if (!ChannelKeyId.IsValid(text)) return false;
            key = Convert.FromHexString(text);
            return true;
        }
        key = new byte[RelayIdentityProof.KeyLength];
        return Convert.TryFromBase64String(text, key, out var length) && length == key.Length;
    }

    /// <summary>Node binding at send time: when the subscriber's node belongs to a trusted key, it must be this key.</summary>
    private async Task<bool> IsBoundToAsync(Subscription subscription, CancellationToken ct)
        => await trust.GetBoundKeyAsync(subscription.Node(), ct) is not { } bound || bound == subscription.Key;
}
