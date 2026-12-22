using RelayMessenger.Client.Interops;
using RelayMessenger.Client.Services.Direct;
using RelayMessenger.Client.Services.Mesh;
using RelayMessenger.Shared;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Client.Services;

// Direct messages between web apps (docs/direct-delivery-plan.md): the <c>web/</c> handler beside the mesh one, the decision every
// direct text passes (<c>web/</c> and <c>msh/</c> alike), the <c>mode</c> notices, requests and the switch.
// RADIO SAFETY: nothing here publishes on msh/. What the app answers to a stored packet goes out through
// OutboundQueue.EnqueueWeb only, a lane no radio can subscribe to.
public sealed partial class MessageRouterService
{
    /// <summary>The ids an own device or this one reported as ignored, and the texts ignored, are remembered up to this many.</summary>
    private const int MaxRemembered = 2048;

    private readonly DeliveryModeService _delivery;
    private readonly ContactLinks _contactLinks;
    private readonly HashSet<uint> _openedThreads = new();                  // DM threads the user opened or a link made (guarded by _gate)
    private readonly Remembered<(uint Peer, uint Id)> _reported = new();     // texts of the peer a <c>mode</c> reported or an <c>ack</c> confirmed (ours or an own device's)
    private readonly Remembered<(uint From, uint Id)> _ignored = new();      // direct texts on msh/ that were ignored: a repeat is not acknowledged either
    private readonly Dictionary<uint, WaitingIds> _waitingModes = new();    // the <c>mode</c> that still waits in the queue, per peer (guarded by _gate)
    private readonly Dictionary<uint, WaitingIds> _waitingAcks = new();     // the <c>ack</c> that still waits in the queue, per peer (guarded by _gate)
    private readonly HashSet<(string Conversation, uint Target, string Emoji)> _reacting = new(); // reactions of ours being sent (guarded by _gate)
    private readonly List<HeldReaction> _heldReactions = new();              // the peer's reactions that wait for their key or the request's end (guarded by _gate)

    private sealed record WaitingIds(uint MessageId, List<uint> Ids);

    /// <summary>A peer's reaction in a DM, held until <paramref name="Key"/> is the one on record and no request waits.</summary>
    private sealed record HeldReaction(uint Peer, byte[] Key, ChatMessage Message, bool Replayed);

    /// <summary>A set that forgets its oldest entries.</summary>
    private sealed class Remembered<T> where T : notnull
    {
        private readonly HashSet<T> _set = new();
        private readonly Queue<T> _order = new();
        public bool Contains(T item) => _set.Contains(item);
        public bool Add(T item)
        {
            if (!_set.Add(item)) return false;
            _order.Enqueue(item);
            while (_order.Count > MaxRemembered) _set.Remove(_order.Dequeue());
            return true;
        }
    }

    /// <summary>Storage that keeps nothing, for a router built without one (tests): the switch then lasts for the session.</summary>
    private sealed class MemoryStorage : IStorageInterop
    {
        private readonly Dictionary<string, string> _items = new();
        public Task<string?> GetItemAsync(string key) => Task.FromResult(_items.GetValueOrDefault(key));
        public Task SetItemAsync(string key, string value) { _items[key] = value; return Task.CompletedTask; }
    }

    /// <summary>
    /// A request had to give way to a newer one (at most <see cref="MessageRequests.MaxRequests"/> wait): it goes as a denied one,
    /// which <see cref="ConversationService"/> carries out. Raised outside every lock.
    /// </summary>
    public event Action<uint>? OnRequestDropped;

    /// <summary>Relay time now, Unix ms.</summary>
    internal long RelayNowMs => new DateTimeOffset(DateTime.SpecifyKind(RelayNowUtc, DateTimeKind.Utc)).ToUnixTimeMilliseconds();

    // ---- Threads that exist ----

    /// <summary>Makes a DM thread count as a conversation before it has a message (the user opened it, or a link did). True when it was not yet.</summary>
    public bool OpenThread(uint peer)
    {
        lock (_gate) { return _openedThreads.Add(peer); }
    }

    /// <summary>The DM threads opened without a message yet.</summary>
    public IReadOnlyList<uint> OpenedThreads
    {
        get { lock (_gate) { return _openedThreads.ToList(); } }
    }

    internal void CloseThread(uint peer)
    {
        lock (_gate) { _openedThreads.Remove(peer); }
    }

    private bool HasConversation(uint peer)
    {
        lock (_gate) { return _openedThreads.Contains(peer) || (_threads.TryGetValue($"d:{peer}", out var list) && HasShownLocked(list)); }
    }

    /// <summary>
    /// Whether a location <paramref name="peer"/> shares is kept: only in a DM the user started or approved (a contact link
    /// they opened counts), never while a request waits and never from someone with no conversation.
    /// </summary>
    private bool TakesSharesFrom(uint peer)
        => _delivery.StateOf(peer, HasConversation(peer) || _delivery.LinkOpened(peer)).Standing == Standing.Approved;

    /// <summary>A thread of reactions only is no conversation: a reaction never starts one. Call under <c>_gate</c>.</summary>
    private static bool HasShownLocked(List<Entry> list)
    {
        foreach (var e in list) if (!e.Message.IsReaction) return true;
        return false;
    }

