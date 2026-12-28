using System.Diagnostics;
using Google.Protobuf;
using Meshtastic.Protobufs;
using RelayMessenger.Client.Interops;
using RelayMessenger.Client.Services.Approvals;
using RelayMessenger.Client.Services.Direct;
using RelayMessenger.Client.Services.Mesh;
using RelayMessenger.Client.Services.RelayServices;
using RelayMessenger.Shared;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Client.Services;

/// <summary>
/// Bridges MQTT and the Meshtastic mesh: decodes inbound <c>ServiceEnvelope</c>s (channel AES-CTR and PKI),
/// updates node state / chat, and builds outbound packets.
/// <para>
/// Inbound packets are queued and handled in short time slices, yielding to the browser between slices, so a large
/// history page never freezes the page (Blazor WebAssembly runs on the UI thread). Outbound packets go through the
/// <see cref="OutboundQueue"/>, which paces them to the relay's rate limit.
/// </para>
/// </summary>
public sealed partial class MessageRouterService : Notifications.IHeldDirects
{
    /// <summary>
    /// Texts kept in memory per conversation: the relay's default store size (<c>History:MaxPackets</c>), so a stream
    /// bringing older texts last (newest first) never loses them. The archive on disk keeps only
    /// <see cref="MessageArchive.MaxPerConversation"/>.
    /// </summary>
    internal const int MaxInMemoryPerConversation = 50_000;

    /// <summary>The cap in force (tests lower it).</summary>
    internal int InMemoryCap { get; set; } = MaxInMemoryPerConversation;

    private const int MaxSeen = 2048;
    /// <summary>A request older than this (by its packet time) is not answered.</summary>
    private static readonly TimeSpan MaxRequestAge = TimeSpan.FromMinutes(5);
    /// <summary>At most this many acknowledgments wait to go out, so a burst of direct messages cannot hold up what the user sends.</summary>
    private const int MaxWaitingAcks = 10;
    /// <summary>The same message is acknowledged again only after this long: copies from several gateways arrive closer together, a radio's retries further apart.</summary>
    private static readonly TimeSpan AckAgainAfter = TimeSpan.FromSeconds(5);
    private readonly Dictionary<(uint From, uint Id), DateTime> _acked = new(); // when we last acknowledged a message (guarded by _gate)

    /// <summary>A pause this long between packets means the browser had its turn, so a new slice starts.</summary>
    private static readonly TimeSpan IdleReset = TimeSpan.FromMilliseconds(16);

    /// <summary>One queued delivery; <paramref name="Done"/> completes once it was handled, dropped or failed.</summary>
    private readonly record struct Inbound(MeshDelivery Delivery, TaskCompletionSource? Done = null)
    {
        public string Topic => Delivery.Topic;
    }

    private readonly IMqttService _mqtt;
    private readonly IRelayServicesClient? _services;
    private readonly NodeService _nodes;
    private readonly MeshIdentityService _identity;
    private readonly ChannelService _channels;

    /// <summary>The channels, for position sharing's "which channel carries my position" questions.</summary>
    public ChannelService Channels => _channels;
    private readonly ILogger<MessageRouterService> _logger;
    private readonly OutboundQueue _outbound;
    private readonly MessageArchive? _archive;
    private readonly IStorageInterop? _storage;
    private readonly HashSet<(uint From, uint Id)> _unsent = new(); // our messages that were still waiting when the page closed
    private readonly Dictionary<(uint From, uint Id), byte[]> _unsentSealed = new(); // the packets of the direct ones among them
    private readonly Dictionary<(uint From, uint Id), WebPosition> _sharedPositions = new(); // what our location shares of this visit carried, for a resend
    private readonly Dictionary<uint, (uint From, string Conversation)> _pending = new(); // our messages not yet handed to the relay (saved as pending), by id

    private readonly object _inboxGate = new();
    private readonly Queue<Inbound> _inbox = new();
    private bool _pumping;
    private long _sliceStart;   // Stopwatch timestamp: start of the current run of work without yielding
    private long _lastWorkEnd;  // Stopwatch timestamp: when the last packet was handled

    private readonly object _gate = new();

    private readonly MessageThreads _messages = new(); // the chat; its dedupe is independent of the bounded _seen window
    private readonly HashSet<(uint, uint)> _seen = new();
    private readonly Queue<(uint, uint)> _seenOrder = new();
    private readonly OwnLocation? _ownLocation;
    private Task? _startTask;

    // The channels' keys, made once: they seal and open what goes on web/, and sign every Broadcast text of a channel.
    private readonly ChannelKeyring _keyring;

