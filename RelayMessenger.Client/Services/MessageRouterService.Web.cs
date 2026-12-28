using RelayMessenger.Client.Interops;
using RelayMessenger.Client.Services.Direct;
using RelayMessenger.Client.Services.Mesh;
using RelayMessenger.Shared;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Client.Services;

// What goes between web apps on <c>web/</c>, in a message (docs/direct-delivery-plan.md) and in a Direct channel
// (docs/conversation-modes-plan.md §5): the handlers beside the mesh one, what every text of a message goes through, whichever way it
// came, the confirmations, and requests. How the user sends says nothing about what arrives: all of it is shown.
// RADIO SAFETY: nothing here publishes on msh/. What the app answers to a stored packet goes out through
// OutboundQueue.EnqueueWeb only, a lane no radio can subscribe to.
public sealed partial class MessageRouterService
{
    /// <summary>The ids an own device or this one confirmed are remembered up to this many.</summary>
    private const int MaxRemembered = 2048;

    private readonly DeliveryModeService _delivery;
    private readonly ContactLinks _contactLinks;
    private readonly HashSet<uint> _openedThreads = new();                  // DM threads the user opened or a link made (guarded by _gate)
    private readonly Remembered<(uint Peer, uint Id)> _reported = new();     // texts of the peer an <c>ack</c> confirmed (ours or an own device's)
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
        lock (_gate) { return _openedThreads.Contains(peer) || _messages.HasShown(DirectId(peer)); }
    }

    /// <summary>
    /// Whether a location <paramref name="peer"/> shares is kept: only in a DM the user started or approved (a contact link
    /// they opened counts), never while a request waits and never from someone with no conversation.
    /// </summary>
    private bool TakesSharesFrom(uint peer) => !_delivery.IsWaiting(peer) && (HasConversation(peer) || _delivery.LinkOpened(peer));

    // ---- Receiving on web/ ----

    private DateTime NotLaterThanNow(DateTime? relayTimeUtc) => RelayNowUtc is var now && relayTimeUtc < now ? relayTimeUtc.Value : now;

    private void OnWebMessage(WebDelivery d) => Enqueue(new Inbound(new MeshDelivery(d.Topic, d.Payload, d.RelayTime, false)));

    // ---- A Direct channel ----

    /// <summary>
    /// What came in a Direct channel, live or from a history page. Dropped: a channel we do not have, what does not open, bad content,
    /// a repeat (also of what came on <c>msh/</c> under the same id) and what comes under another key than the one on record. It is
    /// shown whichever way the user sends there, and nothing is ever answered. A kind the app does not read is dropped.
    /// </summary>
    private async Task HandleWebChannelAsync(MeshIdentity me, WebTopic t, byte[] payload, DateTime? relayTimeUtc, bool replayed)
    {
        if (_channels.Channels.FirstOrDefault(c => DirectKeyOf(c).ChannelId == t.Address) is not { } channel) return;
        if (WebMessage.OpenForChannel(DirectKeyOf(channel).SealingKey, t, payload) is not { } content || !WebMessage.TryReadId(payload, out var id)) return;
        switch (t.Kind)
        {
            case WebTopic.Text when WebMessage.ReadText(content) is { } text:
                if (await TakesFromMemberAsync(me, t, id, text.Name, text.ShortName, relayTimeUtc).ConfigureAwait(false)) Show(text.Text, text.ReplyId, false);
                break;
            case WebTopic.React when WebMessage.ReadReaction(content) is { } reaction && MessageReactions.IsEmoji(reaction.Emoji):
                if (await TakesFromMemberAsync(me, t, id, reaction.Name, reaction.ShortName, relayTimeUtc).ConfigureAwait(false)) Show(reaction.Emoji, reaction.ReplyId, true);
                break;
            case WebTopic.NodeInfo:
                await HandleWebNodeInfoAsync(me, t, id, content, relayTimeUtc, replayed).ConfigureAwait(false);
                break;
            case WebTopic.Position when WebMessage.ReadLocation(content) is { } location:
                if (await TakesFromMemberAsync(me, t, id, location.Name, location.ShortName, relayTimeUtc).ConfigureAwait(false)) RecordMemberPosition(me, t, channel.Name, location.Position, relayTimeUtc);
                break;
            case WebTopic.Pin when WebMessage.ReadPin(content) is { } pin:
                if (await TakesFromMemberAsync(me, t, id, pin.Name, pin.ShortName, relayTimeUtc).ConfigureAwait(false)) TakeChannelPin(t.FromNode, id, pin, channel, relayTimeUtc);
                break;
            case WebTopic.Share when WebMessage.ReadShare(content) is { } share:
                if (!await TakesFromMemberAsync(me, t, id, share.Name, share.ShortName, relayTimeUtc).ConfigureAwait(false)) break;
                var own = t.FromNode == me.NodeNum;
                AddMessage(LinkNote(id, t.FromNode, own ? me.LongName : _nodes.DisplayName(t.FromNode), channel.Name, own, NotLaterThanNow(relayTimeUtc), RelayMsOf(relayTimeUtc) ?? RelayNowMs), replayed);
                break;
        }

        void Show(string text, uint replyId, bool isReaction)
        {
            var ours = t.FromNode == me.NodeNum;
            AddMessage(new ChatMessage(id, t.FromNode, MeshPacketCodec.BroadcastAddress, ours ? me.LongName : _nodes.DisplayName(t.FromNode), text, channel.Name, false, ours,
                NotLaterThanNow(relayTimeUtc), RelayMsOf(relayTimeUtc) ?? RelayNowMs, DeliveryMode.Direct, ReplyId: replyId, IsReaction: isReaction), replayed);
        }
    }

    /// <summary>
    /// Whether something another web app sent, under a key the relay had proven, is taken in: our own (another device's, or our copy that
    /// came back: whoever adds it tells whether it is news), or somebody else's that is no repeat, under a usable node number and the key
    /// on record. That person's key and names are recorded and they are seen on the web app, so the first message to them is Direct;
    /// theirs to us is a request all the same.
    /// </summary>
    private async Task<bool> TakesFromMemberAsync(MeshIdentity me, WebTopic t, uint id, string name, string shortName, DateTime? relayTimeUtc)
    {
        var (from, key) = (t.FromNode, t.FromKey);
        if (key.AsSpan().SequenceEqual(me.PublicKey)) return true;
        if (from == me.NodeNum || !MeshNodeNumber.IsUsable(from) || !MarkSeen(from, id)) return false;
        if (!_nodes.RecordMember(from, key, name, shortName, RelayMsOf(relayTimeUtc) ?? RelayNowMs)) return false;
        // Their key may be news: what waited for it is opened.
        if (IsWaitingForNodeInfo(from)) await RetryHeldForKeyAsync(from).ConfigureAwait(false);
        ReleaseHeldReactions(from);
        return true;
    }

    // ---- A message ----

    /// <summary>
    /// A Direct message, live or from a history page (the same handler; <paramref name="replayed"/> only keeps it from being
    /// reported when it is old, and the caps from running mid-stream). Nothing here enters the mesh decoder or the packet stream.
    /// Dropped unopened: a topic without our key. Dropped: what does not open, bad content, another key than the one on record.
    /// </summary>
    private async Task HandleWebAsync(string topic, byte[] payload, DateTime? relayTimeUtc, bool replayed)
    {
        if (_identity.Current is not { } me || !WebTopic.TryParse(topic, out var t)) return;
        if (!t.IsMessage) { await HandleWebChannelAsync(me, t, payload, relayTimeUtc, replayed).ConfigureAwait(false); return; }
        var fromOwn = t.FromKey.AsSpan().SequenceEqual(me.PublicKey);
        if (!fromOwn && !t.AddressKey.AsSpan().SequenceEqual(me.PublicKey)) return;
        if (WebMessage.Open(me.PrivateKey, t, payload) is not { } content || !WebMessage.TryReadId(payload, out var id)) return;

        var peerKey = fromOwn ? t.AddressKey : t.FromKey;
        var peer = fromOwn ? t.ToNode : t.FromNode;
        if (peer == me.NodeNum || !MeshNodeNumber.IsUsable(peer)) return;
        var from = fromOwn ? me.NodeNum : peer;
        var relayMs = RelayMsOf(relayTimeUtc) ?? RelayNowMs;
        await _delivery.EnsureLoadedAsync().ConfigureAwait(false);

        if (t.Kind == WebTopic.NodeInfo)
        {
            await HandleWebNodeInfoAsync(me, t, id, content, relayTimeUtc, replayed).ConfigureAwait(false);
            return;
        }
        if (t.Kind == WebTopic.Ack)
        {
            if (WebMessage.ReadAck(content) is not { } ack || !MarkSeen(from, id)) return;
            await Pins.LoadAsync().ConfigureAwait(false); // it may be about a pin from before the page was loaded
            HandleAck(peer, peerKey, fromOwn, ack, relayMs);
            return;
        }
        if (t.Kind == WebTopic.React)
        {
            if (WebMessage.ReadReaction(content) is not { } reaction || !MessageReactions.IsEmoji(reaction.Emoji)) return;
            // Theirs only under the key on record (another key is dropped) and in a conversation they may write to; never answered.
            var recorded = fromOwn ? null : _nodes.GetPublicKey(peer);
            if (recorded is not null && !recorded.AsSpan().SequenceEqual(peerKey)) return;
            if (!fromOwn && !MarkSeen(from, id)) return;
            if (!fromOwn) _nodes.NoteSealedNames(peer, peerKey, reaction.Name, reaction.ShortName, relayMs);
            var when = NotLaterThanNow(relayTimeUtc);
            var given = new ChatMessage(id, from, fromOwn ? peer : me.NodeNum, fromOwn ? me.LongName : NameOf(peer, string.Empty), reaction.Emoji, null, true, fromOwn,
                when, relayMs, DeliveryMode.Direct, ReplyId: reaction.ReplyId, IsReaction: true);
            // History comes newest first: their reaction can come before their key is on record, or while the conversation still
            // looks like a request (our own older text has not come yet). It waits for that, as their texts do.
            if (!fromOwn && (recorded is null || _delivery.IsWaiting(peer))) HoldReaction(new HeldReaction(peer, peerKey, given, replayed));
            else AddMessage(given, replayed);
            return;
        }
        if (t.Kind == WebTopic.Pin)
        {
            // Taken, it is confirmed as a text is; never one of somebody with no conversation here.
            if (WebMessage.ReadPin(content) is { } pin && TakeMessagePin(me, peer, peerKey, fromOwn, id, pin, relayTimeUtc) && !fromOwn && IsConfirmable(relayMs))
                await OweAckAsync(peer, id).ConfigureAwait(false);
            return;
        }
        if (t.Kind != WebTopic.Text || WebMessage.ReadText(content) is not { } text) return;
        // Our own copy comes back (live echo, or history after a reload): AddMessage tells whether it is news.
        if (!fromOwn && !MarkSeen(from, id)) return;

        // Our own text carries our names, which say nothing about them.
        var (sentName, sentShort) = fromOwn ? (string.Empty, string.Empty) : (Utf8Text.CutLine(text.Name, MeshIdentityService.MaxLongNameBytes), text.ShortName);
        var at = NotLaterThanNow(relayTimeUtc);
        var msg = new ChatMessage(id, from, fromOwn ? peer : me.NodeNum,
            fromOwn ? me.LongName : NameOf(peer, sentName), text.Text, null, true, fromOwn, at, relayMs, DeliveryMode.Direct, ReplyId: text.ReplyId);
        if (_archive?.Tombstones.IsHidden(msg, replayed) == true) return;
        var held = KnownMessage(from, id);
        if (fromOwn && held) { AddMessage(msg, replayed); return; }

        if (!await TakesTextAsync(new TextArrival(peer, !fromOwn, relayMs, FromRadio: false, new WebSender(peerKey, text.Invite, sentName, sentShort))).ConfigureAwait(false)) return;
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

    /// <summary>A text older than this is not confirmed any more: history may bring very old ones.</summary>
    internal static readonly TimeSpan ConfirmWindow = TimeSpan.FromDays(7);

    private bool IsConfirmable(long relayMs) => RelayNowMs - relayMs <= ConfirmWindow.TotalMilliseconds;

    /// <summary>
    /// An <c>ack</c>. From the peer it marks our texts and pins "delivered", whichever way they went, only when its key is the one on record; with
    /// none on record (history comes newest first, so it can come before our own text) <see cref="MarkReceipts"/> keeps the key and checks
    /// it when the text arrives. From an own device it marks nothing: its ids are confirmed already. It shows their web app, in a
    /// conversation the user started or approved.
    /// </summary>
    private void HandleAck(uint peer, byte[] peerKey, bool fromOwn, WebAck ack, long relayMs)
    {
        var recorded = _nodes.GetPublicKey(peer);
        if (recorded is not null && !recorded.AsSpan().SequenceEqual(peerKey))
        {
            _nodes.NoteOfferedKey(peer, peerKey, relayMs);
            return;
        }
        if (fromOwn) foreach (var id in ack.Ids) lock (_gate) { _reported.Add((peer, id)); }
        else MarkReceipts(peer, ack.Ids, Receipt.Delivered, peerKey);
        if (!TakesSharesFrom(peer)) return;
        if (recorded is null) _nodes.RecordContact(peer, peerKey, null, null, relayMs);
        NoteOnWeb(peer, peerKey, relayMs, theirs: !fromOwn);
        ReleaseHeldReactions(peer);
    }

    /// <summary>
    /// A Direct text or <c>ack</c> of this message arrived: the other person has the web app. Only what they sent themselves says when they
    /// were heard: ours, from another device of this identity or from history, tells nothing about when they were there.
    /// </summary>
    private void NoteOnWeb(uint peer, byte[] key, long relayMs, bool theirs)
    {
        if (theirs) _nodes.NoteHeardOnWeb(peer, key, relayMs);
        else _nodes.NoteSeenOnWeb(peer, key, relayMs);
    }

    private bool KnownMessage(uint from, uint id)
    {
        lock (_gate) { return _messages.Contains(from, id); }
    }

    /// <summary>The name a first Direct text carries is the sender's own: it stands in only where none is on record.</summary>
    private string NameOf(uint peer, string sealedName)
        => _nodes.GetUser(peer)?.LongName is { Length: > 0 } recorded ? recorded
            : sealedName.Length > 0 ? sealedName
            : _nodes.DisplayName(peer);

    // ---- What every text of a message goes through ----

    /// <summary>What a text on <c>web/</c> says of its sender: the peer's key, as the topic names it, the token of our contact link if they opened it, and their names (empty in our own text).</summary>
    private sealed record WebSender(byte[] Key, string? Invite, string Name, string ShortName);

    /// <param name="Peer">The other person's node.</param>
    /// <param name="FromPeer">They sent it; else it is ours, from another device.</param>
    /// <param name="FromRadio">
    /// Their radio wrote it: it came on <c>msh/</c>, sealed with their key, and the relay did not prove a web app's for it. One under a
    /// channel's key says nothing about them: anyone on the channel can write it.
    /// </param>
    /// <param name="Web">Null for a text on <c>msh/</c>, whose key is the recorded one.</param>
    private readonly record struct TextArrival(uint Peer, bool FromPeer, long RelayMs, bool FromRadio, WebSender? Web);

    /// <summary>
    /// Takes in a text of a message, from the peer or from one of our own devices, on <c>web/</c> or <c>msh/</c>: the key must be the one
    /// on record, and it is a request or a conversation. The conversation keeps its mode from here on: Broadcast when a radio wrote,
    /// which has no other way, else as it stands. False: dropped (a key that differs is recorded as a mismatch). The message itself is
    /// the caller's to add.
    /// </summary>
    private async Task<bool> TakesTextAsync(TextArrival a)
    {
        var recorded = _nodes.GetPublicKey(a.Peer);
        if (a.Web is { Key: var key })
        {
            var waiting = _delivery.IsWaiting(a.Peer);
            if ((recorded is not null && !recorded.AsSpan().SequenceEqual(key)) || (waiting && !await _delivery.NoteWaitingKeyAsync(a.Peer, key).ConfigureAwait(false)))
            {
                _nodes.NoteOfferedKey(a.Peer, key, a.RelayMs);
                return false;
            }
        }

        var standing = MessageRequests.Classify(new RequestInput(
            ConversationExists: HasConversation(a.Peer), LinkOpened: _delivery.LinkOpened(a.Peer),
            CarriesToken: a.FromPeer && await IsOurTokenAsync(a.Web?.Invite).ConfigureAwait(false),
            RequestWaiting: _delivery.IsWaiting(a.Peer), OwnText: !a.FromPeer));
        switch (standing)
        {
            case TextStanding.StartsRequest:
            case TextStanding.JoinsRequest: // history brings older texts last: the request starts at its earliest text
                await _delivery.SetWaitingAsync(a.Peer, a.RelayMs, a.Web?.Key).ConfigureAwait(false);
                break;
            case TextStanding.EndsRequest:
                // The user wrote to them from another device: it is a DM, as if approved.
                await ApproveRequestAsync(a.Peer).ConfigureAwait(false);
                break;
            // Every text of theirs brings their names, also after the key (our own text from another device) or under a new name.
            case TextStanding.NoRequest when a.Web is { } known:
                if (recorded is null) _nodes.RecordContact(a.Peer, known.Key, null, null, a.RelayMs);
                _nodes.NoteSealedNames(a.Peer, known.Key, known.Name, known.ShortName, a.RelayMs);
                break;
        }

        // Nothing about the person is learned from a request until the user approves it.
        if (standing is TextStanding.NoRequest or TextStanding.EndsRequest && a.Web is { } web) NoteOnWeb(a.Peer, web.Key, a.RelayMs, theirs: a.FromPeer);
        await _delivery.KeepModeAsync(a.Peer, a.FromRadio ? DeliveryMode.Broadcast : a.Web is not null ? DeliveryMode.Direct : _delivery.ModeOf(a.Peer)).ConfigureAwait(false);
        return true;
    }

    private async Task<bool> IsOurTokenAsync(string? invite)
    {
        if (string.IsNullOrEmpty(invite)) return false;
        try { return await _identity.IsContactTokenAsync(LinkPayload.Decode(invite)).ConfigureAwait(false); }
        catch (FormatException) { return false; }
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

    /// <summary>
    /// A text or a reaction somebody sent on <c>msh/</c>, in a channel or to us. Always shown, whichever way the user sends there. A web
    /// app's message (<paramref name="provenKey"/>) is confirmed as a Direct one is, on <c>web/</c>: no airtime, and no approval needed.
    /// </summary>
    /// <param name="provenKey">The public key the relay proved for the web app that sent it; null for a radio's packet.</param>
    private async Task HandleTextAsync(DecodedMeshPacket decoded, MeshIdentity? me, bool replayed, byte[]? provenKey)
    {
        var packet = decoded.Packet;
        var broadcast = packet.To == MeshPacketCodec.BroadcastAddress;
        if (!broadcast && (me is null || packet.To != me.NodeNum)) return;

        var data = decoded.Data!;
        var relayMs = RelayMsOf(decoded.RelayTimeUtc) ?? RelayNowMs;
        var msg = new ChatMessage(
            packet.Id, packet.From, packet.To,
            _nodes.DisplayName(packet.From),
            data.Payload.ToStringUtf8(),
            broadcast ? decoded.ChannelName : null,
            IsMessage: !broadcast,
            IsOutgoing: false,
            PacketTime(decoded),
            RelayMsOf(decoded.RelayTimeUtc),
            ReplyId: data.ReplyId,
            IsReaction: MeshPacketCodec.IsReaction(data));
        // A reaction that is not one emoji is not drawn anywhere.
        if (msg.IsReaction && !MessageReactions.IsEmoji(msg.Text)) return;
        if (broadcast)
        {
            AddMessage(msg, replayed);
            // Live only: history brings the NodeInfo of the time as well, and every old sender would be asked.
            if (!replayed && !IsStaleRequest(decoded) && IsUnknown(packet.From)) _ = AskNodeInfoAsync(packet.From, provenKey, ArrivalChannel(decoded));
            return;
        }
        if (_archive?.Tombstones.IsHidden(msg, replayed) == true) return;
        await _delivery.EnsureLoadedAsync().ConfigureAwait(false);
        var recorded = _nodes.GetPublicKey(packet.From);
        if (msg.IsReaction)
        {
            // A reaction never starts a request or joins one. Without a key on record there is no conversation it could belong to.
            if (recorded is null) return;
            if (_delivery.IsWaiting(packet.From)) HoldReaction(new HeldReaction(packet.From, recorded, msg, replayed));
            else AddMessage(msg, replayed);
            return;
        }

        var ofWebApp = provenKey is not null && recorded is not null && recorded.AsSpan().SequenceEqual(provenKey);
        if (ofWebApp) _nodes.NoteHeardOnWeb(packet.From, provenKey!, relayMs);
        var held = KnownMessage(packet.From, packet.Id);
        if (!await TakesTextAsync(new TextArrival(packet.From, true, relayMs, FromRadio: provenKey is null && decoded.IsPki, null)).ConfigureAwait(false)) return;
        if (decoded.IsPki) await _delivery.NoteKnowsUsAsync(packet.From, true).ConfigureAwait(false); // it was sealed with our key
        AddMessage(msg, replayed);
        await AfterTextShownAsync(packet.From, true).ConfigureAwait(false);
        if (ofWebApp && decoded.IsPki && !held && !_delivery.IsWaiting(packet.From) && IsConfirmable(relayMs)) await OweAckAsync(packet.From, packet.Id).ConfigureAwait(false);
    }

    /// <summary>Our own packet on <c>msh/</c>: a copy of what we sent, or a text of one of our other devices.</summary>
    private async Task HandleOwnTextAsync(DecodedMeshPacket decoded, MeshIdentity me, bool replayed)
    {
        var packet = decoded.Packet;
        var broadcast = packet.To == MeshPacketCodec.BroadcastAddress;
        var data = decoded.Data!;
        var msg = new ChatMessage(
            packet.Id, me.NodeNum, packet.To, me.LongName,
            data.Payload.ToStringUtf8(),
            broadcast ? decoded.ChannelName : null,
            IsMessage: !broadcast,
            IsOutgoing: true,
            PacketTime(decoded),
            RelayMsOf(decoded.RelayTimeUtc),
            ReplyId: data.ReplyId,
            IsReaction: MeshPacketCodec.IsReaction(data));
        if (msg.IsReaction && !MessageReactions.IsEmoji(msg.Text)) return;
        if (!broadcast && !msg.IsReaction && !KnownMessage(me.NodeNum, packet.Id) && _archive?.Tombstones.IsHidden(msg, replayed) != true)
            await TakesTextAsync(new TextArrival(packet.To, false, RelayMsOf(decoded.RelayTimeUtc) ?? RelayNowMs, FromRadio: false, null)).ConfigureAwait(false);
        AddMessage(msg, replayed);
    }

    // ---- What goes out on web/ ----

    /// <summary>
    /// An <c>ack</c> is owed to <paramref name="peer"/> for their text or pin <paramref name="id"/>: it joins the <c>ack</c> that still waits, up
    /// to <see cref="WebMessage.MaxAckIds"/>, else another goes. Not when it was confirmed already (also by an own device). The caller has
    /// checked everything else (no request waits, the text is new and not old). It goes on <c>web/</c> only, also for a text from
    /// history: a radio never gets it.
    /// </summary>
    private async Task OweAckAsync(uint peer, uint id)
    {
        if (_nodes.GetPublicKey(peer) is not { } peerKey) return;
        var me = await _identity.GetAsync().ConfigureAwait(false);
        WaitingIds? replace = null;
        List<uint> ids = [id];
        lock (_gate)
        {
            if (!_reported.Add((peer, id))) return;
            if (_waitingAcks.TryGetValue(peer, out var waiting) && _outbound.IsQueued(waiting.MessageId) && waiting.Ids.Count < WebMessage.MaxAckIds)
                (replace, ids) = (waiting, [.. waiting.Ids, id]);
        }
        var publish = Seal(ids);
        if (replace is null || !_outbound.ReplaceWaiting(replace.MessageId, publish))
        {
            // The waiting one went out meanwhile with its ids: this one carries the new id alone, so no id is sent twice.
            if (replace is not null) publish = Seal(ids = [id]);
            _outbound.EnqueueWeb(publish, OutboundKind.WebAck);
        }
        lock (_gate) { _waitingAcks[peer] = new WaitingIds(publish.Id, ids); }

        WebPublish Seal(List<uint> confirmed) => SealFor(me, peerKey, WebTopic.Ack, MeshCrypto.NewPacketId(), ServicesJson.Serialize(new WebAck([.. confirmed])));
    }

    private WebPublish BuildWebText(MeshIdentity me, uint to, byte[] key, string text, uint id, uint replyId, WebPosition? position = null)
    {
        var invite = _delivery.InviteFor(to) is { } token ? LinkPayload.Encode(token) : null;
        return SealFor(me, key, WebTopic.Text, id, ServicesJson.Serialize(new WebText(text, RelayNowMs, me.LongName, me.ShortName, invite, replyId, position)));
    }

    private WebPublish BuildWebReaction(MeshIdentity me, byte[] key, uint replyId, string emoji, uint id)
        => SealFor(me, key, WebTopic.React, id, ServicesJson.Serialize(new WebReaction(replyId, emoji, RelayNowMs, me.LongName, me.ShortName)));

    private WebPublish BuildChannelWebText(MeshIdentity me, MeshChannel channel, string text, uint id, uint replyId)
        => SealFor(me, channel, WebTopic.Text, id, ServicesJson.Serialize(new WebText(text, RelayNowMs, me.LongName, me.ShortName, ReplyId: replyId)));

    private WebPublish BuildChannelWebReaction(MeshIdentity me, MeshChannel channel, uint replyId, string emoji, uint id)
        => SealFor(me, channel, WebTopic.React, id, ServicesJson.Serialize(new WebReaction(replyId, emoji, RelayNowMs, me.LongName, me.ShortName)));

    /// <summary>Sealed between us and the person with <paramref name="key"/>.</summary>
    private static WebPublish SealFor(MeshIdentity me, byte[] key, string kind, uint id, byte[] content)
    {
        var topic = WebTopic.ForMessage(kind, key, me.PublicKey);
        return new WebPublish(topic.Topic, WebMessage.Seal(me.PrivateKey, topic, id, content), id);
    }

    /// <summary>Sealed for the members of a Direct channel.</summary>
    private WebPublish SealFor(MeshIdentity me, MeshChannel channel, string kind, uint id, byte[] content)
    {
        var key = DirectKeyOf(channel);
        var topic = WebTopic.ForChannel(kind, key.ChannelId, me.PublicKey);
        return new WebPublish(topic.Topic, WebMessage.SealForChannel(key.SealingKey, topic, id, content), id);
    }

    /// <summary>
    /// Our Direct text or reaction <paramref name="m"/>, sealed anew as <paramref name="id"/> (a resend). A location share keeps
    /// its position (<see cref="SharedPositionOf"/>): in Direct the words and the position are one message.
    /// </summary>
    private WebPublish BuildWebFor(MeshIdentity me, ChatMessage m, uint id)
    {
        if (m.IsMessage)
            return m.IsReaction ? BuildWebReaction(me, PeerKey(m.To), m.ReplyId, m.Text, id) : BuildWebText(me, m.To, PeerKey(m.To), m.Text, id, m.ReplyId, SharedPositionOf(me, m));
        var channel = ResolveChannel(m.Channel);
        return m.IsReaction ? BuildChannelWebReaction(me, channel, m.ReplyId, m.Text, id) : BuildChannelWebText(me, channel, m.Text, id, m.ReplyId);
    }

    /// <summary>The <c>web/</c> topic of our text or reaction <paramref name="m"/>.</summary>
    private WebTopic WebTopicOf(MeshIdentity me, ChatMessage m)
    {
        var kind = m.IsReaction ? WebTopic.React : WebTopic.Text;
        return m.IsMessage ? WebTopic.ForMessage(kind, PeerKey(m.To), me.PublicKey) : WebTopic.ForChannel(kind, DirectKeyOf(ResolveChannel(m.Channel)).ChannelId, me.PublicKey);
    }

    /// <summary>Opens our own sealed text or reaction; null when it was sealed for another key than <paramref name="topic"/> names now.</summary>
    private byte[]? OpenWeb(MeshIdentity me, ChatMessage m, WebTopic topic, byte[] payload)
        => m.IsMessage ? WebMessage.Open(me.PrivateKey, topic, payload) : WebMessage.OpenForChannel(DirectKeyOf(ResolveChannel(m.Channel)).SealingKey, topic, payload);

    /// <summary>
    /// The position our location share <paramref name="m"/> was made with on this visit (in either mode), for sealing it anew;
    /// it keeps its own time, so a resend never makes it look newer. Null for any other message, and for a share from before
    /// this page load: that one is sent again as the bytes it was (the position is inside) or, where those can no longer be
    /// used, as its words alone, as a Broadcast resend goes.
    /// </summary>
    private WebPosition? SharedPositionOf(MeshIdentity me, ChatMessage m)
    {
        if (!m.IsMessage || m.From != me.NodeNum || !LocationShare.IsShareBy(m.Text, m.From)) return null;
        lock (_gate) { return _sharedPositions.GetValueOrDefault((m.From, m.PacketId)); }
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
            return _messages.In(DirectId(peer)).LastOrDefault(m => m is { IsOutgoing: false, FromName.Length: > 0 } && m.FromName != MeshPacketCodec.FormatNodeId(peer))?.FromName;
        }
    }

    /// <summary>
    /// Approve: the request is a conversation as any other, in the mode it has. Records the key it held and the newest name, marks the
    /// person seen on the web app from the earliest Direct text held, ends the waiting, and confirms what it holds on <c>web/</c> with an
    /// <c>ack</c> when that person has the web app (not texts over 7 days old). Nothing when no request waits. Right after the start it waits for
    /// the messages kept on this device: before that it holds none that could be confirmed.
    /// </summary>
    public async Task ApproveRequestAsync(uint peer)
    {
        await WhenRestoredAsync().ConfigureAwait(false);
        await _delivery.EnsureLoadedAsync().ConfigureAwait(false);
        if (!_delivery.IsWaiting(peer)) return;
        ChatMessage[] held;
        lock (_gate) { held = _messages.In(DirectId(peer)).Where(m => !m.IsOutgoing).ToArray(); }
        var key = _delivery.WaitingKey(peer);
        var since = _delivery.WaitingSinceMs(peer) ?? RelayNowMs;
        if (key is not null) _nodes.RecordContact(peer, key, RequestName(peer), null, since);
        if ((key ?? _nodes.GetPublicKey(peer)) is { } seenKey)
            foreach (var m in held.Where(m => m.Mode == DeliveryMode.Direct)) _nodes.NoteHeardOnWeb(peer, seenKey, ArrivedMs(m));
        await _delivery.ClearWaitingAsync(peer).ConfigureAwait(false);
        // Nothing the request held was confirmed while it waited.
        if (_delivery.IsSeenOnWeb(peer))
            foreach (var m in held)
                if (IsConfirmable(ArrivedMs(m))) await OweAckAsync(peer, m.PacketId).ConfigureAwait(false);
        ReleaseHeldReactions(peer); // their reactions that waited with the request

        static long ArrivedMs(ChatMessage m) => m.RelayMs ?? RelayMsOf(m.TimestampUtc)!.Value;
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
                held = _messages.In(DirectId(peer)).Where(m => !m.IsOutgoing).Select(m => new HeldText(m.From, m.PacketId, m.RelayMs ?? 0)).ToList();
            }
            var cut = MessageRequests.TextsToCut(held).Select(h => h.PacketId).ToHashSet();
            if (cut.Count > 0) RemoveMessages(m => m.IsMessage && !m.IsOutgoing && m.From == peer && cut.Contains(m.PacketId));
        }
        foreach (var peer in MessageRequests.RequestsToDrop(_delivery.Requests)) OnRequestDropped?.Invoke(peer);
    }

    /// <summary>A DM thread was deleted or a request denied: its delivery entry (mode, waiting mark, link token) goes.</summary>
    internal void ForgetDelivery(IEnumerable<uint> peers)
    {
        peers = peers.ToArray();
        _ = ForgetPinsAsync((uint[])peers);
        foreach (var peer in peers)
        {
            CloseThread(peer);
            lock (_gate) { _heldReactions.RemoveAll(h => h.Peer == peer); } // a denied request's reactions go with it
            DropHeld(peer);
            _nodes.ForgetDmPosition(peer); // and the location shared in it: no pin outlives its conversation
            _ = _delivery.ForgetAsync(peer);
        }
    }

    /// <summary>Every conversation was deleted.</summary>
    internal Task ForgetAllDeliveryAsync()
    {
        lock (_gate) { _openedThreads.Clear(); _heldReactions.Clear(); }
        DropHeld(null);
        _nodes.ForgetDmPositions();
        _ = ForgetPinsAsync(null);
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
