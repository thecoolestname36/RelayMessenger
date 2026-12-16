namespace RelayMessenger.Server.Services.Access.Storage;

/// <summary>
/// Approved users in memory only (tests, and the base the file repository builds on). A change is saved first and seen in
/// memory only after that, so a failed save changes nothing and can be tried again.
/// </summary>
internal class MemoryAccessRepository : IAccessRepository
{
    private readonly object _gate = new();
    private readonly SemaphoreSlim _change = new(1, 1); // one change at a time, its save included
    private List<ApprovedUser> _approved = [];

    protected void Seed(IEnumerable<ApprovedUser> users)
    {
        lock (_gate)
            foreach (var user in users)
                if (!_approved.Exists(a => a.Key == user.Key)) _approved.Add(user);
    }

    public Task<IReadOnlyList<ApprovedUser>> GetApprovedAsync(CancellationToken ct = default)
    {
        lock (_gate) return Task.FromResult<IReadOnlyList<ApprovedUser>>(_approved.OrderBy(a => a.AtMs).ToArray());
    }

    public Task<ApprovedUser?> FindApprovedAsync(string key, CancellationToken ct = default)
    {
        lock (_gate) return Task.FromResult(_approved.Find(a => a.Key == key));
    }

    public async Task<bool> AddApprovedAsync(ApprovedUser user, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(user);
        return await ChangeAsync(now => now.Exists(a => a.Key == user.Key) ? null : [.. now, user], ct);
    }

    public Task<bool> RemoveApprovedAsync(string key, CancellationToken ct = default)
        => ChangeAsync(now => now.Exists(a => a.Key == key) ? now.FindAll(a => a.Key != key) : null, ct);

    /// <param name="next">The list after the change, or null when there is nothing to change. Never alters the one it gets.</param>
    private async Task<bool> ChangeAsync(Func<List<ApprovedUser>, List<ApprovedUser>?> next, CancellationToken ct)
    {
        await _change.WaitAsync(ct);
        try
        {
            List<ApprovedUser> now;
            lock (_gate) now = _approved;
            if (next(now) is not { } changed) return false;
            await PersistAsync(changed); // not cancellable: a caller that goes away must not leave half a change
            lock (_gate) _approved = changed;
            return true;
        }
        finally { _change.Release(); }
    }

    /// <summary>Saves the whole list before a change takes effect; memory has nothing to do.</summary>
    protected virtual Task PersistAsync(IReadOnlyList<ApprovedUser> approved) => Task.CompletedTask;
}