    // ---- Receiving on web/ ----

    private void OnWebMessage(WebDelivery d) => Enqueue(new Inbound(new MeshDelivery(d.Topic, d.Payload, d.RelayTime, false)));

    /// <summary>
    /// A Direct message, live or from a history page (the same handler; <paramref name="replayed"/> only keeps it from being
    /// reported when it is old, and the caps from running mid-stream). Nothing here enters the mesh decoder or the packet stream.
    /// Dropped unopened: a topic without our key. Dropped: what does not open, bad content, another key than the one on record.
    /// </summary>
    private async Task HandleWebAsync(string topic, byte[] payload, DateTime? relayTimeUtc, bool replayed)
    {
        if (_identity.Current is not { } me || !WebTopic.TryParse(topic, out var t)) return;
        var fromOwn = t.FromKey.AsSpan().SequenceEqual(me.PublicKey);
        if (!fromOwn && !t.ToKey.AsSpan().SequenceEqual(me.PublicKey)) return;
        if (WebMessage.Open(me.PrivateKey, t, payload) is not { } content || !WebMessage.TryReadId(payload, out var id)) return;

        var peerKey = fromOwn ? t.ToKey : t.FromKey;
        var peer = fromOwn ? t.ToNode : t.FromNode;
        if (peer == me.NodeNum || !MeshNodeNumber.IsUsable(peer)) return;
        var from = fromOwn ? me.NodeNum : peer;
        var relayMs = RelayMsOf(relayTimeUtc) ?? RelayNowMs;
        await _delivery.EnsureLoadedAsync().ConfigureAwait(false);

        if (t.Kind == WebTopic.Mode)
        {
            if (WebMessage.ReadMode(content) is { } mode && MarkSeen(from, id)) await HandleModeAsync(me, peer, peerKey, fromOwn, mode, relayMs).ConfigureAwait(false);
            return;
        }
        if (t.Kind == WebTopic.Ack)
        {
            if (WebMessage.ReadAck(content) is { } ack && MarkSeen(from, id)) await HandleAckAsync(me, peer, peerKey, fromOwn, ack, relayMs).ConfigureAwait(false);
            return;
        }
        if (t.Kind == WebTopic.React)
        {
            if (WebMessage.ReadReaction(content) is not { } reaction || !MessageReactions.IsEmoji(reaction.Emoji)) return;
            // Theirs only under the key on record (another key is dropped) and in a conversation they may write to; never answered.
            var recorded = fromOwn ? null : _nodes.GetPublicKey(peer);
            if (recorded is not null && !recorded.AsSpan().SequenceEqual(peerKey)) return;
            if (!fromOwn && !MarkSeen(from, id)) return;
            var when = relayTimeUtc is { } rt && rt < Clock() ? rt : Clock();
            var given = new ChatMessage(id, from, fromOwn ? peer : me.NodeNum, fromOwn ? me.LongName : NameOf(peer, string.Empty), reaction.Emoji, null, true, fromOwn,
                when, relayMs, DeliveryMode.Direct, ReplyId: reaction.ReplyId, IsReaction: true);
            // History comes newest first: their reaction can come before their key is on record, or while the conversation still
            // looks like a request (our own older text has not come yet). It waits for that, as their texts do.
            if (!fromOwn && (recorded is null || _delivery.IsWaiting(peer))) HoldReaction(new HeldReaction(peer, peerKey, given, replayed));
            else AddMessage(given, replayed);
            return;
        }
        if (WebMessage.ReadText(content) is not { } text) return;
        // Our own copy comes back (live echo, or history after a reload): AddMessage tells whether it is news.
        if (!fromOwn && !MarkSeen(from, id)) return;

        var sentName = fromOwn ? string.Empty : CutName(text.Name); // our own text carries our name, which says nothing about them
        var at = relayTimeUtc is { } r && r < Clock() ? r : Clock();
        var msg = new ChatMessage(id, from, fromOwn ? peer : me.NodeNum,
            fromOwn ? me.LongName : NameOf(peer, sentName), text.Text, null, true, fromOwn, at, relayMs, DeliveryMode.Direct, ReplyId: text.ReplyId);
        if (_archive?.Tombstones.IsHidden(msg, replayed) == true) return;
        var held = KnownMessage(from, id);
        if (fromOwn && held) { AddMessage(msg, replayed); return; }

        var arrival = new TextArrival(peer, from, !fromOwn, ArrivalPath.Web, id, relayMs, replayed, peerKey, text.Invite, sentName, Pki: true, WebProven: false);
        if (await DecideTextAsync(arrival).ConfigureAwait(false) is not { Show: true }) return;
        AddMessage(msg, replayed);
        await AfterTextShownAsync(peer, !fromOwn).ConfigureAwait(false);
        if (text.Position is { } shared && !fromOwn && !_delivery.IsWaiting(peer)
            && _nodes.GetPublicKey(peer) is { } onRecord && onRecord.AsSpan().SequenceEqual(peerKey))
            RecordSharedPosition(peer, shared, at, relayTimeUtc);
        // Nothing while a request waits (a stranger must not learn that the app got a text), nothing for a text this device had.
        if (!fromOwn && !held && !_delivery.IsWaiting(peer) && IsConfirmable(relayMs)) await OweAckAsync(peer, id).ConfigureAwait(false);
    }

