using System.Diagnostics;
using System.Text;
using Google.Protobuf;
using Meshtastic.Protobufs;
using Microsoft.Extensions.Logging;
using RelayMessenger.Client.Services.Mesh;
using RelayMessenger.Shared;

namespace RelayMessenger.Client.Services;

/// <summary>A text message shown in chat (inbound or outbound).</summary>
public sealed record ChatMessage(
    uint PacketId,
    uint From,
    uint To,
    string FromName,
    string Text,
    string? Channel,
    bool IsDirect,
    bool IsOutgoing,
    DateTime TimestampUtc);

/// <summary>
/// What the user fills in for a waypoint. <paramref name="Id"/> 0 = a new one. <paramref name="Icon"/> is a Unicode
/// code point (0 = 📍); <paramref name="Locked"/> locks it to our node; <paramref name="ExpiresUtc"/> null = never.
/// </summary>
public sealed record WaypointDraft(uint Id, double Latitude, double Longitude, string Name, string Description, int Icon, bool Locked, DateTime? ExpiresUtc);

/// <summary>
/// Bridges MQTT and the Meshtastic mesh: decodes inbound <c>ServiceEnvelope</c>s (channel AES-CTR and PKI),
/// updates node state / chat, and builds outbound packets.
/// <para>
/// Inbound packets are queued and handled in short time slices, yielding to the browser between slices, so a large
/// history page never freezes the page (Blazor WebAssembly runs on the UI thread). Outbound packets go through the
/// <see cref="OutboundQueue"/>, which paces them to the relay's rate limit.
/// </para>
/// </summary>
public sealed class MessageRouterService
{
    private const int MaxMessages = 2000;
    private readonly Dictionary<uint, uint> _lastWaypointPacket = new(); // waypoint id -> packet id of our latest send of it

    /// <summary>Waypoint name and description limits in UTF-8 bytes (firmware buffers of 30 and 100, less the terminator).</summary>
    public const int MaxWaypointNameBytes = 29;
    public const int MaxWaypointDescriptionBytes = 99;

    /// <summary>The latest expiry a waypoint can carry (the wire's int.MaxValue epoch second is reserved for "never").</summary>
    public static readonly DateTime MaxWaypointExpiryUtc = DateTime.UnixEpoch.AddSeconds(int.MaxValue - 1);

    /// <summary>The default waypoint icon, 📍 (as in the Meshtastic apps).</summary>
    public const int DefaultWaypointIcon = 0x1F4CD;
    private const int MaxSeen = 2048;
    private const int MaxTextBytes = 200;
    private static readonly TimeSpan ReannounceThrottle = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan ReplyThrottle = TimeSpan.FromMinutes(5);

    /// <summary>A pause this long between packets means the browser had its turn, so a new slice starts.</summary>
    private static readonly TimeSpan IdleReset = TimeSpan.FromMilliseconds(16);

    /// <summary><paramref name="Replayed"/>: the relay delivered this as stored history (a fetch), not live traffic.</summary>
    private readonly record struct Inbound(string Topic, byte[] Payload, DateTime? RelayTime, bool Replayed);

    private readonly IMqttService _mqtt;
    private readonly NodeService _nodes;
    private readonly MeshIdentityService _identity;
    private readonly ChannelService _channels;
    private readonly ILogger<MessageRouterService> _logger;
    private readonly OutboundQueue _outbound;

    private readonly object _inboxGate = new();
    private readonly Queue<Inbound> _inbox = new();
    private bool _pumping;
    private long _sliceStart;   // Stopwatch timestamp: start of the current run of work without yielding
    private long _lastWorkEnd;  // Stopwatch timestamp: when the last packet was handled

    private readonly object _gate = new();
    private readonly List<ChatMessage> _messages = new();
    private readonly HashSet<(uint From, uint Id)> _messageKeys = new(); // chat dedupe, independent of the bounded _seen window
    private readonly HashSet<(uint, uint)> _seen = new();
    private readonly Queue<(uint, uint)> _seenOrder = new();
    private readonly Dictionary<uint, DateTime> _lastReplyTo = new();
    private Task? _startTask;
    private DateTime _lastNodeInfoUtc = DateTime.MinValue;

