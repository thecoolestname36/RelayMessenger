using Microsoft.Extensions.Logging;
using RelayMessenger.Server.Services.Common.Hub;
using RelayMessenger.Server.Services.Common.Membership;
using RelayMessenger.Server.Services.History.Storage;
using RelayMessenger.Shared;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.History.Services;

/// <summary>
/// History's rules (docs/conversation-modes-plan.md §6, §7, docs/no-server-keys-plan.md §2.7), transport-free. What is stored is what an
/// admin approved (<see cref="ApprovedHistory"/>), and every packet of it is in the store: nothing stays here. Who may read is
/// <see cref="IMembership"/>'s answer, served only while the exact id that was named is approved, and of a channel from
/// when the member joined it, or from when the link they came with was made (<see cref="ChannelMembers"/>).
/// <para>
/// RADIO SAFETY (fundamental): stored packets leave only in <see cref="PageAsync"/>'s answer, which becomes an HTTPS
/// response. Nothing here can publish to MQTT, and nothing hands a packet to the broker.
/// </para>
/// </summary>
public sealed class HistoryService(
    ApprovedHistory approved,
    IHistoryRepository repository,
    HistoryCleanup cleanup,
    ChannelMembers members,
    HistoryRelayState relay,
    IMembership membership,
    IHubNotifier hub,
    ILogger<HistoryService> logger) : IHistoryService
{
    // ---- Sync, status, links, page ----

    public async Task<HistoryResult<HistorySyncResponse>> SyncAsync(HistoryCaller caller, HistorySyncRequest request, CancellationToken ct = default)
    {
        if (relay.NowMs is not { } relayNow) return HistoryResult<HistorySyncResponse>.Fail(HistoryFailures.NotReady);
        if (request.Conversations is null || request.Conversations.Length > ServicesLimits.MaxConversations)
            return HistoryResult<HistorySyncResponse>.Fail(HistoryFailures.BadRequest("Too many conversations."));

        var index = await approved.GetAsync(ct).ConfigureAwait(false);
        var asked = MembersOf(caller, request.Conversations);
        // Every stored message conversation that names the caller's key, for any proven identity: a recipient with no thread must still load it.
        var messages = index.MessagesOf(caller.KeyBytes);
        asked.AddRange(messages.Except(asked).ToArray());
        try
        {
            // Asked every time: a store that restarted is empty and starts a new epoch, now.
            var epoch = await repository.GetOrSetEpochAsync(relayNow, ct).ConfigureAwait(false);
            // A reader before it can ask for a page: nothing of these conversations goes until its own cursor passes it.
            await MoveCursorsAsync(caller, index, messages.Select(id => (id, 0L)), ct).ConfigureAwait(false);
            await JoinAsync(caller, index, asked, ct).ConfigureAwait(false);
            return HistoryResult<HistorySyncResponse>.Ok(new HistorySyncResponse(StatusesOf(index, asked), epoch));
        }
        catch (StoreUnavailableException) { return HistoryResult<HistorySyncResponse>.Fail(HistoryFailures.NotReady); }
    }

    public async Task<HistoryResult<HistoryStatusResponse>> StatusAsync(HistoryCaller caller, HistoryStatusRequest request, CancellationToken ct = default)
    {
        if (request.Conversations is null || request.Conversations.Length > ServicesLimits.MaxConversations)
            return HistoryResult<HistoryStatusResponse>.Fail(HistoryFailures.BadRequest("Too many conversations."));
        var index = await approved.GetAsync(ct).ConfigureAwait(false);
        var asked = MembersOf(caller, request.Conversations);
        // "Stored" tells a member of a channel that its history is theirs from now on, so it is not said before they have joined.
        if (relay.NowMs is null && asked.Any(id => Joins(index, id))) return HistoryResult<HistoryStatusResponse>.Fail(HistoryFailures.NotReady);
        try { await JoinAsync(caller, index, asked, ct).ConfigureAwait(false); }
        catch (StoreUnavailableException) { return HistoryResult<HistoryStatusResponse>.Fail(HistoryFailures.NotReady); }
        return HistoryResult<HistoryStatusResponse>.Ok(new HistoryStatusResponse(StatusesOf(index, asked)));
    }

    public async Task<HistoryResult<bool>> UseLinkAsync(HistoryCaller caller, HistoryLinkRequest request, CancellationToken ct = default)
    {
        if (relay.NowMs is null) return HistoryResult<bool>.Fail(HistoryFailures.NotReady);
        if (request.Channel is null || !KeyedConversationId.TryParse(request.Channel.Id, out var id) || id.ChannelId is null
            || !ChannelSignature.TryDecode(request.Signature, out var signature))
            return HistoryResult<bool>.Fail(HistoryFailures.BadRequest("A link needs its channel's Direct side and a signature."));
        if (!membership.IsMember(caller.KeyBytes, id, request.Channel.Proof) || !HistoryLink.Verify(request.Link, id.ChannelId, caller.KeyBytes, signature))
            return HistoryResult<bool>.Fail(HistoryFailures.Forbidden);

        var index = await approved.GetAsync(ct).ConfigureAwait(false);
        if (!index.Contains(id) || members.LinkTimeOf(id, request.Link) is not { } made) return HistoryResult<bool>.Fail(HistoryFailures.UnknownLink);
        members.Join(id, caller.Key, made - 1); // so with the line in the thread that says so
        return HistoryResult<bool>.Ok(true);
    }

    public async Task<HistoryResult<HistoryPageResponse>> PageAsync(HistoryCaller caller, HistoryPageRequest request, CancellationToken ct = default)
    {
        if (relay.NowMs is null) return HistoryResult<HistoryPageResponse>.Fail(HistoryFailures.NotReady);
        if (request.Conversations is null || request.Conversations.Length > ServicesLimits.MaxConversations
            || request.Limit is < 1 or > ServicesLimits.MaxPageLimit || request.After < 0 || request.Before < request.After)
            return HistoryResult<HistoryPageResponse>.Fail(HistoryFailures.BadRequest("Malformed page request."));

        // The page is stateless, so every conversation is checked here: the caller must be a member of each (a request with one
        // it is not a member of is refused as a whole, not skipped: our client never asks for one), and it is served only
        // while that exact id is approved: a channel's bucket is its name and hash, which one with another key may have too.
        var index = await approved.GetAsync(ct).ConfigureAwait(false);
        var served = new HashSet<KeyedConversationId>();
        foreach (var entry in request.Conversations)
        {
            if (entry is null || !KeyedConversationId.TryParse(entry.Id, out var id))
                return HistoryResult<HistoryPageResponse>.Fail(HistoryFailures.BadRequest("A conversation id does not parse."));
            if (!membership.IsMember(caller.KeyBytes, id, entry.Proof)) return HistoryResult<HistoryPageResponse>.Fail(HistoryFailures.Forbidden);
            if (index.Contains(id)) served.Add(id);
        }

        // Read the as-of time first: a packet stored after it has a later relay time, so a client never closes a hole too early.
        var asOf = relay.AsOfMs;
        PageResult page;
        try
        {
            var joined = await JoinAsync(caller, index, served, ct).ConfigureAwait(false);
            var sources = new Dictionary<ConversationId, PageSource>();
            foreach (var id in served)
            {
                // A message conversation is its two people's from the start, in both of its buckets.
                var after = request.After;
                if (!id.IsMessage)
                {
                    if (!joined.TryGetValue(id, out var start)) continue; // its approval went meanwhile
                    after = Math.Max(after, start);
                }
                foreach (var bucket in HistoryIndex.BucketsOf(id)) sources.TryAdd(bucket, new PageSource(bucket, after));
            }
            page = sources.Count == 0
                ? new PageResult([], false)
                : await repository.GetPageAsync(sources.Values.ToArray(), request.Before, request.Limit, ct).ConfigureAwait(false);
        }
        catch (StoreUnavailableException) { return HistoryResult<HistoryPageResponse>.Fail(HistoryFailures.NotReady); }
        long? nextBefore = page.More && page.Packets.Count > 0 ? page.Packets[^1].RelayTimeMs - 1 : null;
        var packets = page.Packets.Select(p => new HistoryPacket(p.Topic, p.Payload, p.RelayTimeMs,
            p.Topic.StartsWith(WebTopic.Prefix, StringComparison.Ordinal) ? null : p.SenderKey)).ToArray();
        return HistoryResult<HistoryPageResponse>.Ok(new HistoryPageResponse(packets, page.More, asOf, nextBefore));
    }

    public async Task<HistoryResult<bool>> SetCursorsAsync(HistoryCaller caller, HistoryCursorsRequest request, CancellationToken ct = default)
    {
        if (relay.NowMs is null) return HistoryResult<bool>.Fail(HistoryFailures.NotReady);
        if (request.Cursors is null || request.Cursors.Length > ServicesLimits.MaxConversations)
            return HistoryResult<bool>.Fail(HistoryFailures.BadRequest("Malformed cursor request."));

        // Checked as a whole before anything moves: our client only ever sends its own message conversations.
        var asked = new List<(KeyedConversationId Id, long UpToMs)>(request.Cursors.Length);
        foreach (var entry in request.Cursors)
        {
            if (entry is null || entry.UpToMs < 0 || !KeyedConversationId.TryParse(entry.Conversation, out var id) || !id.IsMessage)
                return HistoryResult<bool>.Fail(HistoryFailures.BadRequest("A cursor names no message conversation."));
            if (!membership.IsMember(caller.KeyBytes, id, null)) return HistoryResult<bool>.Fail(HistoryFailures.Forbidden);
            asked.Add((id, entry.UpToMs));
        }

        var index = await approved.GetAsync(ct).ConfigureAwait(false);
        try { await MoveCursorsAsync(caller, index, asked.Where(a => index.Contains(a.Id)), ct).ConfigureAwait(false); } // one that is not stored has nothing to delete
        catch (StoreUnavailableException) { return HistoryResult<bool>.Fail(HistoryFailures.NotReady); }
        return HistoryResult<bool>.Ok(true);
    }

    /// <summary>The caller's cursor on both buckets of each of these message conversations, whose history is approved.</summary>
    private async Task MoveCursorsAsync(HistoryCaller caller, HistoryIndex index, IEnumerable<(KeyedConversationId Id, long UpToMs)> cursors, CancellationToken ct)
    {
        var moves = cursors.SelectMany(c => HistoryIndex.BucketsOf(c.Id).Select(b => new CursorMove(b, c.UpToMs))).ToArray();
        if (moves.Length == 0) return;
        await repository.SetCursorsAsync(caller.Key, moves, ct).ConfigureAwait(false);
        await cleanup.AfterWriteAsync(approved, index, moves.Select(m => m.Bucket)).ConfigureAwait(false);
    }

    /// <summary>
    /// The conversations of these entries that the caller is a member of (<see cref="IMembership"/>), each once. An entry that does not
    /// parse, or that is not the caller's, is skipped: one stale entry must not cut a device off from all history.
    /// </summary>
    private List<KeyedConversationId> MembersOf(HistoryCaller caller, ConversationProof[] entries)
    {
        var asked = new List<KeyedConversationId>();
        var seen = new HashSet<KeyedConversationId>();
        foreach (var entry in entries)
        {
            if (entry is not null && KeyedConversationId.TryParse(entry.Id, out var id) && membership.IsMember(caller.KeyBytes, id, entry.Proof))
            {
                if (seen.Add(id)) asked.Add(id);
            }
            else logger.LogDebug("history: skipped an entry that does not parse or is not the caller's.");
        }
        return asked;
    }

    /// <summary>A channel is joined, while its history is approved. A message conversation is its two people's own.</summary>
    private static bool Joins(HistoryIndex index, KeyedConversationId id) => !id.IsMessage && index.Contains(id);

    /// <summary>
    /// The caller, a member of all of these, shows up in them: after what time it is served each side of a channel whose history is
    /// approved (docs/conversation-modes-plan.md §7), which is now for a channel it was never seen in. Not before the first CONNACK.
    /// </summary>
    private async Task<Dictionary<KeyedConversationId, long>> JoinAsync(HistoryCaller caller, HistoryIndex index, IEnumerable<KeyedConversationId> sides, CancellationToken ct)
    {
        var joined = new Dictionary<KeyedConversationId, long>();
        long? now = null;
        foreach (var side in sides.Where(id => Joins(index, id)))
        {
            if (await approved.ChannelOfAsync(side, ct).ConfigureAwait(false) is not { } channel) continue;
            joined[side] = members.AfterOf(channel, caller.Key) ?? members.Join(channel, caller.Key, now ??= await JoinTimeAsync(ct).ConfigureAwait(false));
        }
        return joined;
    }

    /// <summary>Now, or the newest time stored so far when that is later: whatever is here already was there before a new member.</summary>
    private async Task<long> JoinTimeAsync(CancellationToken ct)
        => Math.Max(relay.JoinMs ?? throw new InvalidOperationException("The relay's time is not known yet."),
            await repository.GetNewestRelayTimeAsync(ct).ConfigureAwait(false) ?? 0);

    private static HistoryStatus[] StatusesOf(HistoryIndex index, IEnumerable<KeyedConversationId> conversations)
        => conversations.Select(c => new HistoryStatus(c.ToString(), index.Contains(c))).ToArray();

    // ---- Admin ----

    public async Task<HistoryResult<HistoryAdminOverview>> OverviewAsync(CancellationToken ct = default)
    {
        HistoryUsage usage;
        try { usage = await repository.GetUsageAsync(ct).ConfigureAwait(false); }
        catch (StoreUnavailableException) { return HistoryResult<HistoryAdminOverview>.Fail(HistoryFailures.NotReady); }
        var entries = usage.Buckets.Where(b => b.Packets > 0)
            .Select(b => new StorageUsageEntry(b.Bucket.ToString(), b.Packets, b.Unproven, b.OldestMs, b.NewestMs)).ToArray();
        return HistoryResult<HistoryAdminOverview>.Ok(new HistoryAdminOverview(usage.MaxPackets, usage.Total, entries));
    }

    public async Task<HistoryResult<CountResponse>> PurgeAsync(AdminPurgeBody body, CancellationToken ct = default)
    {
        ConversationId[]? buckets = null;
        if (!body.Everything)
        {
            if (!ConversationId.TryParse(body.Bucket, out var bucket)) return HistoryResult<CountResponse>.Fail(HistoryFailures.BadRequest("The bucket does not parse."));
            buckets = bucket.NodeBucket is { } nodes ? [bucket, nodes] : [bucket]; // a message conversation's packets are in both of its buckets
        }
        else if (body.Bucket is not null) return HistoryResult<CountResponse>.Fail(HistoryFailures.BadRequest("Everything, or one bucket."));
        try
        {
            var removed = 0;
            if (buckets is null) removed = await repository.PurgeAsync(null, ct).ConfigureAwait(false);
            else foreach (var b in buckets) removed += await repository.PurgeAsync(b, ct).ConfigureAwait(false);
            logger.LogInformation("Admin purged {Target}: {Count} packets.", body.Bucket ?? "everything", removed);
            var index = await approved.GetAsync(CancellationToken.None).ConfigureAwait(false);
            await hub.TellAsync(buckets is null ? index.Ids : buckets.SelectMany(index.OwnersOf).Distinct(), logger).ConfigureAwait(false);
            return HistoryResult<CountResponse>.Ok(new CountResponse(removed));
        }
        catch (StoreUnavailableException) { return HistoryResult<CountResponse>.Fail(HistoryFailures.NotReady); }
    }

    public Task TidyAsync(CancellationToken ct = default) => cleanup.TidyAsync(approved, ct);
}