    /// <summary>Records the location a Direct text carried as one that came in a DM; (0, 0) is dropped, a time after <paramref name="at"/> is clamped.</summary>
    private void RecordSharedPosition(uint peer, WebPosition shared, DateTime at, DateTime? relayTimeUtc)
        => _nodes.UpdateDmPosition(PositionNode(peer, shared.LatitudeI, shared.LongitudeI, 0, shared.PrecisionBits, shared.Time, at), relayTimeUtc);

    /// <summary>A text is confirmed only while it is not old: history may bring very old ones (the window of <c>mode</c>).</summary>
    private bool IsConfirmable(long relayMs) => RelayNowMs - relayMs <= DeliveryRules.ReportWindow.TotalMilliseconds;

    /// <summary>
    /// An <c>ack</c>. From the peer it marks our Direct texts "delivered", only when its key is the one on record; with none on
    /// record (history comes newest first, so it can come before our own text) <see cref="MarkReceipts"/> keeps the key and checks
    /// it when the text arrives. From an own device it marks nothing: its ids are confirmed already. Like a <c>mode</c> it shows
    /// their web app, in a conversation the user started or approved.
    /// </summary>
    private async Task HandleAckAsync(MeshIdentity me, uint peer, byte[] peerKey, bool fromOwn, WebAck ack, long relayMs)
    {
        var recorded = _nodes.GetPublicKey(peer);
        if (recorded is not null && !recorded.AsSpan().SequenceEqual(peerKey))
        {
            _nodes.NoteOfferedKey(peer, peerKey, relayMs);
            return;
        }
        if (fromOwn) foreach (var id in ack.Ids) lock (_gate) { _reported.Add((peer, id)); }
        else MarkReceipts(peer, ack.Ids, Receipt.Delivered, DeliveryMode.Direct, peerKey);

        var dm = _delivery.StateOf(peer, HasConversation(peer) || _delivery.LinkOpened(peer));
        var arrival = new Arrival(ArrivalKind.Mode, ArrivalPath.Web, relayMs, fromOwn ? ArrivalFrom.OwnDevice : ArrivalFrom.Peer, 0);
        if (DeliveryRules.Decide(arrival, dm, RelayNowMs) is { Show: true, NowSeen: true }) NoteSeen(peer, peerKey, relayMs, null);
    }

    private async Task HandleModeAsync(MeshIdentity me, uint peer, byte[] peerKey, bool fromOwn, WebMode mode, long relayMs)
    {
        var recorded = _nodes.GetPublicKey(peer);
        if (recorded is not null && !recorded.AsSpan().SequenceEqual(peerKey))
        {
            _nodes.NoteOfferedKey(peer, peerKey, relayMs);
            return;
        }
        // Only a conversation the user started or approved is told anything: a request that waits answers nothing.
        var dm = _delivery.StateOf(peer, HasConversation(peer) || _delivery.LinkOpened(peer)); // a link the user opened is a conversation they started
        var arrival = new Arrival(ArrivalKind.Mode, ArrivalPath.Web, relayMs, fromOwn ? ArrivalFrom.OwnDevice : ArrivalFrom.Peer, 0);
        var decision = DeliveryRules.Decide(arrival, dm, RelayNowMs);
        if (!decision.Show) return;
        if (decision.NowSeen) NoteSeen(peer, peerKey, relayMs, null);
        // Reported by one device: the others need not report it again. An own device's mode marks nothing.
        if (fromOwn) foreach (var id in mode.Ignored) lock (_gate) { _reported.Add((peer, id)); }
        if (decision.Marks) MarkReceipts(peer, mode.Ignored, Receipt.Ignored, DeliveryMode.Broadcast);
    }

    private bool KnownMessage(uint from, uint id)
    {
        lock (_gate) { return _messageKeys.Contains((from, id)); }
    }

    /// <summary>The name a first Direct text carries is the sender's own: it stands in only where none is on record.</summary>
    private string NameOf(uint peer, string sealedName)
        => _nodes.GetUser(peer)?.LongName is { Length: > 0 } recorded ? recorded
            : sealedName.Length > 0 ? sealedName
            : _nodes.DisplayName(peer);

    private static string CutName(string? name)
    {
        var text = (name ?? string.Empty).Trim();
        if (text.Length <= MeshIdentityService.MaxLongName) return text;
        text = text[..MeshIdentityService.MaxLongName];
        return char.IsHighSurrogate(text[^1]) ? text[..^1] : text;
    }

    /// <summary>Their web app is seen from <paramref name="relayMs"/>. A key not yet on record is recorded first (a Direct message opened with it, so it is theirs).</summary>
    private void NoteSeen(uint peer, byte[] key, long relayMs, string? sealedName)
    {
        if (_nodes.GetPublicKey(peer) is null) _nodes.RecordContact(peer, key, sealedName, null, relayMs);
        _nodes.NoteSeenOnWeb(peer, key, relayMs);
        ReleaseHeldReactions(peer);
    }

