using Microsoft.Extensions.Logging;
using RelayMessenger.Server.Services.Common.Relay;
using RelayMessenger.Server.Services.Common.Trust;
using RelayMessenger.Server.Services.History.Services;
using RelayMessenger.Server.Services.History.Storage;
using RelayMessenger.Shared;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.History.Hosted;

/// <summary>
/// History's relay subscription (<c>msh/#</c>, read-only service account). Stores the encrypted <c>…/2/e/…</c> envelopes of
/// stored conversations with the relay's own time, nothing else: never a <c>decoded</c> (plaintext) packet, never a packet
/// without <c>relay-time-ms</c> (a second clock would break the client's unique relay times).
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

    public IReadOnlyList<string> TopicFilters { get; } = ["msh/#"];

    public async Task OnPacketAsync(RelayPacket packet, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(packet);
        if (packet.RelayTimeMs is not { } relayTime) return; // not stamped by the relay: not stored
        try
        {
            if (!MeshEnvelope.TryReadHeader(packet.Topic, packet.Payload.Span, out var header) || !header.Encrypted) return;
            var snapshot = await keepStore.GetAsync(ct).ConfigureAwait(false);
            if (!snapshot.IsBucketStored(header.Conversation)) return; // only kept channels and leased conversations are stored

            var isTrusted = await IsTrustedAsync(packet, ct).ConfigureAwait(false);
            var stamp = await NextStampAsync(relayTime, ct).ConfigureAwait(false);
            await repository.AddAsync(new StoredPacket(packet.Topic, packet.Payload.ToArray(), stamp, header.From, header.Id, header.Conversation, isTrusted), ct)
                .ConfigureAwait(false);
            if (Interlocked.Exchange(ref _storeDown, 0) == 1) logger.LogInformation("The store answers again; packets are stored.");
        }
        catch (StoreUnavailableException ex)
        {
            // Not stored and not tried again: history is best effort (docs/store-plan.md), and the mesh does not wait.
            if (Interlocked.Exchange(ref _storeDown, 1) == 0) logger.LogWarning("Packets are not being stored: {Reason}", ex.Message);
        }
        finally
        {
            relay.PacketSeen(relayTime); // after the packet is stored: "as of" never runs ahead of what is in the store
        }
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

    public Task OnAliveAsync(DateTimeOffset at, CancellationToken ct)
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

    /// <summary><c>max(relay time, newest stored + 1)</c>: unique and increasing even after a relay restart with its clock stepped back.</summary>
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
            next = Math.Max(relayTime, last + 1);
        } while (Interlocked.CompareExchange(ref _lastStamp, next, last) != last);
        return next;
    }
}