    public MessageRouterService(
        IMqttService mqtt,
        NodeService nodes,
        MeshIdentityService identity,
        ChannelService channels,
        ILogger<MessageRouterService> logger,
        OutboundQueue? outbound = null)
    {
        _mqtt = mqtt;
        _nodes = nodes;
        _identity = identity;
        _channels = channels;
        _logger = logger;
        _outbound = outbound ?? new OutboundQueue(mqtt);
        // Node updates without a packet time (our own position) are stamped on the relay's clock too.
        _nodes.RelayNow = () => RelayNowUtc;

        _mqtt.RawMessageReceived += OnRawMessage;
        _mqtt.OnConnectionStatusChanged += OnConnectionStatus;
        _outbound.OnChanged += () => OnSendQueueChanged?.Invoke();
    }

    /// <summary>Raised when an outgoing packet is queued or handed to the relay.</summary>
    public event Action? OnSendQueueChanged;

    /// <summary>True while one of our outgoing messages is still waiting to be handed to the relay.</summary>
    public bool IsQueued(ChatMessage message) => message.IsOutgoing && _outbound.IsQueued(message.PacketId);

    /// <summary>True for an outgoing message that was given up and never reached the relay (see <see cref="OutboundQueue"/>).</summary>
    public bool IsFailed(ChatMessage message) => message.IsOutgoing && _outbound.IsFailed(message.PacketId);

    /// <summary>Outgoing packets waiting to be handed to the relay.</summary>
    public int QueuedCount => _outbound.Count;

    /// <summary>
    /// Continuous inbound work allowed before yielding to the browser (rendering, input). Packets usually arrive one at
    /// a time from MQTTnet's receive loop, so the budget spans consecutive packets, not one pump run. Tests turn it off.
    /// </summary>
    internal TimeSpan InboundSlice { get; set; } = TimeSpan.FromMilliseconds(12);

    /// <summary>How the pump gives the browser its turn (a 1 ms timer); tests replace it.</summary>
    internal Func<Task> YieldToBrowser { get; set; } = () => Task.Delay(1);

    /// <summary>The time kept between our publishes (the shared rate limit).</summary>
    public TimeSpan SendInterval => _outbound.Interval;

    public bool IsStarted { get; private set; }

    public IReadOnlyList<ChatMessage> Messages
    {
        get { lock (_gate) { return _messages.ToList(); } }
    }

    public event Action<ChatMessage>? OnChatMessage;
    /// <summary>Every decoded inbound packet: topic, packet, and whether the relay sent it as stored history (a fetch) rather than live.</summary>
    public event Action<string, DecodedMeshPacket, bool>? OnPacketDecoded;

    public Task StartAsync(CancellationToken ct = default)
    {
        lock (_gate) { return _startTask ??= StartCoreAsync(ct); }
    }

    private async Task StartCoreAsync(CancellationToken ct)
    {
        await _identity.GetAsync(ct).ConfigureAwait(false);
        await _channels.EnsureLoadedAsync().ConfigureAwait(false);
        // The saved node database first: keys and removal times must be known before any packet is handled.
        await _nodes.LoadAsync().ConfigureAwait(false);

        try
        {
            await _mqtt.ConnectAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Failed to connect to MQTT broker");
        }

        try
        {
            await _mqtt.SubscribeAsync(MeshPacketCodec.RegionSubscription(_mqtt.Region)).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Failed to subscribe to mesh topics");
        }

        IsStarted = true;

        try
        {
            await SendNodeInfoAsync(false, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Initial NODEINFO announce failed");
        }
    }

    public DecodedMeshPacket? Decode(byte[] payload)
        => MeshPacketCodec.TryDecode(payload, _channels.Channels, _identity.Current, _nodes.GetSenderKey);

    // ---- Inbound ----

    private async void OnConnectionStatus(bool connected)
    {
        if (!connected || !IsStarted) return;
        try
        {
            if (DateTime.UtcNow - _lastNodeInfoUtc < ReannounceThrottle) return;
            await SendNodeInfoAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "NODEINFO re-announce after reconnect failed");
        }
    }

    private void OnRawMessage(string topic, byte[] payload, DateTime? relayTimeUtc, bool replayed)
        => Enqueue(new Inbound(topic, payload, relayTimeUtc, replayed));

