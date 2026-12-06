using System.Collections;
using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using MQTTnet;
using MQTTnet.Protocol;
using MQTTnet.Server;
using RelayMessenger.Shared;
using RelayMessenger.Server.Access;
using RelayMessenger.Server.Broker;
using RelayMessenger.Server.Settings;

namespace RelayMessenger.Server.History;

/// <summary>
/// Answers the web client's relay requests (<see cref="RelayProtocol.RequestTopic"/>): history summary, fetch and watch,
/// and the admin operations. See <see cref="RelayOps"/> for what each one means.
/// <para>
/// RADIO SAFETY (fundamental): Meshtastic gateways relay MQTT downlink onto the radio, so history must never reach one.
/// A fetch is the only way stored packets leave the store. They are put straight into the asking session's queue
/// (<see cref="MqttSessionStatus.TryEnqueueApplicationMessage"/>), never published through the broker, and only web
/// sessions get here (<see cref="HistoryWiring"/> drops requests from devices).
/// </para>
/// Delivery is oldest first and paced to the client's queue, so a slow link is never flooded: the broker's queue silently
/// drops its oldest message when full. A client that stops draining has its fetch given up.
/// </summary>
public sealed class RelayRequestHandler
{
    /// <summary>Keep at most this many messages waiting in a client's queue while delivering history (slow links drain slowly).</summary>
    internal const int MaxQueued = 100;

    private static readonly TimeSpan PollDelay = TimeSpan.FromMilliseconds(25);

    /// <summary>Queue room kept for a fetch (tests set 0 to force a stall).</summary>
    internal int QueueLimit { get; set; } = MaxQueued;

    /// <summary>How long a client may stop draining before its fetch is given up.</summary>
    internal TimeSpan StallTimeout { get; set; } = TimeSpan.FromMinutes(2);

    private sealed class ClientState
    {
        public MqttSessionStatus? Session;
        public CancellationTokenSource Cancel = new();
        public int Fetching; // 1 while a fetch is in flight
        public volatile ConversationId? Watching;
        public volatile RelayIdentity? Identity; // for statuses pushed to this session
    }

    private readonly ConversationStore _store;
    private readonly ILogger<RelayRequestHandler> _logger;
    private readonly ConcurrentDictionary<string, ClientState> _clients = new();
    private readonly AccessRequests _requests;

    public RelayRequestHandler(ConversationStore store, ILogger<RelayRequestHandler> logger)
    {
        _store = store;
        _logger = logger;
        var max = store.ConfiguredMaxAccessRequests;
        if (max < 1)
        {
            _logger.LogWarning("History:MaxAccessRequests is {Value}; it must be at least 1. Using {Default}.", max, HistoryOptions.DefaultMaxAccessRequests);
            max = HistoryOptions.DefaultMaxAccessRequests;
        }
        _requests = new AccessRequests(max);
        _requests.PendingChanged += OnPendingChanged;
    }

    /// <summary>
    /// Tells every connected admin session that the pending access requests changed (<see cref="RelayOps.AdminChanged"/>,
    /// with the new count), so the Admin badge and list update live. Straight into those sessions, never published.
    /// </summary>
    private void OnPendingChanged(int pending)
    {
        foreach (var state in _clients.Values)
        {
            if (state.Session is not { } session || EffectiveAccess(state.Identity) != RelayAccess.Admin) continue;
            Respond(session, new RelayResponse { Op = RelayOps.AdminChanged, Count = pending });
        }
    }

    /// <summary>The pending and denied access requests (memory only).</summary>
    internal AccessRequests Requests => _requests;

