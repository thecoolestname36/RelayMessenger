namespace RelayMessenger.Server.Services.Access.Storage;

/// <summary>
/// Where approved users live (docs/relay-services-plan.md storage rules: async, <c>CancellationToken</c>, query-shaped). The
/// first implementations are memory and a JSON file; rules (node binding, revoke fan-out) stay in the service, so a new
/// repository cannot change behaviour.
/// </summary>
internal interface IAccessRepository
{
    /// <summary>Everyone approved, oldest first.</summary>
    Task<IReadOnlyList<ApprovedUser>> GetApprovedAsync(CancellationToken ct = default);

    Task<ApprovedUser?> FindApprovedAsync(string key, CancellationToken ct = default);

    /// <summary>Adds the user. False when the key is already approved (nothing changes).</summary>
    Task<bool> AddApprovedAsync(ApprovedUser user, CancellationToken ct = default);

    /// <summary>Removes the key's approval. False when it was not approved.</summary>
    Task<bool> RemoveApprovedAsync(string key, CancellationToken ct = default);
}
