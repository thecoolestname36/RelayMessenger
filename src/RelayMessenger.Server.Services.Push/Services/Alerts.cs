using System.Globalization;
using Microsoft.Extensions.Logging;
using RelayMessenger.Server.Services.Common.Approvals;
using RelayMessenger.Server.Services.Common.Relay;
using RelayMessenger.Server.Services.Common.Trust;
using RelayMessenger.Server.Services.Push.Storage;
using RelayMessenger.Shared;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.Push.Services;

/// <summary>
/// Which packets alert whom (docs/conversation-modes-plan.md §5.5, §8). Only a text of a proven web session, in a conversation approved
/// for notifications: on <c>web/</c> judged from its topic, on <c>msh/</c> from the plain headers and the app headers, with a signature
/// of the channel's key for a channel text. A radio's packet never alerts. Nothing here reads or sends text.
/// </summary>
public sealed class Alerts(ISubscriptionRepository subscriptions, IApprovals approvals,
    ITrustedUsers trust, PushQueue queue, TimeProvider time, ILogger<Alerts> log)
{
    private readonly SeenPackets _seen = new(time);

    public async Task OnPacketAsync(RelayPacket packet, CancellationToken ct)
    {
        // One test first, for every packet: only a proven web session can cause an alert.
        if (packet.Source != RelayProperties.SourceWebProven || !TryReadKey(packet.Key, out var senderKey)) return;
        if (packet.Topic.StartsWith(WebTopic.Prefix, StringComparison.Ordinal)) { await WebAsync(packet, senderKey, ct); return; }
        if (!MeshTopic.TryParse(packet.Topic, out var level)) return;
        var topicChannel = level.ToString();

        if (packet.Properties.GetValueOrDefault(AppHeaders.Kind) != AppHeaders.KindText) return;
        if (!MeshEnvelope.TryReadHeader(packet.Topic, packet.Payload.Span, out var header)) return;
        if (topicChannel == MeshTopic.PkiChannel)
        {
            if (header.Conversation.IsMessage) await DirectAsync(packet, header, senderKey, ct);
        }
        else if (!header.Conversation.IsMessage && topicChannel == header.Conversation.ChannelName) await ChannelAsync(packet, header, senderKey, ct);
    }

    /// <summary>A channel text on Broadcast: <c>app-chan</c> says which channel, and <c>app-sig</c> that the sender has its key.</summary>
    private async Task ChannelAsync(RelayPacket packet, MeshEnvelopeHeader header, byte[] senderKey, CancellationToken ct)
    {
        var channelId = packet.Properties.GetValueOrDefault(AppHeaders.Channel);
        if (channelId is null || !ChannelKeyId.TryGetPublicKey(channelId, out var channelKey)) return;
        if (!ChannelSignature.TryDecode(packet.Properties.GetValueOrDefault(AppHeaders.Signature), out var signature)) return;
        if (header.To is not (MeshNodeNumber.Broadcast or 0) || header.Id == 0) return;

        var conversation = KeyedConversationId.DirectChannel(channelId);
        if (!await IsApprovedAsync(conversation, ct)) return;
        if (!ChannelSignature.VerifyText(channelKey, senderKey, header.Id, header.Conversation.ChannelName, signature)) return;
        if (_seen.Contains(header.From, header.Id)) return;
        _seen.Add(header.From, header.Id);
        await AlertChannelAsync(conversation, senderKey, ct);
    }

    /// <summary>
    /// A text on <c>web/</c>, judged from its topic alone. Only a session proven under the topic's own <c>from</c> key counts: in a
    /// channel the relay lets only a member publish, so that is all there is to check.
    /// </summary>
    private async Task WebAsync(RelayPacket packet, byte[] senderKey, CancellationToken ct)
    {
        if (!WebTopic.TryParse(packet.Topic, out var topic) || topic.Kind != WebTopic.Text || !WebMessage.TryReadId(packet.Payload.Span, out var id) || id == 0) return;
        if (!senderKey.AsSpan().SequenceEqual(topic.FromKey)) return;
        KeyedConversationId conversation;
        if (!topic.IsMessage) conversation = KeyedConversationId.DirectChannel(topic.Address);
        else if (!TryDirect(senderKey, topic.AddressKey, out conversation)) return;
        if (!await IsApprovedAsync(conversation, ct)) return;
        // The id is the one the text has on msh/ too, so one text alerts once whichever way it comes.
        if (_seen.Contains(topic.FromNode, id)) return;
        _seen.Add(topic.FromNode, id);
        if (topic.IsMessage) await AlertDirectAsync(senderKey, topic.AddressKey, topic.FromNode, ct);
        else await AlertChannelAsync(conversation, senderKey, ct);
    }

    private Task<bool> IsApprovedAsync(KeyedConversationId conversation, CancellationToken ct)
        => approvals.IsApprovedAsync(ApprovalKinds.Notifications, conversation, ct);

    /// <summary>A <c>text</c> alert to every subscription of the channel but the sender's own; it names the channel id and nothing else.</summary>
    private async Task AlertChannelAsync(KeyedConversationId conversation, byte[] senderKey, CancellationToken ct)
    {
        var alert = new PushAlert(1, PushKinds.Text, Channel: conversation.ChannelId);
        var sender = Convert.ToBase64String(senderKey);
        var count = 0;
        foreach (var subscription in await subscriptions.GetForChannelAsync(conversation.ToString(), ct))
        {
            if (subscription.Key == sender) continue;
            if (!await IsBoundToAsync(subscription, ct)) continue;
            if (queue.Writer.TryWrite(new PushJob(subscription, alert, time.GetTimestamp()))) count++;
        }
        if (count > 0) log.LogInformation("Alert for {Count} subscription(s) on a channel", count);
    }

    private async Task DirectAsync(RelayPacket packet, MeshEnvelopeHeader header, byte[] senderKey, CancellationToken ct)
    {
        if (!TryReadKey(packet.Properties.GetValueOrDefault(AppHeaders.To), out var recipientKey, hex: true)) return;
        if (MeshNodeNumber.FromPublicKey(recipientKey) != header.To || header.Id == 0) return;
        if (!TryDirect(senderKey, recipientKey, out var conversation) || !await IsApprovedAsync(conversation, ct)) return;
        if (_seen.Contains(header.From, header.Id)) return;
        _seen.Add(header.From, header.Id);
        await AlertDirectAsync(senderKey, recipientKey, header.From, ct);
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
            if (queue.Writer.TryWrite(new PushJob(subscription, alert, time.GetTimestamp()))) count++;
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