    /// <summary>Handles a request from a web session in the background (the publish interceptor must not wait for it).</summary>
    public void Post(MqttServer server, string clientId, IDictionary? sessionItems, byte[] payload)
    {
        var state = _clients.GetOrAdd(clientId, _ => new ClientState());
        state.Identity = RelayIdentities.Get(sessionItems);
        _ = Task.Run(async () =>
        {
            try { await HandleAsync(server, clientId, state, sessionItems, payload).ConfigureAwait(false); }
            catch (OperationCanceledException) { /* the client disconnected */ }
            catch (Exception ex) { _logger.LogWarning(ex, "Relay request from {Client} failed.", clientId); }
        });
    }

    public void OnDisconnected(string clientId)
    {
        if (!_clients.TryRemove(clientId, out var state)) return;
        state.Watching = null;
        try { state.Cancel.Cancel(); } catch (ObjectDisposedException) { }
    }

    /// <summary>
    /// Pushes the conversation's new status to every session watching it, each computed for that session's own identity
    /// (<c>Mine</c> and <c>Request</c> differ per watcher). Also called when a request changes.
    /// </summary>
    public void OnStatusChanged(ConversationId id)
    {
        foreach (var state in _clients.Values)
        {
            if (state.Watching != id || state.Session is not { } session) continue;
            Respond(session, new RelayResponse { Op = RelayOps.Status, Status = StatusFor(state.Identity, id, null) });
        }
    }

    /// <summary>A status as the given session's identity sees it. Only a proven key may see its own lease or request.</summary>
    private ConversationStatus StatusFor(RelayIdentity? identity, ConversationId id, DateTime? seen)
    {
        if (identity is not { Proven: true }) return _store.Status(id, seen);
        var key = KeyText.Of(identity.PublicKey);
        return _store.Status(id, seen, key, _requests.StateOf(key, id), identity.Node);
    }

    /// <summary>
    /// What this session may do right now. Checked at request time, not from the CONNACK: an approval can change while a
    /// session is open. Admin keys come from config (fixed until restart), so the cached admin result stands.
    /// </summary>
    private string EffectiveAccess(RelayIdentity? identity)
    {
        if (identity is not { Proven: true }) return RelayAccess.Anonymous;
        if (identity.Access == RelayAccess.Admin) return RelayAccess.Admin;
        return _store.State.IsApproved(KeyText.Of(identity.PublicKey)) ? RelayAccess.Approved : RelayAccess.Anonymous;
    }

    private async Task HandleAsync(MqttServer server, string clientId, ClientState state, IDictionary? items, byte[] payload)
    {
        if (state.Session is null)
        {
            var sessions = await server.GetSessionsAsync().ConfigureAwait(false);
            state.Session = sessions.FirstOrDefault(s => s.Id == clientId);
            if (state.Session is null) return; // gone already
        }
        var session = state.Session;

        var request = payload.Length > RelayProtocol.MaxRequestBytes ? null : RelayJson.Deserialize<RelayRequest>(payload);
        if (request is null || string.IsNullOrEmpty(request.Op))
        {
            Respond(session, new RelayResponse { Op = request?.Op ?? "", Id = request?.Id, Error = RelayErrors.BadRequest });
            return;
        }

        var identity = RelayIdentities.Get(items);
        var access = EffectiveAccess(identity);
        var mayLease = access is RelayAccess.Admin or RelayAccess.Approved;
        switch (request.Op)
        {
            case RelayOps.Summary: Respond(session, Summary(identity, access, request)); break;
            case RelayOps.Fetch: await FetchAsync(state, session, identity, request).ConfigureAwait(false); break;
            case RelayOps.Watch: Respond(session, Watch(state, identity, request)); break;
            case RelayOps.LeaseAdd or RelayOps.LeaseRemove or RelayOps.LeaseRemoveAll or RelayOps.LeaseList:
                Respond(session, mayLease ? Lease(identity!, request) : Error(request, RelayErrors.Forbidden));
                break;
            case RelayOps.AccessRequest:
                Respond(session, access == RelayAccess.Anonymous && identity is { Proven: true } ? AccessRequest(identity, request) : Error(request, RelayErrors.Forbidden));
                break;
            case RelayOps.AdminList or RelayOps.AdminKeep or RelayOps.AdminUnkeep or RelayOps.AdminPurge or RelayOps.AdminApprove
                or RelayOps.AdminDeny or RelayOps.AdminRevoke or RelayOps.AdminClearLease or RelayOps.AdminClearRequests:
                if (access != RelayAccess.Admin) { Respond(session, Error(request, RelayErrors.Forbidden)); break; }
                var (answer, afterwards) = Admin(identity!, request);
                Respond(session, answer);
                if (afterwards is not null) await afterwards(server).ConfigureAwait(false); // after the answer, so the admin is never held up by it
                break;
            default: Respond(session, Error(request, RelayErrors.Unknown)); break;
        }
    }

