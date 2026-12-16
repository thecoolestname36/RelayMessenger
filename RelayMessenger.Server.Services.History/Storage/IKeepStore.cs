using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.History.Storage;

/// <summary>
/// Where History keeps what is kept and leased (<c>history.json</c>). Holds no secrets (public keys, node numbers, channel
/// names, times). Mutations are atomic and durable when they return; the rules (one key per bucket, caps, purge when the
/// last keeper goes) live in <see cref="Services.HistoryService"/>, so another store cannot change behaviour.
/// </summary>
public interface IKeepStore
{
    /// <summary>The current state; a later change does not alter a snapshot already returned.</summary>
    Task<KeepSnapshot> GetAsync(CancellationToken ct = default);

    /// <summary>Keeps a channel. False when it is already kept (or is not a channel).</summary>
    Task<bool> AddKeptAsync(KeyedConversationId channel, string byNode, long atMs, CancellationToken ct = default);

    /// <summary>False when it was not kept.</summary>
    Task<bool> RemoveKeptAsync(KeyedConversationId channel, CancellationToken ct = default);

    /// <summary>False when this owner already holds it.</summary>
    Task<bool> AddLeaseAsync(KeyedConversationId conversation, string ownerKey, long atMs, CancellationToken ct = default);

    /// <summary>Removes the leases matching the conversation (null = every conversation) and owner (null = every owner); returns them.</summary>
    Task<IReadOnlyList<Lease>> RemoveLeasesAsync(KeyedConversationId? conversation, string? ownerKey, CancellationToken ct = default);
}