    /// <summary>
    /// Queues an inbound item and starts the pump if it is idle. A lone packet is handled right away (synchronously
    /// when nothing in it awaits); a burst is worked off in slices.
    /// </summary>
    private void Enqueue(Inbound item)
    {
        bool start;
        lock (_inboxGate)
        {
            _inbox.Enqueue(item);
            start = !_pumping;
            _pumping = true;
        }
        if (start) _ = PumpAsync();
    }

    private async Task PumpAsync()
    {
        if (Stopwatch.GetElapsedTime(_lastWorkEnd) > IdleReset) _sliceStart = Stopwatch.GetTimestamp();
        while (true)
        {
            if (Stopwatch.GetElapsedTime(_sliceStart) > InboundSlice)
            {
                // Over budget: let the browser render and handle input (a zero-delay yield would not reach it). Packets
                // arriving meanwhile queue up and are worked off in the next slices.
                await YieldToBrowser().ConfigureAwait(false);
                _sliceStart = Stopwatch.GetTimestamp();
            }

            Inbound item;
            lock (_inboxGate)
            {
                if (!_inbox.TryDequeue(out item))
                {
                    _pumping = false;
                    break;
                }
            }

            try
            {
                await ProcessAsync(item).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to handle MQTT message on {Topic}", item.Topic);
            }
            _lastWorkEnd = Stopwatch.GetTimestamp();
        }
    }

    private Task ProcessAsync(Inbound item) => HandleRawAsync(item.Topic, item.Payload, item.RelayTime, item.Replayed);

    private async Task HandleRawAsync(string topic, byte[] payload, DateTime? relayTimeUtc = null, bool replayed = false)
    {
        if (!topic.StartsWith("msh/", StringComparison.Ordinal) || !topic.Contains("/2/e/", StringComparison.Ordinal))
            return;

        var me = _identity.Current;
        var decoded = Decode(payload);
        if (decoded is null) return;
        decoded = decoded with { RelayTimeUtc = relayTimeUtc };

        var packet = decoded.Packet;
        OnPacketDecoded?.Invoke(topic, decoded, replayed);

        if (me is not null && packet.From == me.NodeNum)
        {
            // Our own packets come back from the relay (live echo, or history after a reload). Only our chat matters:
            // it restores our side of conversations. Duplicates of what we already show are dropped by AddMessage.
            if (decoded.Data?.Portnum == PortNum.TextMessageApp) HandleOwnText(decoded, me);
            // Our waypoints come back the same way after a reload (history), so they stay on the map.
            else if (decoded.Data?.Portnum == PortNum.WaypointApp) HandleOwnWaypoint(decoded);
            return;
        }
        if (!MarkSeen(packet.From, packet.Id)) return;
        if (decoded.Data is null && decoded.IsPki && me is not null && packet.To == me.NodeNum && _nodes.GetSenderKey(packet.From) is null)
        {
            // A DM to us from a node whose key we have not learned yet (e.g. history replayed before its NODEINFO):
            // hold it and decode it once that node's NODEINFO arrives, instead of trusting a key in the packet.
            HoldForKey(packet.From, packet.Id, topic, payload, relayTimeUtc, replayed);
            return;
        }
        // Hops away (Meshtastic "Hops Away"): set when the sender's firmware fills hop_start.
        if (packet.HopStart > 0 && packet.HopStart >= packet.HopLimit)
            _nodes.UpdateHops(new NodeHops(packet.From, (int)(packet.HopStart - packet.HopLimit), PacketTime(decoded)), decoded.RelayTimeUtc);
        if (decoded.Data is null) return;

        var data = decoded.Data;
        switch (data.Portnum)
        {
            case PortNum.TextMessageApp:
                HandleText(decoded, me);
                break;
            case PortNum.PositionApp:
                HandlePosition(decoded);
                break;
            case PortNum.NodeinfoApp:
                await HandleNodeInfoAsync(decoded, me, replayed).ConfigureAwait(false);
                break;
            case PortNum.NeighborinfoApp:
                HandleNeighborInfo(decoded);
                break;
            case PortNum.WaypointApp:
                HandleWaypoint(decoded);
                break;
            case PortNum.TelemetryApp:
                HandleTelemetry(decoded);
                break;
        }
    }

