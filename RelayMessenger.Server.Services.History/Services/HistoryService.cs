using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RelayMessenger.Server.Services.Common.Access;
using RelayMessenger.Server.Services.Common.Hub;
using RelayMessenger.Server.Services.Common.Membership;
using RelayMessenger.Server.Services.History.Options;
using RelayMessenger.Server.Services.History.Storage;
using RelayMessenger.Shared;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.History.Services;

/// <summary>
/// History's rules (docs/relay-services-plan.md §2 History, docs/no-server-keys-plan.md §2.7), transport-free: stored = kept
/// (an admin) or leased (an approved user); a channel is its name, hash and key id, packets are filed per <c>(name, hash)</c>
/// bucket; one key per bucket; when the last keeper of a conversation goes its packets go at once. Who may read is
/// <see cref="IMembership"/>'s answer and nothing else.
/// <para>
/// RADIO SAFETY (fundamental): stored packets leave only in <see cref="PageAsync"/>'s answer, which becomes an HTTPS
/// response. Nothing here can publish to MQTT, and nothing hands a packet to the broker.
/// </para>
/// </summary>
public sealed class HistoryService(
    IOptions<HistoryOptions> options,
    IKeepStore keepStore,
    IHistoryRepository repository,
    HistoryRelayState relay,
    IMembership membership,
    IHubNotifier hub,
    IAccessRequestLookup requests,
    TimeProvider time,
    ILogger<HistoryService> logger) : IHistoryService
{
    private readonly SemaphoreSlim _writes = new(1, 1); // keep, lease and purge changes are checked and made one at a time

    private volatile bool _untidy = true; // the repository may hold buckets nobody keeps: one from before this start, or a purge that failed

    private bool Enabled => options.Value.Enabled;

    private long NowMs => time.GetUtcNow().ToUnixTimeMilliseconds();

    // ---- Sync, status, page ----

    public async Task<HistoryResult<HistorySyncResponse>> SyncAsync(HistoryCaller caller, HistorySyncRequest request, CancellationToken ct = default)
    {
        if (!Enabled || relay.RelayTimeAt(time.GetUtcNow()) is not { } relayNow) return HistoryResult<HistorySyncResponse>.Fail(HistoryFailures.NotReady);
        if (request.Conversations is null || request.Conversations.Length > ServicesLimits.MaxConversations)
            return HistoryResult<HistorySyncResponse>.Fail(HistoryFailures.BadRequest("Too many conversations."));

        var snapshot = await keepStore.GetAsync(ct).ConfigureAwait(false);
        var asked = new List<KeyedConversationId>();
        var seen = new HashSet<KeyedConversationId>();
        foreach (var entry in request.Conversations)
        {
            // An entry that does not parse, or that the caller is not a member of, is skipped: one stale entry must not cut a
            // device off from all history.
            if (!TryMember(caller, entry, out var id)) { logger.LogDebug("history sync: skipped an entry that does not parse or is not the caller's."); continue; }
            if (seen.Add(id)) asked.Add(id);
        }
        // Every stored DM that names the caller's key, for any proven identity: a recipient with no thread must still load it.
        var directs = snapshot.StoredDirects(caller.KeyBytes);
        foreach (var dm in directs)
            if (seen.Add(dm)) asked.Add(dm);

        var statuses = await StatusesAsync(caller, snapshot, asked, ct).ConfigureAwait(false);
        try
        {
            // Asked every time: a store that restarted is empty and starts a new epoch, now.
            var epoch = await repository.GetOrSetEpochAsync(relayNow, ct).ConfigureAwait(false);
            // A reader before it can ask for a page: nothing of these DMs goes until its own cursor passes it.
            var joins = directs.SelectMany(BucketsOf).Select(b => new CursorMove(b, 0)).ToArray();
            if (joins.Length > 0) await repository.SetCursorsAsync(caller.Key, joins, ct).ConfigureAwait(false);
            return HistoryResult<HistorySyncResponse>.Ok(new HistorySyncResponse(statuses, epoch));
        }
        catch (StoreUnavailableException) { return HistoryResult<HistorySyncResponse>.Fail(HistoryFailures.NotReady); }
    }

    public async Task<HistoryResult<HistoryStatusResponse>> StatusAsync(HistoryCaller caller, HistoryStatusRequest request, CancellationToken ct = default)
    {
        if (!Enabled) return HistoryResult<HistoryStatusResponse>.Fail(HistoryFailures.NotReady);
        if (request.Conversations is null || request.Conversations.Length > ServicesLimits.MaxConversations)
            return HistoryResult<HistoryStatusResponse>.Fail(HistoryFailures.BadRequest("Too many conversations."));
        var snapshot = await keepStore.GetAsync(ct).ConfigureAwait(false);
        var asked = new List<KeyedConversationId>();
        foreach (var entry in request.Conversations)
            if (TryMember(caller, entry, out var id) && !asked.Contains(id)) asked.Add(id);
        return HistoryResult<HistoryStatusResponse>.Ok(new HistoryStatusResponse(await StatusesAsync(caller, snapshot, asked, ct).ConfigureAwait(false)));
    }

    public async Task<HistoryResult<HistoryPageResponse>> PageAsync(HistoryCaller caller, HistoryPageRequest request, CancellationToken ct = default)
    {
        if (!Enabled || relay.RelayTimeAt(time.GetUtcNow()) is null) return HistoryResult<HistoryPageResponse>.Fail(HistoryFailures.NotReady);
        if (request.Conversations is null || request.Conversations.Length > ServicesLimits.MaxConversations
            || request.Limit is < 1 or > ServicesLimits.MaxPageLimit || request.After < 0 || request.Before < request.After)
            return HistoryResult<HistoryPageResponse>.Fail(HistoryFailures.BadRequest("Malformed page request."));

        // The page is stateless, so every conversation is checked here: the caller must be a member of each (a request with one
        // it is not a member of is refused as a whole, not skipped: our client never asks for one), and it is served only
        // while that exact conversation is stored. A DM reads both of its buckets.
        var snapshot = await keepStore.GetAsync(ct).ConfigureAwait(false);
        var sources = new Dictionary<ConversationId, PageSource>();
        foreach (var entry in request.Conversations)
        {
            if (entry is null || !KeyedConversationId.TryParse(entry.Id, out var id))
                return HistoryResult<HistoryPageResponse>.Fail(HistoryFailures.BadRequest("A conversation id does not parse."));
            if (!membership.IsMember(caller.KeyBytes, id, entry.Proof)) return HistoryResult<HistoryPageResponse>.Fail(HistoryFailures.Forbidden);
            if (!snapshot.IsStored(id)) continue; // not kept (any more): nothing to serve
            var from = Math.Max(request.After, entry.FromMs ?? 0);
            sources.TryAdd(id.Bucket, new PageSource(id.Bucket, from));
            if (id.Bucket.NodeBucket is { } nodes) sources.TryAdd(nodes, new PageSource(nodes, from));
        }

        // Read the as-of time first: a packet stored after it has a later relay time, so a client never closes a hole too early.
        var asOf = relay.AsOfMs;
        PageResult page;
        try
        {
            page = sources.Count == 0
                ? new PageResult([], false)
                : await repository.GetPageAsync(sources.Values.ToArray(), request.Before, request.Limit, ct).ConfigureAwait(false);
        }
        catch (StoreUnavailableException) { return HistoryResult<HistoryPageResponse>.Fail(HistoryFailures.NotReady); }
        long? nextBefore = page.More && page.Packets.Count > 0 ? page.Packets[^1].RelayTimeMs - 1 : null;
        var packets = page.Packets.Select(p => new HistoryPacket(p.Topic, p.Payload, p.RelayTimeMs)).ToArray();
        return HistoryResult<HistoryPageResponse>.Ok(new HistoryPageResponse(packets, page.More, asOf, nextBefore));
    }

    public async Task<HistoryResult<bool>> SetCursorsAsync(HistoryCaller caller, HistoryCursorsRequest request, CancellationToken ct = default)
    {
        if (!Enabled || relay.RelayTimeAt(time.GetUtcNow()) is null) return HistoryResult<bool>.Fail(HistoryFailures.NotReady);
        if (request.Cursors is null || request.Cursors.Length > ServicesLimits.MaxConversations)
            return HistoryResult<bool>.Fail(HistoryFailures.BadRequest("Malformed cursor request."));

        // Checked as a whole before anything moves: our client only ever sends its own DMs.
        var asked = new List<(KeyedConversationId Id, long UpToMs)>(request.Cursors.Length);
        foreach (var entry in request.Cursors)
        {
            if (entry is null || entry.UpToMs < 0 || !KeyedConversationId.TryParse(entry.Conversation, out var id) || !id.IsDirect)
                return HistoryResult<bool>.Fail(HistoryFailures.BadRequest("A cursor names no DM."));
            if (!membership.IsMember(caller.KeyBytes, id, null)) return HistoryResult<bool>.Fail(HistoryFailures.Forbidden);
            asked.Add((id, entry.UpToMs));
        }

        var snapshot = await keepStore.GetAsync(ct).ConfigureAwait(false);
        var moves = asked.Where(a => snapshot.IsStored(a.Id)) // a DM that is not stored has nothing to delete
            .SelectMany(a => BucketsOf(a.Id).Select(b => new CursorMove(b, a.UpToMs)))
            .ToArray();
        if (moves.Length == 0) return HistoryResult<bool>.Ok(true);
        try { await repository.SetCursorsAsync(caller.Key, moves, ct).ConfigureAwait(false); }
        catch (StoreUnavailableException) { return HistoryResult<bool>.Fail(HistoryFailures.NotReady); }
        return HistoryResult<bool>.Ok(true);
    }

    /// <summary>A DM's buckets: its key pair, and the node pair of what a radio or an unproven session sent.</summary>
    private static IEnumerable<ConversationId> BucketsOf(KeyedConversationId dm)
    {
        yield return dm.Bucket;
        if (dm.Bucket.NodeBucket is { } nodes) yield return nodes;
    }

    /// <summary>The entry parses and the caller is a member of it (<see cref="IMembership"/>).</summary>
    private bool TryMember(HistoryCaller caller, ConversationProof? entry, out KeyedConversationId id)
    {
        id = null!;
        return entry is not null && KeyedConversationId.TryParse(entry.Id, out id) && membership.IsMember(caller.KeyBytes, id, entry.Proof);
    }

    private async Task<HistoryStatus[]> StatusesAsync(HistoryCaller caller, KeepSnapshot snapshot, IReadOnlyList<KeyedConversationId> conversations, CancellationToken ct)
    {
        AccessRequestState? request = null;
        try { request = await requests.GetAsync(caller.Key, ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException) { logger.LogWarning(ex, "Could not read the access request of a key."); }
        return conversations.Select(c => StatusOf(snapshot, c, caller.Key, request)).ToArray();
    }

    private static HistoryStatus StatusOf(KeepSnapshot snapshot, KeyedConversationId c, string? key, AccessRequestState? request)
    {
        var text = c.ToString();
        var asked = request is not null && request.Subject == text ? request.State : null;
        return new HistoryStatus(text, snapshot.IsStored(c), snapshot.IsKept(c), key is not null && snapshot.HasLease(c, key), asked);
    }

    // ---- Leases ----

    public async Task<HistoryResult<LeaseListResponse>> ListLeasesAsync(HistoryCaller caller, CancellationToken ct = default)
    {
        if (!Enabled) return HistoryResult<LeaseListResponse>.Fail(HistoryFailures.NotReady);
        var snapshot = await keepStore.GetAsync(ct).ConfigureAwait(false);
        return HistoryResult<LeaseListResponse>.Ok(new LeaseListResponse(snapshot.LeasesOf(caller.Key).Select(c => c.ToString()).ToArray()));
    }

    public async Task<HistoryResult<HistoryStatus>> AddLeaseAsync(HistoryCaller caller, LeaseBody body, CancellationToken ct = default)
    {
        if (!Enabled) return HistoryResult<HistoryStatus>.Fail(HistoryFailures.NotReady);
        if (!KeyedConversationId.TryParse(body.Conversation, out var id)) return HistoryResult<HistoryStatus>.Fail(HistoryFailures.BadRequest("The conversation does not parse."));
        if (id.IsKeyless) return HistoryResult<HistoryStatus>.Fail(HistoryFailures.Keyless);
        if (!membership.IsMember(caller.KeyBytes, id, body.Proof)) return HistoryResult<HistoryStatus>.Fail(HistoryFailures.Forbidden);

        await _writes.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var snapshot = await keepStore.GetAsync(ct).ConfigureAwait(false);
            if (!snapshot.HasLease(id, caller.Key))
            {
                if (snapshot.LeaseCount(caller.Key) >= ServicesLimits.MaxLeasesPerIdentity) return HistoryResult<HistoryStatus>.Fail(HistoryFailures.Busy);
                if (snapshot.IsBucketTakenByAnotherKey(id)) return HistoryResult<HistoryStatus>.Fail(HistoryFailures.NameTaken);
                await keepStore.AddLeaseAsync(id, caller.Key, NowMs, ct).ConfigureAwait(false);
                await NudgeAsync([id]).ConfigureAwait(false);
                snapshot = await keepStore.GetAsync(ct).ConfigureAwait(false);
            }
            return HistoryResult<HistoryStatus>.Ok(await StatusForAsync(caller, snapshot, id, ct).ConfigureAwait(false));
        }
        finally { _writes.Release(); }
    }

    public async Task<HistoryResult<HistoryStatus>> RemoveLeaseAsync(HistoryCaller caller, string conversation, CancellationToken ct = default)
    {
        if (!Enabled) return HistoryResult<HistoryStatus>.Fail(HistoryFailures.NotReady);
        if (!KeyedConversationId.TryParse(conversation, out var id)) return HistoryResult<HistoryStatus>.Fail(HistoryFailures.BadRequest("The conversation does not parse."));
        await _writes.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var removed = await keepStore.RemoveLeasesAsync(id, caller.Key, ct).ConfigureAwait(false);
            await AfterRemovalAsync(removed.Select(l => l.Conversation)).ConfigureAwait(false);
            // Only a holder of the lease was a member when it was added: anyone else is told nothing about the conversation.
            if (removed.Count == 0) return HistoryResult<HistoryStatus>.Ok(new HistoryStatus(id.ToString(), false, false));
            var snapshot = await keepStore.GetAsync(ct).ConfigureAwait(false);
            return HistoryResult<HistoryStatus>.Ok(await StatusForAsync(caller, snapshot, id, ct).ConfigureAwait(false));
        }
        finally { _writes.Release(); }
    }

    public async Task<HistoryResult<CountResponse>> RemoveAllLeasesAsync(HistoryCaller caller, CancellationToken ct = default)
    {
        if (!Enabled) return HistoryResult<CountResponse>.Fail(HistoryFailures.NotReady);
        await _writes.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var removed = await keepStore.RemoveLeasesAsync(null, caller.Key, ct).ConfigureAwait(false);
            await AfterRemovalAsync(removed.Select(l => l.Conversation)).ConfigureAwait(false);
            return HistoryResult<CountResponse>.Ok(new CountResponse(removed.Count));
        }
        finally { _writes.Release(); }
    }

    // Also while History is disabled: the leases must not be there when it is enabled again.
    public async Task OnRevokedAsync(string key, CancellationToken ct = default)
    {
        await _writes.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var removed = await keepStore.RemoveLeasesAsync(null, key, ct).ConfigureAwait(false);
            await AfterRemovalAsync(removed.Select(l => l.Conversation)).ConfigureAwait(false);
            logger.LogInformation("A key was revoked: {Count} lease(s) removed.", removed.Count);
        }
        finally { _writes.Release(); }
    }

    // ---- Admin ----

    public async Task<HistoryResult<HistoryAdminOverview>> OverviewAsync(CancellationToken ct = default)
    {
        if (!Enabled) return HistoryResult<HistoryAdminOverview>.Fail(HistoryFailures.NotReady);
        var snapshot = await keepStore.GetAsync(ct).ConfigureAwait(false);
        HistoryUsage usage;
        try { usage = await repository.GetUsageAsync(ct).ConfigureAwait(false); }
        catch (StoreUnavailableException) { return HistoryResult<HistoryAdminOverview>.Fail(HistoryFailures.NotReady); }
        var keptEntries = snapshot.Kept.Select(k => new KeptChannelEntry(k.Conversation.ToString(), k.By, k.AtMs)).ToArray();
        var usageEntries = usage.Buckets.Select(b => new StorageUsageEntry(b.Bucket.ToString(), b.Packets, b.Untrusted, b.OldestMs, b.NewestMs)).ToArray();
        var leases = snapshot.Leases
            .Select(l => new LeaseEntry(l.Conversation.ToString(), HistoryKeys.Node(HistoryKeys.NodeOf(l.OwnerKey)), l.OwnerKey, l.AtMs))
            .ToArray();
        return HistoryResult<HistoryAdminOverview>.Ok(new HistoryAdminOverview(usage.MaxPackets, usage.Total, keptEntries, usageEntries, leases));
    }

    public async Task<HistoryResult<HistoryStatus>> KeepAsync(HistoryCaller admin, AdminKeepBody body, CancellationToken ct = default)
    {
        if (!Enabled) return HistoryResult<HistoryStatus>.Fail(HistoryFailures.NotReady);
        // Only channels can be kept (a DM is stored through leases).
        if (!KeyedConversationId.TryParse(body.Conversation, out var id) || id.IsDirect) return HistoryResult<HistoryStatus>.Fail(HistoryFailures.BadRequest("Only a channel can be kept."));
        if (id.IsKeyless) return HistoryResult<HistoryStatus>.Fail(HistoryFailures.Keyless);
        // The certificate must verify for the member key it names: the admin's own, or that of the request the admin answers.
        var memberKey = HistoryKeys.Normalize(body.MemberKey);
        if (memberKey is null) return HistoryResult<HistoryStatus>.Fail(HistoryFailures.BadRequest("The member key does not parse."));
        if (!membership.IsMember(Convert.FromBase64String(memberKey), id, body.Proof)) return HistoryResult<HistoryStatus>.Fail(HistoryFailures.WrongKey);
        var adminNode = HistoryKeys.Node(HistoryKeys.NodeOf(admin.Key));

        await _writes.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var snapshot = await keepStore.GetAsync(ct).ConfigureAwait(false);
            if (!snapshot.IsKept(id))
            {
                if (snapshot.IsBucketTakenByAnotherKey(id)) return HistoryResult<HistoryStatus>.Fail(HistoryFailures.NameTaken);
                await keepStore.AddKeptAsync(id, adminNode, NowMs, ct).ConfigureAwait(false);
                logger.LogInformation("Admin {Node} keeps {Channel}.", adminNode, id);
                await NudgeAsync([id]).ConfigureAwait(false);
                snapshot = await keepStore.GetAsync(ct).ConfigureAwait(false);
            }
            return HistoryResult<HistoryStatus>.Ok(await StatusForAsync(admin, snapshot, id, ct).ConfigureAwait(false));
        }
        finally { _writes.Release(); }
    }

    public async Task<HistoryResult<HistoryStatus>> UnkeepAsync(HistoryCaller admin, string conversation, CancellationToken ct = default)
    {
        if (!Enabled) return HistoryResult<HistoryStatus>.Fail(HistoryFailures.NotReady);
        if (!KeyedConversationId.TryParse(conversation, out var id) || id.IsDirect) return HistoryResult<HistoryStatus>.Fail(HistoryFailures.BadRequest("Only a channel can be unkept."));
        await _writes.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (await keepStore.RemoveKeptAsync(id, ct).ConfigureAwait(false))
            {
                logger.LogInformation("Admin {Node} unkeeps {Channel}.", HistoryKeys.Node(HistoryKeys.NodeOf(admin.Key)), id);
                await AfterRemovalAsync([id]).ConfigureAwait(false);
            }
            var snapshot = await keepStore.GetAsync(ct).ConfigureAwait(false);
            return HistoryResult<HistoryStatus>.Ok(await StatusForAsync(admin, snapshot, id, ct).ConfigureAwait(false));
        }
        finally { _writes.Release(); }
    }

    public async Task<HistoryResult<CountResponse>> PurgeAsync(string? conversation, CancellationToken ct = default)
    {
        if (!Enabled) return HistoryResult<CountResponse>.Fail(HistoryFailures.NotReady);
        ConversationId[]? buckets = null;
        if (!string.IsNullOrEmpty(conversation))
        {
            if (!KeyedConversationId.TryParse(conversation, out var id)) return HistoryResult<CountResponse>.Fail(HistoryFailures.BadRequest("The conversation does not parse."));
            buckets = id.Bucket.NodeBucket is { } nodes ? [id.Bucket, nodes] : [id.Bucket]; // a DM's packets are in both of its buckets
        }
        await _writes.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var removed = 0;
            if (buckets is null) removed = await repository.PurgeAsync(null, ct).ConfigureAwait(false);
            else foreach (var bucket in buckets) removed += await repository.PurgeAsync(bucket, ct).ConfigureAwait(false);
            var snapshot = await keepStore.GetAsync(ct).ConfigureAwait(false);
            var affected = buckets is null
                ? snapshot.Kept.Select(k => k.Conversation).Concat(snapshot.Leases.Select(l => l.Conversation)).Distinct().ToList()
                : buckets.SelectMany(snapshot.StoredIn).Distinct().ToList();
            await NudgeAsync(affected).ConfigureAwait(false);
            logger.LogInformation("Admin purged {Target}: {Count} packets.", buckets is null ? "everything" : conversation, removed);
            return HistoryResult<CountResponse>.Ok(new CountResponse(removed));
        }
        catch (StoreUnavailableException) { return HistoryResult<CountResponse>.Fail(HistoryFailures.NotReady); }
        finally { _writes.Release(); }
    }

    public async Task<HistoryResult<CountResponse>> ClearLeaseAsync(string conversation, string? key, CancellationToken ct = default)
    {
        if (!Enabled) return HistoryResult<CountResponse>.Fail(HistoryFailures.NotReady);
        if (!KeyedConversationId.TryParse(conversation, out var id)) return HistoryResult<CountResponse>.Fail(HistoryFailures.BadRequest("The conversation does not parse."));
        string? owner = null;
        if (!string.IsNullOrEmpty(key) && (owner = HistoryKeys.Normalize(key)) is null) return HistoryResult<CountResponse>.Fail(HistoryFailures.BadRequest("The key does not parse."));
        await _writes.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var removed = await keepStore.RemoveLeasesAsync(id, owner, ct).ConfigureAwait(false);
            await AfterRemovalAsync(removed.Select(l => l.Conversation)).ConfigureAwait(false);
            logger.LogInformation("Admin cleared {Count} lease(s) on {Conversation}.", removed.Count, id);
            return HistoryResult<CountResponse>.Ok(new CountResponse(removed.Count));
        }
        finally { _writes.Release(); }
    }

    // ---- A repository in another process ----

    public async Task TidyAsync(CancellationToken ct = default)
    {
        if (!_untidy) return;
        await _writes.WaitAsync(ct).ConfigureAwait(false); // no keep can be added between reading what is kept and deleting the rest
        try
        {
            var snapshot = await keepStore.GetAsync(ct).ConfigureAwait(false);
            var usage = await repository.GetUsageAsync(ct).ConfigureAwait(false);
            foreach (var bucket in usage.Buckets.Select(b => b.Bucket).Where(b => !snapshot.IsBucketStored(b)))
            {
                var removed = await repository.PurgeAsync(bucket, ct).ConfigureAwait(false);
                logger.LogInformation("Deleted {Count} packets of {Bucket}, which nobody keeps.", removed, bucket);
            }
            _untidy = false;
        }
        catch (StoreUnavailableException) { } // still untidy: the next call tries again
        finally { _writes.Release(); }
    }

    // ---- Shared ----

    private async Task<HistoryStatus> StatusForAsync(HistoryCaller caller, KeepSnapshot snapshot, KeyedConversationId id, CancellationToken ct)
        => (await StatusesAsync(caller, snapshot, [id], ct).ConfigureAwait(false))[0];

    /// <summary>
    /// After keeps or leases were removed (caller holds the write lock): a bucket nothing keeps any more is purged at once (a
    /// DM's key-pair bucket, and its node-pair bucket only when no other stored DM maps to it), and each affected conversation
    /// is announced to the hub. The store has changed by now, so nothing here follows the request's token.
    /// </summary>
    private async Task AfterRemovalAsync(IEnumerable<KeyedConversationId> conversations)
    {
        var affected = conversations.Distinct().ToList();
        if (affected.Count == 0) return;
        var snapshot = await keepStore.GetAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            foreach (var bucket in affected.SelectMany(c => c.Bucket.NodeBucket is { } nodes ? new[] { c.Bucket, nodes } : [c.Bucket]).Distinct())
                if (!snapshot.IsBucketStored(bucket)) await repository.PurgeAsync(bucket, CancellationToken.None).ConfigureAwait(false);
        }
        catch (StoreUnavailableException ex)
        {
            _untidy = true; // the removal stands; TidyAsync deletes the packets when the store answers again
            logger.LogWarning("Packets nobody keeps any more are still to be deleted: {Reason}", ex.Message);
        }
        await NudgeAsync(affected).ConfigureAwait(false);
    }

    /// <summary>
    /// A status changed (keep, unkeep, lease, purge) and is stored: a nudge per conversation, never per packet, and never with
    /// the request's token. A failing hub never fails the change.
    /// </summary>
    private async Task NudgeAsync(IEnumerable<KeyedConversationId> conversations)
    {
        foreach (var c in conversations.Distinct())
        {
            try { await hub.StatusChangedAsync(c, CancellationToken.None).ConfigureAwait(false); }
            catch (Exception ex) { logger.LogWarning(ex, "Could not announce a status change of {Conversation}.", c); }
        }
    }
}