    // ---- The decision every direct text passes ----

    /// <param name="Peer">The other person's node.</param>
    /// <param name="From">The node that sent the packet (the peer, or us when it comes from an own device).</param>
    /// <param name="Key">The peer's key the <c>web/</c> topic names; null on <c>msh/</c>, where it is the recorded one.</param>
    /// <param name="Pki">Sealed with the peer's key: only such a text is reported in a <c>mode</c>.</param>
    /// <param name="WebProven">A live <c>msh/</c> packet whose proven key is the one on record.</param>
    private readonly record struct TextArrival(uint Peer, uint From, bool FromPeer, ArrivalPath Path, uint Id, long RelayMs, bool Replayed,
        byte[]? Key, string? Invite, string? SealedName, bool Pki, bool WebProven);

    /// <summary>
    /// Decides a direct text, from the peer or from one of our own devices, on <c>web/</c> or <c>msh/</c>: the key must be the one
    /// on record, it is a request or a DM, <see cref="DeliveryRules"/> says whether it is shown and what is owed, and the
    /// side effects of that happen here (the person seen on the web app, a <c>mode</c> queued). Null: dropped (a key that
    /// differs is recorded as today's mismatch). The message itself is the caller's to add.
    /// </summary>
    private async Task<DeliveryDecision?> DecideTextAsync(TextArrival a)
    {
        var recorded = _nodes.GetPublicKey(a.Peer);
        if (a.Key is { } key)
        {
            var waiting = _delivery.IsWaiting(a.Peer);
            if ((recorded is not null && !recorded.AsSpan().SequenceEqual(key)) || (waiting && !await _delivery.NoteWaitingKeyAsync(a.Peer, key).ConfigureAwait(false)))
            {
                _nodes.NoteOfferedKey(a.Peer, key, a.RelayMs);
                return null;
            }
        }

        var standing = MessageRequests.Classify(new RequestInput(
            ConversationExists: HasConversation(a.Peer), UserWroteFirst: false, LinkOpened: _delivery.LinkOpened(a.Peer),
            CarriesToken: a.FromPeer && await IsOurTokenAsync(a.Invite).ConfigureAwait(false),
            RequestWaiting: _delivery.IsWaiting(a.Peer), OwnText: !a.FromPeer));
        switch (standing)
        {
            case TextStanding.StartsRequest:
            case TextStanding.JoinsRequest: // history brings older texts last: the request starts at its earliest text
                await _delivery.SetWaitingAsync(a.Peer, a.RelayMs, a.Key).ConfigureAwait(false);
                break;
            case TextStanding.EndsRequest:
                // The user wrote to them from another device: it is a DM, as if approved.
                await ApproveRequestAsync(a.Peer).ConfigureAwait(false);
                break;
            // Also when the key came first and no name with it (our own text from another device): their text brings the name.
            case TextStanding.NoRequest when a.Key is { } known && (recorded is null || a.SealedName is { Length: > 0 } && _nodes.GetUser(a.Peer)?.LongName is not { Length: > 0 }):
                _nodes.RecordContact(a.Peer, known, a.SealedName, null, a.RelayMs);
                break;
        }

        var approved = standing is TextStanding.NoRequest or TextStanding.EndsRequest;
        var arrival = new Arrival(ArrivalKind.Text, a.Path, a.RelayMs, a.FromPeer ? ArrivalFrom.Peer : ArrivalFrom.OwnDevice, a.Id, a.WebProven);
        var decision = DeliveryRules.Decide(arrival, _delivery.StateOf(a.Peer, approved), RelayNowMs);
        var peerKey = a.Key ?? _nodes.GetPublicKey(a.Peer);
        if (decision.NowSeen && peerKey is not null) _nodes.NoteSeenOnWeb(a.Peer, peerKey, a.RelayMs);
        if (!decision.Show && a.Path == ArrivalPath.Mesh) lock (_gate) { _ignored.Add((a.From, a.Id)); }
        // A text under a channel key can be forged by anyone on the channel: only one sealed with the peer's key is answered.
        if (decision.Owed is { } owed && (owed.IgnoredId is null || a.Pki)) await OweModeAsync(a.Peer, owed.IgnoredId).ConfigureAwait(false);
        return decision;
    }

    private async Task<bool> IsOurTokenAsync(string? invite)
    {
        if (string.IsNullOrEmpty(invite)) return false;
        try { return await _identity.IsContactTokenAsync(ContactLink.FromBase64Url(invite)).ConfigureAwait(false); }
        catch (FormatException) { return false; }
    }

    /// <summary>Whether a direct text on <c>msh/</c> was ignored (a Direct conversation): a radio's repeat of it is not acknowledged either.</summary>
    private bool IsIgnoredText(uint from, uint id)
    {
        lock (_gate) { return _ignored.Contains((from, id)); }
    }