    /// <summary>Held DMs to us, waiting for their sender's key, oldest first (bounded: <see cref="MaxHeldForKey"/>).</summary>
    private readonly LinkedList<(uint From, string Topic, byte[] Payload, DateTime? RelayTime, bool Replayed)> _heldForKey = new();
    private const int MaxHeldForKey = 64;

    private void HoldForKey(uint from, uint id, string topic, byte[] payload, DateTime? relayTimeUtc, bool replayed)
    {
        lock (_gate)
        {
            _seen.Remove((from, id)); // not handled yet: its retry must not count as a duplicate
            _heldForKey.AddLast((from, topic, payload, relayTimeUtc, replayed));
            while (_heldForKey.Count > MaxHeldForKey) _heldForKey.RemoveFirst();
        }
    }

    /// <summary>Decodes the DMs held for <paramref name="from"/> now that its key is known.</summary>
    private async Task RetryHeldForKeyAsync(uint from)
    {
        List<(uint From, string Topic, byte[] Payload, DateTime? RelayTime, bool Replayed)> ready;
        lock (_gate)
        {
            ready = _heldForKey.Where(h => h.From == from).ToList();
            if (ready.Count == 0) return;
            for (var n = _heldForKey.First; n is not null;)
            {
                var next = n.Next;
                if (n.Value.From == from) _heldForKey.Remove(n);
                n = next;
            }
        }
        foreach (var h in ready) await HandleRawAsync(h.Topic, h.Payload, h.RelayTime, h.Replayed).ConfigureAwait(false);
    }

    private bool MarkSeen(uint from, uint id)
    {
        lock (_gate)
        {
            if (!_seen.Add((from, id))) return false;
            _seenOrder.Enqueue((from, id));
            while (_seenOrder.Count > MaxSeen) _seen.Remove(_seenOrder.Dequeue());
            return true;
        }
    }

    private void HandleText(DecodedMeshPacket decoded, MeshIdentity? me)
    {
        var packet = decoded.Packet;
        var broadcast = packet.To == MeshPacketCodec.BroadcastAddress;
        if (!broadcast && (me is null || packet.To != me.NodeNum)) return;

        var msg = new ChatMessage(
            packet.Id, packet.From, packet.To,
            _nodes.DisplayName(packet.From),
            decoded.Data!.Payload.ToStringUtf8(),
            broadcast ? decoded.ChannelName : null,
            IsDirect: !broadcast,
            IsOutgoing: false,
            PacketTime(decoded));
        AddMessage(msg);
    }

    private void HandlePosition(DecodedMeshPacket decoded)
    {
        Position pos;
        try { pos = Position.Parser.ParseFrom(decoded.Data!.Payload); }
        catch (InvalidProtocolBufferException) { return; }

        if (!pos.HasLatitudeI || !pos.HasLongitudeI) return;
        var lat = pos.LatitudeI / 1e7;
        var lon = pos.LongitudeI / 1e7;
        if (lat == 0 && lon == 0) return;

        var packet = decoded.Packet;
        var now = PacketTime(decoded);
        _nodes.UpdateLocalNodeList(new NodeStateModel
        {
            Id = packet.From,
            Name = _nodes.GetUser(packet.From)?.LongName ?? string.Empty,
            Latitude = lat,
            Longitude = lon,
            AltitudeMeters = pos.Altitude,
            PrecisionBits = (int)pos.PrecisionBits,
            Snr = (int)packet.RxSnr,
            Rssi = packet.RxRssi,
            LastSeen = now,
            // The sender's clock orders its reports, but never later than when the packet was received: one report
            // stamped in the future (bad RTC, or spoofed) would otherwise freeze the node's position for the session.
            // (Whole seconds, like the reports themselves, so the clamp never outranks the sender's next real one.)
            Timestamp = pos.Time != 0 && DateTimeOffset.FromUnixTimeSeconds(pos.Time).UtcDateTime is var sent && sent < now
                ? sent
                : DateTime.UnixEpoch.AddSeconds(Math.Floor((now - DateTime.UnixEpoch).TotalSeconds)),
            GatewayId = decoded.Envelope.GatewayId,
            Region = _mqtt.Region,
        }, SourceChannel(decoded), decoded.RelayTimeUtc);
    }

