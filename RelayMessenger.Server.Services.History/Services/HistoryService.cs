using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RelayMessenger.Server.Services.Common.Access;
using RelayMessenger.Server.Services.Common.Hub;
using RelayMessenger.Server.Services.History.Options;
using RelayMessenger.Server.Services.History.Storage;
using RelayMessenger.Shared;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.History.Services;

/// <summary>
/// History's rules (docs/relay-services-plan.md §2 History), transport-free: stored = kept (an admin) or leased (an approved
/// user); a channel is its name, hash and key id, packets are filed per <c>(name, hash)</c> bucket; one key per bucket;
/// when the last keeper of a conversation goes its packets go at once.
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
    KeptConversations kept,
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
        foreach (var text in request.Conversations)
        {
            // An entry that does not parse, or a DM without the caller's node, is skipped: one stale entry (a DM id from an
            // old key) must not cut a device off from all history.
            if (!KeyedConversationId.TryParse(text, out var id)) { logger.LogDebug("history sync: skipped an unparseable id '{Id}'.", text); continue; }
            if (id.IsDirect && !id.Includes(caller.Node)) { logger.LogDebug("history sync: skipped {Id}, a DM without the token's node.", id); continue; }
            if (seen.Add(id)) asked.Add(id);
        }
        // Every kept DM with the caller's node, for any proven identity: a recipient with no thread must still load it.
        foreach (var dm in snapshot.StoredDirects(caller.Node))
            if (seen.Add(dm)) asked.Add(dm);

        var statuses = await StatusesAsync(caller, snapshot, asked, ct).ConfigureAwait(false);
        // Asked every time: a store that restarted is empty and starts a new epoch, now.
        try { return HistoryResult<HistorySyncResponse>.Ok(new HistorySyncResponse(statuses, await repository.GetOrSetEpochAsync(relayNow, ct).ConfigureAwait(false))); }
        catch (StoreUnavailableException) { return HistoryResult<HistorySyncResponse>.Fail(HistoryFailures.NotReady); }
    }

    public async Task<HistoryResult<HistoryStatusResponse>> StatusAsync(HistoryCaller caller, HistoryStatusRequest request, CancellationToken ct = default)
    {
        if (!Enabled) return HistoryResult<HistoryStatusResponse>.Fail(HistoryFailures.NotReady);
        if (request.Conversations is null || request.Conversations.Length > ServicesLimits.MaxConversations)
            return HistoryResult<HistoryStatusResponse>.Fail(HistoryFailures.BadRequest("Too many conversations."));
        var snapshot = await keepStore.GetAsync(ct).ConfigureAwait(false);
        var asked = request.Conversations
            .Select(t => KeyedConversationId.TryParse(t, out var id) ? id : null)
            .Where(id => id is not null && (!id.IsDirect || id.Includes(caller.Node)))
            .Distinct()
            .ToList();
        return HistoryResult<HistoryStatusResponse>.Ok(new HistoryStatusResponse(await StatusesAsync(caller, snapshot, asked!, ct).ConfigureAwait(false)));
    }

    public async Task<HistoryResult<HistoryPageResponse>> PageAsync(HistoryCaller caller, HistoryPageRequest request, CancellationToken ct = default)
    {
        if (!Enabled || relay.RelayTimeAt(time.GetUtcNow()) is null) return HistoryResult<HistoryPageResponse>.Fail(HistoryFailures.NotReady);
        if (request.Conversations is null || request.Conversations.Length > ServicesLimits.MaxConversations
            || request.Limit is < 1 or > ServicesLimits.MaxPageLimit || request.After < 0 || request.Before < request.After)
            return HistoryResult<HistoryPageResponse>.Fail(HistoryFailures.BadRequest("Malformed page request."));

        // The page is stateless, so every conversation is checked here: a DM only if it includes the token's node (a foreign
        // DM is refused as a whole, not skipped: our client never asks for one), a channel only while its exact key id is kept.
        var snapshot = await keepStore.GetAsync(ct).ConfigureAwait(false);
        var sources = new Dictionary<ConversationId, PageSource>();
        foreach (var entry in request.Conversations)
        {
            if (entry is null || !KeyedConversationId.TryParse(entry.Id, out var id))
                return HistoryResult<HistoryPageResponse>.Fail(HistoryFailures.BadRequest("A conversation id does not parse."));
            if (id.IsDirect && !id.Includes(caller.Node)) return HistoryResult<HistoryPageResponse>.Fail(HistoryFailures.Forbidden);
            if (!snapshot.IsStored(id)) continue; // not kept (any more): nothing to serve
            sources.TryAdd(id.Bucket, new PageSource(id.Bucket, Math.Max(request.After, entry.FromMs ?? 0)));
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
        // Where the next page starts is counted over what was read, before the key check below: a device must be able to go on
        // past packets it may not have, also from a page that comes out empty.
        long? nextBefore = page.More && page.Packets.Count > 0 ? page.Packets[^1].RelayTimeMs - 1 : null;
        var callerKey = Convert.ToHexStringLower(Convert.FromBase64String(caller.Key));
        var packets = page.Packets.Where(p => MayRead(p, callerKey)).Select(p => new HistoryPacket(p.Topic, p.Payload, p.RelayTimeMs)).ToArray();
        return HistoryResult<HistoryPageResponse>.Ok(new HistoryPageResponse(packets, page.More, asOf, nextBefore));
    }

    /// <summary>
    /// A <c>msh/</c> packet is for whoever its conversation's node is. A <c>web/</c> message is for the two keys in its topic
    /// only: the DM's node numbers are no proof (a second key with the same number can be made).
    /// </summary>
    private static bool MayRead(StoredPacket packet, string callerKeyHex)
        => !packet.Topic.StartsWith(WebTopic.Prefix, StringComparison.Ordinal)
            || (WebTopic.TryParse(packet.Topic, out var topic) && (topic.To == callerKeyHex || topic.From == callerKeyHex));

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

    public async Task<HistoryResult<HistoryStatus>> AddLeaseAsync(HistoryCaller caller, string conversation, CancellationToken ct = default)
    {
        if (!Enabled) return HistoryResult<HistoryStatus>.Fail(HistoryFailures.NotReady);
        if (!KeyedConversationId.TryParse(conversation, out var id)) return HistoryResult<HistoryStatus>.Fail(HistoryFailures.BadRequest("The conversation does not parse."));
        if (id.IsKeyless) return HistoryResult<HistoryStatus>.Fail(HistoryFailures.Keyless);
        if (id.IsDirect && !id.Includes(caller.Node)) return HistoryResult<HistoryStatus>.Fail(HistoryFailures.Forbidden); // only your own DMs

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
        if (id.IsDirect && !id.Includes(caller.Node)) return HistoryResult<HistoryStatus>.Fail(HistoryFailures.Forbidden); // the answer says whether it is kept
        await _writes.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var removed = await keepStore.RemoveLeasesAsync(id, caller.Key, ct).ConfigureAwait(false);
            await AfterRemovalAsync(removed.Select(l => l.Conversation)).ConfigureAwait(false);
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

    public async Task<HistoryResult<HistoryStatus>> KeepAsync(HistoryCaller admin, string conversation, CancellationToken ct = default)
    {
        if (!Enabled) return HistoryResult<HistoryStatus>.Fail(HistoryFailures.NotReady);
        // Only channels can be kept (a DM is stored through leases).
        if (!KeyedConversationId.TryParse(conversation, out var id) || id.IsDirect) return HistoryResult<HistoryStatus>.Fail(HistoryFailures.BadRequest("Only a channel can be kept."));
        if (id.IsKeyless) return HistoryResult<HistoryStatus>.Fail(HistoryFailures.Keyless);

        await _writes.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var snapshot = await keepStore.GetAsync(ct).ConfigureAwait(false);
            if (!snapshot.IsKept(id))
            {
                if (snapshot.IsBucketTakenByAnotherKey(id)) return HistoryResult<HistoryStatus>.Fail(HistoryFailures.NameTaken);
                await keepStore.AddKeptAsync(id, HistoryKeys.Node(admin.Node), NowMs, ct).ConfigureAwait(false);
                logger.LogInformation("Admin {Node} keeps {Channel}.", HistoryKeys.Node(admin.Node), id);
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
                logger.LogInformation("Admin {Node} unkeeps {Channel}.", HistoryKeys.Node(admin.Node), id);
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
        ConversationId? bucket = null;
        if (!string.IsNullOrEmpty(conversation))
        {
            if (!KeyedConversationId.TryParse(conversation, out var id)) return HistoryResult<CountResponse>.Fail(HistoryFailures.BadRequest("The conversation does not parse."));
            bucket = id.Bucket;
        }
        await _writes.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var removed = await repository.PurgeAsync(bucket, ct).ConfigureAwait(false);
            var snapshot = await keepStore.GetAsync(ct).ConfigureAwait(false);
            var affected = bucket is null
                ? snapshot.Kept.Select(k => k.Conversation).Concat(snapshot.Leases.Select(l => l.Conversation)).Distinct().ToList()
                : snapshot.StoredIn(bucket).ToList();
            await NudgeAsync(affected).ConfigureAwait(false);
            logger.LogInformation("Admin purged {Target}: {Count} packets.", bucket?.ToString() ?? "everything", removed);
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
    /// After keeps or leases were removed (caller holds the write lock): a bucket nothing keeps any more is purged at once, a
    /// conversation nobody keeps any more raises <see cref="KeptConversations.Unkept"/> (Push then forgets its key), and each
    /// affected conversation is announced to the hub. The store has changed by now, so nothing here follows the request's
    /// token: a caller that went away must not leave Push holding the key of a channel History no longer keeps.
    /// </summary>
    private async Task AfterRemovalAsync(IEnumerable<KeyedConversationId> conversations)
    {
        var affected = conversations.Distinct().ToList();
        if (affected.Count == 0) return;
        var snapshot = await keepStore.GetAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            foreach (var bucket in affected.Select(c => c.Bucket).Distinct())
                if (!snapshot.IsBucketStored(bucket)) await repository.PurgeAsync(bucket, CancellationToken.None).ConfigureAwait(false);
        }
        catch (StoreUnavailableException ex)
        {
            _untidy = true; // the removal stands; TidyAsync deletes the packets when the store answers again
            logger.LogWarning("Packets nobody keeps any more are still to be deleted: {Reason}", ex.Message);
        }
        foreach (var c in affected)
            if (!snapshot.IsStored(c)) kept.RaiseUnkept(c);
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