    private static RelayResponse Error(RelayRequest r, string error) => new() { Op = r.Op, Id = r.Id, Error = error };

    private RelayResponse Summary(RelayIdentity? identity, string access, RelayRequest request)
    {
        var statuses = new List<ConversationStatus>();
        var named = new HashSet<ConversationId>();
        DateTime? SeenOf(string text) => request.SeenMs is { } map && map.TryGetValue(text, out var ms) ? RelayWire.FromUnixMs(ms) : null;
        foreach (var text in (request.Conversations ?? []).Take(RelayProtocol.MaxSummaryConversations))
        {
            if (!ConversationId.TryParse(text, out var id) || !named.Add(id)) continue; // unparsable names are skipped
            statuses.Add(StatusFor(identity, id, SeenOf(text)));
        }
        // An approved or admin session also hears about every stored DM with its own node, so a first message from
        // someone new still gets an activity dot.
        if (access is RelayAccess.Admin or RelayAccess.Approved && identity is not null)
        {
            foreach (var dm in _store.State.LeasedDirects(identity.Node))
                if (named.Add(dm)) statuses.Add(StatusFor(identity, dm, SeenOf(dm.ToString())));
        }
        return new RelayResponse { Op = request.Op, Id = request.Id, Statuses = statuses.ToArray() };
    }

    private RelayResponse Watch(ClientState state, RelayIdentity? identity, RelayRequest request)
    {
        if (string.IsNullOrEmpty(request.Conversation))
        {
            state.Watching = null;
            return new RelayResponse { Op = request.Op, Id = request.Id };
        }
        if (!ConversationId.TryParse(request.Conversation, out var id)) return Error(request, RelayErrors.BadRequest);
        state.Watching = id;
        return new RelayResponse { Op = request.Op, Id = request.Id, Status = StatusFor(identity, id, null) };
    }

    /// <summary>
    /// <c>lease.*</c> for an approved or admin session. A DM lease must include the session's own node (its key's). Over
    /// <see cref="RelayStateStore.MaxLeasesPerIdentity"/> a new lease is refused with <c>busy</c>.
    /// </summary>
    private RelayResponse Lease(RelayIdentity identity, RelayRequest request)
    {
        var key = KeyText.Of(identity.PublicKey);
        switch (request.Op)
        {
            case RelayOps.LeaseList:
                return new RelayResponse { Op = request.Op, Id = request.Id, Leases = _store.State.LeasesOf(key).Select(c => c.ToString()).Order(StringComparer.Ordinal).ToArray() };
            case RelayOps.LeaseRemoveAll:
                return new RelayResponse { Op = request.Op, Id = request.Id, Count = _store.RemoveLeasesOf(key) };
        }

        if (!ConversationId.TryParse(request.Conversation, out var id)) return Error(request, RelayErrors.BadRequest);
        if (request.Op == RelayOps.LeaseAdd)
        {
            if (id.IsDirect && !id.Includes(identity.Node)) return Error(request, RelayErrors.BadRequest); // only your own DMs
            if (!_store.State.HasLease(id, key) && _store.State.LeaseCount(key) >= RelayStateStore.MaxLeasesPerIdentity) return Error(request, RelayErrors.Busy);
            _store.AddLease(id, key);
        }
        else _store.RemoveLease(id, key);
        return new RelayResponse { Op = request.Op, Id = request.Id, Status = StatusFor(identity, id, null) };
    }