    /// <summary>The channel a packet came in on; null for a direct (PKI) message, which is never on the map's primary channel.</summary>
    private static string? SourceChannel(DecodedMeshPacket decoded) => decoded.IsPki ? null : decoded.ChannelName;

    /// <summary>
    /// When a packet was received: the gateway's <c>rx_time</c> when set, else the time the relay stored it (so
    /// replayed history keeps its real time and newest-wins checks hold in any arrival order), else now.
    /// Never in the future.
    /// </summary>
    internal static DateTime PacketTime(MeshPacket packet, DateTime? relayTimeUtc = null)
    {
        var now = DateTime.UtcNow;
        DateTime t;
        if (packet.RxTime != 0) t = DateTimeOffset.FromUnixTimeSeconds(packet.RxTime).UtcDateTime;
        else if (relayTimeUtc is { } relay) t = relay;
        else return now;
        return t > now ? now : t;
    }

    internal static DateTime PacketTime(DecodedMeshPacket decoded) => PacketTime(decoded.Packet, decoded.RelayTimeUtc);

    private void HandleOwnText(DecodedMeshPacket decoded, MeshIdentity me)
    {
        var packet = decoded.Packet;
        var broadcast = packet.To == MeshPacketCodec.BroadcastAddress;
        AddMessage(new ChatMessage(
            packet.Id, me.NodeNum, packet.To, me.LongName,
            decoded.Data!.Payload.ToStringUtf8(),
            broadcast ? decoded.ChannelName : null,
            IsDirect: !broadcast,
            IsOutgoing: true,
            PacketTime(decoded)));
    }

    private void HandleNeighborInfo(DecodedMeshPacket decoded)
    {
        NeighborInfo info;
        try { info = NeighborInfo.Parser.ParseFrom(decoded.Data!.Payload); }
        catch (InvalidProtocolBufferException) { return; }

        var from = decoded.Packet.From;
        var now = PacketTime(decoded);
        _nodes.UpdateNeighbors(from, info.Neighbors
            .Where(n => n.NodeId != 0)
            .Select(n => new NodeLink(from, n.NodeId, n.Snr, now))
            .ToList(), receivedUtc: now, relayTimeUtc: decoded.RelayTimeUtc);
    }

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

        var now = DateTime.UtcNow;
        DateTime? expires = ExpiryFromWire(wp.Expire);
        var lat = wp.LatitudeI / 1e7;
        var lon = wp.LongitudeI / 1e7;
        // No usable position (or an already-expired one) is a delete: UpdateWaypoint drops expired entries.
        if (lat == 0 && lon == 0) expires = now.AddSeconds(-1);

        _nodes.UpdateWaypoint(new MeshWaypoint(wp.Id, from, lat, lon, wp.Name, wp.Description, (int)wp.Icon, expires, PacketTime(decoded), wp.LockedTo, SourceChannel(decoded)), now, decoded.RelayTimeUtc);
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

    // Device metrics only (battery, voltage, channel and air use); environment and other telemetry are ignored.
    private void HandleTelemetry(DecodedMeshPacket decoded)
    {
        Telemetry telemetry;
        try { telemetry = Telemetry.Parser.ParseFrom(decoded.Data!.Payload); }
        catch (InvalidProtocolBufferException) { return; }
        if (telemetry.VariantCase != Telemetry.VariantOneofCase.DeviceMetrics) return;

        var m = telemetry.DeviceMetrics;
        _nodes.UpdateTelemetry(new NodeTelemetry(
            decoded.Packet.From,
            m.HasBatteryLevel ? m.BatteryLevel : null,
            m.HasVoltage && m.Voltage > 0 ? m.Voltage : null,
            m.HasChannelUtilization ? m.ChannelUtilization : null,
            m.HasAirUtilTx ? m.AirUtilTx : null,
            PacketTime(decoded)), decoded.RelayTimeUtc);
    }

