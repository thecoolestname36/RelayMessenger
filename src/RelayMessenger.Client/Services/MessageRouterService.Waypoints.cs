using Google.Protobuf;
using Meshtastic.Protobufs;
using RelayMessenger.Client.Services.Direct;
using RelayMessenger.Client.Services.Mesh;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Client.Services;

/// <summary>
/// What the user fills in for a waypoint. <paramref name="Id"/> 0 = a new one. <paramref name="Icon"/> is a Unicode
/// code point (0 = 📍); <paramref name="Locked"/> locks it to our node; <paramref name="ExpiresUtc"/> null = never.
/// </summary>
/// <param name="To">
/// The places a new waypoint is sent to, channels and conversations (null: <see cref="WaypointChannels.DefaultFor"/>). A change and a
/// delete always go to the places it went to.
/// </param>
public sealed record WaypointDraft(uint Id, double Latitude, double Longitude, string Name, string Description, int Icon, bool Locked, DateTime? ExpiresUtc,
    IReadOnlyList<ConversationKey>? To = null);

/// <summary>A place a pin can be sent to, as the editor lists it. <paramref name="Why"/>: what stands in the way; null when it can be ticked.</summary>
public sealed record PinChoice(ConversationKey Conversation, string Name, DeliveryMode Mode, string? Why);

/// <summary>A pin as a line in the thread of a message. <paramref name="Status"/>: what became of our send; null for a pin we did not send there.</summary>
public sealed record PinLine(uint PinId, DateTime AtUtc, bool IsOurs, string Title, string Icon, string? Status, bool Failed);

// Waypoints, the pins on the map (docs/conversation-modes-plan.md §4.8): received, sent, changed and deleted in the places each was sent
// to, every place by its own rule: a channel the way the user sends there, a message by its conversation's mode. The places and what
// became of each send are MapPinBook's. RADIO SAFETY: what goes Direct goes on web/ and causes nothing on msh/; a stored pin that comes
// back is recorded, never answered and never sent again.
public sealed partial class MessageRouterService
{
    /// <summary>The default waypoint icon, 📍 (as in the Meshtastic apps).</summary>
    public const int DefaultWaypointIcon = 0x1F4CD;

    /// <summary>Waypoint name and description limits in UTF-8 bytes (firmware buffers of 30 and 100, less the terminator).</summary>
    public const int MaxWaypointNameBytes = WebMessage.MaxPinTitleBytes;
    public const int MaxWaypointDescriptionBytes = WebMessage.MaxPinMessageBytes;

    /// <summary>The latest expiry a waypoint can carry (the wire's int.MaxValue epoch second is reserved for "never").</summary>
    public static readonly DateTime MaxWaypointExpiryUtc = DateTime.UnixEpoch.AddSeconds(int.MaxValue - 1);

    private readonly HashSet<uint> _supersededPinSends = new(); // ids of our sends that a later version of the pin replaced (guarded by _gate)
    private MapPinBook? _pins;

    /// <summary>Where each pin was sent to and received from, and what became of our sends.</summary>
    public MapPinBook Pins
    {
        get
        {
            lock (_gate)
            {
                if (_pins is null)
                {
                    _pins = new MapPinBook(_storage ?? new MemoryStorage(), _logger);
                    _ = _pins.LoadAsync();
                }
                return _pins;
            }
        }
    }

    /// <summary>Reads what <see cref="PinChoices"/> and the sends go by. Never needed twice.</summary>
    public async Task LoadPinsAsync()
    {
        await _delivery.EnsureLoadedAsync().ConfigureAwait(false);
        await NamesReadAsync().ConfigureAwait(false);
        await Pins.LoadAsync().ConfigureAwait(false);
    }

    // ---- Where a pin can go ----

    /// <summary>The channels, by number, then the conversations, by name, each with what stands in the way. A request that waits is no conversation yet.</summary>
    public IReadOnlyList<PinChoice> PinChoices()
    {
        var channels = _channels.ByNumber.Select(c => Choice(ConversationKey.ForChannel(c.Name), c.Name));
        var people = DirectPeers().Union(OpenedThreads).Where(p => !_delivery.IsWaiting(p))
            .Select(p => Choice(ConversationKey.ForDirect(p), _nodes.DisplayName(p)))
            .OrderBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase);
        return [.. channels, .. people];

