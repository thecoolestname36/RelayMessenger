using Google.Protobuf;
using Meshtastic.Protobufs;
using RelayMessenger.Client.Services.Mesh;
using RelayMessenger.Shared;

namespace RelayMessenger.Client.Services;

/// <summary>
/// What the user fills in for a waypoint. <paramref name="Id"/> 0 = a new one. <paramref name="Icon"/> is a Unicode
/// code point (0 = 📍); <paramref name="Locked"/> locks it to our node; <paramref name="ExpiresUtc"/> null = never.
/// </summary>
/// <param name="Channel">The channel a new waypoint goes out on (null: the primary). Edits and deletes always use the channel it was made on.</param>
public sealed record WaypointDraft(uint Id, double Latitude, double Longitude, string Name, string Description, int Icon, bool Locked, DateTime? ExpiresUtc, string? Channel = null);

// Waypoints: received, sent, changed and deleted on the channel each was made on.
public sealed partial class MessageRouterService
{
    /// <summary>The default waypoint icon, 📍 (as in the Meshtastic apps).</summary>
    public const int DefaultWaypointIcon = 0x1F4CD;

    private readonly Dictionary<uint, uint> _lastWaypointPacket = new(); // waypoint id -> packet id of our latest send of it

    /// <summary>Waypoint name and description limits in UTF-8 bytes (firmware buffers of 30 and 100, less the terminator).</summary>
    public const int MaxWaypointNameBytes = 29;
    public const int MaxWaypointDescriptionBytes = 99;

    /// <summary>The latest expiry a waypoint can carry (the wire's int.MaxValue epoch second is reserved for "never").</summary>
    public static readonly DateTime MaxWaypointExpiryUtc = DateTime.UnixEpoch.AddSeconds(int.MaxValue - 1);

    private void HandleWaypoint(DecodedMeshPacket decoded)
    {
        Waypoint wp;
        try { wp = Waypoint.Parser.ParseFrom(decoded.Data!.Payload); }
        catch (InvalidProtocolBufferException) { return; }

        if (wp.Id == 0) return;
        var from = decoded.Packet.From;
        // Meshtastic lock rules: a waypoint locked to a node can only be created, changed or deleted by that node,
        // so a stranger can neither take one over nor unlock it (locked_to = 0) by reusing its id.
        if (wp.LockedTo != 0 && wp.LockedTo != from) return;
        if (_nodes.GetWaypoint(wp.Id) is { } stored && !stored.IsModifiableBy(from)) return;

        var now = RelayNowUtc;
        DateTime? expires = ExpiryFromWire(wp.Expire);
        var lat = wp.LatitudeI / 1e7;
        var lon = wp.LongitudeI / 1e7;
        // Without a position (or with an expiry that has passed) it is a delete: UpdateWaypoint drops expired entries, and ignores
        // one at a place that does not exist.
        if (lat == 0 && lon == 0) expires = now.AddSeconds(-1);

        _nodes.UpdateWaypoint(new MeshWaypoint(wp.Id, from, lat, lon, Utf8Text.CutLine(wp.Name, MaxWaypointNameBytes), Utf8Text.Cut(wp.Description, MaxWaypointDescriptionBytes), (int)wp.Icon, expires, PacketTime(decoded), wp.LockedTo, SourceChannel(decoded)), now, decoded.RelayTimeUtc);
    }

    // An echo of a waypoint packet we sent. While this session remembers sending a later version of that waypoint, an
    // echo of an earlier one (still queued when we changed or deleted it, so it reaches the relay after) is stale.
    private void HandleOwnWaypoint(DecodedMeshPacket decoded)
    {
        uint waypointId;
        try { waypointId = Waypoint.Parser.ParseFrom(decoded.Data!.Payload).Id; }
        catch (InvalidProtocolBufferException) { return; }
        lock (_gate)
        {
            if (_lastWaypointPacket.TryGetValue(waypointId, out var latest) && latest != decoded.Packet.Id) return;
        }
        HandleWaypoint(decoded);
    }

    /// <summary>Waypoint <c>expire</c>: 0 and int.MaxValue mean never (the Android app sends the latter), else epoch seconds.</summary>
    private static DateTime? ExpiryFromWire(uint expire)
        => expire is 0 or int.MaxValue ? null : DateTimeOffset.FromUnixTimeSeconds(expire).UtcDateTime;

