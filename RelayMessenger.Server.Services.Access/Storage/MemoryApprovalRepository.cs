namespace RelayMessenger.Server.Services.Access.Storage;

/// <summary>
/// Answers in memory only (tests, and the base the file repository builds on). A change is saved first and seen in memory only after
/// that, so a failed save changes nothing and can be tried again. One caller saves at a time (<c>ApprovalService</c>).
/// </summary>
internal class MemoryApprovalRepository(IReadOnlyList<Decision> decisions) : IApprovalRepository
{
    private volatile IReadOnlyList<Decision> _decisions = decisions;

    public Task<IReadOnlyList<Decision>> GetAsync(CancellationToken ct = default) => Task.FromResult(_decisions);

    public Task SaveAsync(IReadOnlyList<Decision> decisions, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(decisions);
        ct.ThrowIfCancellationRequested();
        Persist(decisions);
        _decisions = decisions;
        return Task.CompletedTask;
    }

    /// <summary>Saves the whole list before a change takes effect; memory has nothing to do.</summary>
    protected virtual void Persist(IReadOnlyList<Decision> decisions) { }
}
