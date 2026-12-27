using Microsoft.Extensions.Logging;
using RelayMessenger.Server.Services.History.Storage;
using RelayMessenger.Shared;

namespace RelayMessenger.Server.Services.History.Services;

/// <summary>
/// Deletes what is kept of conversations that are approved no longer, and knows when something may be left: from before this process
/// started, or because the store did not answer. It does not ask what is approved, because Access, which knows, asks the rule that uses
/// this (<see cref="HistoryApprovalRule"/>).
/// </summary>
public sealed class HistoryCleanup(IHistoryRepository repository, ChannelMembers members, ILogger<HistoryCleanup> logger)
{
    private long _noted = 1; // how often something may have been left; a start counts
    private long _done;      // ... of which a pass has taken care

    private bool IsDue => Interlocked.Read(ref _done) != Interlocked.Read(ref _noted);

    /// <summary>
    /// Deletes everything of these buckets at once. A store that does not answer fails nothing: <see cref="TidyAsync"/> deletes them when it
    /// is back. The approval is gone by now, so this follows no caller's token.
    /// </summary>
    public async Task DeleteAsync(IEnumerable<ConversationId> buckets)
    {
        try
        {
            foreach (var bucket in buckets) await repository.PurgeAsync(bucket, CancellationToken.None).ConfigureAwait(false);
        }
        catch (StoreUnavailableException ex)
        {
            Interlocked.Increment(ref _noted);
            logger.LogWarning("Packets that are approved no longer are still to be deleted: {Reason}", ex.Message);
        }
    }

    /// <summary>
    /// After something was written into these buckets, which <paramref name="before"/> said were approved: an approval that went meanwhile
    /// has had its deletion already, so what was just written goes too.
    /// </summary>
    public async Task AfterWriteAsync(ApprovedHistory approved, HistoryIndex before, IEnumerable<ConversationId> buckets)
    {
        var now = await approved.GetAsync(CancellationToken.None).ConfigureAwait(false);
        if (!ReferenceEquals(now, before)) await DeleteAsync(buckets.Where(b => !now.Owns(b))).ConfigureAwait(false);
    }

    /// <summary>Deletes every bucket that nothing approved owns, if any may be left; tried again at the next call when the store does not answer.</summary>
    public async Task TidyAsync(ApprovedHistory approved, CancellationToken ct = default)
    {
        if (!IsDue) return;
        var noted = Interlocked.Read(ref _noted);
        try
        {
            // First what is there, then what is approved: a conversation approved in between is then never taken for a leftover.
            var usage = await repository.GetUsageAsync(ct).ConfigureAwait(false);
            var index = await approved.GetAsync(ct).ConfigureAwait(false);
            members.Keep(index);
            foreach (var bucket in usage.Buckets.Select(b => b.Bucket).Where(b => !index.Owns(b)))
            {
                var removed = await repository.PurgeAsync(bucket, ct).ConfigureAwait(false);
                logger.LogInformation("Deleted {Count} packets of {Bucket}, which is not approved for history.", removed, bucket);
            }
            Interlocked.Exchange(ref _done, noted);
        }
        catch (StoreUnavailableException) { }
    }

    /// <summary>
    /// Whether these buckets can be stored into from now on: the store answers, and none of them holds anything that was to be deleted.
    /// <see cref="TidyAsync"/> has that done in a moment.
    /// </summary>
    public async Task<bool> IsReadyForAsync(IReadOnlyCollection<ConversationId> buckets, CancellationToken ct = default)
    {
        try
        {
            var usage = await repository.GetUsageAsync(ct).ConfigureAwait(false);
            return !IsDue || !usage.Buckets.Any(b => buckets.Contains(b.Bucket));
        }
        catch (StoreUnavailableException) { return false; }
    }
}