    /// <summary>
    /// A shown text of theirs: the token of their link is no longer needed, and a request keeps only what its caps allow. A text
    /// of either side may have recorded their key: their held reactions may show.
    /// </summary>
    private async Task AfterTextShownAsync(uint peer, bool fromPeer)
    {
        if (fromPeer && _delivery.InviteFor(peer) is not null) await _delivery.ClearInviteAsync(peer).ConfigureAwait(false);
        if (_delivery.IsWaiting(peer)) EnforceRequestCaps(peer);
        else ReleaseHeldReactions(peer);
    }

    // ---- Reactions that wait ----

    /// <summary>The peers' reactions held at most, the oldest going first (a stranger's flood must not grow without end).</summary>
    private const int MaxHeldReactions = 256;

    private void HoldReaction(HeldReaction held)
    {
        lock (_gate)
        {
            _heldReactions.Add(held);
            if (_heldReactions.Count > MaxHeldReactions) _heldReactions.RemoveAt(0);
        }
    }

    /// <summary>
    /// The held reactions of <paramref name="only"/> (null: of everyone) whose key is now the one on record, while no request of
    /// theirs waits, are shown; those whose key differs from the record go. The others wait on.
    /// </summary>
    private void ReleaseHeldReactions(uint? only)
    {
        HeldReaction[] held;
        lock (_gate)
        {
            if (_heldReactions.Count == 0) return;
            held = _heldReactions.Where(h => only is null || h.Peer == only).ToArray();
        }
        var done = new List<HeldReaction>();
        var shown = new List<HeldReaction>();
        foreach (var h in held)
        {
            if (_delivery.IsWaiting(h.Peer) || _nodes.GetPublicKey(h.Peer) is not { } recorded) continue;
            done.Add(h);
            if (recorded.AsSpan().SequenceEqual(h.Key)) shown.Add(h);
        }
        if (done.Count == 0) return;
        lock (_gate) { _heldReactions.RemoveAll(h => done.Exists(d => ReferenceEquals(d, h))); }
        foreach (var h in shown) AddMessage(h.Message, h.Replayed);
    }

    /// <summary>A direct text on <c>msh/</c> from the peer. False when it is ignored (nothing is shown, saved or acknowledged).</summary>
    private async Task<bool> HandleTextAsync(DecodedMeshPacket decoded, MeshIdentity? me, bool replayed, string? relaySource, byte[]? relayKey)
    {
        var packet = decoded.Packet;
        var broadcast = packet.To == MeshPacketCodec.BroadcastAddress;
        if (!broadcast && (me is null || packet.To != me.NodeNum)) return true;

        var data = decoded.Data!;
        var msg = new ChatMessage(
            packet.Id, packet.From, packet.To,
            _nodes.DisplayName(packet.From),
            data.Payload.ToStringUtf8(),
            broadcast ? decoded.ChannelName : null,
            IsDirect: !broadcast,
            IsOutgoing: false,
            PacketTime(decoded),
            RelayMsOf(decoded.RelayTimeUtc),
            ReplyId: data.ReplyId,
            IsReaction: MeshPacketCodec.IsReaction(data));
        // A reaction that is not one emoji is not drawn anywhere; a radio that wants an acknowledgment still gets it.
        if (msg.IsReaction && !MessageReactions.IsEmoji(msg.Text)) return true;
        if (broadcast) { AddMessage(msg, replayed); return true; }
        if (_archive?.Tombstones.IsHidden(msg, replayed) == true) return true;
        if (msg.IsReaction)
        {
            // A reaction never starts a request or joins one, and is never reported in a mode (it is no text the user missed).
            await _delivery.EnsureLoadedAsync().ConfigureAwait(false);
            if (_nodes.GetPublicKey(packet.From) is not { } known) return true;
            // A Direct conversation takes their reactions on web/ only, as their texts (DeliveryRules): one on msh/ since the switch
            // is ignored and not acknowledged, like a text. Under a channel key anyone on the channel could have sent it.
            var relayMs = RelayMsOf(decoded.RelayTimeUtc) ?? RelayNowMs;
            if (_delivery.StateOf(packet.From, HasConversation(packet.From)) is { IsDirect: true, SinceMs: { } since } && relayMs > since)
            {
                lock (_gate) { _ignored.Add((packet.From, packet.Id)); }
                return false;
            }
            if (_delivery.IsWaiting(packet.From)) HoldReaction(new HeldReaction(packet.From, known, msg, replayed));
            else AddMessage(msg, replayed);
            return true;
        }

        var recorded = _nodes.GetPublicKey(packet.From);
        var webProven = !replayed && relaySource == RelayProperties.SourceWebProven && relayKey is not null && recorded is not null && recorded.AsSpan().SequenceEqual(relayKey);
        var arrival = new TextArrival(packet.From, packet.From, true, ArrivalPath.Mesh, packet.Id, RelayMsOf(decoded.RelayTimeUtc) ?? RelayNowMs, replayed,
            null, null, null, decoded.IsPki, webProven);
        if (await DecideTextAsync(arrival).ConfigureAwait(false) is not { Show: true }) return false;
        AddMessage(msg, replayed);
        await AfterTextShownAsync(packet.From, true).ConfigureAwait(false);
        return true;
    }