    public MessageRouterService(
        IMqttService mqtt,
        NodeService nodes,
        MeshIdentityService identity,
        ChannelService channels,
        ILogger<MessageRouterService> logger,
        OutboundQueue? outbound = null,
        MessageArchive? archive = null,
        OwnLocation? ownLocation = null,
        IStorageInterop? storage = null,
        IRelayServicesClient? services = null,
        DeliveryModeService? delivery = null,
        ChannelKeyring? keyring = null,
        IApprovalStates? approvals = null,
        SavedList? list = null,
        IScreen? screen = null,
        ILaterLibraries? libraries = null)
    {
        _list = list;
        _screen = screen;
        _libraries = libraries;
        _keyring = keyring ?? new ChannelKeyring();
        _services = services;
        _delivery = delivery ?? new DeliveryModeService(nodes, storage ?? new MemoryStorage(), identity);
        _contactLinks = new ContactLinks(nodes, identity, _delivery);
        _archive = archive;
        _storage = storage;
        _ownLocation = ownLocation;
        _mqtt = mqtt;
        _nodes = nodes;
        _identity = identity;
        _channels = channels;
        _logger = logger;
        _outbound = outbound ?? new OutboundQueue(mqtt);
        // Node updates without a packet time (our own position) are stamped on the relay's clock too.
        _nodes.RelayNow = () => RelayNowUtc;
        _nodes.Contacts = ContactsWhenKnown;
        // Location switched off, or taken away by the browser: a position of ours that still waits (the relay is away) must not follow.
        if (_ownLocation is not null) _ownLocation.OnChanged += () => { if (_ownLocation.Current is null) _outbound.Drop(OutboundKind.Position, OutboundKind.WebPosition, OutboundKind.PositionReply); };

        _mqtt.RawMessageReceived += OnRawMessage;
        _mqtt.WebMessageReceived += OnWebMessage;
        _mqtt.OnConnectionStatusChanged += OnMqttConnection;
        _outbound.OnChanged += OnOutboundChanged;
        _outbound.OnSent += OnOutboundSent;
        _outbound.OnGivenUp += OnOutboundGivenUp;
        _approvals = approvals;
        _rule = new BroadcastRule(channels, _delivery, () => _approvals);
        if (_approvals is not null) _approvals.Changed += OnApprovalsChanged;
        _channels.OnChannelsChanged += OnApprovalsChanged; // a channel that just came may be approved already
        // Threads are kept by channel name: the messages of a channel that was replaced by another of its name go with it.
        _channels.OnChannelReplaced += name => _ = RemoveReplacedAsync(name);
    }

    // The nodes the user has a conversation with; null while the saved messages are not back yet.
    private IReadOnlyCollection<uint>? ContactsWhenKnown()
    {
        if (!_restored.Task.IsCompleted) return null;
        lock (_gate) { return _messages.DirectPeers().Union(_openedThreads).ToArray(); }
    }

    /// <summary>The clock for the reply throttles (position and NodeInfo) and the age of our requests (tests move it).</summary>
    internal Func<DateTime> Clock { get; set; } = () => DateTime.UtcNow;

    /// <summary>Raised when an outgoing packet is queued or handed to the relay.</summary>
    public event Action? OnSendQueueChanged;

    /// <summary>True while one of our outgoing messages is still waiting to be handed to the relay.</summary>
    public bool IsQueued(ChatMessage message) => message.IsOutgoing && _outbound.IsQueued(message.PacketId);

    /// <summary>
    /// True for an outgoing message that went out once and that the relay did not confirm: it may have it or not. Also for one that was still
    /// on its way when the page closed. Such a message counts as given up (<see cref="IsFailed"/>), and the user can send it again.
    /// </summary>
    public bool IsUnconfirmed(ChatMessage message)
    {
        if (!message.IsOutgoing) return false;
        if (_outbound.Unconfirmed(message.PacketId) is not null || _outbound.UnconfirmedWeb(message.PacketId) is not null) return true;
        lock (_gate) { return _unsent.Contains((message.From, message.PacketId)); }
    }

    /// <summary>True for an outgoing message that was given up: the relay refused it or did not confirm it (see <see cref="OutboundQueue"/>).</summary>
    public bool IsFailed(ChatMessage message)
    {
        if (!message.IsOutgoing) return false;
        if (_outbound.IsFailed(message.PacketId)) return true;
        lock (_gate) { return _unsent.Contains((message.From, message.PacketId)); }
    }

