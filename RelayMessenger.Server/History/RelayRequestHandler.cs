using System.Collections;
using System.Collections.Concurrent;
using MQTTnet;
using MQTTnet.Protocol;
using MQTTnet.Server;
using RelayMessenger.Shared;
using RelayMessenger.Server.Access;
using RelayMessenger.Server.Broker;
using RelayMessenger.Server.Settings;

namespace RelayMessenger.Server.History;

/// <summary>
/// Answers the web client's relay requests (<see cref="RelayProtocol.RequestTopic"/>): history set and stream, leases, access requests and the admin operations. See <see cref="RelayOps"/> for what each one means.
/// <para>
/// RADIO SAFETY (fundamental): Meshtastic gateways relay MQTT downlink onto the radio, so history must never reach one.
/// A stream is the only way stored packets leave the store. They are put straight into the asking session's queue
/// (<see cref="MqttSessionStatus.TryEnqueueApplicationMessage"/>), never published through the broker, and only web
/// sessions get here (<see cref="HistoryWiring"/> drops requests from devices).
/// </para>
/// A stream is paced by the client's acknowledgments (<see cref="HistoryStreamer"/>), so a slow link is never flooded.
/// </summary>
public sealed class RelayRequestHandler
{
    private sealed class ClientState
    {
        public MqttSessionStatus? Session;
        public volatile RelayIdentity? Identity; // for statuses pushed to this session

        /// <summary>The session's sync set (<c>history.set</c>), replaced whole by every set request.</summary>
        public volatile SyncState? Sync;

        /// <summary>The session's stream engine (created by the first <c>history.stream</c>); written under the state's lock, read by acknowledgments.</summary>
        public volatile HistoryStreamer? Streamer;
        public bool Closed; // the session ended; guarded by the state's lock

        /// <summary>Orders <c>history.set</c> and <c>history.stream</c> (a stream is checked against the set that came before it).</summary>
        public Task SyncTail = Task.CompletedTask;
    }

    /// <summary>
    /// A session's <c>history.set</c>: <see cref="Loaded"/> the conversations with load on and their <c>fromMs</c> (what a stream
    /// may take), <see cref="Pushed"/> every conversation whose status changes are pushed (the set plus the DMs added for the identity).
    /// </summary>
    private sealed record SyncState(IReadOnlyDictionary<ConversationId, long> Loaded, HashSet<ConversationId> Pushed);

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
        var request = payload.Length > RelayProtocol.MaxRequestBytes ? null : RelayJson.Deserialize<RelayRequest>(payload);
        async Task RunAsync()
        {
            try { await HandleAsync(server, clientId, state, sessionItems, request).ConfigureAwait(false); }
            catch (OperationCanceledException) { /* the client disconnected */ }
            catch (Exception ex) { _logger.LogWarning(ex, "Relay request from {Client} failed.", clientId); }
        }