    /// <summary>Our own packet on <c>msh/</c>: a copy of what we sent, or a text of one of our other devices (an ignored Broadcast one stays unseen).</summary>
    private async Task HandleOwnTextAsync(DecodedMeshPacket decoded, MeshIdentity me, bool replayed)
    {
        var packet = decoded.Packet;
        var broadcast = packet.To == MeshPacketCodec.BroadcastAddress;
        var data = decoded.Data!;
        var msg = new ChatMessage(
            packet.Id, me.NodeNum, packet.To, me.LongName,
            data.Payload.ToStringUtf8(),
            broadcast ? decoded.ChannelName : null,
            IsDirect: !broadcast,
            IsOutgoing: true,
            PacketTime(decoded),
            RelayMsOf(decoded.RelayTimeUtc),
            ReplyId: data.ReplyId,
            IsReaction: MeshPacketCodec.IsReaction(data));
        if (msg.IsReaction && !MessageReactions.IsEmoji(msg.Text)) return;
        if (!broadcast && !msg.IsReaction && !KnownMessage(me.NodeNum, packet.Id) && _archive?.Tombstones.IsHidden(msg, replayed) != true)
        {
            var arrival = new TextArrival(packet.To, me.NodeNum, false, ArrivalPath.Mesh, packet.Id, RelayMsOf(decoded.RelayTimeUtc) ?? RelayNowMs, replayed,
                null, null, null, decoded.IsPki, false);
            if (await DecideTextAsync(arrival).ConfigureAwait(false) is not { Show: true }) return;
        }
        AddMessage(msg, replayed);
    }

    // ---- What goes out by itself ----

    /// <summary>
    /// A <c>mode</c> is owed to <paramref name="peer"/>: <paramref name="ignoredId"/> names the text it reports, or null for an empty
    /// one ("this conversation is Direct"). An id joins the <c>mode</c> that still waits, up to <see cref="WebMessage.MaxIgnoredIds"/>,
    /// else another goes; an id that was reported already (also by an own device) is not reported again. Goes on <c>web/</c> only,
    /// also for a text from history: a radio never gets an answer.
    /// </summary>
    private Task OweModeAsync(uint peer, uint? ignoredId)
        => OweIdsAsync(peer, ignoredId, WebTopic.Mode, OutboundKind.WebMode, _waitingModes, WebMessage.MaxIgnoredIds, ids => ServicesJson.Serialize(new WebMode(ids)));

    /// <summary>
    /// An <c>ack</c> is owed to <paramref name="peer"/> for their Direct text <paramref name="id"/>: it joins the <c>ack</c> that
    /// still waits, up to <see cref="WebMessage.MaxAckIds"/>, else another goes. Not when it was confirmed already (also by an own
    /// device). The caller has checked everything else (no request waits, the text is new and not old); web/ only.
    /// </summary>
    private Task OweAckAsync(uint peer, uint id)
        => OweIdsAsync(peer, id, WebTopic.Ack, OutboundKind.WebAck, _waitingAcks, WebMessage.MaxAckIds, ids => ServicesJson.Serialize(new WebAck(ids)));

    private async Task OweIdsAsync(uint peer, uint? newId, string kind, OutboundKind outKind, Dictionary<uint, WaitingIds> waitingByPeer, int max, Func<uint[], byte[]> content)
    {
        if (_nodes.GetPublicKey(peer) is not { } peerKey) return;
        var me = await _identity.GetAsync().ConfigureAwait(false);
        var id = MeshCrypto.NewPacketId();
        WaitingIds? replace = null;
        List<uint> ids;
        lock (_gate)
        {
            if (newId is { } reported && !_reported.Add((peer, reported))) return;
            waitingByPeer.TryGetValue(peer, out var waiting);
            if (waiting is not null && !_outbound.IsQueued(waiting.MessageId)) waiting = null;
            if (newId is null) { if (waiting is not null) return; ids = []; }
            else if (waiting is not null && waiting.Ids.Count < max) { replace = waiting; ids = [.. waiting.Ids, newId.Value]; }
            else ids = [newId.Value];
        }
        var topic = WebTopic.Build(kind, peerKey, me.PublicKey);
        var publish = new WebPublish(topic.Topic, WebMessage.Seal(me.PrivateKey, topic, id, content([.. ids])), id);
        if (replace is not null && !_outbound.ReplaceWaiting(replace.MessageId, publish))
        {
            // The waiting one went out meanwhile with its ids: this one carries the new id alone, so no id is sent twice.
            ids = [newId!.Value];
            publish = new WebPublish(topic.Topic, WebMessage.Seal(me.PrivateKey, topic, id, content([.. ids])), id);
            replace = null;
        }
        if (replace is null) _outbound.EnqueueWeb(publish, outKind);
        lock (_gate) { waitingByPeer[peer] = new WaitingIds(id, ids); }
    }

