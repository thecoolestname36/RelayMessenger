using Microsoft.Extensions.Logging;
using RelayMessenger.Server.Services.Common.Relay;
using RelayMessenger.Server.Services.History.Services;
using RelayMessenger.Server.Services.History.Storage;
using RelayMessenger.Shared;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.History.Hosted;

/// <summary>
/// History's relay subscription (<c>msh/#</c> and every kind of both scopes of <c>web/</c>, read-only service account). Hands the
/// encrypted <c>…/2/e/…</c> envelopes and the sealed messages of what is approved for history to the store with the relay's own time,
/// and nothing else: never a <c>decoded</c> packet, never a packet without <c>relay-time-ms</c> (a second clock
/// would break the client's unique relay times). Nothing of them stays here. Filing (docs/no-server-keys-plan.md §2.7,
/// docs/conversation-modes-plan.md §5.5): a channel's envelope by <c>(name, hash)</c>; a message of <c>web/</c> by the channel id or
/// the key pair in its topic, only when a proven session sent it under its own key; a PKI envelope from a proven web session by the
/// key pair (its own key, the <c>app-to</c> header) and not at all without one; a radio's PKI envelope, or an unproven session's, by
/// the node pair, as it carries no key.
/// <para>RADIO SAFETY: this only receives. Nothing here publishes, and no stored packet goes back to the broker.</para>
/// </summary>
public sealed class HistoryIngest(
    ApprovedHistory approved,
    IHistoryRepository repository,
    HistoryCleanup cleanup,
    ChannelMembers members,
    HistoryRelayState relay,
    ILogger<HistoryIngest> logger) : IRelayPacketHandler
{
    private int _storeDown; // 1 while the repository cannot be reached, so an outage is logged once
    private long _lastStamp = -1; // the newest relay time handed out; -1 = not read from the repository yet

    public IReadOnlyList<string> TopicFilters { get; } =
        ["msh/#", .. WebTopic.Scopes.SelectMany(scope => WebTopic.KindsOf(scope).Select(kind => WebTopic.ServiceFilter(scope, kind)))];

    public async Task OnPacketAsync(RelayPacket packet, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(packet);
        if (packet.RelayTimeMs is not { } relayTime) return; // not stamped by the relay: not stored
        if (packet.Payload.Length > WebMessage.MaxPayloadLength) return; // more than the relay takes on any topic
        long? filed = null;
        try
        {
            if (!TryRead(packet, out var from, out var id, out var bucket, out var readers)) return;
            var index = await approved.GetAsync(ct).ConfigureAwait(false);
            if (!index.Owns(bucket)) return; // only what an admin approved for history is stored

            var stamp = await NextStampAsync(relayTime, ct).ConfigureAwait(false);
            var sender = packet.Source == RelayProperties.SourceWebProven && !string.IsNullOrEmpty(packet.Key) ? packet.Key : null; // the relay stamps it
            var proven = sender is not null || packet.Source == RelayProperties.SourceRadio;
            await repository.AddAsync(new StoredPacket(packet.Topic, packet.Payload.ToArray(), stamp, from, id, bucket, proven, sender), readers, ct)
                .ConfigureAwait(false);
            filed = stamp;
            if (TryReadLink(packet, bucket, out var channel, out var link)) members.LinkMade(channel, link, stamp);
            await cleanup.AfterWriteAsync(approved, index, [bucket]).ConfigureAwait(false);
            if (Interlocked.Exchange(ref _storeDown, 0) == 1) logger.LogInformation("The store answers again; packets are stored.");
        }
        catch (StoreUnavailableException ex)
        {
            // Not stored and not tried again: history is best effort (docs/store-plan.md), and the mesh does not wait.
            if (Interlocked.Exchange(ref _storeDown, 1) == 0) logger.LogWarning("Packets are not being stored: {Reason}", ex.Message);
        }
        finally
        {
            relay.PacketSeen(relayTime, filed); // after the packet is stored: "as of" never runs ahead of what is in the store
        }
    }

    /// <summary>
    /// Who wrote the packet, its id, the bucket it is filed in and who becomes a reader of it (a message on <c>web/</c> names
    /// both of its keys: the relay refuses radios there, so it can only be meant for a web app); false for what is not stored.
    /// </summary>
    private static bool TryRead(RelayPacket packet, out uint from, out uint id, out ConversationId bucket, out string[]? readers)
    {
        (from, id, bucket, readers) = (0, 0, null!, null);
        if (packet.Topic.StartsWith(WebTopic.Prefix, StringComparison.Ordinal)) return TryReadWeb(packet, out from, out id, out bucket, out readers);
        if (!MeshEnvelope.TryReadHeader(packet.Topic, packet.Payload.Span, out var header) || !header.Encrypted) return false;
        (from, id, bucket) = (header.From, header.Id, header.Conversation);
        if (bucket.IsMessage && packet.Source == RelayProperties.SourceWebProven && !TryFileByKeys(packet, header, out bucket)) return false;
        return true;
    }

    /// <summary>
    /// A PKI packet from a proven web session is filed by the key pair of the session's key and the <c>app-to</c> header, which
    /// must be a key whose node is the packet's <c>to</c>. Without such a header it is not stored.
    /// </summary>
    private static bool TryFileByKeys(RelayPacket packet, MeshEnvelopeHeader header, out ConversationId bucket)
    {
        bucket = null!;
        if (!packet.Properties.TryGetValue(AppHeaders.To, out var toText) || toText.Length != AppHeaders.MaxToLength || string.IsNullOrEmpty(packet.Key)) return false;
        byte[] to, sender;
        try { (to, sender) = (Convert.FromHexString(toText), Convert.FromBase64String(packet.Key)); }
        catch (FormatException) { return false; }
        if (to.Length != 32 || sender.Length != 32 || toText != Convert.ToHexStringLower(to)) return false;
        if (MeshNodeNumber.FromPublicKey(to) != header.To) return false;
        return TryDirectKeys(sender, to, out bucket);
    }

    /// <summary>The key-pair DM of two keys; false for two keys the mesh cannot address (one node number, or an unusable one).</summary>
    private static bool TryDirectKeys(byte[] a, byte[] b, out ConversationId bucket)
    {
        bucket = null!;
        var (nodeA, nodeB) = (MeshNodeNumber.FromPublicKey(a), MeshNodeNumber.FromPublicKey(b));
        if (nodeA == nodeB || !MeshNodeNumber.IsUsable(nodeA) || !MeshNodeNumber.IsUsable(nodeB)) return false;
        bucket = ConversationId.DirectKeys(a, b);
        return true;
    }

    /// <summary>
    /// Any kind there is on <c>web/</c>, from a proven session whose key is the topic's <c>from</c> (the relay stamps both, so a
    /// forged one never gets this far). In a channel: under the channel id, and it waits for nobody. Between two people: under the key
    /// pair. Two keys with one node number, or a number no node has, name no conversation.
    /// </summary>
    private static bool TryReadWeb(RelayPacket packet, out uint from, out uint id, out ConversationId bucket, out string[]? readers)
    {
        (from, id, bucket, readers) = (0, 0, null!, null);
        if (!WebTopic.TryParse(packet.Topic, out var topic) || !WebMessage.TryReadId(packet.Payload.Span, out id)) return false;
        if (packet.Source != RelayProperties.SourceWebProven || packet.Key != Convert.ToBase64String(topic.FromKey)) return false;
        from = topic.FromNode;
        if (!topic.IsMessage)
        {
            bucket = ConversationId.DirectChannel(topic.Address);
            return true;
        }
        readers = [Convert.ToBase64String(topic.FromKey), Convert.ToBase64String(topic.AddressKey)];
        return TryDirectKeys(topic.FromKey, topic.AddressKey, out bucket);
    }

    /// <summary>
    /// A member's word that they made a link to the channel (<see cref="HistoryLink"/>): its public key is in the header the relay hands to
    /// service accounts only, and the time it is filed under is the one the link's history begins at.
    /// </summary>
    private static bool TryReadLink(RelayPacket packet, ConversationId bucket, out KeyedConversationId channel, out string link)
    {
        (channel, link) = (null!, "");
        if (bucket.ChannelId is not { } id || !WebTopic.TryParse(packet.Topic, out var topic) || topic.Kind != WebTopic.Share) return false;
        if (!packet.Properties.TryGetValue(AppHeaders.Link, out var named) || !ChannelKeyId.TryGetPublicKey(named, out _)) return false;
        (channel, link) = (KeyedConversationId.DirectChannel(id), named);
        return true;
    }

    public async Task OnConnectedAsync(RelayConnected connected, CancellationToken ct)
    {
        relay.Connected(connected);
        try
        {
            // The first connection starts the epoch; a store that outlived this process answers its own, older one.
            var epoch = await repository.GetOrSetEpochAsync(connected.ServerTimeMs, ct).ConfigureAwait(false);
            logger.LogInformation("History is connected to the relay (epoch {Epoch}).", epoch);
        }
        catch (StoreUnavailableException ex)
        {
            logger.LogWarning("History is connected to the relay, but: {Reason}", ex.Message); // the first sync or packet sets the epoch
        }
    }

    public Task OnAliveAsync(Moment at, CancellationToken ct)
    {
        relay.Alive(at);
        return Task.CompletedTask;
    }

    /// <summary>
    /// <c>max(relay time, newest stored + 1, as-of + 1)</c>: unique and increasing even after a relay restart with its clock
    /// stepped back, and never in the time a client was already told is complete.
    /// </summary>
    private async Task<long> NextStampAsync(long relayTime, CancellationToken ct)
    {
        if (Interlocked.Read(ref _lastStamp) < 0)
        {
            var newest = await repository.GetNewestRelayTimeAsync(ct).ConfigureAwait(false);
            Interlocked.CompareExchange(ref _lastStamp, newest ?? 0, -1);
        }
        long last, next;
        do
        {
            last = Interlocked.Read(ref _lastStamp);
            next = Math.Max(relayTime, Math.Max(last, relay.AsOfMs) + 1);
        } while (Interlocked.CompareExchange(ref _lastStamp, next, last) != last);
        return next;
    }
}