    private async Task HandleNodeInfoAsync(DecodedMeshPacket decoded, MeshIdentity? me, bool replayed)
    {
        User user;
        try { user = User.Parser.ParseFrom(decoded.Data!.Payload); }
        catch (InvalidProtocolBufferException) { return; }

        var packet = decoded.Packet;
        _nodes.UpdateUser(new MeshUser(
            packet.From,
            user.LongName,
            user.ShortName,
            user.PublicKey.Length == 32 ? user.PublicKey.ToByteArray() : null,
            user.HwModel.ToString(),
            PacketTime(decoded),
            user.Role.ToString()), decoded.RelayTimeUtc);
        if (_nodes.GetSenderKey(packet.From) is not null) await RetryHeldForKeyAsync(packet.From).ConfigureAwait(false);

        // Never answer a request that is history delivered to us (relay-replay flag): it was answered long ago.
        var stale = replayed || DateTime.UtcNow - PacketTime(decoded) > TimeSpan.FromMinutes(5);
        if (!stale && decoded.Data.WantResponse && me is not null &&
            (packet.To == me.NodeNum || packet.To == MeshPacketCodec.BroadcastAddress))
        {
            var now = DateTime.UtcNow;
            lock (_gate)
            {
                if (_lastReplyTo.TryGetValue(packet.From, out var last) && now - last < ReplyThrottle) return;
                _lastReplyTo[packet.From] = now;
            }
            await SendNodeInfoAsync().ConfigureAwait(false);
        }
    }

    private void AddMessage(ChatMessage msg)
    {
        lock (_gate)
        {
            // The same message can arrive twice (live echo, replay overlap after a long gap): keep one.
            if (!_messageKeys.Add((msg.From, msg.PacketId))) return;
            // Keep the list in time order (history and live traffic can interleave).
            var i = _messages.Count;
            while (i > 0 && _messages[i - 1].TimestampUtc > msg.TimestampUtc) i--;
            _messages.Insert(i, msg);
            while (_messages.Count > MaxMessages) RemoveAtLocked(0);
        }
        OnChatMessage?.Invoke(msg);
    }

    /// <summary>Deletes the chat held for a channel (by name). Returns how many messages were removed.</summary>
    public int RemoveChannelMessages(string channelName)
    {
        ArgumentNullException.ThrowIfNull(channelName);
        lock (_gate)
        {
            var removed = 0;
            for (var i = _messages.Count - 1; i >= 0; i--)
            {
                var m = _messages[i];
                if (m.IsDirect || m.Channel != channelName) continue;
                RemoveAtLocked(i);
                removed++;
            }
            return removed;
        }
    }

    private void RemoveAtLocked(int index)
    {
        var m = _messages[index];
        _messages.RemoveAt(index);
        _messageKeys.Remove((m.From, m.PacketId));
    }

    // ---- Outbound ----

    /// <summary>
    /// Shows the text in its channel and queues it (see <see cref="OutboundQueue"/>): this returns once it is queued,
    /// not when it is sent. <see cref="IsQueued"/> tells whether it is still waiting.
    /// </summary>
    public async Task SendTextAsync(string text, string? channelName = null, CancellationToken ct = default)
    {
        ValidateText(text);
        var me = await _identity.GetAsync(ct).ConfigureAwait(false);
        var channel = ResolveChannel(channelName);

        var publish = MeshPacketCodec.BuildChannelPacket(_mqtt.Region, me, channel, MeshPacketCodec.TextData(text));
        // Shown first, then queued: the bubble is marked pending until the packet is handed to the relay.
        AddMessage(new ChatMessage(publish.Packet.Id, me.NodeNum, MeshPacketCodec.BroadcastAddress, me.LongName, text,
            channel.Name, false, true, RelayNowUtc));
        _outbound.Enqueue(publish, OutboundKind.Text);
    }

    public async Task SendDirectTextAsync(uint to, string text, CancellationToken ct = default)
    {
        ValidateText(text);
        var me = await _identity.GetAsync(ct).ConfigureAwait(false);
        var key = _nodes.GetPublicKey(to)
            ?? throw new InvalidOperationException($"No public key known for {MeshPacketCodec.FormatNodeId(to)}; wait for its NODEINFO");

        var publish = MeshPacketCodec.BuildPkiPacket(_mqtt.Region, me, to, key, MeshPacketCodec.TextData(text));
        AddMessage(new ChatMessage(publish.Packet.Id, me.NodeNum, to, me.LongName, text, null, true, true, RelayNowUtc));
        _outbound.Enqueue(publish, OutboundKind.Text);
    }