    /// <summary>Outgoing packets waiting to be handed to the relay.</summary>
    public int QueuedCount => _outbound.Count;

    /// <summary>
    /// Continuous inbound work allowed before yielding to the browser (rendering, input). Packets usually arrive one at
    /// a time from MQTTnet's receive loop, so the budget spans consecutive packets, not one pump run. Tests turn it off.
    /// </summary>
    internal TimeSpan InboundSlice { get; set; } = TimeSpan.FromMilliseconds(12);

    /// <summary>Tests: nothing inbound waits or is being handled (what was handed in so far is done, its answers queued).</summary>
    internal bool InboundIdle { get { lock (_inboxGate) { return !_pumping && _inbox.Count == 0; } } }

    /// <summary>How the pump gives the browser its turn (a 1 ms timer); tests replace it.</summary>
    internal Func<Task> YieldToBrowser { get; set; } = () => Task.Delay(1);

    /// <summary>The time kept between our publishes (the shared rate limit).</summary>
    public TimeSpan SendInterval => _outbound.Interval;

    public IReadOnlyList<ChatMessage> Messages
    {
        get { lock (_gate) { return _messages.All(); } }
    }

    /// <summary>
    /// One conversation's messages, oldest first. Costs nothing while it has not changed, and never depends on how many
    /// messages the other conversations hold: use it, not a filter over <see cref="Messages"/>, for anything that runs
    /// while history streams in.
    /// </summary>
    public IReadOnlyList<ChatMessage> MessagesIn(ConversationKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        lock (_gate) { return _messages.In(MessageTombstones.ConversationId(key)); }
    }

    /// <summary>The nodes we have direct messages with.</summary>
    public IReadOnlyList<uint> DirectPeers()
    {
        lock (_gate) { return _messages.DirectPeers(); }
    }

    public event Action<ChatMessage>? OnChatMessage;

    /// <summary>Raised when messages were restored from this device or removed (deleted, trimmed, a channel removed).</summary>
    public event Action? OnMessagesChanged;
    /// <summary>Every decoded inbound packet: topic, packet, and whether the relay sent it as stored history (a fetch) rather than live.</summary>
    public event Action<string, DecodedMeshPacket, bool>? OnPacketDecoded;

    public Task StartAsync(CancellationToken ct = default)
    {
        lock (_gate) { return _startTask ??= StartCoreAsync(ct); }
    }

    private readonly TaskCompletionSource _restored = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// Completes when what this device keeps is back (identity, channels, nodes, DM states, messages), before the relay is
    /// connected, and also when loading it failed: from then on the conversation list says which threads exist.
    /// </summary>
    public Task WhenRestoredAsync() => _restored.Task;

    /// <summary>Whether <see cref="WhenRestoredAsync"/> has completed. Until then a thread's messages and what is known about a person are still to come.</summary>
    public bool IsRestored => _restored.Task.IsCompleted;

    private readonly TaskCompletionSource _listReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly SavedList? _list;
    private readonly IScreen? _screen;
    private readonly ILaterLibraries? _libraries;

    /// <summary>
    /// Completes when the first screen can be drawn: with the saved conversation list, before nodes and messages are read; without one (a first visit)
    /// together with <see cref="WhenRestoredAsync"/>.
    /// </summary>
    public Task WhenListReadyAsync() => _listReady.Task;

    // Whoever waited has drawn (a turn of its own), and the browser shows it.
    private async Task ShownAsync()
    {
        await YieldToBrowser().ConfigureAwait(false);
        if (_screen is not null) await _screen.PaintedAsync().ConfigureAwait(false);
    }

    private async Task StartCoreAsync(CancellationToken ct)
    {
        try
        {
            await _identity.GetAsync(ct).ConfigureAwait(false);
            await NamesReadAsync().ConfigureAwait(false);
            await _channels.EnsureLoadedAsync().ConfigureAwait(false);
            await _delivery.EnsureLoadedAsync().ConfigureAwait(false);
            if (_list is not null && await _list.ReadAsync().ConfigureAwait(false))
            {
                _listReady.TrySetResult();
                await ShownAsync().ConfigureAwait(false);
                _ = _libraries?.LoadAsync(); // fetched while the rest is read; whoever needs them waits for them
            }
            // The saved node database first: keys and removal times must be known before any packet is handled.
            await _nodes.LoadAsync().ConfigureAwait(false);
            // The messages kept on this device, before anything is handled: threads, previews and unread counts are back at once.
            await RestoreMessagesAsync().ConfigureAwait(false);
            await RestoreHeldAsync().ConfigureAwait(false);
        }
        finally
        {
            _restored.TrySetResult();
            _listReady.TrySetResult();
        }
        await ShownAsync().ConfigureAwait(false);
        _ = _libraries?.LoadAsync(); // a first visit

        // Subscribe first: the subscription is kept and applied by the connect before it reports "connected", so nothing
        // can fall between the history sync's connect hole and the live subscription (docs/history-sync-plan.md §4).
        try
        {
            await _mqtt.SubscribeAsync(MeshPacketCodec.RegionSubscription(_mqtt.Region)).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Failed to subscribe to mesh topics");
        }

        try
        {
            await _mqtt.ConnectAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Failed to connect to MQTT broker");
        }
    }

