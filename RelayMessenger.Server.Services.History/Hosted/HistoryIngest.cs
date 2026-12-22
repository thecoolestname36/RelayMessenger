using Microsoft.Extensions.Logging;
using RelayMessenger.Server.Services.Common.Relay;
using RelayMessenger.Server.Services.Common.Trust;
using RelayMessenger.Server.Services.History.Services;
using RelayMessenger.Server.Services.History.Storage;
using RelayMessenger.Shared;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.History.Hosted;

/// <summary>
/// History's relay subscription (<c>msh/#</c> and the <c>web/</c> texts, modes and acks, read-only service account). Stores the
/// encrypted <c>…/2/e/…</c> envelopes and the sealed Direct messages of stored conversations with the relay's own time,
/// nothing else: never a <c>decoded</c> (plaintext) packet, never a packet without <c>relay-time-ms</c> (a second clock
/// would break the client's unique relay times). Filing (docs/no-server-keys-plan.md §2.7): a channel envelope by
/// <c>(name, hash)</c>; a Direct message by the key pair of its topic, only when a proven session sent it under its own key;
/// a PKI envelope from a proven web session by the key pair (its own key, the <c>app-to</c> header) and not at all without
/// one; a radio's PKI envelope, or an unproven session's, by the node pair, as it carries no key.
/// <para>RADIO SAFETY: this only receives. Nothing here publishes, and no stored packet goes back to the broker.</para>
/// </summary>
public sealed class HistoryIngest(
    IKeepStore keepStore,
    IHistoryRepository repository,
    ITrustedUsers trusted,
    HistoryRelayState relay,
    ILogger<HistoryIngest> logger) : IRelayPacketHandler
{
    private int _storeDown; // 1 while the repository cannot be reached, so an outage is logged once
    private long _lastStamp = -1; // the newest relay time handed out; -1 = not read from the repository yet

    public IReadOnlyList<string> TopicFilters { get; } = ["msh/#", WebTopic.ServiceTextFilter, WebTopic.ServiceModeFilter, WebTopic.ServiceAckFilter, WebTopic.ServiceReactFilter];

    public async Task OnPacketAsync(RelayPacket packet, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(packet);
        if (packet.RelayTimeMs is not { } relayTime) return; // not stamped by the relay: not stored
        if (packet.Payload.Length > WebMessage.MaxPayloadLength) return; // more than the relay takes on any topic
        long? filed = null;
        try
        {
            if (!TryRead(packet, out var from, out var id, out var conversation, out var readers)) return;
            var snapshot = await keepStore.GetAsync(ct).ConfigureAwait(false);
            if (!snapshot.IsBucketStored(conversation)) return; // only kept channels and leased conversations are stored

            var isTrusted = await IsTrustedAsync(packet, ct).ConfigureAwait(false);
            var stamp = await NextStampAsync(relayTime, ct).ConfigureAwait(false);
            var sender = packet.Source == RelayProperties.SourceWebProven && !string.IsNullOrEmpty(packet.Key) ? packet.Key : null; // the relay stamps it
            await repository.AddAsync(new StoredPacket(packet.Topic, packet.Payload.ToArray(), stamp, from, id, conversation, isTrusted, sender), readers, ct)
                .ConfigureAwait(false);
            filed = stamp;
            // The last keeper went while the packet was on its way in, so its purge has already been: this one must not stay.
            var after = await keepStore.GetAsync(ct).ConfigureAwait(false);
            if (!ReferenceEquals(after, snapshot) && !after.IsBucketStored(conversation)) await repository.PurgeAsync(conversation, ct).ConfigureAwait(false);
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
    /// Who wrote the packet, its id, the conversation it belongs to and who becomes a reader of it (a <c>web/</c> message names
    /// both of its keys: the relay refuses radios there, so it can only be meant for a web app); false for what is not stored.
    /// </summary>
    private static bool TryRead(RelayPacket packet, out uint from, out uint id, out ConversationId conversation, out string[]? readers)
    {
        (from, id, conversation, readers) = (0, 0, null!, null);
        if (packet.Topic.StartsWith(WebTopic.Prefix, StringComparison.Ordinal)) return TryReadWeb(packet, out from, out id, out conversation, out readers);
        if (!MeshEnvelope.TryReadHeader(packet.Topic, packet.Payload.Span, out var header) || !header.Encrypted) return false;
        (from, id, conversation) = (header.From, header.Id, header.Conversation);
        if (conversation.IsDirect && packet.Source == RelayProperties.SourceWebProven && !TryFileByKeys(packet, header, out conversation)) return false;
        return true;
    }

    /// <summary>
    /// A PKI packet from a proven web session is filed by the key pair of the session's key and the <c>app-to</c> header, which
    /// must be a key whose node is the packet's <c>to</c>. Without such a header it is not stored.
    /// </summary>
    private static bool TryFileByKeys(RelayPacket packet, MeshEnvelopeHeader header, out ConversationId conversation)
    {
        conversation = null!;
        if (!packet.Properties.TryGetValue(AppHeaders.To, out var toText) || toText.Length != AppHeaders.MaxToLength || string.IsNullOrEmpty(packet.Key)) return false;
        byte[] to, sender;
        try { (to, sender) = (Convert.FromHexString(toText), Convert.FromBase64String(packet.Key)); }
        catch (FormatException) { return false; }
        if (to.Length != 32 || sender.Length != 32 || toText != Convert.ToHexStringLower(to)) return false;
        if (MeshNodeNumber.FromPublicKey(to) != header.To) return false;
        return TryDirectKeys(sender, to, out conversation);
    }

    /// <summary>The key-pair DM of two keys; false for two keys the mesh cannot address (one node number, or an unusable one).</summary>
    private static bool TryDirectKeys(byte[] a, byte[] b, out ConversationId conversation)
    {
        conversation = null!;
        var (nodeA, nodeB) = (MeshNodeNumber.FromPublicKey(a), MeshNodeNumber.FromPublicKey(b));
        if (nodeA == nodeB || !MeshNodeNumber.IsUsable(nodeA) || !MeshNodeNumber.IsUsable(nodeB)) return false;
        conversation = ConversationId.DirectKeys(a, b);
        return true;
    }

    /// <summary>
    /// A Direct text, mode, ack or reaction, from a proven session whose key is the topic's <c>from</c> (the relay stamps both, so a
    /// forged one never gets this far), under the key pair of its topic. Two keys with one node number, or a number no node has, name no DM.
    /// </summary>
    private static bool TryReadWeb(RelayPacket packet, out uint from, out uint id, out ConversationId conversation, out string[]? readers)
    {
        (from, id, conversation, readers) = (0, 0, null!, null);
        if (!WebTopic.TryParse(packet.Topic, out var topic) || topic.Kind is not (WebTopic.Text or WebTopic.Mode or WebTopic.Ack or WebTopic.React)) return false;
        if (!WebMessage.TryReadId(packet.Payload.Span, out id)) return false;
        if (packet.Source != RelayProperties.SourceWebProven || packet.Key != Convert.ToBase64String(topic.FromKey)) return false;
        from = topic.FromNode;
        readers = [Convert.ToBase64String(topic.FromKey), Convert.ToBase64String(topic.ToKey)];
        return TryDirectKeys(topic.FromKey, topic.ToKey, out conversation);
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

    /// <summary>From a logged-in radio, or a web session that proved a key an admin approved (the relay stamps <c>relay-key</c> itself).</summary>
    private async Task<bool> IsTrustedAsync(RelayPacket packet, CancellationToken ct)
    {
        if (packet.Source == RelayProperties.SourceRadio) return true;
        if (packet.Source != RelayProperties.SourceWebProven || string.IsNullOrEmpty(packet.Key)) return false;
        try { return await trusted.GetTrustAsync(packet.Key, ct).ConfigureAwait(false) >= TrustLevel.Approved; }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not check a packet's trust; storing it as untrusted.");
            return false;
        }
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