    /// <summary>
    /// Broadcasts a new or changed waypoint on the primary channel (as the Meshtastic apps do) and shows it on our map
    /// straight away. A new waypoint (<see cref="WaypointDraft.Id"/> 0) gets a random id. Returns the waypoint id.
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
        // A new waypoint goes on the channel the user picked (null: the primary; an unknown one is an ArgumentException).
        // An edit goes on the channel the waypoint was made on, whatever the draft says.
        MeshChannel channel;
        if (draft.Id == 0) channel = ResolveChannel(draft.Channel);
        else
        {
            // Saving an edit of a waypoint deleted meanwhile would bring it back (and step around its lock).
            var stored = _nodes.GetWaypoint(draft.Id) ?? throw new InvalidOperationException("That waypoint was deleted meanwhile.");
            if (!stored.IsModifiableBy(me.NodeNum)) throw new InvalidOperationException("This waypoint is locked by the node that made it.");
            channel = WaypointChannel(stored);
        }

        var id = draft.Id != 0 ? draft.Id : MeshCrypto.NewPacketId();
        var name = Utf8Text.CutLine(draft.Name, MaxWaypointNameBytes);
        var description = Utf8Text.Cut(draft.Description, MaxWaypointDescriptionBytes);
        var icon = draft.Icon > 0 ? draft.Icon : DefaultWaypointIcon;
        var lockedTo = draft.Locked ? me.NodeNum : 0u;
        var wp = new Waypoint
        {
            Id = id,
            LatitudeI = (int)Math.Round(draft.Latitude * 1e7),
            LongitudeI = (int)Math.Round(draft.Longitude * 1e7),
            Name = name,
            Description = description,
            Icon = (uint)icon,
            LockedTo = lockedTo,
            Expire = expire,
        };
        await EnsureParticipatingAsync(ct).ConfigureAwait(false);
        await AnnounceNamesOnAsync(channel, me).ConfigureAwait(false);
        QueueWaypoint(me, wp, channel);
        _nodes.UpdateWaypoint(new MeshWaypoint(id, me.NodeNum, wp.LatitudeI / 1e7, wp.LongitudeI / 1e7, name, description, icon,
            ExpiryFromWire(wp.Expire), _nodes.LocalWaypointStamp(id), lockedTo, channel.Name));
        return id;
    }

    /// <summary>
    /// The channel an existing waypoint is edited or deleted on: the one it was created on (the primary when that was not
    /// recorded). A waypoint whose channel has since been removed cannot be sent on any other, so that is an error.
    /// </summary>
    private MeshChannel WaypointChannel(MeshWaypoint stored)
    {
        if (string.IsNullOrWhiteSpace(stored.Channel)) return ResolveChannel(null);
        return _channels.Channels.FirstOrDefault(c => c.Name == stored.Channel)
            ?? throw new InvalidOperationException($"The channel \"{stored.Channel}\" this waypoint was made on has been removed.");
    }

    /// <summary>
    /// Deletes a waypoint for everyone: re-sends it with <c>expire = 1</c> (how Meshtastic deletes), on the channel it was
    /// created on, and removes it here. Only allowed when it is unlocked or locked to us.
    /// </summary>
    public async Task DeleteWaypointAsync(uint id, CancellationToken ct = default)
    {
        var me = await _identity.GetAsync(ct).ConfigureAwait(false);
        var stored = _nodes.GetWaypoint(id) ?? throw new InvalidOperationException("That waypoint is no longer on the map.");
        if (!stored.IsModifiableBy(me.NodeNum))
            throw new InvalidOperationException("This waypoint is locked by the node that made it.");

        var wp = new Waypoint
        {
            Id = id,
            LatitudeI = (int)Math.Round(stored.Latitude * 1e7),
            LongitudeI = (int)Math.Round(stored.Longitude * 1e7),
            Name = stored.Name,
            Description = stored.Description,
            Icon = (uint)Math.Max(0, stored.Icon),
            LockedTo = stored.LockedTo,
            Expire = 1,
        };
        var channel = WaypointChannel(stored);
        await EnsureParticipatingAsync(ct).ConfigureAwait(false);
        QueueWaypoint(me, wp, channel);
        _nodes.UpdateWaypoint(stored with { ExpiresUtc = DateTime.UnixEpoch.AddSeconds(1), ReceivedUtc = _nodes.LocalWaypointStamp(id) });
    }

    private void QueueWaypoint(MeshIdentity me, Waypoint wp, MeshChannel channel)
    {
        var publish = MeshPacketCodec.BuildChannelPacket(_mqtt.Region, me, channel, MeshPacketCodec.WaypointData(wp));
        lock (_gate) { _lastWaypointPacket[wp.Id] = publish.Packet.Id; }
        _outbound.Enqueue(publish, OutboundKind.Waypoint, wp.Id);
    }
}