    /// <summary><c>access.request</c>: a proven, not approved identity asks for a lease on a conversation it could lease.</summary>
    private RelayResponse AccessRequest(RelayIdentity identity, RelayRequest request)
    {
        if (!ConversationId.TryParse(request.Conversation, out var id)) return Error(request, RelayErrors.BadRequest);
        if (id.IsDirect && !id.Includes(identity.Node)) return Error(request, RelayErrors.BadRequest);
        var key = KeyText.Of(identity.PublicKey);
        var before = _requests.Pending(key)?.Conversation;
        var filed = new AccessRequest(key, AccessRequests.CleanLabel(request.Label), id, _store.NowUtc);
        if (!_requests.Submit(filed)) return Error(request, RelayErrors.Busy);
        if (before is not null && before != id) OnStatusChanged(before);
        OnStatusChanged(id);
        return new RelayResponse { Op = request.Op, Id = request.Id, Status = StatusFor(identity, id, null) };
    }

    private async Task FetchAsync(ClientState state, MqttSessionStatus session, RelayIdentity? identity, RelayRequest request)
    {
        if (!ConversationId.TryParse(request.Conversation, out var id)) { Respond(session, Error(request, RelayErrors.BadRequest)); return; }
        if (Interlocked.CompareExchange(ref state.Fetching, 1, 0) != 0) { Respond(session, Error(request, RelayErrors.Busy)); return; }
        var delivered = 0;
        try
        {
            var limit = Math.Clamp(request.Limit ?? RelayProtocol.ThreadPageSize, 1, RelayProtocol.MaxFetchLimit);
            var page = _store.Fetch(id,
                request.SinceMs is { } s ? RelayWire.FromUnixMs(s) : null,
                request.BeforeMs is { } b ? RelayWire.FromUnixMs(b) : null,
                limit, out var more);
            var ct = state.Cancel.Token;

            foreach (var p in page)
            {
                var message = new MqttApplicationMessageBuilder()
                    .WithTopic(p.Topic)
                    .WithPayload(p.Payload)
                    .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtMostOnce)
                    .WithUserProperty(RelayProtocol.RelayTimeProperty, RelayWire.Property(RelayProtocol.RelayTimeProperty, RelayWire.ToUnixMs(p.ReceivedUtc)).ValueBuffer)
                    .WithUserProperty(RelayProtocol.ReplayFlagProperty, RelayWire.Property(RelayProtocol.ReplayFlagProperty, 1).ValueBuffer)
                    .Build();
                if (!await EnqueueWhenRoomAsync(session, message, ct).ConfigureAwait(false))
                {
                    _logger.LogInformation("History fetch for {Client} given up after {Count} packets (client not draining).", session.Id, delivered);
                    Respond(session, new RelayResponse { Op = request.Op, Id = request.Id, Error = RelayErrors.Busy, Count = delivered });
                    return;
                }
                delivered++;
            }

            var answer = new RelayResponse
            {
                Op = request.Op, Id = request.Id, Count = page.Count, More = more,
                OldestMs = page.Count > 0 ? RelayWire.ToUnixMs(page[0].ReceivedUtc) : null,
                NewestMs = page.Count > 0 ? RelayWire.ToUnixMs(page[^1].ReceivedUtc) : null,
                Status = StatusFor(identity, id, page.Count > 0 ? page[^1].ReceivedUtc : null),
            };
            var msg = new MqttApplicationMessageBuilder().WithTopic(RelayProtocol.ResponseTopic).WithPayload(RelayJson.Serialize(answer))
                .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtMostOnce).Build();
            // After the last packet, so the client has every packet when it reads the answer; waits for room like they did.
            if (!await EnqueueWhenRoomAsync(session, msg, ct).ConfigureAwait(false))
                Respond(session, new RelayResponse { Op = request.Op, Id = request.Id, Error = RelayErrors.Busy, Count = delivered });
        }
        finally { Interlocked.Exchange(ref state.Fetching, 0); }
    }

    /// <summary>
    /// Admin ops. Returns the answer and optionally work to do after it was sent (disconnecting the sessions of an
    /// identity whose access changed: they reconnect and prove again, so their next CONNACK says what they now are).
    /// </summary>
    private (RelayResponse Answer, Func<MqttServer, Task>? Afterwards) Admin(RelayIdentity admin, RelayRequest request)
    {
        RelayResponse Ok(ConversationStatus? status = null, int? count = null) => new() { Op = request.Op, Id = request.Id, Status = status, Count = count };
        var adminNode = KeyText.Node(admin.Node);

        switch (request.Op)
        {
            case RelayOps.AdminList:
            {
                var requests = _requests.List().Select(r => new AccessRequestInfo(r.Key, KeyText.Node(r.Node), r.Label, r.Conversation.ToString(), RelayWire.ToUnixMs(r.AtUtc))).ToArray();
                return (new RelayResponse { Op = request.Op, Id = request.Id, Admin = _store.Overview() with { Requests = requests } }, null);
            }

            case RelayOps.AdminKeep or RelayOps.AdminUnkeep:
                // Only channels can be kept (a direct-message conversation is not a channel).
                if (!ConversationId.TryParse(request.Conversation, out var channel) || channel.IsDirect) return (Error(request, RelayErrors.BadRequest), null);
                if (request.Op == RelayOps.AdminKeep)
                {
                    // Keeping it for everyone satisfies the people who asked for it: their requests are dropped (before the
                    // keep, so the status push already shows Kept without a Request).
                    _requests.ClearFor(channel);
                    if (!_store.Keep(channel, adminNode)) OnStatusChanged(channel);
                }
                else _store.Unkeep(channel);
                _logger.LogInformation("Admin {Node}: {Op} {Channel}.", adminNode, request.Op, channel);
                return (Ok(StatusFor(admin, channel, null)), null);

            case RelayOps.AdminPurge:
            {
                ConversationId? target = null;
                if (!string.IsNullOrEmpty(request.Conversation))
                {
                    if (!ConversationId.TryParse(request.Conversation, out var one)) return (Error(request, RelayErrors.BadRequest), null);
                    target = one;
                }
                var removed = _store.Purge(target);
                _logger.LogInformation("Admin {Node} purged {Target}: {Count} packets.", adminNode, target?.ToString() ?? "everything", removed);
                return (Ok(count: removed), null);
            }

            case RelayOps.AdminApprove:
            {
                var key = KeyText.Normalize(request.Key);
                var asked = key is null ? null : _requests.Take(key);
                if (key is null || asked is null) return (Error(request, RelayErrors.BadRequest), null);
                // Approval first, then the lease it was asked for (its status push then already says Mine, not pending).
                _store.State.AddApproved(key, asked.Label, adminNode);
                if (_store.State.LeaseCount(key) < RelayStateStore.MaxLeasesPerIdentity) _store.AddLease(asked.Conversation, key);
                OnStatusChanged(asked.Conversation);
                _logger.LogInformation("Admin {Node} approved {Who} ({Label}) for {Conversation}.", adminNode, KeyText.Node(asked.Node), asked.Label, asked.Conversation);
                return (Ok(StatusFor(admin, asked.Conversation, null)), server => DisconnectSessionsAsync(server, key));
            }

            case RelayOps.AdminDeny:
            {
                var key = KeyText.Normalize(request.Key);
                var denied = key is null ? null : _requests.Deny(key);
                if (denied is null) return (Error(request, RelayErrors.BadRequest), null);
                OnStatusChanged(denied.Conversation);
                _logger.LogInformation("Admin {Node} denied {Who}.", adminNode, KeyText.Node(denied.Node));
                return (Ok(StatusFor(admin, denied.Conversation, null)), null);
            }

            case RelayOps.AdminRevoke:
            {
                var key = KeyText.Normalize(request.Key);
                if (key is null || !_store.State.RemoveApproved(key)) return (Error(request, RelayErrors.BadRequest), null);
                var asked = _requests.Pending(key)?.Conversation;
                _requests.Forget(key);
                var removed = _store.RemoveLeasesOf(key); // purges conversations nothing else keeps
                if (asked is not null) OnStatusChanged(asked);
                _logger.LogInformation("Admin {Node} revoked an identity and its {Count} leases.", adminNode, removed);
                return (Ok(count: removed), server => DisconnectSessionsAsync(server, key));
            }

            case RelayOps.AdminClearLease:
            {
                if (!ConversationId.TryParse(request.Conversation, out var id)) return (Error(request, RelayErrors.BadRequest), null);
                string? owner = null;
                if (!string.IsNullOrEmpty(request.Key) && (owner = KeyText.Normalize(request.Key)) is null) return (Error(request, RelayErrors.BadRequest), null);
                var cleared = _store.ClearLeases(id, owner);
                _logger.LogInformation("Admin {Node} cleared {Count} lease(s) on {Conversation}.", adminNode, cleared, id);
                return (Ok(count: cleared), null);
            }

            default: // AdminClearRequests
            {
                var dropped = _requests.ClearPending();
                foreach (var c in dropped.Select(r => r.Conversation).Distinct()) OnStatusChanged(c);
                return (Ok(count: dropped.Count), null);
            }
        }
    }

    /// <summary>
    /// Disconnects every open session that proved this key (except admin sessions: config decides those). The client
    /// reconnects and proves again, and its new CONNACK carries the new access. Works from the broker's own session list,
    /// so a session that never sent a relay request is found too.
    /// </summary>
    private async Task DisconnectSessionsAsync(MqttServer server, string key)
    {
        foreach (var session in await server.GetSessionsAsync().ConfigureAwait(false))
        {
            if (RelayIdentities.Get(session.Items) is not { Proven: true } who || who.Access == RelayAccess.Admin || KeyText.Of(who.PublicKey) != key) continue;
            try
            {
                await server.DisconnectClientAsync(session.Id, new MqttServerClientDisconnectOptions
                {
                    ReasonCode = MqttDisconnectReasonCode.AdministrativeAction,
                    ReasonString = "Access changed",
                }).ConfigureAwait(false);
            }
            catch (Exception ex) { _logger.LogDebug(ex, "Disconnecting {Client} failed (already gone?).", session.Id); }
        }
    }

    /// <summary>Puts an answer or push straight into the session (never published through the broker).</summary>
    private void Respond(MqttSessionStatus session, RelayResponse response)
    {
        var message = new MqttApplicationMessageBuilder()
            .WithTopic(RelayProtocol.ResponseTopic)
            .WithPayload(RelayJson.Serialize(response))
            .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtMostOnce)
            .Build();
        try { session.TryEnqueueApplicationMessage(message, out _); }
        catch (Exception ex) { _logger.LogDebug(ex, "Could not answer {Client} (already gone?).", session.Id); }
    }

    /// <summary>
    /// Waits until the client's queue has room, then queues the message. Returns false when the client stops draining
    /// (gone or stuck).
    /// </summary>
    private async Task<bool> EnqueueWhenRoomAsync(MqttSessionStatus session, MqttApplicationMessage message, CancellationToken ct)
    {
        var waited = TimeSpan.Zero;
        while (session.PendingApplicationMessagesCount >= QueueLimit)
        {
            if (waited >= StallTimeout) return false;
            await Task.Delay(PollDelay, ct).ConfigureAwait(false);
            waited += PollDelay;
        }
        ct.ThrowIfCancellationRequested();
        return session.TryEnqueueApplicationMessage(message, out _);
    }
}