        PinChoice Choice(ConversationKey key, string name) => new(key, name, SendsAs(key), PinBlock(key));
    }

    /// <summary>Why a pin cannot be sent there right now; null when it can.</summary>
    private string? PinBlock(ConversationKey to)
    {
        if (to.DirectNode is not { } peer) return SendsOnBroadcast(to) ? null : NoWebChannel(ResolveChannel(to.Channel));
        var block = BlockOf(to);
        if (block == SendBlock.NotApproved) return "Needs the admin's approval";
        if (block != SendBlock.None) return SendBlockText.Of(block, _nodes.DisplayName(peer));
        return _delivery.ModeOf(peer) == DeliveryMode.Direct && _mqtt.WebDm == WebDmStatus.Unproven ? "The server could not confirm your key." : null;
    }

    private string PlaceName(ConversationKey place) => place.DirectNode is { } peer ? _nodes.DisplayName(peer) : place.Channel!;

    /// <summary>A place is still what it was: a channel of this name may since be another one, or gone.</summary>
    private bool StillThere(PinPlace place)
        => place.Peer is not null || (_channels.Channels.FirstOrDefault(c => c.Name == place.Channel) is { } channel && ChannelId(channel) == place.ChannelHash);

    /// <summary>
    /// The places a change of <paramref name="stored"/> goes to: where it was sent and received, else (nothing noted) the channel it was
    /// made on. Never another one: what stood in a message must not turn up in a channel.
    /// </summary>
    private List<ConversationKey> PlacesOf(MeshWaypoint stored)
    {
        var pin = Pins.Get(stored.Id);
        if (pin is null)
        {
            if (stored.Channel is not { } name) throw new InvalidOperationException("It is not known where this waypoint was sent.");
            return _channels.Channels.Any(c => c.Name == name) ? [ConversationKey.ForChannel(name)] : throw Removed(name);
        }
        var there = pin.Places.Where(StillThere).Select(p => p.Conversation).ToList();
        return there.Count > 0 ? there : throw Removed(pin.Places[0].Channel!);

        static InvalidOperationException Removed(string channel) => new($"The channel \"{channel}\" this waypoint was sent to has been removed.");
    }

    // ---- Sending ----

    /// <summary>
    /// Sends a new or changed waypoint to its places and shows it on our map straight away. A new one (<see cref="WaypointDraft.Id"/> 0)
    /// gets a random id, the same in every place; one that went to more than one place is locked to its maker. Returns the id.
    /// Throws <see cref="InvalidOperationException"/>, sending nothing, when a ticked place cannot be written to (for a change: when none can).
    /// </summary>
    public async Task<uint> SendWaypointAsync(WaypointDraft draft, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(draft);
        ValidatePoint(draft.Latitude, draft.Longitude);
        uint expire = int.MaxValue; // never, as the Android app sends it
        if (draft.ExpiresUtc is { } exp)
        {
            if (exp <= DateTime.UtcNow) throw new ArgumentException("The expiry must be in the future.", nameof(draft));
            // The wire field is epoch seconds and int.MaxValue (2038-01-19) means "never": anything at or past it
            // would read as never, or wrap to 1970 and delete the waypoint on every node.
            var seconds = new DateTimeOffset(DateTime.SpecifyKind(exp, DateTimeKind.Utc)).ToUnixTimeSeconds();
            if (seconds >= int.MaxValue) throw new ArgumentException($"Pick an expiry before {MaxWaypointExpiryUtc:yyyy-MM-dd}.", nameof(draft));
            expire = (uint)seconds;
        }
        var me = await _identity.GetAsync(ct).ConfigureAwait(false);
        await LoadPinsAsync().ConfigureAwait(false);
        List<ConversationKey> places;
        var maker = me.NodeNum;
        var total = 0;
        if (draft.Id == 0)
        {
            places = draft.To?.Distinct().ToList()
                ?? (WaypointChannels.DefaultFor(_channels.ByNumber) is { } channel ? [ConversationKey.ForChannel(channel)] : []);
            if (places.Count == 0) throw new InvalidOperationException("Tick at least one place to send it to.");
            foreach (var place in places)
                if (PinBlock(place) is { } why) throw new InvalidOperationException($"{PlaceName(place)}: {why}");
        }
        else
        {
            // Saving an edit of a waypoint deleted meanwhile would bring it back (and step around its lock).
            var stored = _nodes.GetWaypoint(draft.Id) ?? throw new InvalidOperationException("That waypoint was deleted meanwhile.");
            if (!stored.IsModifiableBy(me.NodeNum)) throw new InvalidOperationException("This waypoint is locked by the node that made it.");
            places = PlacesOf(stored);
            maker = Pins.Get(draft.Id)?.Maker ?? stored.From;
            total = Pins.Get(draft.Id)?.Places.Count ?? 0;
        }

        var id = draft.Id != 0 ? draft.Id : MeshCrypto.NewPacketId();
        // Whoever is in only one of the places could not change it in the others.
        var several = Math.Max(total, places.Count) > 1 && maker == me.NodeNum;
        var content = new PinContent(
            (int)Math.Round(draft.Latitude * 1e7), (int)Math.Round(draft.Longitude * 1e7), expire, draft.Locked || several ? me.NodeNum : 0u,
            Utf8Text.CutLine(draft.Name, MaxWaypointNameBytes), Utf8Text.Cut(draft.Description, MaxWaypointDescriptionBytes),
            (uint)(draft.Icon > 0 ? draft.Icon : DefaultWaypointIcon));
        await DeliverPinAsync(me, id, content, places, ct).ConfigureAwait(false);
        _nodes.UpdateWaypoint(new MeshWaypoint(id, me.NodeNum, content.LatitudeI / 1e7, content.LongitudeI / 1e7, content.Title, content.Message, (int)content.Icon,
            ExpiryFromWire(content.Expire), _nodes.LocalWaypointStamp(id), content.LockedTo, places.FirstOrDefault(p => p.DirectNode is null)?.Channel));
        return id;
    }

    /// <summary>
    /// Deletes a waypoint for everyone: re-sends it with <c>expire = 1</c> (how Meshtastic deletes) to every place it went to,
    /// and removes it here. Only allowed when it is unlocked or locked to us.
    /// </summary>
    public async Task DeleteWaypointAsync(uint id, CancellationToken ct = default)
    {
        var me = await _identity.GetAsync(ct).ConfigureAwait(false);
        await LoadPinsAsync().ConfigureAwait(false);
        var stored = _nodes.GetWaypoint(id) ?? throw new InvalidOperationException("That waypoint is no longer on the map.");
        if (!stored.IsModifiableBy(me.NodeNum))
            throw new InvalidOperationException("This waypoint is locked by the node that made it.");

        var content = new PinContent((int)Math.Round(stored.Latitude * 1e7), (int)Math.Round(stored.Longitude * 1e7), 1, stored.LockedTo,
            stored.Name, stored.Description, (uint)Math.Max(0, stored.Icon));
        await DeliverPinAsync(me, id, content, PlacesOf(stored), ct).ConfigureAwait(false);
        _nodes.UpdateWaypoint(stored with { ExpiresUtc = DateTime.UnixEpoch.AddSeconds(1), ReceivedUtc = _nodes.LocalWaypointStamp(id) });
    }

    /// <summary>
    /// Conversations were deleted here (null: every one), so the pins that stood in them go too, as a location shared there does; one that
    /// is somewhere else as well stays there. On this device only: nothing is sent.
    /// </summary>
    private async Task ForgetPinsAsync(IReadOnlyCollection<uint>? peers)
    {
        foreach (var id in await Pins.ForgetAsync(peers).ConfigureAwait(false))
            if (_nodes.GetWaypoint(id) is { } gone) _nodes.UpdateWaypoint(gone with { ExpiresUtc = DateTime.UnixEpoch.AddSeconds(1), ReceivedUtc = _nodes.LocalWaypointStamp(id) });
    }

    /// <summary>One version of a pin to each of its places; one that cannot be written to keeps that it did not go there.</summary>
    private async Task DeliverPinAsync(MeshIdentity me, uint id, PinContent content, List<ConversationKey> places, CancellationToken ct)
    {
        var blocked = places.Select(p => (Place: p, Why: PinBlock(p))).Where(b => b.Why is not null).ToList();
        if (blocked.Count == places.Count) throw new InvalidOperationException($"{PlaceName(blocked[0].Place)}: {blocked[0].Why}");
        lock (_gate)
        {
            foreach (var place in Pins.Get(id)?.Places ?? [])
                if (place.State != PinSend.None) _supersededPinSends.Add(place.SendId);
        }
        // A new id: it was never used for this version, so it can be sent under it later. What the other person's device said was about the version before.
        foreach (var (place, _) in blocked)
            Pins.Update(id, place, p => p with { SendId = MeshCrypto.NewPacketId(), State = PinSend.NotSent, Refused = BroadcastRefusal.None, OnWeb = false, Noticed = false, Receipt = Receipt.None });
        foreach (var place in places.Where(p => blocked.All(b => b.Place != p)))
            await SendPinToAsync(me, id, content, place, MeshCrypto.NewPacketId(), onWeb: false, ct).ConfigureAwait(false);
    }

    /// <summary>One send to one place, the way the user sends there, under <paramref name="sendId"/>. Noted before it is queued.</summary>
    private async Task SendPinToAsync(MeshIdentity me, uint id, PinContent content, ConversationKey to, uint sendId, bool onWeb, CancellationToken ct)
    {
        HookOutbound();
        var slot = unchecked((uint)HashCode.Combine(id, to.DirectNode, to.Channel));
        if (to.DirectNode is { } peer)
        {
            var (_, key, mode) = await OpenToWriteAsync(peer, ct).ConfigureAwait(false);
            Note(null, mode);
            if (mode == DeliveryMode.Direct) _outbound.EnqueueWeb(SealFor(me, key, WebTopic.Pin, sendId, WebContent(me, id, content)), OutboundKind.WebText);
            else _outbound.Enqueue(MeshPacketCodec.BuildPkiPacket(_mqtt.Region, me, peer, key, MeshPacketCodec.WaypointData(Waypoint(id, content)), sendId, wantAck: true), OutboundKind.Waypoint, slot);
            return;
        }

        var channel = ResolveChannel(to.Channel);
        if (SendsBroadcastOn(channel.Name))
        {
            await AnnounceNamesOnAsync(channel, me).ConfigureAwait(false);
            var publish = MeshPacketCodec.BuildChannelPacket(_mqtt.Region, me, channel, MeshPacketCodec.WaypointData(Waypoint(id, content)), packetId: sendId);
            Note(channel, DeliveryMode.Broadcast);
            _outbound.Enqueue(publish, OutboundKind.Waypoint, slot);
        }
        else
        {
            var web = SealFor(me, channel, WebTopic.Pin, sendId, WebContent(me, id, content));
            Note(channel, DeliveryMode.Direct);
            _outbound.EnqueueWeb(web, OutboundKind.WebText);
        }

        void Note(MeshChannel? inChannel, DeliveryMode mode)
        {
            var held = Pins.Get(id)?.In(to);
            Pins.Put(id, new PinPlace(to.Channel, inChannel is null ? null : ChannelId(inChannel), to.DirectNode, held?.From ?? me.NodeNum,
                held?.AtMs ?? RelayNowMs, sendId, mode, PinSend.Sending, OnWeb: onWeb), content);
        }
    }

    /// <summary>
    /// Sends a pin to one place again, by the user's tap, where our send did not get through: the way the user sends there now, under the
    /// same id and as it was (a radio that could not take it has seen that id, so it gets a new one). After a refused Broadcast it goes on Broadcast after all. False when there is nothing to send there.
    /// Throws <see cref="InvalidOperationException"/> when the place cannot be written to (any more).
    /// </summary>
    public async Task<bool> ResendPinAsync(uint id, ConversationKey to, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(to);
        var me = await _identity.GetAsync(ct).ConfigureAwait(false);
        await LoadPinsAsync().ConfigureAwait(false);
        if (Pins.Get(id) is not { Content: { } content } pin || pin.In(to) is not { IsProblem: true } place) return false;
        if (!StillThere(place)) throw new InvalidOperationException($"The channel \"{place.Channel}\" this waypoint was sent to has been removed.");
        var mode = SendsAs(to);
        var onWeb = place.OnWeb || place.State == PinSend.FellBack;
        if (place.State == PinSend.FellBack && mode == DeliveryMode.Direct) return false;
        if (PinBlock(to) is { } why) throw new InvalidOperationException(why);
        if (mode == DeliveryMode.Direct && onWeb) // the web apps have it already
        {
            Pins.Update(id, to, p => p with { State = PinSend.FellBack, Noticed = false });
            return true;
        }
        _outbound.ForgetFailed(place.SendId);
        await SendPinToAsync(me, id, content, to, place.NotReceived ? MeshCrypto.NewPacketId() : place.SendId, onWeb, ct).ConfigureAwait(false);
        return true;
    }

    private static Waypoint Waypoint(uint id, PinContent c) => new()
    {
        Id = id, LatitudeI = c.LatitudeI, LongitudeI = c.LongitudeI, Expire = c.Expire, LockedTo = c.LockedTo,
        Name = c.Title, Description = c.Message, Icon = c.Icon,
    };

    private byte[] WebContent(MeshIdentity me, uint id, PinContent c)
        => ServicesJson.Serialize(new WebPin(id, c.LatitudeI, c.LongitudeI, c.Expire, c.LockedTo, c.Title, c.Message, c.Icon, RelayNowMs, me.LongName, me.ShortName));

    // ---- What became of a send ----

    private void SettlePin(uint sendId, Func<PinPlace, PinPlace> change)
    {
        // One that was given up too: our own copy can still come back, which shows that the relay has it.
        if (Pins.Sent(sendId) is not var (pin, place) || place.State is not (PinSend.Sending or PinSend.Unconfirmed or PinSend.Failed)) return;
        Pins.Update(pin.Id, place.Conversation, change);
        OnSendQueueChanged?.Invoke();
    }

    private void PinSent(uint sendId) => SettlePin(sendId, p => p.Refused != BroadcastRefusal.None && p.Mode == DeliveryMode.Direct
        ? p with { State = PinSend.FellBack, OnWeb = true }
        : p with { State = PinSend.Sent });

    private void PinWebGivenUp(uint sendId, bool unconfirmed)
        => SettlePin(sendId, p => p with { State = unconfirmed ? PinSend.Unconfirmed : p.Refused != BroadcastRefusal.None ? PinSend.NotSent : PinSend.Failed });

    /// <summary>
    /// A pin of ours was given up on <c>msh/</c>. Refused, it goes Direct under the same id, in a channel to its members, in a message only to
    /// somebody who was seen on the web app; else nobody has it. Either way the map says so, because the user sent it by hand.
    /// </summary>
    private void PinGivenUp(uint sendId, BroadcastRefusal refusal, bool unconfirmed)
    {
        if (Pins.Sent(sendId) is not var (pin, place) || place.State != PinSend.Sending) return;
        WebPublish? web = null;
        if (refusal != BroadcastRefusal.None && !place.OnWeb && pin.Content is { } content && _identity.Current is { } me && StillThere(place))
        {
            if (place.Peer is { } peer)
            {
                if (_delivery.IsSeenOnWeb(peer) && _nodes.GetPublicKey(peer) is { } key) web = SealFor(me, key, WebTopic.Pin, sendId, WebContent(me, pin.Id, content));
            }
            else if (ResolveChannel(place.Channel) is var channel && NoWebChannel(channel) is null)
                web = SealFor(me, channel, WebTopic.Pin, sendId, WebContent(me, pin.Id, content));
        }
        SettlePin(sendId, p => refusal == BroadcastRefusal.None ? p with { State = unconfirmed ? PinSend.Unconfirmed : PinSend.Failed }
            : web is not null ? p with { Mode = DeliveryMode.Direct, Refused = refusal }
            : p with { State = p.OnWeb ? PinSend.FellBack : PinSend.NotSent, Refused = refusal });
        if (web is not null) _outbound.EnqueueWeb(web, OutboundKind.WebText);
    }

    // ---- Receiving ----

    /// <summary>
    /// Somebody's waypoint on <c>msh/</c>. One sealed to us that was taken is confirmed as a text is: to a radio that asks for it over the
    /// mesh (<see cref="AnswerWantAck"/>, live only), to a web app on <c>web/</c>, at no airtime.
    /// </summary>
    private async Task HandleWaypointAsync(DecodedMeshPacket decoded, MeshIdentity? me, bool replayed, byte[]? provenKey)
    {
        var packet = decoded.Packet;
        if (!TakeMeshPin(decoded) || me is null || packet.To != me.NodeNum) return;
        if (provenKey is null)
        {
            if (!replayed) AnswerWantAck(decoded, me);
        }
        else if (decoded.IsPki && _nodes.GetPublicKey(packet.From) is { } recorded && recorded.AsSpan().SequenceEqual(provenKey)
            && IsConfirmable(RelayMsOf(decoded.RelayTimeUtc) ?? RelayNowMs))
            await OweAckAsync(packet.From, packet.Id).ConfigureAwait(false);
    }

    /// <summary>Whether the waypoint was taken in.</summary>
    private bool TakeMeshPin(DecodedMeshPacket decoded)
    {
        Waypoint wp;
        try { wp = Meshtastic.Protobufs.Waypoint.Parser.ParseFrom(decoded.Data!.Payload); }
        catch (InvalidProtocolBufferException) { return false; }

        var from = decoded.Packet.From;
        var ours = from == _identity.Current?.NodeNum;
        // One sealed to us is a pin in a message: taken only where a shared location is, so a stranger cannot put one on the map.
        if (decoded.IsPki && !ours && !TakesSharesFrom(from)) return false;
        PinPlace? place = null;
        if (decoded.IsPki) place = new PinPlace(null, null, ours ? decoded.Packet.To : from, from, RelayNowMs);
        else if (ArrivalChannel(decoded) is { } name) place = new PinPlace(name, ChannelId(ResolveChannel(name)), null, from, RelayNowMs);
        if (place is not null) place = place with { AtMs = RelayMsOf(decoded.RelayTimeUtc) ?? place.AtMs };
        return TakePin(from, wp, SourceChannel(decoded), place, PacketTime(decoded), decoded.RelayTimeUtc);
    }

    // An echo of a waypoint packet we sent. One of a version this session has replaced since (still queued when we changed or deleted
    // it, so it reaches the relay after) is stale.
    private void HandleOwnWaypoint(DecodedMeshPacket decoded)
    {
        lock (_gate) { if (_supersededPinSends.Contains(decoded.Packet.Id)) return; }
        TakeMeshPin(decoded);
    }

    /// <summary>A pin a member sent in a Direct channel, live or from history; ours, from here or another of our devices, too.</summary>
    private void TakeChannelPin(uint from, uint id, WebPin pin, MeshChannel channel, DateTime? relayTimeUtc)
    {
        if (from == _identity.Current?.NodeNum && !TakesOwnEcho(id)) return;
        var at = NotLaterThanNow(relayTimeUtc);
        TakePin(from, FromWeb(pin), channel.Name, new PinPlace(channel.Name, ChannelId(channel), null, from, RelayMsOf(relayTimeUtc) ?? RelayNowMs), at, relayTimeUtc);
    }

    /// <summary>
    /// A pin in a message. Theirs is taken only where a shared location is (<see cref="TakesSharesFrom"/>) and under the key on record.
    /// Returns whether it was.
    /// </summary>
    private bool TakeMessagePin(MeshIdentity me, uint peer, byte[] peerKey, bool fromOwn, uint id, WebPin pin, DateTime? relayTimeUtc)
    {
        var relayMs = RelayMsOf(relayTimeUtc) ?? RelayNowMs;
        if (fromOwn)
        {
            if (!TakesOwnEcho(id)) return false;
        }
        else
        {
            if (!TakesSharesFrom(peer) || (_nodes.GetPublicKey(peer) is { } recorded && !recorded.AsSpan().SequenceEqual(peerKey)) || !MarkSeen(peer, id)) return false;
            _nodes.NoteSealedNames(peer, peerKey, pin.Name, pin.ShortName, relayMs);
        }
        var from = fromOwn ? me.NodeNum : peer;
        return TakePin(from, FromWeb(pin), null, new PinPlace(null, null, peer, from, relayMs), NotLaterThanNow(relayTimeUtc), relayTimeUtc);
    }

    /// <summary>Our own send that comes back shows that the relay has it; one of a replaced version is not taken.</summary>
    private bool TakesOwnEcho(uint sendId)
    {
        lock (_gate) { if (_supersededPinSends.Contains(sendId)) return false; }
        if (_outbound.MarkArrived(sendId)) PinSent(sendId);
        return true;
    }

    private static Waypoint FromWeb(WebPin p) => Waypoint(p.PinId, new PinContent(p.LatitudeI, p.LongitudeI, p.Expire, p.LockedTo, p.Title, p.Message, p.Icon));

    /// <summary>Whether the waypoint was taken in: not when it is locked by somebody else.</summary>
    private bool TakePin(uint from, Waypoint wp, string? channel, PinPlace? place, DateTime at, DateTime? relayTimeUtc)
    {
        if (wp.Id == 0) return false;
        // Meshtastic lock rules: a waypoint locked to a node can only be created, changed or deleted by that node,
        // so a stranger can neither take one over nor unlock it (locked_to = 0) by reusing its id.
        if (wp.LockedTo != 0 && wp.LockedTo != from) return false;
        if (_nodes.GetWaypoint(wp.Id) is { } stored && !stored.IsModifiableBy(from)) return false;

        var now = RelayNowUtc;
        DateTime? expires = ExpiryFromWire(wp.Expire);
        var lat = wp.LatitudeI / 1e7;
        var lon = wp.LongitudeI / 1e7;
        // Without a position (or with an expiry that has passed) it is a delete: UpdateWaypoint drops expired entries, and ignores
        // one at a place that does not exist.
        if (lat == 0 && lon == 0) expires = now.AddSeconds(-1);

        // The place first: whoever redraws for the waypoint finds it.
        if (place is not null) Pins.Received(wp.Id, place);
        _nodes.UpdateWaypoint(new MeshWaypoint(wp.Id, from, lat, lon, Utf8Text.CutLine(wp.Name, MaxWaypointNameBytes), Utf8Text.Cut(wp.Description, MaxWaypointDescriptionBytes), (int)wp.Icon, expires, at, wp.LockedTo, channel), now, relayTimeUtc);
        return true;
    }

    /// <summary>Waypoint <c>expire</c>: 0 and int.MaxValue mean never (the Android app sends the latter), else epoch seconds.</summary>
    private static DateTime? ExpiryFromWire(uint expire)
        => expire is 0 or int.MaxValue ? null : DateTimeOffset.FromUnixTimeSeconds(expire).UtcDateTime;

    /// <summary>The pins that stand in the thread of the message with <paramref name="peer"/>, newest first; one that is gone from the map is gone here.</summary>
    public IReadOnlyList<PinLine> PinLines(uint peer)
    {
        var here = ConversationKey.ForDirect(peer);
        var waypoints = _nodes.GetWaypoints().ToDictionary(w => w.Id);
        var me = _identity.Current?.NodeNum;
        return Pins.All
            .Select(pin => (Pin: pin, Place: pin.In(here)))
            .Where(x => x.Place is not null && waypoints.ContainsKey(x.Pin.Id))
            .Select(x => (w: waypoints[x.Pin.Id], p: x.Place!))
            .OrderByDescending(x => x.p.AtMs)
            .Select(x => new PinLine(x.w.Id, DateTimeOffset.FromUnixTimeMilliseconds(x.p.AtMs).UtcDateTime, x.p.State != PinSend.None || x.p.From == me,
                x.w.Name, MapOverlayBuilder.IconText(x.w.Icon), x.p.State == PinSend.None ? null : MapPinText.Title(x.p), x.p.IsProblem))
            .ToList();
    }
}