    private WebPublish BuildWebText(MeshIdentity me, uint to, byte[] key, string text, uint id, uint replyId, WebPosition? position = null)
    {
        var topic = WebTopic.Build(WebTopic.Text, key, me.PublicKey);
        var invite = _delivery.InviteFor(to) is { } token ? ContactLink.ToBase64Url(token) : null;
        var content = ServicesJson.Serialize(new WebText(text, RelayNowMs, me.LongName ?? string.Empty, invite, replyId, position));
        return new WebPublish(topic.Topic, WebMessage.Seal(me.PrivateKey, topic, id, content), id);
    }

    private WebPublish BuildWebReaction(MeshIdentity me, byte[] key, uint replyId, string emoji, uint id)
    {
        var topic = WebTopic.Build(WebTopic.React, key, me.PublicKey);
        var content = ServicesJson.Serialize(new WebReaction(replyId, emoji, RelayNowMs));
        return new WebPublish(topic.Topic, WebMessage.Seal(me.PrivateKey, topic, id, content), id);
    }

    /// <summary>
    /// Our Direct text or reaction <paramref name="m"/>, sealed anew as <paramref name="id"/> (a resend). A location share keeps
    /// its position (<see cref="SharedPositionOf"/>): in Direct the words and the position are one message.
    /// </summary>
    private WebPublish BuildWebFor(MeshIdentity me, ChatMessage m, byte[] key, uint id)
        => m.IsReaction ? BuildWebReaction(me, key, m.ReplyId, m.Text, id) : BuildWebText(me, m.To, key, m.Text, id, m.ReplyId, SharedPositionOf(me, m));

    /// <summary>
    /// The position our location share <paramref name="m"/> was made with on this visit (in either mode), for sealing it anew;
    /// it keeps its own time, so a resend never makes it look newer. Null for any other message, and for a share from before
    /// this page load: that one is sent again as the bytes it was (the position is inside) or, where those can no longer be
    /// used, as its words alone, as a Broadcast resend goes.
    /// </summary>
    private WebPosition? SharedPositionOf(MeshIdentity me, ChatMessage m)
    {
        if (!m.IsDirect || m.From != me.NodeNum || !LocationShare.IsShareBy(m.Text, m.From)) return null;
        lock (_gate) { return _sharedPositions.GetValueOrDefault((m.From, m.PacketId)); }
    }

    /// <summary>Our text or reaction <paramref name="m"/> as Meshtastic carries it (a resend).</summary>
    private static Meshtastic.Protobufs.Data DataFor(ChatMessage m) => MeshPacketCodec.TextData(m.Text, m.ReplyId, emoji: m.IsReaction);

    /// <summary>
    /// The user turns Direct on or off for a DM (<see cref="DeliveryModeService"/> keeps the choice). On: from the relay's
    /// current time, and one empty <c>mode</c> goes out so the other app knows at once (only when it went from off to on, and not
    /// while locked). Off: nothing goes out.
    /// </summary>
    public async Task SetDirectDeliveryAsync(uint peer, bool direct)
    {
        await _delivery.EnsureLoadedAsync().ConfigureAwait(false);
        if (!direct) { await _delivery.TurnOffAsync(peer).ConfigureAwait(false); return; }
        if (await _delivery.TurnOnAsync(peer, RelayNowMs).ConfigureAwait(false)) await OweModeAsync(peer, null).ConfigureAwait(false);
    }

    // ---- Requests ----

    /// <summary>A first text from someone this device has no conversation with waits as a request until the user approves or denies it.</summary>
    public bool IsRequest(uint peer) => _delivery.IsWaiting(peer);

    /// <summary>
    /// The sender's name for a request's title: the newest name its texts carried (the sealed one, cut to the app's limit), or
    /// null when they carried none. The recorded name, when there is one, is the caller's first choice.
    /// </summary>
    public string? RequestName(uint peer)
    {
        lock (_gate)
        {
            if (!_threads.TryGetValue($"d:{peer}", out var thread)) return null;
            for (var i = thread.Count - 1; i >= 0; i--)
                if (thread[i].Message is { IsOutgoing: false, FromName: { Length: > 0 } name } && name != MeshPacketCodec.FormatNodeId(peer)) return name;
            return null;
        }
    }