    public DecodedMeshPacket? Decode(byte[] payload)
        => MeshPacketCodec.TryDecode(payload, _channels.Channels, _identity.Current, _nodes.GetSenderKey);

    /// <summary>
    /// A live packet (<c>msh/</c> or <c>web/</c>, never a replayed one) that carries a relay time was handled, in arrival
    /// order. History sync counts it as heard only now: a packet that arrived but was not handled must still be paged.
    /// </summary>
    public event Action<MeshDelivery>? LiveHandled;

    private void OnRawMessage(MeshDelivery d) => Enqueue(new Inbound(d));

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
                if (item.Delivery is { Replayed: false, RelayTime: not null }) LiveHandled?.Invoke(item.Delivery);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to handle MQTT message on {Topic}", item.Topic);
            }
            finally
            {
                item.Done?.TrySetResult();
            }
            _lastWorkEnd = Stopwatch.GetTimestamp();
        }
    }

    private Task ProcessAsync(Inbound item)
        => item.Topic.StartsWith(WebTopic.Prefix, StringComparison.Ordinal)
            ? HandleWebAsync(item.Topic, item.Delivery.Payload, item.Delivery.RelayTime, item.Delivery.Replayed)
            : HandleRawAsync(item.Topic, item.Delivery.Payload, item.Delivery.RelayTime, item.Delivery.Replayed, item.Delivery.ProvenKey);

    /// <summary>
    /// A stored packet from Relay Services (a history page): handled exactly like a live one through the same queue, but as
    /// replayed: the same dedupe, never acknowledged, never put on the air, answered only on <c>web/</c>. Completes once handled.
    /// </summary>
    /// <param name="provenKey">The public key the relay proved for the web session that sent it; null when it proved none.</param>
    public Task HandleReplayedAsync(string topic, byte[] payload, DateTime? relayTimeUtc, byte[]? provenKey = null)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Enqueue(new Inbound(new MeshDelivery(topic, payload, relayTimeUtc, true, provenKey), done));
        return done.Task;
    }

    private async Task HandleRawAsync(string topic, byte[] payload, DateTime? relayTimeUtc = null, bool replayed = false, byte[]? provenKey = null)
    {
        if (!MeshTopic.IsEnvelope(topic)) return;

        var me = _identity.Current;
        var decoded = Decode(payload);
        if (decoded is null) return;
        decoded = decoded with { RelayTimeUtc = relayTimeUtc };

        var packet = decoded.Packet;
        OnPacketDecoded?.Invoke(topic, decoded, replayed);

        if (me is not null && packet.From == me.NodeNum)
        {
            // What one of our own devices sent, live or from history: only our chat and waypoints matter, and duplicates of what
            // we already show are dropped. Our node number in a packet proves nothing (anyone who holds the channel's key can
            // write it): it is ours only when the relay checked our key for it.
            if (provenKey is null || !provenKey.AsSpan().SequenceEqual(me.PublicKey)) return;
            if (decoded.Data?.Portnum == PortNum.TextMessageApp) await HandleOwnTextAsync(decoded, me, replayed).ConfigureAwait(false);
            else if (decoded.Data?.Portnum == PortNum.WaypointApp) HandleOwnWaypoint(decoded);
            return;
        }
        if (!MarkSeen(packet.From, packet.Id))
        {
            // A radio that missed our acknowledgment sends its message again: answer again, as the firmware does for a repeat
            // straight from the sender (NextHopRouter::shouldFilterReceived), not for a copy that was relayed.
            // The same for a routing packet that asks for an acknowledgment (an answer repeated by a radio that missed ours), and for a pin
            // that got one: what we did not take in was not acknowledged, and is not at its repeat.
            if (!replayed && provenKey is null && packet.HopStart > 0 && packet.HopStart == packet.HopLimit &&
                (decoded.Data?.Portnum is PortNum.RoutingApp or PortNum.TextMessageApp || (decoded.Data?.Portnum == PortNum.WaypointApp && WasAcknowledged(packet.From, packet.Id))))
                AnswerWantAck(decoded, me);
            return;
        }
        if (decoded.Data is null && decoded.IsPki && me is not null && packet.To == me.NodeNum && _nodes.GetSenderKey(packet.From) is null)
        {
            // A DM to us from a node whose key we have not learned yet (e.g. history replayed before its NODEINFO):
            // hold it and decode it once that node's NODEINFO arrives, instead of trusting a key in the packet.
            HoldForKey(packet.From, new HeldDm(0, packet.Id, topic, payload, relayTimeUtc, replayed, provenKey));
            return;
        }
        // Hops away (Meshtastic "Hops Away"): set when the sender's firmware fills hop_start.
        if (packet.HopStart > 0 && packet.HopStart >= packet.HopLimit)
            _nodes.UpdateHops(new NodeHops(packet.From, (int)(packet.HopStart - packet.HopLimit), PacketTime(decoded)), decoded.RelayTimeUtc);
        var webProven = !replayed && provenKey is not null;
        // Their web app showed itself on this packet, readable or not: the relay checked its from. History never counts.
        if (decoded.Data is null)
        {
            if (webProven) _nodes.NoteLiveWebProven(packet.From, provenKey!, RelayMsOf(relayTimeUtc) ?? RelayNowMs);
            // We lack its key now, but may get it: joining the channel streams this packet again as history, and that copy
            // must not be dropped as a duplicate of this unreadable one.
            lock (_gate) { _seen.Remove((packet.From, packet.Id)); }
            return;
        }
        // Where to reach this node until its NODEINFO says better (requests go on its recorded channel).
        if (ArrivalChannel(decoded) is { } arrival) _nodes.NoteHeardOn(packet.From, arrival, PacketTime(decoded), decoded.RelayTimeUtc);

        var data = decoded.Data;
        switch (data.Portnum)
        {
            case PortNum.TextMessageApp:
                await HandleTextAsync(decoded, me, replayed, provenKey).ConfigureAwait(false);
                // What a web app sent is confirmed on web/ (HandleTextAsync), at no airtime.
                if (!replayed && provenKey is null) AnswerWantAck(decoded, me);
                break;
            case PortNum.PositionApp:
                await HandlePositionAsync(decoded, me, replayed).ConfigureAwait(false);
                break;
            case PortNum.RoutingApp:
                await HandleRoutingAsync(decoded, me, replayed).ConfigureAwait(false);
                break;
            case PortNum.NodeinfoApp:
                await HandleNodeInfoAsync(decoded, me, replayed).ConfigureAwait(false);
                break;
            case PortNum.NeighborinfoApp:
                HandleNeighborInfo(decoded);
                break;
            case PortNum.WaypointApp:
                await HandleWaypointAsync(decoded, me, replayed, provenKey).ConfigureAwait(false);
                break;
            case PortNum.TelemetryApp:
                HandleTelemetry(decoded);
                break;
        }
        // (it may be the NodeInfo that brought the key)
        if (webProven)
            _nodes.NoteLiveWebProven(packet.From, provenKey, RelayMsOf(relayTimeUtc) ?? RelayNowMs);
    }

    private bool WasAcknowledged(uint from, uint id) { lock (_gate) return _acked.ContainsKey((from, id)); }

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

    /// <summary>
    /// Acknowledges a live packet to us whose sender asked for it (<c>want_ack</c>), as a radio does
    /// (<c>ReliableRouter::sniffReceived</c>): without it the sender's radio transmits the packet again and again and reports
    /// it as undelivered. That is a direct message (a text, or a pin that was taken), or a radio's answer to one of ours (its acknowledgment or error asks too).
    /// It goes back the way the packet came: sealed to the sender for a PKI packet (the firmware's own form when the two share
    /// no channel), else on the packet's channel. Once, and again when the sender repeats the packet.
    /// An answer is acknowledged only when it came straight from its sender (hop limit 0, so it reaches no further) and
    /// without asking in turn.
    /// <para>
    /// An acknowledgment is a broadcast too: a message gets one only while the user sends on Broadcast to that person and, where this relay
    /// asks for it, an admin has approved that. What goes back on a channel needs the same of the channel. It tells nobody who we are:
    /// whoever sealed a message for us has our key.
    /// </para>
    /// <para>
    /// RADIO SAFETY: never for history or an old packet (callers pass only live ones, and the age is checked here), and one
    /// that cannot go out in time is dropped: by then the sender's radio has long stopped waiting, and it would only cost airtime.
    /// </para>
    /// </summary>
    private void AnswerWantAck(DecodedMeshPacket decoded, MeshIdentity? me)
    {
        var packet = decoded.Packet;
        if (me is null || !packet.WantAck || packet.To != me.NodeNum || IsStaleRequest(decoded)) return;
        var answer = decoded.Data?.Portnum == PortNum.RoutingApp;
        if (answer && (packet.HopStart == 0 || packet.HopStart != packet.HopLimit)) return;
        if ((decoded.IsPki || !answer) && !SendsOnBroadcast(ConversationKey.ForDirect(packet.From))) return; // a message, also one under a channel's key
        if (_outbound.CountOf(OutboundKind.Ack) >= MaxWaitingAcks) return;

        var data = MeshPacketCodec.AckData(packet.Id);
        var hops = answer ? 0 : MeshPacketCodec.ResponseHopLimit(packet);
        MeshPublish ack;
        if (decoded.IsPki)
        {
            if (_nodes.GetSenderKey(packet.From) is not { } key) return;
            ack = MeshPacketCodec.BuildPkiPacket(_mqtt.Region, me, packet.From, key, data, hopLimit: hops);
        }
        else
        {
            if (ArrivalChannel(decoded) is not { } name || !SendsBroadcastOn(name)) return;
            ack = MeshPacketCodec.BuildChannelPacket(_mqtt.Region, me, ResolveChannel(name), data, packet.From, hopLimit: hops);
        }
        var now = Clock();
        lock (_gate)
        {
            if (_acked.TryGetValue((packet.From, packet.Id), out var last) && now - last < AckAgainAfter) return;
            if (_acked.Count >= 100) foreach (var old in _acked.Where(a => now - a.Value > MaxRequestAge).Select(a => a.Key).ToList()) _acked.Remove(old);
            _acked[(packet.From, packet.Id)] = now;
        }
        _outbound.Enqueue(ack, OutboundKind.Ack, packet.Id, MaxRequestAge);
    }

    /// <summary>
    /// A routing packet to us. An error or acknowledgment for one of our direct texts or pins (matched by its request id, and only
    /// when it comes from the node it went to) marks it, live or from history alike
    /// (<see cref="MarkReceipts"/>); "no response" ends one of our position requests; an answer that asks for an acknowledgment
    /// gets one.
    /// <para>
    /// RADIO SAFETY: the answer to an answer and the NodeInfo after a missing key are the only sends here, and both need a live
    /// packet (<paramref name="replayed"/> false) that is not old (<see cref="IsStaleRequest"/>).
    /// </para>
    /// </summary>
    private async Task HandleRoutingAsync(DecodedMeshPacket decoded, MeshIdentity? me, bool replayed)
    {
        if (me is null || decoded.Packet.To != me.NodeNum) return;
        Routing routing;
        try { routing = Routing.Parser.ParseFrom(decoded.Data!.Payload); }
        catch (InvalidProtocolBufferException) { return; }

        var packet = decoded.Packet;
        var requestId = decoded.Data.RequestId;
        if (routing.VariantCase == Routing.VariantOneofCase.ErrorReason && requestId != 0)
        {
            await Pins.LoadAsync().ConfigureAwait(false); // it may be about a pin from before the page was loaded
            switch (routing.ErrorReason)
            {
                case Routing.Types.Error.NoResponse:
                    ClearNoResponse(packet.From, requestId);
                    break;
                case Routing.Types.Error.None:
                    MarkReceipts(packet.From, [requestId], Receipt.Delivered);
                    break;
                case Routing.Types.Error.PkiUnknownPubkey:
                    var repair = !replayed && !IsStaleRequest(decoded) && AwaitsConfirmation(packet.From, requestId);
                    MarkReceipts(packet.From, [requestId], Receipt.NeedsKey);
                    if (repair)
                    {
                        await _delivery.NoteKnowsUsAsync(packet.From, false).ConfigureAwait(false);
                        SendNodeInfoForMissingKey(decoded, me);
                    }
                    break;
                case Routing.Types.Error.NoChannel:
                    MarkReceipts(packet.From, [requestId], Receipt.Unreadable);
                    break;
            }
        }
        if (!replayed) AnswerWantAck(decoded, me);
    }

    private void ClearNoResponse(uint from, uint requestId)
    {
        lock (_gate)
        {
            if (!_requests.TryGetValue(from, out var pending) || !pending.Ids.Contains(requestId)) return;
            pending.Status = new PositionRequestStatus(PositionRequestState.NoPositionReturned);
        }
        OnPositionRequestChanged?.Invoke();
    }

    /// <summary>True when <paramref name="id"/> is a Broadcast text or pin of ours to <paramref name="peer"/> that is not confirmed yet.</summary>
    private bool AwaitsConfirmation(uint peer, uint id)
    {
        if (Pins.Sent(id) is var (_, place)) return place.Peer == peer && place is { Mode: DeliveryMode.Broadcast, Receipt: not Receipt.Delivered };
        lock (_gate)
        {
            return _identity.Current is { } me
                && _messages.Find(DirectId(peer), me.NodeNum, id) is { Mode: DeliveryMode.Broadcast, Receipt: not Receipt.Delivered };
        }
    }

    /// <summary>
    /// The channel (one of ours) a decoded packet came in on; null for a direct (PKI) message, an unreadable packet, or a
    /// name the envelope claims that we do not hold.
    /// </summary>
    private string? ArrivalChannel(DecodedMeshPacket decoded)
        => decoded.IsPki || decoded.Data is null || decoded.ChannelName is not { } name || _channels.Find(name) is null ? null : name;

    /// <summary>
    /// True when a request is older than <see cref="MaxRequestAge"/> by its packet time. Age only: callers must also refuse
    /// history (the <c>replayed</c> flag) themselves.
    /// </summary>
    private bool IsStaleRequest(DecodedMeshPacket decoded) => RelayNowUtc - PacketTime(decoded) > MaxRequestAge;

    /// <summary>The channel a packet came in on; null for a direct (PKI) message, which is never on the map's primary channel.</summary>
    private static string? SourceChannel(DecodedMeshPacket decoded) => decoded.IsPki ? null : decoded.ChannelName;

    /// <summary>
    /// When a packet was received: the gateway's <c>rx_time</c> when set, else the time the relay stored it (so
    /// replayed history keeps its real time and newest-wins checks hold in any arrival order), else now.
    /// Never in the future. All of it on the relay's clock: this device's may be off by any amount.
    /// </summary>
    private DateTime PacketTime(DecodedMeshPacket decoded)
    {
        var now = RelayNowUtc;
        var t = decoded.Packet.RxTime != 0 ? DateTimeOffset.FromUnixTimeSeconds(decoded.Packet.RxTime).UtcDateTime : decoded.RelayTimeUtc ?? now;
        return t > now ? now : t;
    }

    private static long? RelayMsOf(DateTime? relayTimeUtc)
        => relayTimeUtc is { } t ? new DateTimeOffset(DateTime.SpecifyKind(t, DateTimeKind.Utc)).ToUnixTimeMilliseconds() : null;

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

    private void AddMessage(ChatMessage msg, bool replayed = false, bool pending = false, byte[]? sealedPacket = null)
    {
        // Deleted on this device: history or another copy must not bring it back.
        if (_archive?.Tombstones.IsHidden(msg, replayed) == true) return;
        msg = WithEarlyReceipt(msg);
        List<ChatMessage> trimmed;
        ChatMessage? delivered = null;
        lock (_gate)
        {
            if (_messages.Add(msg))
            {
                if (pending) PendLocked(msg);
                trimmed = _messages.Trim(MessageTombstones.ConversationId(msg), InMemoryCap);
                foreach (var m in trimmed) ForgetLocked(m);
            }
            // The same message can arrive twice (live echo, replay overlap after a long gap): keep one. A relay copy of
            // our message that still waits for its confirmation, was given up, or came back as failed after a reload, shows
            // that it did arrive. Only the way it goes now: the copy that went Direct says nothing about Broadcast.
            else if (msg.IsOutgoing && _messages.Find(MessageTombstones.ConversationId(msg), msg.From, msg.PacketId) is { } ours && ours.Mode == msg.Mode
                && (_unsent.Remove((msg.From, msg.PacketId)) | _outbound.MarkArrived(msg.PacketId)))
            {
                _unsentSealed.Remove((msg.From, msg.PacketId));
                _pending.Remove(msg.PacketId);
                delivered = ours;
                trimmed = [];
            }
            else return;
        }
        if (delivered is not null)
        {
            _archive?.Save(delivered, false);
            OnSendQueueChanged?.Invoke(); // the bubble now says it was delivered
            return;
        }
        if (trimmed.Count > 0) _archive?.Remove(trimmed);
        if (trimmed.Contains(msg)) return; // older than the newest kept ones of its conversation
        _archive?.Save(msg, pending, sealedPacket: sealedPacket);
        OnChatMessage?.Invoke(msg);
    }

    private async Task RestoreMessagesAsync()
    {
        if (_archive is null) return;
        var snapshot = await _archive.LoadAsync().ConfigureAwait(false);
        lock (_gate)
        {
            foreach (var m in snapshot.Messages) _messages.Add(m);
            foreach (var k in snapshot.Unsent) _unsent.Add((k.From, k.Id));
            foreach (var (k, packet) in snapshot.Sealed) _unsentSealed[(k.From, k.Id)] = packet;
        }
        if (snapshot.Messages.Count > 0) OnMessagesChanged?.Invoke();
    }

    /// <summary>
    /// A sent message stops being "pending" in the saved copy once it left the queue (handed to the relay); one given up
    /// stays pending, so it also comes back as one the user can send again.
    /// </summary>
    private void OnOutboundChanged()
    {
        if (_archive is not null)
        {
            List<ChatMessage> sent = [];
            lock (_gate)
            {
                foreach (var (id, (from, conversation)) in _pending.Where(p => !_outbound.IsQueued(p.Key) && !_outbound.IsFailed(p.Key)).ToArray())
                {
                    _pending.Remove(id);
                    if (_messages.Find(conversation, from, id) is { } message) sent.Add(message);
                }
            }
            foreach (var m in sent) _archive.Save(m, false);
        }
        OnSendQueueChanged?.Invoke();
    }

    // A channel replaced right after the start, from a link the app was opened with: what is still being read is the old channel's.
    private async Task RemoveReplacedAsync(string channelName)
    {
        await WhenRestoredAsync().ConfigureAwait(false);
        RemoveChannelMessages(channelName);
    }

    /// <summary>The channel of this name is gone: deletes the chat held for it, and nobody counts as heard on it. Returns how many messages were removed.</summary>
    public int RemoveChannelMessages(string channelName)
    {
        ArgumentNullException.ThrowIfNull(channelName);
        _nodes.ForgetHeardOn(channelName);
        return RemoveMessages(m => !m.IsMessage && m.Channel == channelName).Count;
    }

    /// <summary>Removes the messages <paramref name="match"/> picks, here and from this device's saved copy. Returns them.</summary>
    public IReadOnlyList<ChatMessage> RemoveMessages(Func<ChatMessage, bool> match)
    {
        ArgumentNullException.ThrowIfNull(match);
        List<ChatMessage> removed;
        lock (_gate)
        {
            removed = _messages.Remove(match);
            foreach (var m in removed) ForgetLocked(m);
        }
        if (removed.Count == 0) return removed;
        _archive?.Remove(removed);
        OnMessagesChanged?.Invoke();
        return removed;
    }

    /// <summary>What is kept about a message beside it goes with it. Call under <c>_gate</c>.</summary>
    private void ForgetLocked(ChatMessage m)
    {
        _unsent.Remove((m.From, m.PacketId));
        _unsentSealed.Remove((m.From, m.PacketId));
        _sharedPositions.Remove((m.From, m.PacketId));
        if (m.IsOutgoing) _pending.Remove(m.PacketId);
    }

    /// <summary>The message waits for the relay. Call under <c>_gate</c>.</summary>
    private void PendLocked(ChatMessage m) => _pending[m.PacketId] = (m.From, MessageTombstones.ConversationId(m));

    private static string DirectId(uint peer) => MessageTombstones.ConversationId(ConversationKey.ForDirect(peer));

    /// <summary>Our own identity once it is loaded (null before): for what names our own node.</summary>
    public MeshIdentity? Me => _identity.Current;

    private void OnOutboundSent(OutboundKind kind, uint packetId)
    {
        if (kind == OutboundKind.NodeInfo) ConfirmNames(packetId);
        if (kind == OutboundKind.WebNodeInfo) SettleWebAnnounce(packetId, AnnounceState.Sent);
        if (kind == OutboundKind.Position)
        {
            (uint Id, string Key, double Latitude, double Longitude, int Bits)? sent;
            lock (_gate) { sent = _positionSending; }
            if (sent is { } p && p.Id == packetId) OnPositionConfirmed?.Invoke(p.Key, p.Latitude, p.Longitude, p.Bits);
        }
    }

    /// <summary>Now on the relay's clock: how our own messages are stamped (see <see cref="IMqttService.RelayClockOffset"/>).</summary>
    public DateTime RelayNowUtc => Clock() + _mqtt.RelayClockOffset;
}