        if (request?.Op is RelayOps.SyncSet or RelayOps.Stream)
        {
            // Handled in the order sent: a stream is checked against the set that came before it, and of two streams the
            // later one must win. (Task.Run alone gives no order.)
            lock (state) state.SyncTail = state.SyncTail.ContinueWith(_ => RunAsync(), TaskScheduler.Default).Unwrap();
        }
        else _ = Task.Run(RunAsync);
    }

    public void OnDisconnected(string clientId)
    {
        if (!_clients.TryRemove(clientId, out var state)) return;
        state.Sync = null;
        HistoryStreamer? streamer;
        lock (state) { state.Closed = true; streamer = state.Streamer; state.Streamer = null; }
        streamer?.Dispose();
    }

    /// <summary>
    /// The session acknowledged a QoS 1 packet (MQTTnet's <c>ClientAcknowledgedPublishPacketAsync</c>): frees room in its
    /// stream's window. Ids that are not stream packets are ignored by the streamer.
    /// </summary>
    public void OnAcknowledged(string clientId, ushort packetId)
    {
        if (_clients.TryGetValue(clientId, out var state)) state.Streamer?.Acknowledge(packetId);
    }

    /// <summary>
    /// Pushes the conversation's new status to every session holding it in its sync set, each computed for
    /// that session's own identity (<c>Mine</c> and <c>Request</c> differ per session). Called when keep, lease, request or
    /// purge state changes, never per stored packet.
    /// </summary>
    public void OnStatusChanged(ConversationId id)
    {
        foreach (var state in _clients.Values)
        {
            if (state.Session is not { } session) continue;
            if (state.Sync?.Pushed.Contains(id) != true) continue;
            Respond(session, new RelayResponse { Op = RelayOps.Status, Status = StatusFor(state.Identity, id) });
        }
    }

    /// <summary>A status as the given session's identity sees it. Only a proven key may see its own lease or request.</summary>
    private ConversationStatus StatusFor(RelayIdentity? identity, ConversationId id)
    {
        if (identity is not { Proven: true }) return _store.Status(id);
        var key = KeyText.Of(identity.PublicKey);
        return _store.Status(id, key, _requests.StateOf(key, id));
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

    private async Task HandleAsync(MqttServer server, string clientId, ClientState state, IDictionary? items, RelayRequest? request)
    {
        if (state.Session is null)
        {
            var sessions = await server.GetSessionsAsync().ConfigureAwait(false);
            state.Session = sessions.FirstOrDefault(s => s.Id == clientId);
            if (state.Session is null) return; // gone already
        }
        var session = state.Session;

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
            case RelayOps.SyncSet: Respond(session, SyncSet(state, identity, access, request)); break;
            case RelayOps.Stream: StartStream(server, state, session, request); break;
            case RelayOps.LeaseAdd or RelayOps.LeaseRemove or RelayOps.LeaseRemoveAll or RelayOps.LeaseList:
                Respond(session, mayLease ? Lease(identity!, request) : Error(request, RelayErrors.Forbidden));
                break;
            case RelayOps.AccessRequest:
            {
                if (access != RelayAccess.Anonymous || identity is not { Proven: true }) { Respond(session, Error(request, RelayErrors.Forbidden)); break; }
                var (granted, then) = _store.AutoApproveAccessRequests ? AutoApprove(identity, request, clientId) : (AccessRequest(identity, request), null);
                Respond(session, granted);
                if (then is not null) await then(server).ConfigureAwait(false);
                break;
            }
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

    /// <summary>
    /// <c>history.set</c>: stores the session's whole sync set and answers a status for every conversation in it. A set over
    /// <see cref="RelayProtocol.MaxSyncConversations"/>, or a request with no set, is a <c>bad-request</c> (the previous set
    /// stays). An id that does not parse, or a DM that does not include the session's own proven node, is skipped (debug log)
    /// and gets no status. For an approved or admin session the answer also
    /// carries every stored DM with its own node, so a first message from someone new still arrives; those get status pushes
    /// too, but only what the client names with load on can be streamed.
    /// </summary>
    private RelayResponse SyncSet(ClientState state, RelayIdentity? identity, string access, RelayRequest request)
    {
        if (request.Sync is not { } sync || sync.Length > RelayProtocol.MaxSyncConversations) return Error(request, RelayErrors.BadRequest);
        var named = new List<ConversationId>();
        var loaded = new Dictionary<ConversationId, long>();
        var seen = new HashSet<ConversationId>();
        foreach (var c in sync)
        {
            // An invalid entry (e.g. a stale DM id after a key change) is skipped, so it cannot cut a device off from all history.
            if (c is null || !ConversationId.TryParse(c.Id, out var id)) { _logger.LogDebug("history.set: skipped an unparseable id '{Id}'.", c?.Id); continue; }
            if (id.IsDirect && !(identity is { Proven: true } && id.Includes(identity.Node))) { _logger.LogDebug("history.set: skipped {Id}, a DM without the session's own proven node.", id); continue; } // only your own DMs
            if (!seen.Add(id)) continue; // listed twice: the first counts
            named.Add(id);
            if (c.Load) loaded[id] = Math.Max(0, c.FromMs ?? 0);
        }

        var all = new List<ConversationId>(named);
        if (access is RelayAccess.Admin or RelayAccess.Approved && identity is not null)
        {
            // Stored DMs the client did not name (a first DM from someone it has no thread with): told to it, and streamed,
            // since the client puts them in its holes. One it named with load off stays off (seen above).
            foreach (var dm in _store.State.LeasedDirects(identity.Node))
                if (seen.Add(dm)) { all.Add(dm); loaded[dm] = 0; }
        }
        state.Sync = new SyncState(loaded, new HashSet<ConversationId>(all));
        return new RelayResponse { Op = request.Op, Id = request.Id, Statuses = all.Select(id => StatusFor(identity, id)).ToArray() };
    }

    /// <summary>
    /// <c>history.stream</c>: hands the holes to the session's <see cref="HistoryStreamer"/> (created on first use, disposed on
    /// disconnect) with the loaded part of its sync set. No answer: the streamer sends markers and packets into the session.
    /// </summary>
    private void StartStream(MqttServer server, ClientState state, MqttSessionStatus session, RelayRequest request)
    {
        HistoryStreamer streamer;
        lock (state)
        {
            if (state.Closed) return;
            if (state.Streamer is null)
            {
                var sink = new MqttSessionSink(server, session, _logger);
                var created = new HistoryStreamer(sink, _store, session.Id, _logger);
                sink.InFlight = () => created.InFlight;
                state.Streamer = created;
            }
            streamer = state.Streamer;
        }
        streamer.Start(request.Stream, request.Holes, state.Sync?.Loaded ?? new Dictionary<ConversationId, long>());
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
        return new RelayResponse { Op = request.Op, Id = request.Id, Status = StatusFor(identity, id) };
    }

    /// <summary><c>access.request</c>: a proven, not approved identity asks for a lease on a conversation it could lease.</summary>
    private RelayResponse AccessRequest(RelayIdentity identity, RelayRequest request)
    {
        var (id, error) = RequestedConversation(identity, request);
        if (error is not null) return error;
        var key = KeyText.Of(identity.PublicKey);
        var before = _requests.Pending(key)?.Conversation;
        var filed = new AccessRequest(key, AccessRequests.CleanLabel(request.Label), id!, _store.NowUtc);
        if (!_requests.Submit(filed)) return Error(request, RelayErrors.Busy);
        if (before is not null && before != id) OnStatusChanged(before);
        OnStatusChanged(id!);
        return new RelayResponse { Op = request.Op, Id = request.Id, Status = StatusFor(identity, id!) };
    }

    /// <summary>
    /// <c>access.request</c> with <see cref="HistoryOptions.AutoApproveAccessRequests"/> on: approved at once, as
    /// <c>admin.approve</c> does (approval, then the lease asked for). Any earlier request or denial of this identity is
    /// dropped. The asking session stays connected: access is checked per request, so it may lease at once, and the
    /// answer (its own lease, <c>Mine</c>) tells the client it is approved now. Disconnecting it would lose that answer:
    /// closing the socket right after writing can discard what is still in flight. The identity's other sessions are
    /// disconnected afterwards so they reconnect as approved.
    /// </summary>
    private (RelayResponse Answer, Func<MqttServer, Task>? Afterwards) AutoApprove(RelayIdentity identity, RelayRequest request, string askingClient)
    {
        var (id, error) = RequestedConversation(identity, request);
        if (error is not null) return (error, null);
        var key = KeyText.Of(identity.PublicKey);
        var before = _requests.Pending(key)?.Conversation;
        _requests.Forget(key);
        _store.State.AddApproved(key, AccessRequests.CleanLabel(request.Label), HistoryOptions.AutoApprover);
        if (_store.State.LeaseCount(key) < RelayStateStore.MaxLeasesPerIdentity) _store.AddLease(id!, key);
        if (before is not null && before != id) OnStatusChanged(before);
        OnStatusChanged(id!);
        _logger.LogInformation("Auto-approved {Who} for {Conversation}.", KeyText.Node(identity.Node), id);
        return (new RelayResponse { Op = request.Op, Id = request.Id, Status = StatusFor(identity, id!) }, server => DisconnectSessionsAsync(server, key, except: askingClient));
    }

    /// <summary>The conversation an access request names: a channel, or a DM that includes the asker's own node.</summary>
    private (ConversationId? Id, RelayResponse? Error) RequestedConversation(RelayIdentity identity, RelayRequest request)
    {
        if (!ConversationId.TryParse(request.Conversation, out var id)) return (null, Error(request, RelayErrors.BadRequest));
        if (id.IsDirect && !id.Includes(identity.Node)) return (null, Error(request, RelayErrors.BadRequest));
        return (id, null);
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
                return (Ok(StatusFor(admin, channel)), null);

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
                return (Ok(StatusFor(admin, asked.Conversation)), server => DisconnectSessionsAsync(server, key));
            }

            case RelayOps.AdminDeny:
            {
                var key = KeyText.Normalize(request.Key);
                var denied = key is null ? null : _requests.Deny(key);
                if (denied is null) return (Error(request, RelayErrors.BadRequest), null);
                OnStatusChanged(denied.Conversation);
                _logger.LogInformation("Admin {Node} denied {Who}.", adminNode, KeyText.Node(denied.Node));
                return (Ok(StatusFor(admin, denied.Conversation)), null);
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
    /// so a session that never sent a relay request is found too. <paramref name="except"/> (a client id) is left connected.
    /// </summary>
    private async Task DisconnectSessionsAsync(MqttServer server, string key, string? except = null)
    {
        foreach (var session in await server.GetSessionsAsync().ConfigureAwait(false))
        {
            if (session.Id == except) continue;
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
        try { session.TryEnqueueApplicationMessage(ResponseMessage(response), out _); }
        catch (Exception ex) { _logger.LogDebug(ex, "Could not answer {Client} (already gone?).", session.Id); }
    }

    internal static MqttApplicationMessage ResponseMessage(RelayResponse response) => new MqttApplicationMessageBuilder()
        .WithTopic(RelayProtocol.ResponseTopic)
        .WithPayload(RelayJson.Serialize(response))
        .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtMostOnce)
        .Build();
}