    /// <summary>
    /// Sends a text that was given up (<see cref="IsFailed"/>) again, as the Meshtastic app's Resend does: the same bubble
    /// (same place, same time), a new packet id, back in the queue (so it shows queued, then sent or not sent).
    /// False when there is nothing to resend (not given up, or no longer held). Throws
    /// <see cref="InvalidOperationException"/> when it can no longer be built: no key known for the DM peer, or its
    /// channel was removed (<see cref="ArgumentException"/>).
    /// </summary>
    public async Task<bool> ResendAsync(ChatMessage message, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (!IsFailed(message)) return false;
        var me = await _identity.GetAsync(ct).ConfigureAwait(false);
        var data = MeshPacketCodec.TextData(message.Text);
        var publish = message.IsDirect
            ? MeshPacketCodec.BuildPkiPacket(_mqtt.Region, me, message.To,
                _nodes.GetPublicKey(message.To) ?? throw new InvalidOperationException($"No public key known for {MeshPacketCodec.FormatNodeId(message.To)}; wait for its NODEINFO"),
                data)
            : MeshPacketCodec.BuildChannelPacket(_mqtt.Region, me, ResolveChannel(message.Channel), data);
        lock (_gate)
        {
            var i = _messages.FindIndex(m => m.From == message.From && m.PacketId == message.PacketId);
            if (i < 0) return false;
            _messageKeys.Remove((message.From, message.PacketId));
            _messages[i] = _messages[i] with { PacketId = publish.Packet.Id };
            _messageKeys.Add((message.From, publish.Packet.Id));
        }
        _outbound.ForgetFailed(message.PacketId);
        _outbound.Enqueue(publish, OutboundKind.Text); // raises OnSendQueueChanged: the bubble shows queued again
        return true;
    }

    public async Task SendPositionAsync(double latitude, double longitude, int? altitudeMeters = null, CancellationToken ct = default)
    {
        ValidatePoint(latitude, longitude);

        var me = await _identity.GetAsync(ct).ConfigureAwait(false);
        var channel = ResolveChannel(null);
        var now = DateTimeOffset.UtcNow;

        var publish = MeshPacketCodec.BuildChannelPacket(_mqtt.Region, me, channel,
            MeshPacketCodec.PositionData(latitude, longitude, altitudeMeters, now));
        _outbound.Enqueue(publish, OutboundKind.Position);

        _nodes.UpdateLocalNodeList(new NodeStateModel
        {
            Id = me.NodeNum,
            Name = me.LongName,
            Latitude = latitude,
            Longitude = longitude,
            AltitudeMeters = altitudeMeters ?? 0,
            LastSeen = now.UtcDateTime,
            Timestamp = now.UtcDateTime,
            Region = _mqtt.Region,
            GatewayId = me.UserId,
        }, channel.Name);
    }

    public async Task SendNodeInfoAsync(bool wantResponse = false, CancellationToken ct = default)
    {
        var me = await _identity.GetAsync(ct).ConfigureAwait(false);
        var channel = ResolveChannel(null);

        var publish = MeshPacketCodec.BuildChannelPacket(_mqtt.Region, me, channel, MeshPacketCodec.NodeInfoData(me, wantResponse));
        _outbound.Enqueue(publish, OutboundKind.NodeInfo);
        _lastNodeInfoUtc = DateTime.UtcNow;
    }