    /// <summary>
    /// Approve: the request is a DM as any other. Records the key it held and the newest name, marks the person seen on the web app
    /// from the earliest Direct text held, ends the waiting, and sends the empty <c>mode</c> when the DM is Direct and the request
    /// holds Broadcast texts of theirs (their app learns that this one is Direct), and confirms the Direct texts it holds with an
    /// <c>ack</c> (not those over 7 days old). Nothing when no request waits.
    /// </summary>
    public async Task ApproveRequestAsync(uint peer)
    {
        await _delivery.EnsureLoadedAsync().ConfigureAwait(false);
        if (!_delivery.IsWaiting(peer)) return;
        ChatMessage[] held;
        lock (_gate) { held = _threads.TryGetValue($"d:{peer}", out var thread) ? thread.Select(e => e.Message).ToArray() : []; }
        var key = _delivery.WaitingKey(peer);
        var since = _delivery.WaitingSinceMs(peer) ?? RelayNowMs;
        if (key is not null) _nodes.RecordContact(peer, key, RequestName(peer), null, since);
        var approval = MessageRequests.Approve(
            held.Select(m => new ApprovedText(m.Mode == DeliveryMode.Direct ? ArrivalPath.Web : ArrivalPath.Mesh, m.RelayMs ?? new DateTimeOffset(DateTime.SpecifyKind(m.TimestampUtc, DateTimeKind.Utc)).ToUnixTimeMilliseconds(), !m.IsOutgoing)).ToList(),
            seenBefore: _nodes.GetWebSinceMs(peer) is not null, off: _delivery.IsOff(peer));
        if (approval.SeenFromMs is { } seenFrom && (key ?? _nodes.GetPublicKey(peer)) is { } seenKey) _nodes.NoteSeenOnWeb(peer, seenKey, seenFrom);
        await _delivery.ClearWaitingAsync(peer).ConfigureAwait(false);
        if (approval.OwesEmptyMode) await OweModeAsync(peer, null).ConfigureAwait(false);
        // The Direct texts the request held were not confirmed while it waited.
        foreach (var m in held)
            if (m is { IsOutgoing: false, Mode: DeliveryMode.Direct } && IsConfirmable(m.RelayMs ?? new DateTimeOffset(DateTime.SpecifyKind(m.TimestampUtc, DateTimeKind.Utc)).ToUnixTimeMilliseconds()))
                await OweAckAsync(peer, m.PacketId).ConfigureAwait(false);
        ReleaseHeldReactions(peer); // their reactions that waited with the request
    }

    /// <summary>
    /// The caps on requests (20 texts each, 50 requests), which run only while no history stream is pending (history comes newest
    /// first, so a real conversation looks like a request until our own older text arrives) and once when it ends. A cut text is
    /// removed without a tombstone: a flood must not push the user's own deletions out of that bounded list. A request that gives
    /// way is raised as <see cref="OnRequestDropped"/>.
    /// </summary>
    private void EnforceRequestCaps(uint? only)
    {
        lock (_gate) { if (_streaming) return; }
        foreach (var peer in only is { } one ? [one] : _delivery.WaitingPeers)
        {
            if (!_delivery.IsWaiting(peer)) continue;
            List<HeldText> held;
            lock (_gate)
            {
                held = _threads.TryGetValue($"d:{peer}", out var thread)
                    ? thread.Where(e => !e.Message.IsOutgoing).Select(e => new HeldText(e.Message.From, e.Message.PacketId, e.Message.RelayMs ?? 0)).ToList()
                    : [];
            }
            var cut = MessageRequests.TextsToCut(held).Select(h => h.PacketId).ToHashSet();
            if (cut.Count > 0) RemoveMessages(m => m.IsDirect && !m.IsOutgoing && m.From == peer && cut.Contains(m.PacketId));
        }
        foreach (var peer in MessageRequests.RequestsToDrop(_delivery.Requests)) OnRequestDropped?.Invoke(peer);
    }

    /// <summary>A DM thread was deleted or a request denied: its delivery entry (switch, waiting mark, link token) goes.</summary>
    internal void ForgetDelivery(IEnumerable<uint> peers)
    {
        foreach (var peer in peers)
        {
            CloseThread(peer);
            lock (_gate) { _heldReactions.RemoveAll(h => h.Peer == peer); } // a denied request's reactions go with it
            _nodes.ForgetDmPosition(peer); // and the location shared in it: no pin outlives its conversation
            _ = _delivery.ForgetAsync(peer);
        }
    }

    /// <summary>Every conversation was deleted.</summary>
    internal Task ForgetAllDeliveryAsync()
    {
        lock (_gate) { _openedThreads.Clear(); _heldReactions.Clear(); }
        _nodes.ForgetDmPositions();
        return _delivery.ForgetAllAsync();
    }

    // ---- Contact links ----

    /// <summary>
    /// Opens a contact link (the address, "Join link" or a link in a message): records the key and names, marks the person seen on
    /// the web app, and, when a request of theirs waits, approves it (the user opened their link, so none is needed). Publishes
    /// nothing. A link whose key differs from the key a waiting request holds is refused like one that differs from the record.
    /// </summary>
    public async Task<ContactOpenResult> OpenContactLinkAsync(string? link)
    {
        // A link in the address at start-up can arrive before the saved nodes are read: its key must meet the one on record.
        await _nodes.LoadAsync().ConfigureAwait(false);
        await _delivery.EnsureLoadedAsync().ConfigureAwait(false);
        ContactLink.TryParse(link, out var contact, out _);
        if (contact is not null && _delivery.WaitingKey(contact.Node) is { } held && !held.AsSpan().SequenceEqual(contact.Key))
            return new ContactOpenResult(ContactOutcome.KeyDiffers, contact.Node);
        var result = await _contactLinks.OpenAsync(link, RelayNowMs).ConfigureAwait(false);
        if (result.Outcome == ContactOutcome.KeyDiffers && contact is not null) return result with { Peer = contact.Node };
        if (result is { Outcome: ContactOutcome.Opened, Peer: { } peer })
        {
            if (_delivery.IsWaiting(peer)) await ApproveRequestAsync(peer).ConfigureAwait(false);
            else ReleaseHeldReactions(peer); // the link recorded their key
        }
        return result;
    }
}
