using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.Push.Services;

/// <summary>Channel push leases and the channel keys they carry (docs/relay-services-plan.md §2 Push). Holds every rule.</summary>
public interface IPushLeaseService
{
    /// <summary>Adds (or repeats) a lease from a sealed upload; the key is stored with it.</summary>
    Task<PushResult<PushLeaseStatus>> AddAsync(PushLeaseBody body, string ownerKey, CancellationToken ct = default);

    /// <summary>The caller's push leases (conversation ids).</summary>
    Task<string[]> ListAsync(string ownerKey, CancellationToken ct = default);

    /// <summary>Removes every push lease of the caller (their own, not others'); channels left with none forget their key.</summary>
    Task<int> RemoveAllOfAsync(string ownerKey, CancellationToken ct = default);

    /// <summary>Turns the channel's notifications off for everyone: every push lease on it goes and its key is forgotten.</summary>
    Task<PushResult<PushLeaseStatus>> RemoveForEveryoneAsync(string conversation, string callerKey, CancellationToken ct = default);

    Task<PushAdminOverview> AdminOverviewAsync(CancellationToken ct = default);

    /// <summary>An admin clears one owner's lease, or every lease on the conversation.</summary>
    Task<PushResult<CountResponse>> AdminClearAsync(AdminClearLeaseBody body, CancellationToken ct = default);

    /// <summary>The last keeper of the conversation went: its leases go and its key is forgotten.</summary>
    Task OnUnkeptAsync(KeyedConversationId conversation, CancellationToken ct = default);

    /// <summary>At startup: drops the leases of channels no longer kept (nothing while History is disabled).</summary>
    Task PruneUnkeptAsync(CancellationToken ct = default);

    /// <summary>A revoked key's push leases go; a channel left with none stops alerting everyone.</summary>
    Task OnRevokedAsync(string key, CancellationToken ct = default);
}
