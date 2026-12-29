namespace RelayMessenger.Server.Services.Access.Storage;

/// <summary>
/// Where the admins' answers live (docs/relay-services-plan.md storage rules: async, <c>CancellationToken</c>). The rules (sides, pairing,
/// what replaces what) stay in the services, so a new repository cannot change behaviour.
/// </summary>
internal interface IApprovalRepository
{
    /// <summary>Every saved answer. The same list instance until one is saved.</summary>
    Task<IReadOnlyList<Decision>> GetAsync(CancellationToken ct = default);

    /// <summary>Replaces them all, at once or not at all: one answer can change others (a channel gains a side).</summary>
    Task SaveAsync(IReadOnlyList<Decision> decisions, CancellationToken ct = default);
}