    /// <summary>
    /// Android's "Request user info": sends our NodeInfo straight to <paramref name="to"/> on the primary channel, asking it
    /// to answer with its own (<c>want_response</c>), so a removed node's current key arrives live at once.
    /// Queued like any publish (paced). It is a separate kind from our broadcast announce, so neither replaces the other.
    /// </summary>
    public async Task RequestUserInfoAsync(uint to, CancellationToken ct = default)
    {
        var me = await _identity.GetAsync(ct).ConfigureAwait(false);
        if (to == me.NodeNum || to == MeshPacketCodec.BroadcastAddress || to < 4)
            throw new ArgumentException("Pick another node.", nameof(to));
        var publish = MeshPacketCodec.BuildChannelPacket(_mqtt.Region, me, ResolveChannel(null), MeshPacketCodec.NodeInfoData(me, wantResponse: true), to);
        _outbound.Enqueue(publish, OutboundKind.Text);
    }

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
        if (draft.Id != 0)
        {
            // Saving an edit of a waypoint deleted meanwhile would bring it back (and step around its lock).
            var stored = _nodes.GetWaypoint(draft.Id) ?? throw new InvalidOperationException("That waypoint was deleted meanwhile.");
            if (!stored.IsModifiableBy(me.NodeNum)) throw new InvalidOperationException("This waypoint is locked by the node that made it.");
        }

        var id = draft.Id != 0 ? draft.Id : MeshCrypto.NewPacketId();
        var name = TrimToBytes(draft.Name, MaxWaypointNameBytes);
        var description = TrimToBytes(draft.Description, MaxWaypointDescriptionBytes);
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
        QueueWaypoint(me, wp);
        _nodes.UpdateWaypoint(new MeshWaypoint(id, me.NodeNum, wp.LatitudeI / 1e7, wp.LongitudeI / 1e7, name, description, icon,
            ExpiryFromWire(wp.Expire), _nodes.LocalWaypointStamp(id), lockedTo, ResolveChannel(null).Name));
        return id;
    }

    /// <summary>
    /// Deletes a waypoint for everyone: re-sends it with <c>expire = 1</c> (how Meshtastic deletes) and removes it here.
    /// Only allowed when it is unlocked or locked to us.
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
        QueueWaypoint(me, wp);
        _nodes.UpdateWaypoint(stored with { ExpiresUtc = DateTime.UnixEpoch.AddSeconds(1), ReceivedUtc = _nodes.LocalWaypointStamp(id) });
    }

    private void QueueWaypoint(MeshIdentity me, Waypoint wp)
    {
        var publish = MeshPacketCodec.BuildChannelPacket(_mqtt.Region, me, ResolveChannel(null), MeshPacketCodec.WaypointData(wp));
        lock (_gate) { _lastWaypointPacket[wp.Id] = publish.Packet.Id; }
        _outbound.Enqueue(publish, OutboundKind.Text);
    }

    private static void ValidatePoint(double latitude, double longitude)
    {
        if (double.IsNaN(latitude) || double.IsNaN(longitude) ||
            latitude < -90 || latitude > 90 || longitude < -180 || longitude > 180)
            throw new ArgumentOutOfRangeException(nameof(latitude), "Latitude/longitude out of range.");
        if (latitude == 0 && longitude == 0)
            throw new ArgumentException("(0,0) is not a valid position.", nameof(latitude));
    }

    /// <summary>Trims text to at most <paramref name="maxBytes"/> UTF-8 bytes without splitting a character (or emoji).</summary>
    internal static string TrimToBytes(string? text, int maxBytes)
    {
        text = text?.Trim() ?? string.Empty;
        if (Encoding.UTF8.GetByteCount(text) <= maxBytes) return text;
        var sb = new StringBuilder();
        var used = 0;
        var e = System.Globalization.StringInfo.GetTextElementEnumerator(text);
        while (e.MoveNext())
        {
            var element = e.GetTextElement();
            var n = Encoding.UTF8.GetByteCount(element);
            if (used + n > maxBytes) break;
            sb.Append(element);
            used += n;
        }
        return sb.ToString().TrimEnd();
    }

    /// <summary>Now on the relay's clock: how our own messages are stamped (see <see cref="IMqttService.RelayClockOffset"/>).</summary>
    private DateTime RelayNowUtc => DateTime.UtcNow + _mqtt.RelayClockOffset;

    private MeshChannel ResolveChannel(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return _channels.Primary ?? throw new InvalidOperationException("No channel configured.");
        return _channels.Channels.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.Ordinal))
            ?? throw new ArgumentException($"Unknown channel '{name}'.", nameof(name));
    }

    private static void ValidateText(string text)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        if (Encoding.UTF8.GetByteCount(text) > MaxTextBytes)
            throw new ArgumentException($"Text exceeds {MaxTextBytes} bytes.", nameof(text));
    }
}
