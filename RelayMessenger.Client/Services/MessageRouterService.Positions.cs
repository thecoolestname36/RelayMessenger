using Google.Protobuf;
using Meshtastic.Protobufs;
using RelayMessenger.Client.Services.Mesh;
using RelayMessenger.Shared;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Client.Services;

// Positions: what the mesh and the web apps report, our own on the channel that shares it, and the requests for one, ours and
// others', which are on msh/ only. RADIO SAFETY: what goes Direct goes on web/ and causes nothing on msh/.
public sealed partial class MessageRouterService
{
    /// <summary>At most one position reply per this long, overall (firmware's <c>allocReply</c> throttle).</summary>
    private static readonly TimeSpan PositionReplyThrottle = TimeSpan.FromMinutes(3);
    private const int MaxRequestIds = 8;
    private DateTime? _lastPositionReply;

    /// <summary>Raised when the state of a position request changes (sent, answered, no response, no reply yet).</summary>
    public event Action? OnPositionRequestChanged;

    /// <summary>How long a position request waits for an answer before it reads "No reply yet".</summary>
    internal TimeSpan NoReplyDelay { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Our position requests, per node (guarded by <c>_gate</c>): the state shown in the node details and the packet ids that may be answered.</summary>
    private sealed class PendingRequest(PositionRequestStatus status, DateTime sentUtc, List<uint> ids)
    {
        public PositionRequestStatus Status { get; set; } = status;
        public DateTime SentUtc { get; } = sentUtc;
        public List<uint> Ids { get; } = ids;
    }
    private readonly Dictionary<uint, PendingRequest> _requests = new();

    private async Task HandlePositionAsync(DecodedMeshPacket decoded, MeshIdentity? me, bool replayed)
    {
        Position pos;
        try { pos = Position.Parser.ParseFrom(decoded.Data!.Payload); }
        catch (InvalidProtocolBufferException) { return; }

        var packet = decoded.Packet;
        var data = decoded.Data!;
        var valid = TryRecordPosition(decoded, pos);
        // A reply to our request (by its id, on any channel), or any newer position from the node, ends the wait.
        ClearPositionRequest(packet.From, data.RequestId, valid ? PacketTime(decoded) : null);

        // A request is detected before the position is validated: it may carry only a time. Never answer history
        // (it was answered long ago, and old packets must not go back out), nor an old or broadcast request.
        if (data.WantResponse && !replayed && me is not null && packet.To == me.NodeNum && !IsStaleRequest(decoded))
            await AnswerPositionRequestAsync(decoded, me).ConfigureAwait(false);
    }

    /// <summary>
    /// The node state a received position makes. The sender's clock orders its reports, but never later than when the packet was
    /// received (<paramref name="now"/>): one report stamped in the future (bad RTC, or spoofed) would otherwise freeze the node's
    /// position for the session. (Whole seconds, like the reports themselves, so the clamp never outranks the sender's next real one.)
    /// </summary>
    private NodeStateModel PositionNode(uint id, int latitudeI, int longitudeI, int altitude, int precisionBits, long timeSeconds, DateTime now) => new()
    {
        Id = id,
        Name = _nodes.GetUser(id)?.LongName ?? string.Empty,
        Latitude = latitudeI / 1e7,
        Longitude = longitudeI / 1e7,
        AltitudeMeters = altitude,
        PrecisionBits = precisionBits,
        LastSeen = now,
        Timestamp = timeSeconds is > 0 and <= 253402300799 && DateTimeOffset.FromUnixTimeSeconds(timeSeconds).UtcDateTime is var sent && sent < now
            ? sent
            : DateTime.UnixEpoch.AddSeconds(Math.Floor((now - DateTime.UnixEpoch).TotalSeconds)),
        Region = _mqtt.Region,
    };

    /// <summary>Records the position a packet carries on its node; false when it carried none worth keeping.</summary>
    private bool TryRecordPosition(DecodedMeshPacket decoded, Position pos)
    {
        if (!pos.HasLatitudeI || !pos.HasLongitudeI || !GeoPoint.IsValid(pos.LatitudeI / 1e7, pos.LongitudeI / 1e7)) return false;

        var packet = decoded.Packet;
        // A position sealed to us (PKI) is a share in a DM: kept only in a conversation the user takes part in, as a Direct share
        // is. From anyone else (no conversation, or a request that waits) it is dropped, so a stranger cannot put a pin on the map.
        if (decoded.IsPki && !TakesSharesFrom(packet.From)) return false;
        var node = PositionNode(packet.From, pos.LatitudeI, pos.LongitudeI, pos.Altitude, (int)pos.PrecisionBits, pos.Time, PacketTime(decoded)) with
        {
            Snr = (int)packet.RxSnr,
            Rssi = packet.RxRssi,
            GatewayId = decoded.Envelope.GatewayId,
        };
        // It came in a DM: a source of its own, shown whatever channels are checked.
        if (decoded.IsPki) _nodes.UpdateDmPosition(node, decoded.RelayTimeUtc);
        else _nodes.UpdateLocalNodeList(node, SourceChannel(decoded), decoded.RelayTimeUtc);
        return true;
    }

    /// <summary>
    /// Answers a position request addressed to us (firmware: <c>PositionModule::allocReply</c>): only on a channel we hold with
    /// "Enable Position Requests" on and in which the user sends on Broadcast, with a fix from this page load, at most once per <see cref="PositionReplyThrottle"/>.
    /// Anything else is silent (never a "no response" error). The reply goes to the asker on the channel the request came in on,
    /// at that channel's precision, carries the request's packet id and is channel-encrypted (never PKI).
    /// </summary>
    private async Task AnswerPositionRequestAsync(DecodedMeshPacket decoded, MeshIdentity me)
    {
        if (ArrivalChannel(decoded) is not { } name) return;
        if (_channels.Find(name) is not { PositionRequests: true } config || !SendsBroadcastOn(name)) return;
        if (_ownLocation?.Current is not { } fix) return;
        var bits = PositionPrecision.WireBits(config);
        if (bits <= 0) return;

        var now = Clock();
        lock (_gate)
        {
            if (_lastPositionReply is { } last && now - last < PositionReplyThrottle) return;
            _lastPositionReply = now;
        }

        var channel = ResolveChannel(name);
        await AnnounceNamesOnAsync(channel, me).ConfigureAwait(false);
        var data = MeshPacketCodec.PositionData(fix.Latitude, fix.Longitude, fix.Altitude is { } alt ? (int)Math.Round(alt) : null,
            DateTimeOffset.UtcNow, bits, requestId: decoded.Packet.Id);
        var publish = MeshPacketCodec.BuildChannelPacket(_mqtt.Region, me, channel, data, decoded.Packet.From);
        _outbound.Enqueue(publish, OutboundKind.PositionReply, maxAge: MaxRequestAge); // nobody waits for it after that
    }

    /// <summary>
    /// Sends our position to the channel that carries it (<see cref="ChannelService.BroadcastChannel"/>), rounded to that
    /// channel's precision as Meshtastic firmware does, the way the user sends there: on Broadcast a packet on <c>msh/</c>, Direct a
    /// sealed <c>pos</c> to its web apps and nothing on <c>msh/</c>. Shows it on our map. Returns false, sending nothing, when no channel
    /// shares our position or the one that does cannot be written to (<see cref="CanSharePosition"/>). <paramref name="byHand"/>: the user
    /// asked for this one, so <see cref="OnPositionNotSent"/> says when it does not get where it was meant to go.
    /// </summary>
    public async Task<bool> SendPositionAsync(double latitude, double longitude, int? altitudeMeters = null, CancellationToken ct = default, bool byHand = false)
    {
        ValidatePoint(latitude, longitude);

        if (_channels.BroadcastChannel is not { } config || !CanSharePosition(config)) return false;
        var channel = ResolveChannel(config.Name);
        var bits = PositionPrecision.WireBits(config);
        if (bits <= 0) return false;

        var me = await _identity.GetAsync(ct).ConfigureAwait(false);
        var now = DateTimeOffset.UtcNow;
        HookOutbound();
        var onAir = SendsBroadcastOn(channel.Name);
        var sending = new PositionSend(0, channel.Name, PositionKey(config, me, onAir), latitude, longitude, bits, now, byHand);
        if (onAir)
        {
            await AnnounceNamesOnAsync(channel, me).ConfigureAwait(false);
            var publish = MeshPacketCodec.BuildChannelPacket(_mqtt.Region, me, channel,
                MeshPacketCodec.PositionData(latitude, longitude, altitudeMeters, now, bits));
            lock (_gate)
            {
                _positionSending = (publish.Packet.Id, sending.Key, latitude, longitude, bits);
                _positionOnAir = sending with { Id = publish.Packet.Id };
            }
            _outbound.Enqueue(publish, OutboundKind.Position);
        }
        else SendWebPosition(me, channel, sending, MeshCrypto.NewPacketId());

        _nodes.UpdateLocalNodeList(new NodeStateModel
        {
            Id = me.NodeNum,
            Name = me.LongName,
            Latitude = latitude,
            Longitude = longitude,
            AltitudeMeters = altitudeMeters ?? 0,
            PrecisionBits = bits,
            LastSeen = now.UtcDateTime,
            Timestamp = now.UtcDateTime,
            Region = _mqtt.Region,
            GatewayId = me.UserId,
        }, channel.Name);
        return true;
    }

    /// <summary>Why nothing goes to the channel's web apps from this connection; null when it can.</summary>
    private string? NoWebChannel(MeshChannel channel) => _mqtt.ChannelStatus(DirectKeyOf(channel).ChannelId) switch
    {
        WebChannelStatus.OverLimit => "The server takes no more channels from you.",
        WebChannelStatus.Unproven => "The server could not confirm your key.",
        _ => null,
    };

    /// <summary>Whether our position can go out in this channel: on the air, or to its web apps.</summary>
    public bool CanSharePosition(ChannelConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        // A channel on its way out is nowhere.
        return SendsBroadcastOn(config.Name) || (_channels.Channels.FirstOrDefault(c => c.Name == config.Name) is { } channel && NoWebChannel(channel) is null);
    }

    /// <summary>A position of ours on its way: <paramref name="Id"/> is its packet or message id.</summary>
    private sealed record PositionSend(uint Id, string Channel, string Key, double Latitude, double Longitude, int Bits, DateTimeOffset At, bool ByHand);

    // The latest broadcast position handed to the queue: a newer one replaces one still waiting, so only the latest counts.
    private (uint Id, string Key, double Latitude, double Longitude, int Bits)? _positionSending;
    private PositionSend? _positionOnAir;  // the same, for what happens when it is refused (guarded by _gate)
    private PositionSend? _positionOnWeb;  // the latest on web/ (guarded by _gate)

    /// <summary>
    /// A <c>pos</c> to the channel's web apps. Only the latest matters: it takes the place of one still waiting.
    /// </summary>
    private void SendWebPosition(MeshIdentity me, MeshChannel channel, PositionSend sending, uint id)
    {
        var rounded = Position.Parser.ParseFrom(MeshPacketCodec.PositionData(sending.Latitude, sending.Longitude, null, sending.At, sending.Bits).Payload);
        var location = new WebLocation(new WebPosition(rounded.LatitudeI, rounded.LongitudeI, sending.Bits, sending.At.ToUnixTimeSeconds()), me.LongName, me.ShortName);
        var web = SealFor(me, channel, WebTopic.Position, id, ServicesJson.Serialize(location));
        PositionSend? waiting;
        lock (_gate)
        {
            waiting = _positionOnWeb;
            _positionOnWeb = sending with { Id = id };
        }
        if (waiting is null || !_outbound.ReplaceWaiting(waiting.Id, web)) _outbound.EnqueueWeb(web, OutboundKind.WebPosition);
    }

    /// <summary>
    /// Our position was given up on <c>msh/</c>. Refused, it goes to the channel's web apps under the same id; what the app sent by itself
    /// says nothing, one the user asked for says that radios did not get it.
    /// </summary>
    private void PositionGivenUp(uint id, BroadcastRefusal refusal)
    {
        PositionSend? sent;
        lock (_gate)
        {
            sent = _positionOnAir?.Id == id ? _positionOnAir : null;
            if (sent is not null) _positionOnAir = null;
        }
        if (sent is null) return;
        var fell = false;
        if (refusal != BroadcastRefusal.None && _identity.Current is { } me && _channels.BroadcastChannel?.Name == sent.Channel
            && ResolveChannel(sent.Channel) is var channel && NoWebChannel(channel) is null)
        {
            SendWebPosition(me, channel, sent, id);
            fell = true;
        }
        if (sent.ByHand) OnPositionNotSent?.Invoke(PositionChannelText.NotSent(refusal, fell));
    }

    /// <summary>A position the user asked for did not get where it was meant to go; the words say what happened.</summary>
    public event Action<string>? OnPositionNotSent;

    /// <summary>The relay has our broadcast position: the channel's <see cref="PositionKeyAsync"/>, where, and the precision it went out at.</summary>
    public event Action<string, double, double, int>? OnPositionConfirmed;

    /// <summary>
    /// What a position sent in this channel is remembered by: our node, the channel (name and key, hashed) and the way it goes there, so
    /// switching the way counts as a change.
    /// </summary>
    public async Task<string> PositionKeyAsync(ChannelConfig config)
        => PositionKey(config, await _identity.GetAsync().ConfigureAwait(false), SendsBroadcastOn(config.Name));

    private static string PositionKey(ChannelConfig config, MeshIdentity me, bool onAir)
        => $"{MeshPacketCodec.FormatNodeId(me.NodeNum)}:{ChannelId(MeshChannel.FromBase64(config.Name, config.Psk))}{(onAir ? "" : ":web")}";

    // ---- What became of what we queued (positions and pins) ----

    private bool _outboundHooked;

    private void HookOutbound()
    {
        lock (_gate)
        {
            if (_outboundHooked) return;
            _outboundHooked = true;
        }
        _outbound.OnSent += OnLocationSent;
        _outbound.OnGivenUp += OnLocationGivenUp;
        // Location switched off: what waits is taken back (the queue drops it), so a refusal has nothing to send Direct either.
        if (_ownLocation is not null) _ownLocation.OnChanged += () => { if (_ownLocation.Current is null) ForgetPositions(); };
        // The user shares their position in another channel now, or in none: one that waits for this one must not follow.
        _channels.OnChannelsChanged += () =>
        {
            string? waits;
            lock (_gate) { waits = (_positionOnAir ?? _positionOnWeb)?.Channel; }
            if (waits is null || _channels.BroadcastChannel?.Name == waits) return;
            _outbound.Drop(OutboundKind.Position, OutboundKind.WebPosition);
            ForgetPositions();
        };
    }

    private void ForgetPositions() { lock (_gate) { _positionOnAir = null; _positionOnWeb = null; } }

    private void OnLocationSent(OutboundKind kind, uint id)
    {
        PositionSend? sent = null;
        if (kind == OutboundKind.WebPosition) lock (_gate) { if (_positionOnWeb?.Id == id) sent = _positionOnWeb; }
        if (sent is not null) OnPositionConfirmed?.Invoke(sent.Key, sent.Latitude, sent.Longitude, sent.Bits);
        if (kind is OutboundKind.Waypoint or OutboundKind.WebText) PinSent(id);
    }

    private void OnLocationGivenUp(GivenUp given)
    {
        var (kind, id, _, unconfirmed) = given;
        bool byHand = false;
        if (kind == OutboundKind.WebPosition) lock (_gate) { byHand = _positionOnWeb?.Id == id && _positionOnWeb.ByHand; }
        if (byHand) OnPositionNotSent?.Invoke(PositionChannelText.NotSent(BroadcastRefusal.None, false));
        if (kind == OutboundKind.WebText) PinWebGivenUp(id, unconfirmed);
    }

    /// <summary>A member's position in a Direct channel: recorded on that channel; never answered, and our own from another device is not.</summary>
    private void RecordMemberPosition(MeshIdentity me, WebTopic t, string channel, WebPosition p, DateTime? relayTimeUtc)
    {
        if (t.FromNode == me.NodeNum) return;
        _nodes.UpdateLocalNodeList(PositionNode(t.FromNode, p.LatitudeI, p.LongitudeI, 0, p.PrecisionBits, p.Time, NotLaterThanNow(relayTimeUtc)), channel, relayTimeUtc);
    }

    /// <summary>Why a request to <paramref name="node"/> cannot go out (null when it can): no channel known, the channel was removed, the user does not send on Broadcast there, or no relay connection.</summary>
    private PositionRequestStatus? RequestChannel(uint node, out MeshChannel? channel)
    {
        channel = null;
        if (_nodes.GetRecordedChannel(node) is not { } name) return new PositionRequestStatus(PositionRequestState.NotHeardOnChannel);
        channel = _channels.Channels.FirstOrDefault(c => c.Name == name);
        if (channel is null) return new PositionRequestStatus(PositionRequestState.ChannelRemoved, name);
        if (!SendsBroadcastOn(name)) return new PositionRequestStatus(PositionRequestState.SendsDirect, name);
        if (!_mqtt.IsConnected) return new PositionRequestStatus(PositionRequestState.NotConnected);
        return null;
    }

    /// <summary>Where our latest position request to <paramref name="node"/> stands (<see cref="PositionRequestStatus.None"/> when none).</summary>
    public PositionRequestStatus GetPositionRequestStatus(uint node)
    {
        lock (_gate) { return _requests.TryGetValue(node, out var r) ? r.Status : PositionRequestStatus.None; }
    }

    /// <summary>
    /// Android's "Request position": asks <paramref name="node"/> for its position (a position packet with <c>want_response</c>
    /// addressed to it), on the channel it was last recorded on and nowhere else. The packet carries our position, rounded to
    /// that channel's precision, only when location is on in the app and that channel has either position switch on; else
    /// only the time. Our NodeInfo goes first when it has not gone out there yet. Returns where the request
    /// stands (<see cref="GetPositionRequestStatus"/>); when it could not be made nothing is queued. Raises
    /// <see cref="OnPositionRequestChanged"/>. A second request to the same node replaces the first while it is still queued.
    /// </summary>
    public async Task<PositionRequestStatus> RequestPositionAsync(uint node, CancellationToken ct = default)
    {
        var me = await _identity.GetAsync(ct).ConfigureAwait(false);
        if (node == me.NodeNum || node == MeshPacketCodec.BroadcastAddress || node < 4)
            throw new ArgumentException("Pick another node.", nameof(node));

        if (RequestChannel(node, out var channel) is { } failure)
        {
            SetRequest(node, failure, []);
            return failure;
        }

        await AnnounceNamesOnAsync(channel!, me).ConfigureAwait(false);
        (double, double, int?)? position = null;
        var bits = PositionPrecision.Precise;
        if (_ownLocation?.Current is { } fix && _channels.Find(channel!.Name) is { SharesPosition: true } config)
        {
            // 0 bits: the channel carries no position of ours, so the request asks and tells nothing.
            if (PositionPrecision.WireBits(config) is > 0 and var shared)
                (position, bits) = ((fix.Latitude, fix.Longitude, fix.Altitude is { } alt ? (int)Math.Round(alt) : null), shared);
        }
        var publish = MeshPacketCodec.BuildChannelPacket(_mqtt.Region, me, channel!,
            MeshPacketCodec.PositionRequestData(DateTimeOffset.UtcNow, position, bits), node);

        var status = new PositionRequestStatus(PositionRequestState.Requested);
        List<uint> ids;
        lock (_gate) { ids = _requests.TryGetValue(node, out var prior) ? prior.Ids.ToList() : []; }
        ids.Add(publish.Packet.Id); // a request replaced in the queue never goes out, but a reply to the earlier one still counts
        if (ids.Count > MaxRequestIds) ids.RemoveRange(0, ids.Count - MaxRequestIds);
        SetRequest(node, status, ids);
        _outbound.Enqueue(publish, OutboundKind.PositionRequest, node);
        _ = ExpireRequestAsync(node, publish.Packet.Id);
        return status;
    }

    private void SetRequest(uint node, PositionRequestStatus status, List<uint> ids)
    {
        lock (_gate) { _requests[node] = new PendingRequest(status, RelayNowUtc, ids); }
        OnPositionRequestChanged?.Invoke();
    }

    /// <summary>After <see cref="NoReplyDelay"/> a request that is still the latest and still waiting reads "No reply yet".</summary>
    private async Task ExpireRequestAsync(uint node, uint packetId)
    {
        await Task.Delay(NoReplyDelay).ConfigureAwait(false);
        lock (_gate)
        {
            if (!_requests.TryGetValue(node, out var pending) || pending.Ids.Count == 0 || pending.Ids[^1] != packetId
                || pending.Status.State != PositionRequestState.Requested) return;
            pending.Status = new PositionRequestStatus(PositionRequestState.NoReplyYet);
        }
        OnPositionRequestChanged?.Invoke();
    }

    /// <summary>
    /// Ends the wait for <paramref name="node"/>'s answer: its position reply carries the request's id (any channel), or it
    /// sent a valid position newer than the request (<paramref name="newerPositionAt"/>, its packet time). A reply that comes
    /// late, after "No reply yet" or "No position returned", clears the message too.
    /// </summary>
    private void ClearPositionRequest(uint node, uint requestId, DateTime? newerPositionAt)
    {
        lock (_gate)
        {
            if (!_requests.TryGetValue(node, out var pending)) return;
            var answered = (requestId != 0 && pending.Ids.Contains(requestId)) || (newerPositionAt is { } at && at > pending.SentUtc);
            if (!answered) return;
            _requests.Remove(node);
        }
        OnPositionRequestChanged?.Invoke();
    }

    private static void ValidatePoint(double latitude, double longitude)
    {
        if (!GeoPoint.IsValid(latitude, longitude)) throw new ArgumentException("That is not a place on the map.");
    }
}
