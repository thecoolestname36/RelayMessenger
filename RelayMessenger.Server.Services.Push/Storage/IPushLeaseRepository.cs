namespace RelayMessenger.Server.Services.Push.Storage;

/// <summary>
/// Push leases and the channel keys they carry (<c>push.json</c>). Query-shaped, async with cancellation, so a SQLite
/// implementation can reuse the contract tests; rules (a key goes with its last lease) live in the services. Conversations
/// are <c>KeyedConversationId</c> text forms.
/// </summary>
public interface IPushLeaseRepository
{
    /// <summary>Add-if-new on <c>(conversation, owner)</c>; false when it already existed.</summary>
    Task<bool> AddLeaseAsync(PushLease lease, CancellationToken ct = default);

    Task<int> CountByOwnerAsync(string ownerKey, CancellationToken ct = default);

    Task<IReadOnlyList<PushLease>> GetByOwnerAsync(string ownerKey, CancellationToken ct = default);

    Task<IReadOnlyList<PushLease>> GetByConversationAsync(string conversation, CancellationToken ct = default);

    Task<IReadOnlyList<PushLease>> GetAllAsync(CancellationToken ct = default);

    Task<bool> RemoveLeaseAsync(string conversation, string ownerKey, CancellationToken ct = default);

    /// <summary>Removes every lease of the owner; the conversations they were on.</summary>
    Task<IReadOnlyList<string>> RemoveByOwnerAsync(string ownerKey, CancellationToken ct = default);

    /// <summary>Removes every lease on the conversation; how many.</summary>
    Task<int> RemoveByConversationAsync(string conversation, CancellationToken ct = default);

    /// <summary>Distinct conversations that hold a lease.</summary>
    Task<IReadOnlyList<string>> GetLeasedConversationsAsync(CancellationToken ct = default);

    Task SetKeyAsync(string conversation, byte[] key, CancellationToken ct = default);

    Task<byte[]?> GetKeyAsync(string conversation, CancellationToken ct = default);

    /// <summary>Every stored key of a channel with this name (one per hash and key id).</summary>
    Task<IReadOnlyList<ChannelKeyEntry>> GetKeysByNameAsync(string name, CancellationToken ct = default);

    Task<bool> RemoveKeyAsync(string conversation, CancellationToken ct = default);
}
