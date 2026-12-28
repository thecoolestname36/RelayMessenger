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
/// <see cref="IMembership"/>'s answer, served only while the exact id that was named is approved, and of a channel from the time in the
/// stamp the caller shows, which this server signed (<see cref="HistoryStamps"/>). Nothing about who reads what is kept here.
/// <para>
/// RADIO SAFETY (fundamental): stored packets leave only in <see cref="PageAsync"/>'s answer, which becomes an HTTPS
/// response. Nothing here can publish to MQTT, and nothing hands a packet to the broker.
/// </para>
/// </summary>
public sealed class HistoryService(
    ApprovedHistory approved,
    IHistoryRepository repository,
    HistoryCleanup cleanup,
    HistoryStamps stamps,
    HistoryRelayState relay,
    IMembership membership,
    IHubNotifier hub,
    ILogger<HistoryService> logger) : IHistoryService
{
    /// <summary>How many of a channel's newest packets are looked through for a member's word that they made a link: it came a moment ago.</summary>
    private const int ShareWithin = 200;

    // ---- Sync, status, links, page ----

    public async Task<HistoryResult<HistorySyncResponse>> SyncAsync(HistoryCaller caller, HistorySyncRequest request, CancellationToken ct = default)
    {
        if (relay.NowMs is not { } relayNow) return HistoryResult<HistorySyncResponse>.Fail(HistoryFailures.NotReady);
        if (request.Conversations is null || request.Conversations.Length > ServicesLimits.MaxConversations || request.Stamps?.Length > ServicesLimits.MaxStamps)
            return HistoryResult<HistorySyncResponse>.Fail(HistoryFailures.BadRequest("Too many conversations or stamps."));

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
            return HistoryResult<HistorySyncResponse>.Ok(new HistorySyncResponse(StatusesOf(index, asked), epoch, await StampsForAsync(caller, asked, request.Stamps, ct).ConfigureAwait(false)));
        }
        catch (StoreUnavailableException) { return HistoryResult<HistorySyncResponse>.Fail(HistoryFailures.NotReady); }
    }

    public async Task<HistoryResult<HistoryStatusResponse>> StatusAsync(HistoryCaller caller, HistoryStatusRequest request, CancellationToken ct = default)
    {
        if (request.Conversations is null || request.Conversations.Length > ServicesLimits.MaxConversations)
            return HistoryResult<HistoryStatusResponse>.Fail(HistoryFailures.BadRequest("Too many conversations."));
        var index = await approved.GetAsync(ct).ConfigureAwait(false);
        return HistoryResult<HistoryStatusResponse>.Ok(new HistoryStatusResponse(StatusesOf(index, MembersOf(caller, request.Conversations))));
    }

    public async Task<HistoryResult<HistoryLinkResponse>> LinkAsync(HistoryCaller caller, HistoryLinkRequest request, CancellationToken ct = default)
    {
        if (request.Channel is null || !KeyedConversationId.TryParse(request.Channel.Id, out var id) || id.ChannelId is null || request.Share == 0)
            return HistoryResult<HistoryLinkResponse>.Fail(HistoryFailures.BadRequest("A link needs its channel's Direct side and the message that says so."));
        if (!membership.IsMember(caller.KeyBytes, id, request.Channel.Proof)) return HistoryResult<HistoryLinkResponse>.Fail(HistoryFailures.Forbidden);

        var index = await approved.GetAsync(ct).ConfigureAwait(false);
        if (!index.Contains(id)) return HistoryResult<HistoryLinkResponse>.Fail(HistoryFailures.UnknownLink);
        PageResult newest;
        try { newest = await repository.GetPageAsync([new PageSource(id.Bucket, 0)], null, ShareWithin, ct).ConfigureAwait(false); }
        catch (StoreUnavailableException) { return HistoryResult<HistoryLinkResponse>.Fail(HistoryFailures.NotReady); }
        // The relay has proven who said it. Its time is the link's, and it is served with the rest: the line in the thread that says where the history starts.
        var share = newest.Packets.FirstOrDefault(p => p.Id == request.Share && p.SenderKey == caller.Key && WebTopic.TryParse(p.Topic, out var topic) && topic.Kind == WebTopic.Share);
        return share is null
            ? HistoryResult<HistoryLinkResponse>.Fail(HistoryFailures.UnknownLink)
            : HistoryResult<HistoryLinkResponse>.Ok(new HistoryLinkResponse(stamps.ForLink(id, share.RelayTimeMs - 1).Text));
    }

    public async Task<HistoryResult<HistoryPageResponse>> PageAsync(HistoryCaller caller, HistoryPageRequest request, CancellationToken ct = default)
    {
        if (relay.NowMs is null) return HistoryResult<HistoryPageResponse>.Fail(HistoryFailures.NotReady);
        if (request.Conversations is null || request.Conversations.Length > ServicesLimits.MaxConversations
            || request.Limit is < 1 or > ServicesLimits.MaxPageLimit || request.After < 0 || request.Before < request.After || request.Stamps?.Length > ServicesLimits.MaxStamps)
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
            var sources = new Dictionary<ConversationId, PageSource>();
            foreach (var id in served)
            {
                // A message conversation is its two people's from the start, in both of its buckets. What the app says it has already is its own
                // business; what it may have of a channel begins at its stamp.
                var after = request.After;
                if (!id.IsMessage)
                {
                    if (await approved.ChannelOfAsync(id, ct).ConfigureAwait(false) is not { } channel) continue; // its approval went meanwhile
                    if (StartOf(caller, channel, request.Stamps) is not { } start) return HistoryResult<HistoryPageResponse>.Fail(HistoryFailures.StampNeeded);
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

    /// <summary>After what time the caller is served this channel: the earliest of the stamps they show for it that this server signed. Null without one.</summary>
    private long? StartOf(HistoryCaller caller, KeyedConversationId channel, ShownStamp[]? shown)
    {
        var name = channel.ToString();
        return (shown ?? []).Where(s => s?.Channel == name).Min(s => stamps.Read(channel, caller.KeyBytes, s.Stamp));
    }

    /// <summary>
    /// The caller's own stamp for each channel they are a member of and named by its Direct side: from the earliest they show, or from now for
    /// a channel they show none for. Also where nothing is stored: whoever is in a channel when its history starts has all of it, whether
    /// their app is on at that moment or not.
    /// </summary>
    private async Task<ShownStamp[]> StampsForAsync(HistoryCaller caller, IEnumerable<KeyedConversationId> asked, ShownStamp[]? shown, CancellationToken ct)
    {
        var own = new List<ShownStamp>();
        long? now = null;
        foreach (var channel in asked.Where(id => id.ChannelId is not null))
        {
            var start = StartOf(caller, channel, shown) ?? (now ??= await NowAsync(ct).ConfigureAwait(false));
            own.Add(new ShownStamp(channel.ToString(), stamps.ForMember(channel, caller.KeyBytes, start).Text));
        }
        return [.. own];
    }

    /// <summary>Now, or the newest time stored so far when that is later: whatever is here already was there before a new member.</summary>
    private async Task<long> NowAsync(CancellationToken ct)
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
